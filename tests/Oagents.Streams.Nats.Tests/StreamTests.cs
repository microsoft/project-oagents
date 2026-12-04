using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.JetStream;
using Oagents.Testing;
using Orleans.Durable.Journaling.Json;
using static Oagents.Streams.Nats.Tests.Kit;

namespace Oagents.Streams.Nats.Tests;

/// <summary>
/// A stream topic's events go through NATS JetStream, from clients, agents and producers outside the cluster, to each of the
/// topic's subscribers once; what the cluster can't take goes to the quarantine.
/// </summary>
public sealed class StreamTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AClientsEventReachesEverySubscriberThroughTheStream()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);

        // Whichever publishes first, the client or a silo starting, creates the streams. A caller that publishes an event again,
        // as when it retries, publishes it once.
        var reading = Reading("s-1", 7);
        await cluster.Agents.PublishAsync(reading, CancellationToken);
        await cluster.Agents.PublishAsync(reading, CancellationToken);

        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-1", reading.Id, CancellationToken));
        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "audit", "s-1", reading.Id, CancellationToken));
        Assert.Equal(1, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task AnEventThatWaitedOutAnOutageIsStillDelivered()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).UseFakeTime().StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);

        // The silos' clock is past the inboxes' deduplication window when the event reaches them, as after a long outage: the
        // silos hand it over with their own time, which inboxes admit, rather than the stream's.
        await cluster.AdvanceTimeAsync(TimeSpan.FromHours(8), CancellationToken);
        var reading = Reading("s-11", 1);
        await streams.PublishAsync(streams.Names.SubjectOf(MeasuredType), AgentEventJsonFormat.Serialize(reading), contentType: null, CancellationToken);

        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-11", reading.Id, CancellationToken));
        Assert.Equal(0, await streams.CountAsync(streams.Names.QuarantineStream, CancellationToken));
    }

    [Fact]
    public async Task AnAgentsEventsReachEverySubscriberThroughTheStream()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);

        await cluster.Agents.SendAsync(new AgentId("sensor", "s-2"), new Sampled(0, 3), CancellationToken);

        var tallies = await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "tally", "s-2")), found => found.Count >= 3, TimeSpan.FromSeconds(30), CancellationToken);
        var audits = await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "audit", "s-2")), found => found.Count >= 3, TimeSpan.FromSeconds(30), CancellationToken);
        Assert.All(tallies.Concat(audits), tally => Assert.Equal(1, tally.Count));
        Assert.Equal(tallies.Select(tally => tally.EventId).Order(), audits.Select(tally => tally.EventId).Order());

        // The stream keeps the events as their publisher wrote them, for readers outside the cluster too.
        var messages = await streams.ReadAsync(streams.Names.Stream, 3, CancellationToken);
        Assert.All(messages, message => Assert.Equal(streams.Names.SubjectOf(MeasuredType), message.Subject));
        Assert.All(messages, message => Assert.Equal(AgentEventProtobufFormat.MediaType, (string?)message.Headers?["Content-Type"]));
        var events = messages.Select(message => AgentEventProtobufFormat.Deserialize(message.Data)).ToList();
        Assert.Equal(tallies.Select(tally => tally.EventId).Order(), events.Select(@event => @event.Id).Order());
        Assert.All(events, @event => Assert.Equal($"oagents://{streams.ClusterName}/sensor/s-2", @event.Source));
    }

    [Fact]
    public async Task EventsFromProducersOutsideTheClusterReachTheirSubscribers()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);

        // Structured JSON, as producers mostly write CloudEvents, whether they say so or not, and protobuf.
        var subject = streams.Names.SubjectOf(MeasuredType);
        AgentEvent unsaid = Reading("s-3", 1), said = Reading("s-3", 2), protobuf = Reading("s-3", 3);
        await streams.PublishAsync(subject, AgentEventJsonFormat.Serialize(unsaid), contentType: null, CancellationToken);
        await streams.PublishAsync(subject, AgentEventJsonFormat.Serialize(said), "application/cloudevents+json; charset=utf-8", CancellationToken);
        await streams.PublishAsync(subject, AgentEventProtobufFormat.Serialize(protobuf), AgentEventProtobufFormat.MediaType, CancellationToken);

        foreach (var reading in (AgentEvent[])[unsaid, said, protobuf])
        {
            Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-3", reading.Id, CancellationToken));
        }
    }

    [Fact]
    public async Task OnlyAStreamTopicsEventsGoThroughTheStream()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);

        var note = AgentEvent.Create(Guid.NewGuid().ToString("N"), NotedType, "urn:contoso:sensors", new Noted("calibrated"), StreamsJsonContext.Default.Noted) with { Subject = "s-4" };
        await cluster.Agents.PublishAsync(note, CancellationToken);

        Assert.Equal(new Tallied(note.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-4", note.Id, CancellationToken));
        Assert.Equal(0, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task AClientsPublishThatTheStreamRefusesFails()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);
        await streams.LimitMessageSizeAsync(16, CancellationToken);

        var refusal = await Assert.ThrowsAsync<NatsJSApiException>(() => cluster.Agents.PublishAsync(Reading("s-5", 1), CancellationToken).AsTask());

        Assert.Equal(10054, refusal.Error.ErrCode);
        Assert.Equal(0, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task AnAgentsEventThatTheStreamRefusesIsPublishedAgainUntilTheStreamTakesIt()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);
        await streams.LimitMessageSizeAsync(16, CancellationToken);

        // The sensor's turn commits its reading, which its outbox hands to the stream again, after 1, 2, 4… seconds.
        var sensor = new AgentId("sensor", "s-6");
        await cluster.Agents.SendAsync(sensor, new Sampled(0, 1), CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken);
        Assert.Empty(TalliesOf(cluster, "tally", "s-6"));
        Assert.Equal(0, await streams.CountAsync(streams.Names.Stream, CancellationToken));

        await streams.LimitMessageSizeAsync(-1, CancellationToken);

        var tallies = await Eventually.ReadAsync(() => Task.FromResult(TalliesOf(cluster, "tally", "s-6")), found => found.Count > 0, TimeSpan.FromSeconds(60), CancellationToken);
        Assert.Equal(1, Assert.Single(tallies).Count);
        Assert.Equal(1, await streams.CountAsync(streams.Names.Stream, CancellationToken));
        Assert.Empty(await cluster.DeadLetters.GetAsync(sensor, CancellationToken));
    }

    [Fact]
    public async Task EachSubscriberHandlesEveryEventOnceThoughASiloGoesAway()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).WithSilos(2).StartAsync(CancellationToken);
        const int Sensors = 4;
        const int Readings = 50;

        for (var sensor = 0; sensor < Sensors; sensor++)
        {
            await cluster.Agents.SendAsync(new AgentId("sensor", $"s-{sensor}"), new Sampled(0, Readings), CancellationToken);
        }

        // Once the first reading arrives, the silo of its subscriber goes away, with the events, deliveries and turns it had in hand.
        var first = await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver.Type == "sink", TimeSpan.FromSeconds(30), CancellationToken);
        var subscriber = first.Receiver.Key.Split('-', 2);
        var tallied = cluster.Deliveries.All.Count(delivery => delivery.Receiver.Type == "sink");
        var published = await streams.CountAsync(streams.Names.Stream, CancellationToken);
        await cluster.KillSiloHostingAsync(new AgentId(subscriber[0], subscriber[1]), CancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"A silo went away after {tallied} of {Sensors * Readings * 2} tallies, with {published} of {Sensors * Readings} readings published.");

        const int Expected = Sensors * Readings * 2;
        var tallies = await Eventually.ReadAsync(
            () => Task.FromResult(cluster.Deliveries.All.Where(delivery => delivery.Receiver.Type == "sink").ToList()),
            found => found.Count >= Expected,
            TimeSpan.FromSeconds(120),
            CancellationToken);
        Assert.Equal(Expected, tallies.Count);
        Assert.Equal(Expected, tallies.Select(delivery => (delivery.Receiver, delivery.Event.GetData(StreamsJsonContext.Default.Tallied)!.EventId)).Distinct().Count());
        Assert.All(tallies, delivery => Assert.Equal(1, delivery.Event.GetData(StreamsJsonContext.Default.Tallied)!.Count));

        // Publishing again, as an outbox does after a silo goes away, keeps an event once.
        Assert.Equal(Sensors * Readings, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task WhatTheClusterCantTakeIsQuarantinedAndTheStreamGoesOn()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams, options => options.AddOrderedTopic(NotedType)).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);

        var readings = streams.Names.SubjectOf(MeasuredType);
        var misfiled = streams.Names.SubjectOf("com.contoso.streams.misfiled.v1");
        var notes = streams.Names.SubjectOf(NotedType);
        var note = AgentEvent.Create(Guid.NewGuid().ToString("N"), NotedType, "urn:contoso:sensors", new Noted("early"), StreamsJsonContext.Default.Noted) with { Subject = "s-8" };

        // A producer's headers stay, but not NATS's own, which NATS would check again in the quarantine: that each message is its
        // subject's first, here.
        (string, string)[] firstOfItsSubject = [("Nats-Expected-Last-Subject-Sequence", "0"), ("X-Producer", "p-1")];
        (string Subject, byte[] Data, string? ContentType, (string Name, string Value)[] Headers, string Kind, string Reason)[] refused =
        [
            (readings, [0xff, 0xff, 0xff], AgentEventProtobufFormat.MediaType, [], NatsStreamDispatch.Unreadable, "it isn't an event that Oagents reads"),
            (readings, "{\"specversion\":"u8.ToArray(), null, [], NatsStreamDispatch.Unreadable, "it isn't an event that Oagents reads"),
            (readings, "7"u8.ToArray(), "text/plain", [], NatsStreamDispatch.Unreadable, "its content type is 'text/plain'"),

            // The reason quotes the value that made the event invalid, with its control characters escaped, and cut when it's long,
            // as a copy larger than NATS takes would be.
            (readings, """{"specversion":"1.0","id":"r-1","source":"urn:contoso:sensors","type":"com.contoso.streams.measured.v1","subject":"a\r\nb"}"""u8.ToArray(), null, [], NatsStreamDispatch.Unreadable, @"'a\u000D\u000Ab' isn't a valid 'subject'"),
            (readings, Encoding.UTF8.GetBytes($$"""{"specversion":"1.0","id":"r-2","source":"urn:contoso:sensors","type":"com.contoso.streams.measured.v1","subject":"{{new string('x', 600_000)}}\n"}"""), null, [], NatsStreamDispatch.Unreadable, "it isn't an event that Oagents reads: 'xxx"),
            (streams.Names.SubjectOf("com.contoso.streams.garbled-a.v1"), Garbled(8), AgentEventProtobufFormat.MediaType, firstOfItsSubject, NatsStreamDispatch.Unreadable, "it isn't an event that Oagents reads"),
            (streams.Names.SubjectOf("com.contoso.streams.garbled-b.v1"), Garbled(9), AgentEventProtobufFormat.MediaType, firstOfItsSubject, NatsStreamDispatch.Unreadable, "it isn't an event that Oagents reads"),
            (misfiled, AgentEventJsonFormat.Serialize(Reading("s-8", 1)), null, [], NatsStreamDispatch.Refused, $"its subject isn't its type's, '{readings}'"),
            (notes, AgentEventJsonFormat.Serialize(note), null, [], NatsStreamDispatch.Refused, "is an ordered topic"),
        ];
        foreach (var (subject, data, contentType, headers, _, _) in refused)
        {
            await streams.PublishAsync(subject, data, contentType, headers, CancellationToken);
        }

        var reading = Reading("s-8", 2);
        await streams.PublishAsync(readings, AgentEventJsonFormat.Serialize(reading), contentType: null, CancellationToken);

        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-8", reading.Id, CancellationToken));
        await Eventually.ReadAsync(() => streams.CountAsync(streams.Names.QuarantineStream, CancellationToken), count => count >= refused.Length, TimeSpan.FromSeconds(30), CancellationToken);
        var quarantined = await streams.ReadAsync(streams.Names.QuarantineStream, refused.Length + 1, CancellationToken);
        Assert.Equal(refused.Length, quarantined.Count);
        foreach (var (subject, data, _, headers, kind, reason) in refused)
        {
            // The quarantine keeps each message as it was, under its kind, with its subject and why, on one line.
            var message = Assert.Single(quarantined, message => message.Data!.AsSpan().SequenceEqual(data));
            Assert.Equal(streams.Names.QuarantinePrefix + kind, message.Subject);
            Assert.Equal(subject, (string?)message.Headers![NatsStreamDispatch.SubjectHeader]);
            var why = (string?)message.Headers[NatsStreamDispatch.ReasonHeader];
            Assert.Contains(reason, why, StringComparison.Ordinal);
            Assert.DoesNotContain(why!, char.IsControl);
            Assert.InRange(why!.Length, 1, 1_030);
            Assert.All(headers, header => Assert.Equal(
                header.Name.StartsWith("Nats-", StringComparison.Ordinal) ? null : header.Value,
                message.Headers.TryGetValue(header.Name, out var kept) ? (string?)kept : null));
        }

        Assert.Single(TalliesOf(cluster, "tally", "s-8"));
        await streams.WaitUntilDrainedAsync(CancellationToken);
    }

    [Fact]
    public async Task WhatTheQuarantineCantKeepWholeIsKeptBareOrTerminated()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);
        await streams.LimitMessageSizeAsync(streams.Names.QuarantineStream, 1_024, CancellationToken);
        await using var terminations = await streams.WatchTerminationsAsync(CancellationToken);

        // Unreadable messages: one whose headers make it too large for the quarantine, one too large for it even bare, and one too
        // large for NATS even bare, which takes no message larger than its maximum payload.
        var garbled = streams.Names.SubjectOf("com.contoso.streams.garbled.v1");
        byte[] padded = Garbled(100), large = Garbled(2_000), largest = Garbled(streams.MaxPayload - 100);
        await streams.PublishAsync(garbled, padded, AgentEventProtobufFormat.MediaType, [("X-Padding", new string('x', 3_000))], CancellationToken);
        await streams.PublishAsync(garbled, large, AgentEventProtobufFormat.MediaType, CancellationToken);
        await streams.PublishAsync(garbled, largest, AgentEventProtobufFormat.MediaType, CancellationToken);
        var reading = Reading("s-14", 1);
        await cluster.Agents.PublishAsync(reading, CancellationToken);

        // The first is kept bare, with why alone; the others are terminated, which NATS announces, and the stream still has them.
        Assert.Equal([2ul, 3ul], (await TestStreams.TerminatedAsync(terminations, 2, CancellationToken)).Order());
        var kept = Assert.Single(await streams.ReadAsync(streams.Names.QuarantineStream, 2, CancellationToken));
        Assert.Equal(padded, kept.Data);
        Assert.False(kept.Headers!.ContainsKey("X-Padding"));
        Assert.Contains("it isn't an event that Oagents reads", (string?)kept.Headers[NatsStreamDispatch.ReasonHeader], StringComparison.Ordinal);
        Assert.Equal(garbled, (string?)kept.Headers[NatsStreamDispatch.SubjectHeader]);

        // And the stream goes on.
        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-14", reading.Id, CancellationToken));
        await streams.WaitUntilDrainedAsync(CancellationToken);
        Assert.Equal(4, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task HeadersThatNatsNetWontWriteOrCantReadDontStopTheStream()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);

        // A producer that doesn't check its headers: names with control characters, which NATS.Net reads, but won't write; and a
        // name with a space, which it can't read, so it hands that message over without its data.
        var garbledSubject = streams.Names.SubjectOf("com.contoso.streams.garbled.v1");
        var readings = streams.Names.SubjectOf(MeasuredType);
        var unread = Reading("s-17", 1);
        await TestStreams.PublishRawAsync(garbledSubject, "NATS/1.0\r\nX\u0001Producer: v\r\nY\u007fZ: w\r\nX-Producer: p-2\r\nContent-Type: application/cloudevents+protobuf\r\n\r\n", Garbled(8), CancellationToken);
        await TestStreams.PublishRawAsync(readings, "NATS/1.0\r\nX Producer: v\r\n\r\n", AgentEventJsonFormat.Serialize(unread), CancellationToken);
        var reading = Reading("s-17", 2);
        await cluster.Agents.PublishAsync(reading, CancellationToken);

        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-17", reading.Id, CancellationToken));
        await streams.WaitUntilDrainedAsync(CancellationToken);
        var quarantined = await streams.ReadAsync(streams.Names.QuarantineStream, 3, CancellationToken);
        Assert.Equal(2, quarantined.Count);

        // The quarantine keeps the headers that NATS.Net writes, and drops the others.
        var garbled = Assert.Single(quarantined, message => (string?)message.Headers![NatsStreamDispatch.SubjectHeader] == garbledSubject);
        Assert.Equal(Garbled(8), garbled.Data);
        Assert.Equal("p-2", (string?)garbled.Headers!["X-Producer"]);
        Assert.Equal(AgentEventProtobufFormat.MediaType, (string?)garbled.Headers["Content-Type"]);
        Assert.DoesNotContain(garbled.Headers.Keys, name => name.Any(character => character is <= ' ' or >= '\u007f'));

        // And it keeps the data of the message whose headers NATS.Net can't read, as the stream has it, which isn't dispatched.
        var kept = Assert.Single(quarantined, message => (string?)message.Headers![NatsStreamDispatch.SubjectHeader] == readings);
        Assert.Equal(streams.Names.QuarantinePrefix + NatsStreamDispatch.Unreadable, kept.Subject);
        Assert.Equal(AgentEventJsonFormat.Serialize(unread), kept.Data);
        Assert.StartsWith("its headers can't be read", (string?)kept.Headers![NatsStreamDispatch.ReasonHeader], StringComparison.Ordinal);
        Assert.DoesNotContain(TalliesOf(cluster, "tally", "s-17"), tally => tally.EventId == unread.Id);
    }

    [Fact]
    public async Task AnEventThatNoDispatcherTakesYetComesAgain()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);

        // While the reading's dispatcher can't take it, as while its silo restarts, the silo turns the reading back, rather than
        // acknowledge it, and the stream delivers it again.
        var reading = Reading("s-15", 1);
        using (cluster.Deliveries.Withhold(delivery => delivery.Event.Id == reading.Id && delivery.Receiver.Type == "oagents.streams.dispatcher"))
        {
            await cluster.Agents.PublishAsync(reading, CancellationToken);
            await Eventually.ReadAsync(() => streams.ConsumerAsync(CancellationToken), info => info.NumRedelivered > 0, TimeSpan.FromSeconds(30), CancellationToken);
            Assert.Empty(TalliesOf(cluster, "tally", "s-15"));
        }

        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-15", reading.Id, CancellationToken));
        await streams.WaitUntilDrainedAsync(CancellationToken);
    }

    [Fact]
    public async Task ASiloDispatchesOnceItHasTheRegistrysSubscriptions()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams();

        // The silo's calls to the subscription registry wait until the test lets them through, as for a silo that starts while
        // the registry is slow to answer: until then, the silo has only the subscriptions declared in code.
        var registry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cluster = await Cluster(streams)
            .ConfigureSilo(silo => silo.AddOutgoingGrainCallFilter(async context =>
            {
                if (context.TargetId.Type.ToString() == "oagents.subscription-registry")
                {
                    await registry.Task;
                }

                await context.Invoke();
            }))
            .StartAsync(CancellationToken);
        await streams.WaitUntilProvisionedAsync(CancellationToken);

        // The client subscribes an agent to every reading at run time, then publishes one, which the dispatcher holds.
        var everyReading = new AgentId("tally", "every");
        await cluster.Client.ServiceProvider.GetRequiredService<ISubscriptions>().SubscribeAsync(Subscription.ForAgent(MeasuredType, everyReading), CancellationToken);
        var reading = Reading("s-16", 1);
        await cluster.Agents.PublishAsync(reading, CancellationToken);
        await cluster.Deliveries.WaitForAsync(delivery => delivery.Event.Id == reading.Id, TimeSpan.FromSeconds(30), CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);
        Assert.Equal("oagents.streams.dispatcher", Assert.Single(cluster.Deliveries.All, delivery => delivery.Event.Id == reading.Id).Receiver.Type);

        registry.SetResult();

        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "every", reading.Id, CancellationToken));
        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-16", reading.Id, CancellationToken));
        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "audit", "s-16", reading.Id, CancellationToken));
    }

    [Fact]
    public async Task ADottedClusterNamesStreamsHaveUnderscores()
    {
        await NatsServer.SkipUnlessAvailableAsync();
        await using var streams = new TestStreams(".eu-west");
        Assert.Equal($"oagents_{streams.ClusterName.Replace('.', '_')}", streams.Names.Stream);
        await using var cluster = await Cluster(streams).StartAsync(CancellationToken);

        var reading = Reading("s-9", 1);
        await cluster.Agents.PublishAsync(reading, CancellationToken);

        Assert.Equal(new Tallied(reading.Id, 1), await WaitForTallyAsync(cluster, "tally", "s-9", reading.Id, CancellationToken));
        Assert.Equal(1, await streams.CountAsync(streams.Names.Stream, CancellationToken));
    }

    [Fact]
    public async Task AStreamTopicNeedsAStreamTransport()
    {
        await using var cluster = await new OagentsTestClusterBuilder()
            .ConfigureOagents(options => options.AddStreamTopic(MeasuredType))
            .ConfigureSilo(silo => silo.UseJsonJournalFormat(StreamsJsonContext.Default))
            .StartAsync(CancellationToken);

        var publishing = await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.Agents.PublishAsync(Reading("s-1", 1), CancellationToken).AsTask());
        Assert.Contains("AddNatsStreams", publishing.Message, StringComparison.Ordinal);

        // An agent's publish fails its turn, which retrying can't change: the event that it handled is dead-lettered.
        var sensor = new AgentId("sensor", "s-1");
        await cluster.Agents.SendAsync(sensor, new Sampled(0, 1), CancellationToken);
        var deadLetters = await Eventually.ReadAsync(() => cluster.DeadLetters.GetAsync(sensor, CancellationToken).AsTask(), found => found.Count > 0, TimeSpan.FromSeconds(30), CancellationToken);
        Assert.Contains("AddNatsStreams", Assert.Single(deadLetters).Reason, StringComparison.Ordinal);
    }
}
