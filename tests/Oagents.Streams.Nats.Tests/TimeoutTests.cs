using System.Diagnostics;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream.Models;
using static Oagents.Streams.Nats.Tests.Kit;

namespace Oagents.Streams.Nats.Tests;

/// <summary>
/// A publish waits for NATS for as long as its timeout, whichever of NATS.Net's own comes first, then fails with
/// <see cref="TimeoutException"/>; a process's other requests keep NATS.Net's timeout, so the silos try again soon.
/// </summary>
public sealed class TimeoutTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutProvisioningAPublishThatNatsDoesntAnswerFailsAfterItsTimeout()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        await streams.JetStream.CreateStreamAsync(new StreamConfig(streams.Names.Stream, [streams.Names.Subjects]), CancellationToken);

        // Longer than NATS.Net's own timeout for requests, 5 seconds, after which it reports a publish as it would one to a
        // subject that no stream has, which a process that doesn't provision streams would pass on.
        var timeout = TimeSpan.FromSeconds(6);
        await using var nats = streams.Connect(options => (options.Url, options.Provision, options.PublishTimeout) = (proxy.Url, false, timeout));
        var transport = new NatsStreamTransport(nats);
        await transport.PublishAsync(Reading("s-1", 1), CancellationToken);

        proxy.Stall();
        var late = Reading("s-1", 2);
        var waited = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => transport.PublishAsync(late, CancellationToken).AsTask());
        Assert.InRange(waited.Elapsed, timeout, timeout + TimeSpan.FromSeconds(2));

        // What NATS takes once it answers, it keeps: publishing the event again keeps it once.
        proxy.Flow();
        await transport.PublishAsync(late, CancellationToken);
        Assert.Equal(2, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task APublishThatNatsDoesntReadFailsAfterItsTimeout()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        var timeout = TimeSpan.FromSeconds(8);
        await using var nats = streams.Connect(options => (options.Url, options.PublishTimeout) = (proxy.Url, timeout));
        await new NatsStreamTransport(nats).PublishAsync(Reading("s-1", 1), CancellationToken);

        // NATS reads nothing: what the process writes fills the connection, then NATS.Net's buffer, after which NATS.Net gives up
        // on each publish that waits to be written after 5 seconds, its own timeout for commands. Each still fails after the
        // publish timeout, as one that NATS doesn't answer.
        proxy.Stall();
        var payload = new byte[512 * 1024];
        var waited = Stopwatch.StartNew();
        var failures = await Task.WhenAll(Enumerable.Range(0, 64).Select(async index =>
        {
            try
            {
                await nats.PublishAsync(streams.Names.Stream, streams.Names.SubjectOf("com.contoso.streams.bulk.v1"), payload, new NatsHeaders(), $"bulk-{index}", CancellationToken);
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }));
        var elapsed = waited.Elapsed;

        // Once NATS reads again, a publish goes through, once what the process held is written.
        proxy.Flow();
        await nats.PublishAsync(streams.Names.Stream, streams.Names.SubjectOf("com.contoso.streams.bulk.v1"), payload, new NatsHeaders(), "bulk-0", CancellationToken);

        Assert.All(failures, failure => Assert.IsType<TimeoutException>(failure));
        Assert.InRange(elapsed, timeout, timeout + TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AProcessStopsThoughNatsDoesntRead()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        var nats = streams.Connect(options => (options.Url, options.PublishTimeout) = (proxy.Url, TimeSpan.FromSeconds(1)));
        await new NatsStreamTransport(nats).PublishAsync(Reading("s-1", 1), CancellationToken);

        // NATS reads nothing, and the process stops with what NATS.Net couldn't write: closing the connection doesn't fail, so
        // the process's other services stop too.
        proxy.Stall();
        var payload = new byte[512 * 1024];
        await Task.WhenAll(Enumerable.Range(0, 64).Select(index => Assert.ThrowsAsync<TimeoutException>(
            () => nats.PublishAsync(streams.Names.Stream, streams.Names.SubjectOf("com.contoso.streams.bulk.v1"), payload, new NatsHeaders(), $"bulk-{index}", CancellationToken).AsTask())));
        await nats.DisposeAsync();
        proxy.Flow();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASilosPublishTimeoutIsShorterThanOrleansResponseTimeout(bool streamReadings)
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();

        // An outbox expects a publisher's answer within Orleans' response timeout, 30 seconds unless set, then tries again: a
        // publish that went on longer would overlap the next. A silo checks as it starts, with the journal tap alone too.
        var starting = TapCluster(streams, streamReadings, options => options.PublishTimeout = TimeSpan.FromSeconds(30)).StartAsync(CancellationToken);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => starting);
        Assert.Contains(Flatten(failure), exception => exception is OptionsValidationException && exception.Message.Contains("PublishTimeout must be shorter on silos", StringComparison.Ordinal));

        static IEnumerable<Exception> Flatten(Exception exception) =>
            exception is AggregateException aggregate ? aggregate.InnerExceptions.SelectMany(Flatten).Prepend(exception)
            : exception.InnerException is { } inner ? Flatten(inner).Prepend(exception)
            : [exception];
    }

    [Fact]
    public async Task BindingToTheConsumerDoesntWaitAsLongAsAPublish()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();

        // A publish may wait out a NATS failover, but the silo's dispatch loop, which binds again whenever binding fails, keeps
        // NATS.Net's own timeout for requests, so it tries again soon once NATS answers.
        await using var nats = streams.Connect(options => (options.Url, options.PublishTimeout) = (proxy.Url, TimeSpan.FromMinutes(5)));
        await nats.GetConsumerAsync(CancellationToken);

        proxy.Stall();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        patience.CancelAfter(TimeSpan.FromSeconds(20));
        var waited = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => nats.GetConsumerAsync(patience.Token).AsTask());
        Assert.False(failure is OperationCanceledException, $"Binding waited as long as a publish would: {failure}");
        Assert.InRange(waited.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8));
        proxy.Flow();
    }
}
