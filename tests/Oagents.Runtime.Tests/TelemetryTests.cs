using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Oagents' spans: what agents' turns and clients publish, send and ask, and agents' handling of events and answering of
/// requests, each the child of the span that caused it, through the events' <c>traceparent</c>; and the events published.
/// </summary>
public sealed class TelemetryTests(AgentClusterFixture fixture) : IClassFixture<AgentClusterFixture>
{
    private const string Published = "oagents.events.published";

    private AgentCluster Cluster => fixture.Cluster;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AChainOfEventsAcrossThreeAgentsIsOneTrace()
    {
        using var spans = new SpanRecorder();
        var run = Guid.NewGuid().ToString("N");
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await Cluster.Agents.SendAsync(new AgentId("hop", $"a-{run}"), new Reminded($"b-{run},c-{run}"), CancellationToken);
        }

        var trace = await spans.WaitAsync(root.TraceId, 6);

        // The client's send, then each hop's handling and its send, each the child of the one before.
        var send = Assert.Single(trace, span => span.ParentSpanId == root.SpanId);
        Assert.Equal(
            ($"oagents.send {EventTypes.Reminded}", ActivityKind.Producer, "send", null, "hop", $"a-{run}"),
            (send.DisplayName, send.Kind, Tag(send, "messaging.operation.type"), Tag(send, "oagents.agent.type"), Tag(send, "oagents.target.type"), Tag(send, "oagents.target.key")));
        string? previous = null;
        foreach (var hop in new[] { $"a-{run}", $"b-{run}", $"c-{run}" })
        {
            var handle = Assert.Single(trace, span => span.ParentSpanId == send.SpanId);
            var handled = Assert.Single(Cluster.Hooks.Hops, handled => handled.Hop == hop).Event;
            Assert.Equal(
                ($"oagents.handle hop {EventTypes.Reminded}", ActivityKind.Consumer, "oagents", "handle", "process", EventTypes.Reminded),
                (handle.DisplayName, handle.Kind, Tag(handle, "messaging.system"), Tag(handle, "messaging.operation.name"), Tag(handle, "messaging.operation.type"), Tag(handle, "messaging.destination.name")));
            Assert.Equal(
                ("hop", hop, "completed", 1, ActivityStatusCode.Unset),
                (Tag(handle, "oagents.agent.type"), Tag(handle, "oagents.agent.key"), Tag(handle, "oagents.outcome"), (int?)handle.GetTagItem("oagents.attempt"), handle.Status));

            // The event carries the span that sent it, which its handling links to, as well as descends from.
            Assert.Equal(send.Id, handled.TraceParent);
            Assert.Equal((send.TraceId, send.SpanId), Assert.Single(handle.Links) is var link ? (link.Context.TraceId, link.Context.SpanId) : default);
            Assert.Equal((handled.Id, handled.Source, previous), (Tag(handle, "messaging.message.id"), Tag(handle, "oagents.event.source"), Tag(handle, "messaging.message.conversation_id")));
            previous ??= handled.Id;
            if (hop == $"c-{run}")
            {
                Assert.DoesNotContain(trace, span => span.ParentSpanId == handle.SpanId);
                break;
            }

            send = Assert.Single(trace, span => span.ParentSpanId == handle.SpanId);
            Assert.Equal(
                ($"oagents.send {EventTypes.Reminded}", ActivityKind.Producer, "create", "hop", hop),
                (send.DisplayName, send.Kind, Tag(send, "messaging.operation.type"), Tag(send, "oagents.agent.type"), Tag(send, "oagents.agent.key")));

            // An event that the runtime created carries its send's span, which needs no link.
            Assert.Empty(send.Links);
        }

