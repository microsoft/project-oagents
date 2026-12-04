using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>An agent's turn on the test cluster: what a handler commits, when, and what it carries forward.</summary>
public sealed class AgentTurnTests(AgentClusterFixture fixture) : IClassFixture<AgentClusterFixture>
{
    private const string Inbox = "orleans.messaging.inbox";
    private const string Outbox = "orleans.messaging.outbox";
    private const string SentDeliveries = "oagents.sent.deliveries";

    private AgentCluster Cluster => fixture.Cluster;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AHandlersStateAndEventsCommitWithTheDeliveryInOneJournalWrite()
    {
        var billing = new AgentId("billing", "acme");
        await Cluster.Agents.SendAsync(billing, new OrderPlaced("o-1", "acme", 42m), CancellationToken);

        // The invoice reaches the customer's ledger through its topic, and the auditor directly.
        var entry = Assert.Single(await Eventually.ReadAsync(() => Ledger("acme").GetEntriesAsync(), entries => entries.Length > 0, cancellationToken: CancellationToken));
        Assert.Equal(("o-1", 42m), (entry.OrderId, entry.Amount));
        var audited = await Eventually.ReadAsync(() => Audit("acme").GetSeenAsync(), seen => seen.Length > 0, cancellationToken: CancellationToken);
        Assert.StartsWith(EventTypes.InvoiceIssued, Assert.Single(audited), StringComparison.Ordinal);

        // The billing agent's journal: the delivery's completion, the invoice, and both outgoing events, in one write. The
        // outbox journals a reference to each delivery, and the agent's sent events the event with its receiver.
        var journal = Cluster.Journals.Of(billing).Entries;
        var completion = Assert.Single(journal, change => change.State == Inbox && change.Kind == "complete");
        var turn = journal.Where(change => change.Write == completion.Write).ToArray();
        var invoice = Assert.Single(journal, change => change.State == "invoices");
        Assert.Equal(completion.Write, invoice.Write);
        Assert.Equal(("o-1", 42m), (invoice.Change[1].GetString(), invoice.Change[2].GetDecimal()));
        Assert.Equal(2, turn.Count(change => change.State == Outbox && change.Kind == "enqueueReference"));
        Assert.Equal(2, turn.Count(change => change.State == SentDeliveries && change.Change[0].GetString() == "set"));
        Assert.All(journal.Where(change => change.State == Outbox && change.Kind is "enqueue" or "enqueueReference"), change => Assert.Equal(completion.Write, change.Write));

        // Once delivered, the deliveries go, with their outbox entries.
        var removed = await Eventually.ReadAsync(
            () => Task.FromResult(Cluster.Journals.Of(billing).Entries.Count(change => change.State == SentDeliveries && change.Change[0].GetString() == "remove")),
            count => count == 2, cancellationToken: CancellationToken);
        Assert.Equal(2, removed);

        // A new activation recovers the state from the journal.
        await Cluster.Cluster.DeactivateAsync(Billing("acme"));
        Assert.Equal(42m, (await Billing("acme").GetInvoicesAsync())["o-1"]);
    }

    [Fact]
    public async Task AHandlerThatThrowsCommitsNothingAndTheEventIsDeliveredAgain()
    {
        Cluster.Hooks.FailFirstAttempt["o-2"] = true;
        await Cluster.Agents.SendAsync(new AgentId("billing", "globex"), new OrderPlaced("o-2", "globex", 7m), CancellationToken);

        var entries = await Eventually.ReadAsync(() => Ledger("globex").GetEntriesAsync(), entries => entries.Length > 0, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken);
        Assert.Equal("o-2", Assert.Single(entries).OrderId);
        Assert.Equal(2, Cluster.Hooks.AttemptsOf("billing", "o-2"));

        // The first attempt changed state and staged two events before it threw; none of it reached the journal or a receiver.
        Assert.Single(await Eventually.ReadAsync(() => Audit("globex").GetSeenAsync(), seen => seen.Length > 0, cancellationToken: CancellationToken));
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Single(await Audit("globex").GetSeenAsync());
        Assert.Equal(new Dictionary<string, decimal> { ["o-2"] = 7m }, await Billing("globex").GetInvoicesAsync());
        var journal = Cluster.Journals.Of(new AgentId("billing", "globex")).Entries;
        var invoice = Assert.Single(journal, change => change.State == "invoices");
        Assert.Equal(7m, invoice.Change[2].GetDecimal());
        Assert.Equal(2, journal.Count(change => change.State == Outbox && change.Kind == "enqueueReference"));
        Assert.Equal(2, journal.Count(change => change.State == SentDeliveries && change.Change[0].GetString() == "set"));
    }

