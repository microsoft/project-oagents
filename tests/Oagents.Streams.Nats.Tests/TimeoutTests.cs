using System.Diagnostics;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream.Models;
using Oagents.Testing;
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
        Assert.InRange(waited.Elapsed, timeout - TimerSlack, timeout + TimeSpan.FromSeconds(2));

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
        Assert.InRange(elapsed, timeout - TimerSlack, timeout + TimeSpan.FromSeconds(3));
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
    public async Task AWatchThatNatsDoesntAnswerFailsAfterItsTimeoutOrWhenTheCallerStops()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        var timeout = TimeSpan.FromSeconds(2);
        await using var nats = streams.Connect(options => (options.Url, options.PublishTimeout) = (proxy.Url, timeout));
        await (await nats.SubscribeAsync(streams.Names.EphemeralSubjects, queueGroup: null, confirm: true, static _ => { }, CancellationToken)).DisposeAsync();

        // NATS doesn't answer, though the connection stays: NATS.Net would wait for its PONG until its own ping timer gave up,
        // minutes later.
        proxy.Stall();
        var waited = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => nats.SubscribeAsync(streams.Names.EphemeralSubjects, queueGroup: null, confirm: true, static _ => { }, CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(20), CancellationToken));
        Assert.InRange(waited.Elapsed, timeout - TimerSlack, timeout + TimeSpan.FromSeconds(2));

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        caller.CancelAfter(TimeSpan.FromMilliseconds(500));
        waited.Restart();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nats.SubscribeAsync(streams.Names.EphemeralSubjects, queueGroup: null, confirm: true, static _ => { }, caller.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(20), CancellationToken));
        Assert.InRange(waited.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
        proxy.Flow();
    }

    [Fact]
    public async Task AWatchWhoseSetupFailsLeavesNoSubscriptionOnceNatsReadsAgain()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var proxy = new NatsProxy(NatsServer.Url);
        await using var streams = new TestStreams();
        var timeout = TimeSpan.FromSeconds(4);
        await using var nats = streams.Connect(options => (options.Url, options.PublishTimeout) = (proxy.Url, timeout));
        await new NatsStreamTransport(nats).PublishAsync(Reading("s-1", 1), CancellationToken);

        // NATS stops reading just after the watch's SUB, and what the process writes then fills its buffers: when the watch's
        // setup times out, an UNSUB written at once would wait for room, give up after NATS.Net's command timeout, 5 seconds,
        // and be lost, NATS.Net writing it once; and NATS would keep the subscription.
        proxy.Stall();
        var watching = nats.SubscribeAsync(streams.Names.EphemeralSubjects, queueGroup: null, confirm: true, static _ => { }, CancellationToken).AsTask();
        var payload = new byte[512 * 1024];
        var flood = Task.WhenAll(Enumerable.Range(0, 64).Select(async index =>
        {
            try
            {
                await nats.PublishCoreAsync($"oagents.{streams.ClusterName}.flood", payload, new NatsHeaders(), CancellationToken);
            }
            catch (TimeoutException)
            {
            }
        }));
        await Assert.ThrowsAsync<TimeoutException>(() => watching.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken));
        await flood.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(7), CancellationToken);

        // Once NATS reads again, the watch's subscription goes: a request on its subjects finds no one to answer it.
        proxy.Flow();
        var subject = streams.Names.EphemeralSubjectOf("com.contoso.probes.sent.v1");
        var answered = await Eventually.ReadAsync(
            async () =>
            {
                try
                {
                    await streams.RequestAsync(subject, CancellationToken);
                    return "answered";
                }
                catch (NatsNoRespondersException)
                {
                    return "no one";
                }
                catch (NatsNoReplyException)
                {
                    return "held";
                }
            },
            outcome => outcome == "no one",
            TimeSpan.FromSeconds(30),
            CancellationToken);
        Assert.Equal("no one", answered);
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