        Assert.All(trace, span => Assert.Equal(root.TraceId, span.TraceId));
    }

    [Fact]
    public async Task AnEventThatGoesToSeveralAgentsBranchesItsTraceAndIsCountedOnce()
    {
        using var spans = new SpanRecorder();
        using var metrics = new MetricRecorder(Cluster.Test);
        var run = Guid.NewGuid().ToString("N");
        var customer = $"fan-{run}";
        var fanIn = new AgentId("audit", $"fan-in-{run}");
        var subscriptions = Cluster.Client.ServiceProvider.GetRequiredService<ISubscriptions>();
        var subscription = Subscription.ForAgent(EventTypes.InvoiceIssued, fanIn);
        await subscriptions.SubscribeAsync(subscription, CancellationToken);
        try
        {
            Assert.True(await Eventually.ReadAsync(
                () => Task.FromResult(Cluster.RoutingTables.All(tables => tables.Current.Resolve(EventTypes.InvoiceIssued, customer, tenant: null).Contains(fanIn))),
                routed => routed,
                cancellationToken: CancellationToken));
            ActivityContext root;
            using (var test = spans.StartTrace())
            {
                root = test.Context;
                await Cluster.Agents.SendAsync(new AgentId("billing", customer), new OrderPlaced($"o-{run}", customer, 5m), CancellationToken);
            }

            // The billing agent publishes the invoice to the customer's ledger and to the agent subscribed to every invoice, and
            // sends the customer's auditor a copy: each handling the child of its publish or its send.
            var trace = await spans.WaitAsync(root.TraceId, 7);
            var billing = Assert.Single(trace, span => span.Kind == ActivityKind.Consumer && Tag(span, "oagents.agent.type") == "billing");
            var publish = Assert.Single(trace, span => span.ParentSpanId == billing.SpanId && span.DisplayName == $"oagents.publish {EventTypes.InvoiceIssued}");
            var send = Assert.Single(trace, span => span.ParentSpanId == billing.SpanId && span.DisplayName == $"oagents.send {EventTypes.InvoiceIssued}");
            Assert.Equal((ActivityKind.Producer, "create", null), (publish.Kind, Tag(publish, "messaging.operation.type"), Tag(publish, "oagents.target.type")));
            Assert.Equal([$"audit/{fanIn.Key}", $"ledger/{customer}"], ReceiversOf(trace, publish));
            Assert.Equal([$"audit/{customer}"], ReceiversOf(trace, send));

            // A client's publish to the same subscribers: its span, which sends, is the parent of both handlings.
            ActivityContext published;
            using (var test = spans.StartTrace())
            {
                published = test.Context;
                await Cluster.Agents.PublishAsync(new InvoiceIssued($"p-{run}", 1m), customer, CancellationToken);
            }

            var clientTrace = await spans.WaitAsync(published.TraceId, 3);
            var clientPublish = Assert.Single(clientTrace, span => span.ParentSpanId == published.SpanId);
            Assert.Equal(
                ($"oagents.publish {EventTypes.InvoiceIssued}", ActivityKind.Producer, "send", null),
                (clientPublish.DisplayName, clientPublish.Kind, Tag(clientPublish, "messaging.operation.type"), Tag(clientPublish, "oagents.agent.type")));
            Assert.Equal([$"audit/{fanIn.Key}", $"ledger/{customer}"], ReceiversOf(clientTrace, clientPublish));

            // The client's send and publish count once each, and so do the agent's publish, whatever its receivers, and its send.
            Assert.Equal(
                [
                    $"billing {EventTypes.InvoiceIssued} publish",
                    $"billing {EventTypes.InvoiceIssued} send",
                    $"client {EventTypes.InvoiceIssued} publish",
                    $"client {EventTypes.OrderPlaced} send",
                ],
                metrics.Of(Published)
                    .Select(measurement => $"{(measurement.Tag("oagents.agent.type") is { Length: > 0 } agent ? agent : "client")} {measurement.Tag("oagents.event.type")} {measurement.Tag("oagents.operation")}")
                    .Where(measurement => measurement.StartsWith("billing ", StringComparison.Ordinal) || measurement.StartsWith("client ", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal));
        }
        finally
        {
            await subscriptions.UnsubscribeAsync(subscription, CancellationToken);
        }
    }

    [Fact]
    public async Task AFailedAttemptIsAnErrorOfItsHandlingAndTheRetryIsASpanOfItsOwn()
    {
        using var spans = new SpanRecorder();
        var flaky = new AgentId("flaky", $"spans-{Guid.NewGuid():N}");
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await Cluster.Agents.SendAsync(flaky, new Reminded("fail-until-2"), CancellationToken);
            await Cluster.Agents.SendAsync(flaky, new Reminded("permanent"), CancellationToken);
        }

        var trace = await spans.WaitAsync(root.TraceId, 5, TimeSpan.FromSeconds(30));
        var retried = Assert.Single(trace, span => Tag(span, "oagents.outcome") == "retried");
        Assert.Equal(
            (1, ActivityStatusCode.Error, "System.InvalidOperationException", "Attempt 1 at fail-until-2 fails."),
            ((int?)retried.GetTagItem("oagents.attempt"), retried.Status, Tag(retried, "error.type"), Tag(Assert.Single(retried.Events), "exception.message")));

        // The retry is another attempt at the same event, whose span has the same parent: the client's send.
        var completed = Assert.Single(trace, span => Tag(span, "oagents.outcome") == "completed");
        Assert.Equal((retried.ParentSpanId, 2, ActivityStatusCode.Unset), (completed.ParentSpanId, (int?)completed.GetTagItem("oagents.attempt"), completed.Status));

        var deadLettered = Assert.Single(trace, span => Tag(span, "oagents.outcome") == "dead_lettered");
        Assert.Equal(
            ("permanent", ActivityStatusCode.Error, "Oagents.PermanentFailureException"),
            (Tag(deadLettered, "oagents.dead_letter.reason"), deadLettered.Status, Tag(deadLettered, "error.type")));
        Assert.StartsWith($"Agent '{flaky}' can never handle event '", deadLettered.StatusDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATurnThatFailsAfterItChangedStateRestartsItsAgentAndItsSpanSaysSo()
    {
        using var spans = new SpanRecorder();
        var flaky = new AgentId("flaky", $"spans-dirty-{Guid.NewGuid():N}");
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await Cluster.Agents.SendAsync(flaky, new Reminded("dirty-fail-until-2"), CancellationToken);
        }

        // The first attempt restarts the agent, which then contains its failure without handling the event again; and the
        // second attempt completes.
        var trace = await spans.WaitAsync(root.TraceId, 4, TimeSpan.FromSeconds(30));
        Assert.Equal(
            [
                ("restarted", 1, "System.InvalidOperationException", 1),
                ("retried", 1, "System.InvalidOperationException", 0),
                ("completed", 2, null, 0),
            ],
            trace
                .Where(span => span.Kind == ActivityKind.Consumer)
                .OrderBy(span => span.StartTimeUtc)
                .Select(span => (Tag(span, "oagents.outcome"), (int?)span.GetTagItem("oagents.attempt"), Tag(span, "error.type"), span.Events.Count())));
    }

    [Fact]
    public async Task AnAskIsAClientSpanAndItsAnswerAServerSpanThatItCaused()
    {
        using var spans = new SpanRecorder();
        var run = Guid.NewGuid().ToString("N");
        var asker = new AgentId("asker", $"spans-{run}");
        var tally = new AgentId("tally", $"spans-{run}");
        var rogue = new AgentId("rogue", $"spans-{run}");
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await Cluster.Agents.SendAsync(asker, new Relayed(tally.Key), CancellationToken);
            await Assert.ThrowsAsync<AgentRequestException>(() => Cluster.Agents.AskAsync<GetTally, TallyView>(rogue, new GetTally(), CancellationToken).AsTask());
        }

        var trace = await spans.WaitAsync(root.TraceId, 6);

        // The asker asks from its handler, and the tally answers, the ask's child.
        var handle = Assert.Single(trace, span => span.Kind == ActivityKind.Consumer);
        var ask = Assert.Single(trace, span => span.ParentSpanId == handle.SpanId);
        Assert.Equal(
            ($"oagents.ask {AskTypes.WhoAsked}", ActivityKind.Client, "answered", "asker", "tally", tally.Key, AskTypes.WhoAsked),
            (ask.DisplayName, ask.Kind, Tag(ask, "oagents.outcome"), Tag(ask, "oagents.agent.type"), Tag(ask, "oagents.target.type"), Tag(ask, "oagents.target.key"), Tag(ask, "oagents.request.type")));
        var answer = Assert.Single(trace, span => span.ParentSpanId == ask.SpanId);
        Assert.Equal(
            ($"oagents.answer tally {AskTypes.WhoAsked}", ActivityKind.Server, "answered", ActivityStatusCode.Unset, tally.Key),
            (answer.DisplayName, answer.Kind, Tag(answer, "oagents.outcome"), answer.Status, Tag(answer, "oagents.agent.key")));

        // The client asks the rogue what it has no handler for: an error of both spans.
        var refused = Assert.Single(trace, span => span.Kind == ActivityKind.Client && span.ParentSpanId == root.SpanId);
        Assert.Equal(
            ("no_handler", ActivityStatusCode.Error, "Oagents.AgentRequestException", null),
            (Tag(refused, "oagents.outcome"), refused.Status, Tag(refused, "error.type"), Tag(refused, "oagents.agent.type")));
        var unanswered = Assert.Single(trace, span => span.ParentSpanId == refused.SpanId);
        Assert.Equal(("no_handler", ActivityStatusCode.Error, "no_handler"), (Tag(unanswered, "oagents.outcome"), unanswered.Status, Tag(unanswered, "error.type")));
    }

    [Fact]
    public async Task AnEventPassedInItsEnvelopeKeepsItsOwnTraceWhichItsSendLinksTo()
    {
        using var spans = new SpanRecorder();
        var run = Guid.NewGuid().ToString("N");
        var upstream = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        spans.Track(upstream.TraceId);
        var @event = Envelope($"next-{run}") with { TraceParent = $"00-{upstream.TraceId}-{upstream.SpanId}-01", TraceState = "upstream=1", TenantId = "contoso" };
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await Cluster.Agents.SendAsync(new AgentId("hop", $"first-{run}"), @event, CancellationToken);
        }

        // The client's send is the test's, and links to the event's context, which the event keeps.
        var send = Assert.Single(await spans.WaitAsync(root.TraceId, 1));
        Assert.Equal((upstream.TraceId, upstream.SpanId), Assert.Single(send.Links) is var link ? (link.Context.TraceId, link.Context.SpanId) : default);

        // The hop handles it in the event's trace, its context's child; and what it sends carries the trace on, its state too.
        var trace = await spans.WaitAsync(upstream.TraceId, 3);
        var first = Assert.Single(trace, span => span.ParentSpanId == upstream.SpanId);
        Assert.Equal(@event.TraceParent, Assert.Single(Cluster.Hooks.Hops, hop => hop.Hop == $"first-{run}").Event.TraceParent);
        var next = Assert.Single(trace, span => span.Kind == ActivityKind.Consumer && span != first);
        Assert.Equal(($"first-{run}", "upstream=1", $"next-{run}", "upstream=1"), (Tag(first, "oagents.agent.key"), first.TraceStateString, Tag(next, "oagents.agent.key"), next.TraceStateString));

        // Each span carries the tenant of its event, which the hop's event takes from its cause.
        Assert.All(trace, span => Assert.Equal("contoso", Tag(span, "oagents.tenant.id")));
    }

    [Fact]
    public async Task ATraceStateThatAnEventCantCarryIsLeftOutAndTabsBecomeSpaces()
    {
        // OpenTelemetry's ASP.NET Core instrumentation leaves a request's trace state that isn't valid empty; W3C's allows tabs
        // between its members, which an event's attributes don't.
        using var spans = new SpanRecorder();
        var run = Guid.NewGuid().ToString("N");
        string?[] currents = new string?[2];
        string[] states = [string.Empty, "a=1,\tb=2"];
        for (var i = 0; i < states.Length; i++)
        {
            using var test = spans.StartTrace(tracked: false);
            test.TraceStateString = states[i];
            currents[i] = test.Id;
            await Cluster.Agents.SendAsync(new AgentId("hop", $"state-{i}-{run}"), new Reminded(string.Empty), CancellationToken);
        }

        var handled = await Eventually.ReadAsync(
            () => Task.FromResult(Cluster.Hooks.Hops.Where(handled => handled.Hop.EndsWith(run, StringComparison.Ordinal)).Select(handled => handled.Event).ToArray()),
            events => events.Length == 2,
            cancellationToken: CancellationToken);
        Assert.Equal(
            new (string?, string?)[] { (currents[0], null), (currents[1], "a=1, b=2") },
            handled.Select(@event => (@event.TraceParent, @event.TraceState)).OrderBy(@event => @event.TraceState is not null));
    }

    [Fact]
    public async Task AnEventStagedTwiceInATurnIsSentOnceToEachReceiverAndCountedSo()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var hop = $"twice-{Guid.NewGuid():N}";

        await Cluster.Agents.SendAsync(new AgentId("hop", hop), new Reminded(HopAgent.Again), CancellationToken);

        // The hop's turn committed before the event that it sent one hop twice and another once arrived, once at each.
        Assert.Equal(
            [$"{hop}-again", $"{hop}-also"],
            (await Eventually.ReadAsync(
                () => Task.FromResult(Cluster.Hooks.Hops.Where(handled => handled.Hop.StartsWith($"{hop}-", StringComparison.Ordinal)).Select(handled => handled.Hop).ToArray()),
                handled => handled.Length >= 2,
                cancellationToken: CancellationToken)).Order(StringComparer.Ordinal));
        Assert.Equal(2, metrics.Of(Published, ("oagents.agent.type", "hop"), ("oagents.operation", "send")).Length);
    }

    [Fact]
    public async Task AnEventThatNoSpanSendsCarriesTheCurrentSpan()
    {
        // The test's span is current, as an ASP.NET Core request's is, but the Oagents spans of its trace aren't sampled.
        using var spans = new SpanRecorder();
        var hop = $"untraced-{Guid.NewGuid():N}";
        string? current;
        using (var test = spans.StartTrace(tracked: false))
        {
            current = test.Id;
            await Cluster.Agents.SendAsync(new AgentId("hop", hop), new Reminded(string.Empty), CancellationToken);
        }

        var handled = await Eventually.ReadAsync(
            () => Task.FromResult(Cluster.Hooks.Hops.Where(handled => handled.Hop == hop).Select(handled => handled.Event).ToArray()),
            events => events.Length > 0,
            cancellationToken: CancellationToken);
        Assert.Equal(current, Assert.Single(handled).TraceParent);
    }

    [Fact]
    public async Task WithoutTelemetryAnEventCarriesItsCausesTraceContext()
    {
        var run = Guid.NewGuid().ToString("N");
        const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        var @event = Envelope($"plain-{run}") with { TraceParent = TraceParent, TraceState = "upstream=1" };

        await Cluster.Agents.SendAsync(new AgentId("hop", $"start-{run}"), @event, CancellationToken);

        var next = await Eventually.ReadAsync(
            () => Task.FromResult(Cluster.Hooks.Hops.Where(hop => hop.Hop == $"plain-{run}").Select(hop => hop.Event).ToArray()),
            events => events.Length > 0,
            cancellationToken: CancellationToken);
        Assert.Equal((TraceParent, "upstream=1"), (Assert.Single(next).TraceParent, next[0].TraceState));
    }

    [Fact]
    public async Task WhatTheRuntimeRefusesToStageIsAnErrorOfItsSpan()
    {
        using var spans = new SpanRecorder();
        var echo = new AgentId("echo", $"spans-{Guid.NewGuid():N}");
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await Cluster.Agents.SendAsync(echo, new Reminded("refused"), CancellationToken);
        }

        // The echo schedules the event that it handles, and stages a second event with the first's identity, which the runtime
        // refuses, and the handler catches: it completes.
        var trace = await spans.WaitAsync(root.TraceId, 5);
        var handle = Assert.Single(trace, span => span.Kind == ActivityKind.Consumer);
        Assert.Equal(("completed", ActivityStatusCode.Unset), (Tag(handle, "oagents.outcome"), handle.Status));
        Assert.Equal(
            [$"{ActivityStatusCode.Error} Oagents.Runtime.StagingException", $"{ActivityStatusCode.Error} Oagents.Runtime.StagingException", $"{ActivityStatusCode.Unset} "],
            trace.Where(span => span.ParentSpanId == handle.SpanId).Select(span => $"{span.Status} {Tag(span, "error.type")}").Order(StringComparer.Ordinal));
    }

    private static string? Tag(Activity span, string name) => span.GetTagItem(name)?.ToString();

    private static string? Tag(ActivityEvent @event, string name) => @event.Tags.FirstOrDefault(tag => tag.Key == name).Value?.ToString();

    private static string[] ReceiversOf(Activity[] trace, Activity producer) =>
        [.. trace.Where(span => span.ParentSpanId == producer.SpanId).Select(span => $"{Tag(span, "oagents.agent.type")}/{Tag(span, "oagents.agent.key")}").Order(StringComparer.Ordinal)];

    private static AgentEvent Envelope(string note) =>
        AgentEvent.Create(Guid.NewGuid().ToString(), EventTypes.Reminded, "oagents://test/upstream", new Reminded(note), TestJsonContext.Default.Reminded);
}
