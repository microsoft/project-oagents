using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using static Oagents.Streams.Nats.Tests.Kit;

namespace Oagents.Streams.Nats.Tests;

/// <summary>
/// Silos and clients create the cluster's streams, and the silos its consumer, when they're missing, and never change ones that
/// exist; with provisioning off, they only use them.
/// </summary>
public sealed class ProvisioningTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WhicheverPublishesFirstCreatesTheStreams()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var nats = streams.Connect();

        await new NatsStreamTransport(nats).PublishAsync(Reading("s-1", 1), CancellationToken);

        Assert.Equal(1, await streams.CountAsync(streams.Names.Stream, CancellationToken));
        Assert.Equal(0, await streams.CountAsync(streams.Names.QuarantineStream, CancellationToken));
        var created = (await streams.JetStream.GetStreamAsync(streams.Names.Stream, cancellationToken: CancellationToken)).Info.Config;
        Assert.Equal(streams.Names.Subjects, Assert.Single(created.Subjects!));
        Assert.Equal(StreamConfigRetention.Limits, created.Retention);
        Assert.Equal(StreamConfigStorage.File, created.Storage);
        Assert.Equal(TimeSpan.FromDays(7), created.MaxAge);
        Assert.Equal(TimeSpan.FromMinutes(2), created.DuplicateWindow);
    }

    [Fact]
    public async Task WithoutProvisioningNothingIsCreated()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var nats = streams.Connect(options => options.Provision = false);

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => new NatsStreamTransport(nats).PublishAsync(Reading("s-1", 1), CancellationToken).AsTask());
        var binding = await Assert.ThrowsAsync<NatsJSApiException>(() => nats.GetConsumerAsync(CancellationToken).AsTask());

        Assert.Equal(404, binding.Error.Code);
    }

    [Fact]
    public async Task WithoutProvisioningASiloNeedsTheQuarantineToo()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await streams.JetStream.CreateStreamAsync(new StreamConfig(streams.Names.Stream, [streams.Names.Subjects]), CancellationToken);
        await streams.JetStream.CreateConsumerAsync(streams.Names.Stream, Dispatch(streams), CancellationToken);
        await using var nats = streams.Connect(options => options.Provision = false);

        var binding = await Assert.ThrowsAsync<InvalidOperationException>(() => nats.GetConsumerAsync(CancellationToken).AsTask());
        Assert.Contains($"no quarantine stream, '{streams.Names.QuarantineStream}'", binding.Message, StringComparison.Ordinal);

        await streams.JetStream.CreateStreamAsync(new StreamConfig(streams.Names.QuarantineStream, [streams.Names.QuarantineSubjects]), CancellationToken);
        Assert.Equal(NatsStreamNames.Consumer, (await nats.GetConsumerAsync(CancellationToken)).Info.Config.DurableName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStreamWithTheQuarantinesSubjectsIsNamed(bool provision)
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();

        // As the quarantine was named before the journal tap: JetStream doesn't share its subjects with a stream of another name.
        var former = streams.Names.Stream + "_quarantine";
        await streams.JetStream.CreateStreamAsync(new StreamConfig(former, [streams.Names.QuarantineSubjects]), CancellationToken);
        if (!provision)
        {
            await streams.JetStream.CreateStreamAsync(new StreamConfig(streams.Names.Stream, [streams.Names.Subjects]), CancellationToken);
            await streams.JetStream.CreateConsumerAsync(streams.Names.Stream, Dispatch(streams), CancellationToken);
        }

        await using var nats = streams.Connect(options => options.Provision = provision);

        var binding = await Assert.ThrowsAsync<InvalidOperationException>(() => nats.GetConsumerAsync(CancellationToken).AsTask());
        Assert.Contains($"Stream '{former}' has some of the subjects of stream '{streams.Names.QuarantineStream}'", binding.Message, StringComparison.Ordinal);

        // Once it's gone, the quarantine can be created: by the silos, or as with NACK.
        await streams.JetStream.DeleteStreamAsync(former, CancellationToken);
        if (!provision)
        {
            await streams.JetStream.CreateStreamAsync(new StreamConfig(streams.Names.QuarantineStream, [streams.Names.QuarantineSubjects]), CancellationToken);
        }

        Assert.Equal(NatsStreamNames.Consumer, (await nats.GetConsumerAsync(CancellationToken)).Info.Config.DurableName);
    }

    [Fact]
    public async Task StreamsThatExistKeepTheirSettings()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();

        // As whatever manages them, such as NACK, would create them.
        var managed = new StreamConfig(streams.Names.Stream, [streams.Names.Subjects]) { MaxAge = TimeSpan.FromHours(1), Storage = StreamConfigStorage.Memory };
        await streams.JetStream.CreateStreamAsync(managed, CancellationToken);
        await using var nats = streams.Connect(options => (options.AckWait, options.MaxAckPending) = (TimeSpan.FromSeconds(45), 250));

        var consumer = await nats.GetConsumerAsync(CancellationToken);

        var kept = (await streams.JetStream.GetStreamAsync(streams.Names.Stream, cancellationToken: CancellationToken)).Info.Config;
        Assert.Equal(TimeSpan.FromHours(1), kept.MaxAge);
        Assert.Equal(StreamConfigStorage.Memory, kept.Storage);
        Assert.Equal(0, await streams.CountAsync(streams.Names.QuarantineStream, CancellationToken));
        Assert.Equal(NatsStreamNames.Consumer, consumer.Info.Config.DurableName);
        Assert.Equal(ConsumerConfigAckPolicy.Explicit, consumer.Info.Config.AckPolicy);
        Assert.Equal(TimeSpan.FromSeconds(45), consumer.Info.Config.AckWait);
        Assert.Equal(250, consumer.Info.Config.MaxAckPending);
        Assert.Equal(-1, consumer.Info.Config.MaxDeliver);
        Assert.Equal(streams.Names.Subjects, consumer.Info.Config.FilterSubject);
    }

    // The dispatch consumer, as whatever manages the streams, such as NACK, would create it.
    private static ConsumerConfig Dispatch(TestStreams streams) =>
        new(NatsStreamNames.Consumer) { DurableName = NatsStreamNames.Consumer, AckPolicy = ConsumerConfigAckPolicy.Explicit, FilterSubject = streams.Names.Subjects };
}