    [Fact]
    public async Task OutgoingEventsCarryTheirSourceTypeTimeAndCause()
    {
        var order = new AgentEvent
        {
            Id = "order-3",
            Source = "https://shop.contoso.com",
            Type = EventTypes.OrderPlaced,
            DataContentType = AgentEvent.JsonContentType,
            Data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new OrderPlaced("o-3", "initech", 3m), TestJsonContext.Default.OrderPlaced),
            CorrelationId = "checkout-9",
            TenantId = "contoso",
            Actor = "user:kosta",
        };
        var before = DateTimeOffset.UtcNow;
        await Cluster.Agents.SendAsync(new AgentId("billing", "initech"), order, CancellationToken);

        // The order is the tenant's, so its invoice reaches the tenant's ledger for the customer.
        var entry = Assert.Single(await Eventually.ReadAsync(() => Ledger("contoso/initech").GetEntriesAsync(), entries => entries.Length > 0, cancellationToken: CancellationToken));
        Assert.Equal("oagents://test/billing/initech", entry.Source);
        Assert.Equal(EventTypes.InvoiceIssued, entry.Type);
        Assert.Equal("initech", entry.Subject);
        Assert.Equal("order-3", entry.CausationId);
        Assert.Equal("checkout-9", entry.CorrelationId);
        Assert.InRange(entry.Time!.Value, before, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task AnAgentHandlesOneEventAtATime()
    {
        var slow = new AgentId("slow", "s-1");
        await Task.WhenAll(Enumerable.Range(1, 4).Select(i => Cluster.Agents.SendAsync(slow, new Reminded($"r{i}"), CancellationToken).AsTask()));

        Assert.Equal(4, await Eventually.ReadAsync(() => Cluster.Client.GetGrain<ISlowProbe>("s-1").GetHandledAsync(), handled => handled == 4, cancellationToken: CancellationToken));
        var timeline = Cluster.Hooks.Timeline.ToArray();
        Assert.Equal(8, timeline.Length);
        for (var i = 0; i < timeline.Length; i += 2)
        {
            // Each handler ends before the next starts, though each awaits in the middle.
            Assert.Equal(timeline[i].Replace("start", "end", StringComparison.Ordinal), timeline[i + 1]);
        }
    }

    [Fact]
    public async Task AScheduledEventIsHandledAtItsTime()
    {
        var before = DateTimeOffset.UtcNow;
        await Cluster.Agents.SendAsync(new AgentId("reminder", "r-1"), new OrderPlaced("o-4", "umbrella", 1m), CancellationToken);

        var run = Assert.Single(await Eventually.ReadAsync(() => Cluster.Client.GetGrain<IReminderProbe>("r-1").GetRunsAsync(), runs => runs.Length > 0, cancellationToken: CancellationToken));
        Assert.Equal("o-4", run.Note);
        Assert.True(run.DueAt >= before + ReminderAgent.Delay, $"Due at {run.DueAt:O}, scheduled after {before:O}.");
        Assert.True(run.HandledAt >= run.DueAt, $"Handled at {run.HandledAt:O}, due at {run.DueAt:O}.");
    }

    [Fact]
    public async Task AnEventSentTwiceIsHandledOnce()
    {
        var reminder = new AgentEvent
        {
            Id = "once",
            Source = "https://ops.contoso.com",
            Type = EventTypes.Reminded,
            DataContentType = AgentEvent.JsonContentType,
            Data = "{\"Note\":\"once\"}"u8.ToArray(),
        };
        await Cluster.Agents.SendAsync(new AgentId("audit", "twice"), reminder, CancellationToken);
        await Cluster.Agents.SendAsync(new AgentId("audit", "twice"), reminder, CancellationToken);

        Assert.Single(await Eventually.ReadAsync(() => Audit("twice").GetSeenAsync(), seen => seen.Length > 0, cancellationToken: CancellationToken));
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal([$"{EventTypes.Reminded} once"], await Audit("twice").GetSeenAsync());
    }

    [Fact]
    public async Task AnEventWithoutAHandlerIsDeadLetteredAndTheAgentCarriesOn()
    {
        await Cluster.Agents.SendAsync(new AgentId("ledger", "hooli"), new Reminded("unhandled"), CancellationToken);
        var reason = Assert.Single(await Eventually.ReadAsync(() => Ledger("hooli").GetDeadLettersAsync(), letters => letters.Length > 0, cancellationToken: CancellationToken));
        Assert.Contains($"has no handler for event", reason, StringComparison.Ordinal);
        Assert.Contains(EventTypes.Reminded, reason, StringComparison.Ordinal);

        await Cluster.Agents.PublishAsync(new InvoiceIssued("o-5", 5m), "hooli", CancellationToken);
        Assert.Single(await Eventually.ReadAsync(() => Ledger("hooli").GetEntriesAsync(), entries => entries.Length > 0, cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task APayloadThatItsTypeRejectsIsDeadLettered()
    {
        var unreadable = new AgentEvent
        {
            Id = "audit-1",
            Source = "https://ops.contoso.com",
            Type = EventTypes.Audited,
            DataContentType = AgentEvent.JsonContentType,
            Data = "{\"Id\":\"\"}"u8.ToArray(),
        };
        await Cluster.Agents.SendAsync(new AgentId("ledger", "strict"), unreadable, CancellationToken);
        var reason = Assert.Single(await Eventually.ReadAsync(() => Ledger("strict").GetDeadLettersAsync(), letters => letters.Length > 0, cancellationToken: CancellationToken));
        Assert.Contains("has a payload that isn't", reason, StringComparison.Ordinal);

        await Cluster.Agents.SendAsync(new AgentId("ledger", "strict"), new Audited("audit-2"), CancellationToken);
        Assert.Equal("audit-2", Assert.Single(await Eventually.ReadAsync(() => Ledger("strict").GetEntriesAsync(), entries => entries.Length > 0, cancellationToken: CancellationToken)).OrderId);
    }

    [Fact]
    public async Task WhatTheRuntimeCantStageThrowsWhereTheHandlerStagesIt()
    {
        await Cluster.Agents.SendAsync(new AgentId("echo", "e-1"), new Reminded("echo"), CancellationToken);

        // The handler hears each refusal where it stages the event, and goes on: the delivery commits once.
        var errors = await Eventually.ReadAsync(() => Cluster.Client.GetGrain<IEchoProbe>("e-1").GetErrorsAsync(), errors => errors.Length > 0, cancellationToken: CancellationToken);
        Assert.Equal(2, errors.Length);
        Assert.Contains("an agent gets an event once", errors[0], StringComparison.Ordinal);
        Assert.Contains("already staged a different event 'twin'", errors[1], StringComparison.Ordinal);
        Assert.Equal([$"{EventTypes.Reminded} twin"], await Eventually.ReadAsync(() => Audit("e-1").GetSeenAsync(), seen => seen.Length > 0, cancellationToken: CancellationToken));
        await Task.Delay(TimeSpan.FromSeconds(1.5), CancellationToken);
        Assert.Equal(1, Cluster.Hooks.AttemptsOf("echo", "echo"));
    }

    [Fact]
    public async Task AnEventStagedBeforeAnAwaitCommitsOnlyWithItsTurn()
    {
        var starter = new AgentId("starter", "s-1");
        await Cluster.Agents.SendAsync(starter, new Reminded("x"), CancellationToken);
        await Cluster.Hooks.StarterWaiting.Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);

        // While the first attempt at x awaits, the next delivery's journal write persists whatever the activation has staged.
        await Cluster.Agents.SendAsync(starter, new Reminded("y"), CancellationToken);

        var entries = await Eventually.ReadAsync(() => Ledger("s-1").GetEntriesAsync(), entries => entries.Length >= 2, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken);
        Assert.Equal(["x-attempt2", "y-attempt1"], entries.Select(entry => entry.OrderId).Order());
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal(2, (await Ledger("s-1").GetEntriesAsync()).Length);
    }

    [Fact]
    public async Task TheSameEventStagedInTwoTurnsReachesItsReceiverOnce()
    {
        // The receiver doesn't activate until the gate opens, so the first turn's copy is still in the outbox when the second
        // turn stages the event again.
        var relay = new AgentId("relay", "r-1");
        await Cluster.Agents.SendAsync(relay, new Reminded("a"), CancellationToken);
        await Cluster.Agents.SendAsync(relay, new Reminded("b"), CancellationToken);
        var relayed = await Eventually.ReadAsync(() => Cluster.Client.GetGrain<IRelayProbe>("r-1").GetRelayedAsync(), relayed => relayed.Length == 2, cancellationToken: CancellationToken);
        Assert.Equal(["a", "b"], relayed);
        Assert.Equal((1, 1), (Cluster.Hooks.AttemptsOf("relay", "a"), Cluster.Hooks.AttemptsOf("relay", "b")));

        Cluster.Hooks.Gate.TrySetResult();
        Assert.Single(await Eventually.ReadAsync(() => Cluster.Client.GetGrain<IGatedProbe>("r-1").GetSeenAsync(), seen => seen.Length > 0, cancellationToken: CancellationToken));
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal([$"{EventTypes.Reminded} fixed"], await Cluster.Client.GetGrain<IGatedProbe>("r-1").GetSeenAsync());
    }

    [Fact]
    public async Task AnAgentKnowsItsIdAndSource()
    {
        await Cluster.Agents.SendAsync(new AgentId("audit", "who"), new Reminded("hello"), CancellationToken);
        Assert.Equal(["audit/who", "oagents://test/audit/who"], await Audit("who").GetIdentityAsync());
    }

    [Fact]
    public async Task AgentStateNamesThatTheRuntimeReservesAreRejected()
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => Cluster.Agents.SendAsync(new AgentId("reserved", "r"), new Reminded("x"), CancellationToken).AsTask());
        Assert.Contains("'oagents.value' is reserved", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheClientChecksWhatItPublishesAndWhereItSends()
    {
        // An event without a subject doesn't match subscriptions that key agents by subject: it reaches no one, and throws nothing.
        await Cluster.Agents.PublishAsync(new AgentEvent { Id = "e", Source = "/s", Type = EventTypes.InvoiceIssued }, CancellationToken);
        await Assert.ThrowsAsync<ArgumentException>(() => Cluster.Agents.SendAsync(new AgentId("nobody", "x"), new Reminded("x"), CancellationToken).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Cluster.Agents.SendAsync(new AgentId("audit", "x"), new Unregistered(), CancellationToken).AsTask());
    }

    private IBillingProbe Billing(string customer) => Cluster.Client.GetGrain<IBillingProbe>(customer);

    private ILedgerProbe Ledger(string customer) => Cluster.Client.GetGrain<ILedgerProbe>(customer);

    private IAuditProbe Audit(string key) => Cluster.Client.GetGrain<IAuditProbe>(key);

    private sealed record Unregistered;
}
