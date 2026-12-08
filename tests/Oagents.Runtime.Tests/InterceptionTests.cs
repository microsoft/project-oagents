using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Interceptors and policies (ADR-0012): what agents and clients publish, send and ask, and what agents receive, goes past
/// them, which let it through, change it, drop it or deny it; and subscriptions made at run time go past the policies.
/// </summary>
public sealed class InterceptionTests(PolicyClusterFixture fixture) : IClassFixture<PolicyClusterFixture>
{
    private const string Interceptions = "oagents.interceptions";

    private static readonly string Interceptor = typeof(ScriptedInterceptor).FullName!;

    private AgentCluster Cluster => fixture.Cluster;

    private InterceptorScript Script => fixture.Script;

    private IDeadLetters DeadLetters => Cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APolicyDeniesWhatAnAgentPublishesAndItsHandlerGoesOn()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var clerk = new AgentId("clerk", "big");
        await Cluster.Agents.SendAsync(clerk, new Charged("big-1", 5000m, "publish"), CancellationToken);

        var log = await Eventually.ReadAsync(() => Clerk("big").GetLogAsync(), log => log.Length == 2, cancellationToken: CancellationToken);
        Assert.Equal("big-1 5000", log[0]);
        Assert.StartsWith("denied by receipts-up-to-1000: Agent 'clerk/big' can't publish event '", log[1], StringComparison.Ordinal);
        Assert.EndsWith(
            $"' of type '{PolicyTypes.Receipted}': Policy 'receipts-up-to-1000' denies it: A receipt over 1,000 needs an approval.", log[1], StringComparison.Ordinal);
        Assert.Single(metrics.Of(
            Interceptions,
            ("oagents.operation", "publish"),
            ("oagents.interception.decision", "deny"),
            ("oagents.interception.by", "receipts-up-to-1000"),
            ("oagents.agent.type", "clerk"),
            ("oagents.event.type", PolicyTypes.Receipted)));

        // The interceptor saw the receipt before the policy judged it, nearest the wire.
        Assert.Contains($"big-1 Publish {PolicyTypes.Receipted} by clerk/big", Script.SeenOf("big-1"));

        // A receipt within the policy goes to the vault that subscribes to the clerk's topic, and the denied one never does.
        await Cluster.Agents.SendAsync(clerk, new Charged("big-2", 10m, "publish"), CancellationToken);
        Assert.Equal(["big-2 10"], await Eventually.ReadAsync(() => Vault("big").GetLogAsync(), log => log.Length > 0, cancellationToken: CancellationToken));
        await Cluster.SettleAsync(CancellationToken);
        Assert.Equal(["big-2 10"], await Vault("big").GetLogAsync());
    }

    [Fact]
    public async Task ADenialThatEscapesItsHandlerDeadLettersTheEventAtOnce()
    {
        var clerk = new AgentId("clerk", "escape");
        await Cluster.Agents.SendAsync(clerk, new Charged("escape-1", 5000m, "send", Escape: true), CancellationToken);

        // Retrying meets the same policy, so the first attempt is the last.
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(clerk, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal((DeadLetterKind.Unhandled, 1), (letter.Kind, letter.Attempts));
        Assert.Contains("Agent 'clerk/escape' can never handle event", letter.Reason, StringComparison.Ordinal);
        Assert.Contains("OperationDeniedException: Agent 'clerk/escape' can't send agent 'vault/escape' event '", letter.Reason, StringComparison.Ordinal);
        Assert.EndsWith("Policy 'receipts-up-to-1000' denies it: A receipt over 1,000 needs an approval.", letter.Reason, StringComparison.Ordinal);
        Assert.Empty(await Clerk("escape").GetLogAsync());
        Assert.Empty(await Vault("escape").GetLogAsync());
    }

    [Fact]
    public async Task APolicyThatCantBeEvaluatedOnWhatItReadsDenies()
    {
        // The receipt has no amount, which the policy's rule reads.
        await Cluster.Agents.SendAsync(new AgentId("clerk", "blank"), new Charged("blank-1", 10m, "blank"), CancellationToken);

        var log = await Eventually.ReadAsync(() => Clerk("blank").GetLogAsync(), log => log.Length == 2, cancellationToken: CancellationToken);
        Assert.Equal("blank-1 10", log[0]);
        Assert.Contains("Policy 'receipts-up-to-1000' denies it, since its rule, data.Amount <= 1000, can't be evaluated: ", log[1], StringComparison.Ordinal);
        Assert.Contains("Amount", log[1][log[1].IndexOf("can't be evaluated", StringComparison.Ordinal)..], StringComparison.Ordinal);
        await Cluster.SettleAsync(CancellationToken);
        Assert.Empty(await Vault("blank").GetLogAsync());
    }

    [Fact]
    public async Task APolicyGovernsWhoAsksWhomAndAClientIsDeniedBeforeItAsks()
    {
        var vault = new AgentId("vault", "asked");

        var denied = await Assert.ThrowsAsync<OperationDeniedException>(() => Cluster.Agents.AskAsync<GetLog, string[]>(vault, new GetLog(), CancellationToken).AsTask());

        Assert.Equal("vaults-asked-by-clerks", denied.DeniedBy);
        Assert.StartsWith("The client can't ask agent 'vault/asked' request '", denied.Message, StringComparison.Ordinal);
        Assert.EndsWith(
            $"' of type '{PolicyTypes.GetLog}': Policy 'vaults-asked-by-clerks' denies it: its rule, {PolicyClusterFixture.VaultsAskedByClerks.Rule}, doesn't hold.",
            denied.Message,
            StringComparison.Ordinal);

        // The vault never saw the request.
        Assert.Equal([$"asked Ask {PolicyTypes.GetLog} by client to vault/asked"], Script.SeenOf("asked"));

        // A clerk asks it.
        await Cluster.Agents.SendAsync(new AgentId("clerk", "asked"), new Charged("asked-1", 10m, "ask"), CancellationToken);
        Assert.Equal(["asked-1 10", "vault has 0"], await Eventually.ReadAsync(() => Clerk("asked").GetLogAsync(), log => log.Length == 2, cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task WhatAnAgentAsksGoesPastTheInterceptorsWhereItAsksAndWhereItsAnswered()
    {
        // Denied where the clerk asks: its handler catches the denial.
        Script.Outgoing["ask-denied"] = outgoing => outgoing.Operation == AgentOperations.Ask ? Interception.Deny("Not now.") : Interception.Proceed;
        await Cluster.Agents.SendAsync(new AgentId("clerk", "ask-denied"), new Charged("ask-denied-1", 10m, "ask"), CancellationToken);
        var log = await Eventually.ReadAsync(() => Clerk("ask-denied").GetLogAsync(), log => log.Length == 2, cancellationToken: CancellationToken);
        Assert.StartsWith($"denied by {Interceptor}: Agent 'clerk/ask-denied' can't ask agent 'vault/ask-denied' request '", log[1], StringComparison.Ordinal);
        Assert.EndsWith($"' of type '{PolicyTypes.GetLog}': Interceptor '{Interceptor}' denies it: Not now.", log[1], StringComparison.Ordinal);

        // Denied where the vault answers: the clerk's handler lets the AgentRequestException escape, and asking again would meet
        // the same denial, so its event is dead-lettered at once.
        Script.Incoming["ask-refused"] = incoming => incoming.IsRequest ? Interception.Deny("Closed.") : Interception.Proceed;
        var clerk = new AgentId("clerk", "ask-refused");
        await Cluster.Agents.SendAsync(clerk, new Charged("ask-refused-1", 10m, "ask"), CancellationToken);
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(clerk, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal(1, letter.Attempts);
        Assert.Contains("Agent 'clerk/ask-refused' can never handle event", letter.Reason, StringComparison.Ordinal);
        Assert.Contains("AgentRequestException: Agent 'vault/ask-refused' refused request '", letter.Reason, StringComparison.Ordinal);

        // A client's ask that an interceptor drops is denied, since the client awaits its answer.
        Script.Outgoing["ask-dropped"] = _ => Interception.Drop("Lost.");
        var dropped = await Assert.ThrowsAsync<OperationDeniedException>(
            () => Cluster.Agents.AskAsync<GetLog, string[]>(new AgentId("clerk", "ask-dropped"), new GetLog(), CancellationToken).AsTask());
        Assert.EndsWith($"Interceptor '{Interceptor}' dropped it, and an ask awaits its answer: Lost.", dropped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAgentRefusesARequestThatAnInterceptorDeniesOrDrops()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var clerk = new AgentId("clerk", "refused");

        Script.Incoming["refused"] = incoming => incoming.IsRequest ? Interception.Deny("not today") : Interception.Proceed;
        var refused = await Assert.ThrowsAsync<AgentRequestException>(() => Cluster.Agents.AskAsync<GetLog, string[]>(clerk, new GetLog(), CancellationToken).AsTask());
        Assert.Equal(AgentRequestFailure.Denied, refused.Failure);
        Assert.EndsWith($"of type '{PolicyTypes.GetLog}': Interceptor '{Interceptor}' denies it: not today", refused.Message, StringComparison.Ordinal);

        // A request that's dropped is denied, since its asker awaits its answer.
        Script.Incoming["refused"] = _ => Interception.Drop("lost");
        refused = await Assert.ThrowsAsync<AgentRequestException>(() => Cluster.Agents.AskAsync<GetLog, string[]>(clerk, new GetLog(), CancellationToken).AsTask());
        Assert.Equal(AgentRequestFailure.Denied, refused.Failure);
        Assert.EndsWith($"Interceptor '{Interceptor}' dropped it, and a request awaits its answer: lost", refused.Message, StringComparison.Ordinal);

        // An interceptor that throws fails the request.
        Script.Incoming["refused"] = _ => throw new TimeoutException("Too busy.");
        var failed = await Assert.ThrowsAsync<AgentRequestException>(() => Cluster.Agents.AskAsync<GetLog, string[]>(clerk, new GetLog(), CancellationToken).AsTask());
        Assert.Equal(AgentRequestFailure.Failed, failed.Failure);
        Assert.EndsWith("since an interceptor failed: TimeoutException: Too busy.", failed.Message, StringComparison.Ordinal);

        Script.Incoming.TryRemove("refused", out _);
        Assert.Empty(await Cluster.Agents.AskAsync<GetLog, string[]>(clerk, new GetLog(), CancellationToken));
        Assert.Equal(2, metrics.Of("oagents.requests.answered", ("oagents.agent.type", "clerk"), ("oagents.outcome", "denied")).Length);
        Assert.Single(metrics.Of("oagents.requests.answered", ("oagents.agent.type", "clerk"), ("oagents.outcome", "failed")));
        Assert.Equal(
            [$"refused Ask {PolicyTypes.GetLog} by client to clerk/refused", $"refused Receive {PolicyTypes.GetLog} at clerk/refused attempt 1 request"],
            Script.SeenOf("refused")[..2]);
    }

    [Fact]
    public async Task AnAgentsInterceptorsChangeARequestBeforeItsHandler()
    {
        Script.Incoming["who"] = incoming => incoming.IsRequest ? Interception.Replace(incoming.Event with { TenantId = "contoso", Subject = "screened" }) : Interception.Proceed;

        var asker = await Cluster.Agents.AskAsync<WhoAsked, AskerView>(new AgentId("tally", "who"), new WhoAsked(), CancellationToken);

        Assert.Equal(new AskerView(Caller: null, "oagents://test/client", CausationId: null, CorrelationId: null, "contoso", "screened"), asker);
    }

    [Fact]
    public async Task AnEventThatAnAgentIsDeniedIsDeadLetteredBeforeItsInterceptorsSeeIt()
    {
        using var metrics = new MetricRecorder(Cluster.Test);

        // The key names a tenant, acme: the silos keep agents' events within their tenants, though the client doesn't check.
        var clerk = new AgentId("clerk", "acme/1");
        await Cluster.Agents.SendAsync(clerk, Charge("tenant-1", tenant: "globex"), CancellationToken);
        await Cluster.Agents.SendAsync(clerk, Charge("tenant-2", tenant: null), CancellationToken);
        await Cluster.Agents.SendAsync(clerk, Charge("tenant-3", tenant: "acme"), CancellationToken);

        Assert.Equal(["tenant-3 10 @acme"], await Eventually.ReadAsync(() => Clerk("acme/1").GetLogAsync(), log => log.Length > 0, cancellationToken: CancellationToken));
        var letters = await Eventually.ReadAsync(() => DeadLetters.GetAsync(clerk, CancellationToken).AsTask(), letters => letters.Count == 2, cancellationToken: CancellationToken);
        Assert.Equal(["tenant-1", "tenant-2"], letters.Select(letter => letter.Event!.GetData(TestJsonContext.Default.Charged)!.Card).Order(StringComparer.Ordinal));
        Assert.All(letters, letter =>
        {
            Assert.Equal(1, letter.Attempts);
            Assert.StartsWith("Agent 'clerk/acme/1' was denied event '", letter.Reason, StringComparison.Ordinal);
            Assert.EndsWith(
                $"' of type '{PolicyTypes.Charged}': Policy 'oagents.tenant-isolation' denies it: {AgentPolicy.TenantIsolation.Message}", letter.Reason, StringComparison.Ordinal);
        });

        // Policies come first on what comes in: the interceptor saw the denied events leave the client, and never arrive.
        Assert.Equal([$"tenant-1 Send {PolicyTypes.Charged} by client to clerk/acme/1"], Script.SeenOf("tenant-1"));
        Assert.Equal(2, metrics.Of("oagents.events.handled", ("oagents.agent.type", "clerk"), ("oagents.outcome", "dead_lettered"), ("oagents.dead_letter.reason", "denied")).Length);
        Assert.Equal(2, metrics.Of(Interceptions, ("oagents.operation", "receive"), ("oagents.interception.by", "oagents.tenant-isolation")).Length);
    }

    [Fact]
    public async Task AnAgentThatHandlesATenantsEventSendsOnlyThatTenants()
    {
        // A shared agent, whose key names no tenant, handles every tenant's events.
        var clerk = new AgentId("clerk", "shared");
        await Cluster.Agents.SendAsync(clerk, Charge("cross-1", tenant: "acme", then: "cross"), CancellationToken);

        var log = await Eventually.ReadAsync(() => Clerk("shared").GetLogAsync(), log => log.Length == 2, cancellationToken: CancellationToken);
        Assert.Equal("cross-1 10 @acme", log[0]);
        Assert.StartsWith("denied by oagents.tenant-isolation: Agent 'clerk/shared' can't send agent 'vault/shared' event '", log[1], StringComparison.Ordinal);

        // What it sends caused by the event carries the event's tenant, and the denied receipt never arrives.
        await Cluster.Agents.SendAsync(clerk, Charge("cross-2", tenant: "acme", then: "send"), CancellationToken);
        Assert.Equal(["cross-2 10 @acme"], await Eventually.ReadAsync(() => Vault("shared").GetLogAsync(), log => log.Length > 0, cancellationToken: CancellationToken));
        await Cluster.SettleAsync(CancellationToken);
        Assert.Equal(["cross-2 10 @acme"], await Vault("shared").GetLogAsync());
    }

    [Fact]
    public async Task ASubscriptionThatAPolicyDeniesIsntMade()
    {
        var subscriptions = Cluster.Client.ServiceProvider.GetRequiredService<ISubscriptions>();
        const string Nothing = "com.contoso.policies.nothing-happened.v1";

        var denied = await Assert.ThrowsAsync<OperationDeniedException>(() => subscriptions.SubscribeAsync(Subscription.ForType(Nothing, "vault", tenant: "acme"), CancellationToken).AsTask());

        Assert.Equal("vaults-subscribe-in-code", denied.DeniedBy);
        Assert.Equal(
            $"This process can't subscribe agent type 'vault' to '{Nothing}' for tenant 'acme': Policy 'vaults-subscribe-in-code' denies it: Vaults' subscriptions are declared in code.",
            denied.Message);
        Assert.DoesNotContain(await subscriptions.GetAsync(CancellationToken), subscription => subscription.EventType == Nothing);

        await subscriptions.SubscribeAsync(Subscription.ForType(Nothing, "clerk"), CancellationToken);
        Assert.Contains(await subscriptions.GetAsync(CancellationToken), subscription => subscription.EventType == Nothing && subscription.AgentType == "clerk");
        await subscriptions.UnsubscribeAsync(Subscription.ForType(Nothing, "clerk"), CancellationToken);
    }

    [Fact]
    public async Task AClientsInterceptorsDecideOnWhatItSendsBeforeAnythingIsSent()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var clerk = new AgentId("clerk", "client");
        Script.Outgoing["client-deny"] = _ => Interception.Deny("Blocked card.");
        Script.Outgoing["client-drop"] = _ => Interception.Drop("Not worth it.");
        Script.Outgoing["client-renamed"] = outgoing => Interception.Replace(outgoing.Event with { Id = "another" });

        var denied = await Assert.ThrowsAsync<OperationDeniedException>(() => Cluster.Agents.SendAsync(clerk, new Charged("client-deny", 10m), CancellationToken).AsTask());
        Assert.Equal(Interceptor, denied.DeniedBy);
        Assert.StartsWith("The client can't send agent 'clerk/client' event '", denied.Message, StringComparison.Ordinal);
        Assert.EndsWith($"' of type '{PolicyTypes.Charged}': Interceptor '{Interceptor}' denies it: Blocked card.", denied.Message, StringComparison.Ordinal);

        await Cluster.Agents.SendAsync(clerk, new Charged("client-drop", 10m), CancellationToken);
        await Cluster.Agents.PublishAsync(new Receipted("client-drop", 10m), "client", CancellationToken);

        var renamed = await Assert.ThrowsAsync<InvalidOperationException>(() => Cluster.Agents.SendAsync(clerk, new Charged("client-renamed", 10m), CancellationToken).AsTask());
        Assert.StartsWith($"Interceptor '{Interceptor}' replaced event '", renamed.Message, StringComparison.Ordinal);
        Assert.EndsWith("a replacement keeps the id, the source and the type of the event that it replaces, which identify it.", renamed.Message, StringComparison.Ordinal);

        await Cluster.Agents.SendAsync(clerk, new Charged("client-ok", 10m), CancellationToken);
        Assert.Equal(["client-ok 10"], await Eventually.ReadAsync(() => Clerk("client").GetLogAsync(), log => log.Length > 0, cancellationToken: CancellationToken));
        await Cluster.SettleAsync(CancellationToken);
        Assert.Equal(["client-ok 10"], await Clerk("client").GetLogAsync());
        Assert.Empty(await Vault("client").GetLogAsync());
        Assert.Equal(2, metrics.Of(Interceptions, ("oagents.interception.decision", "drop"), ("oagents.interception.by", Interceptor), ("oagents.agent.type", string.Empty)).Length);
    }

    [Fact]
    public async Task AnAgentsInterceptorsDropAndChangeWhatItSends()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var clerk = new AgentId("clerk", "outgoing");
        Script.Outgoing["drop-1"] = outgoing => outgoing.Event.Type == PolicyTypes.Receipted ? Interception.Drop("No receipts today.") : Interception.Proceed;
        Script.Outgoing["redact-1"] = outgoing => outgoing.Event.Type == PolicyTypes.Receipted
            ? Interception.Replace(outgoing.Event with { Data = JsonSerializer.SerializeToUtf8Bytes(new Receipted("****", 10m), TestJsonContext.Default.Receipted) })
            : Interception.Proceed;

        await Cluster.Agents.SendAsync(clerk, new Charged("drop-1", 10m, "publish"), CancellationToken);
        await Cluster.Agents.SendAsync(clerk, new Charged("redact-1", 10m, "send"), CancellationToken);

        Assert.Equal(["**** 10"], await Eventually.ReadAsync(() => Vault("outgoing").GetLogAsync(), log => log.Length > 0, cancellationToken: CancellationToken));
        var log = await Eventually.ReadAsync(() => Clerk("outgoing").GetLogAsync(), log => log.Length == 2, cancellationToken: CancellationToken);
        Assert.Equal(["drop-1 10", "redact-1 10"], log.Order(StringComparer.Ordinal));
        await Cluster.SettleAsync(CancellationToken);
        Assert.Equal(["**** 10"], await Vault("outgoing").GetLogAsync());
        Assert.Single(metrics.Of(Interceptions, ("oagents.operation", "publish"), ("oagents.interception.decision", "drop"), ("oagents.agent.type", "clerk")));
        Assert.Single(metrics.Of(Interceptions, ("oagents.operation", "send"), ("oagents.interception.decision", "replace"), ("oagents.agent.type", "clerk")));
    }

    [Fact]
    public async Task AnAgentsInterceptorsDecideOnWhatItReceivesBeforeItsHandler()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var clerk = new AgentId("clerk", "incoming");
        Script.Incoming["in-deny"] = _ => Interception.Deny("Stolen card.");
        Script.Incoming["in-drop"] = _ => Interception.Drop("Seen it.");
        Script.Incoming["in-enrich"] = incoming => Interception.Replace(incoming.Event with { Extensions = new Dictionary<string, object> { ["screened"] = true } });

        await Cluster.Agents.SendAsync(clerk, new Charged("in-deny", 10m), CancellationToken);
        await Cluster.Agents.SendAsync(clerk, new Charged("in-drop", 10m), CancellationToken);
        await Cluster.Agents.SendAsync(clerk, new Charged("in-enrich", 10m), CancellationToken);

        Assert.Equal(["in-enrich 10 screened=True"], await Eventually.ReadAsync(() => Clerk("incoming").GetLogAsync(), log => log.Length > 0, cancellationToken: CancellationToken));
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(clerk, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal("in-deny", letter.Event!.GetData(TestJsonContext.Default.Charged)!.Card);
        Assert.EndsWith($"' of type '{PolicyTypes.Charged}': Interceptor '{Interceptor}' denies it: Stolen card.", letter.Reason, StringComparison.Ordinal);

        // A dropped event is done without its handler.
        Assert.Single(await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of("oagents.events.handled", ("oagents.agent.type", "clerk"), ("oagents.outcome", "dropped"))),
            dropped => dropped.Length == 1,
            cancellationToken: CancellationToken));
        Assert.Single(await Clerk("incoming").GetLogAsync());
        Assert.Single(metrics.Of(Interceptions, ("oagents.operation", "receive"), ("oagents.interception.decision", "replace"), ("oagents.agent.type", "clerk")));
    }

    [Fact]
    public async Task AnInterceptorThatThrowsFailsTheAttemptWhichIsRetried()
    {
        // As a rate limit would: the event is handled later, rather than denied.
        Script.Incoming["in-busy"] = incoming => incoming.Attempt == 1 ? throw new InvalidOperationException("Over the rate: try later.") : Interception.Proceed;

        await Cluster.Agents.SendAsync(new AgentId("clerk", "busy"), new Charged("in-busy", 10m), CancellationToken);

        Assert.Equal(["in-busy 10"], await Eventually.ReadAsync(() => Clerk("busy").GetLogAsync(), log => log.Length > 0, cancellationToken: CancellationToken));
        Assert.Equal(
            [$"in-busy Receive {PolicyTypes.Charged} at clerk/busy attempt 1", $"in-busy Receive {PolicyTypes.Charged} at clerk/busy attempt 2"],
            Script.SeenOf("in-busy").Where(entry => entry.Contains(" Receive ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WhatAnAgentSendsItselfIsntIntercepted()
    {
        await Cluster.Agents.SendAsync(new AgentId("clerk", "self"), new Charged("self-1", 10m, "schedule"), CancellationToken);

        Assert.Equal(["self-1 10", "self-1 10"], await Eventually.ReadAsync(() => Clerk("self").GetLogAsync(), log => log.Length == 2, cancellationToken: CancellationToken));
        Assert.Equal(
            [$"self-1 Send {PolicyTypes.Charged} by client to clerk/self", $"self-1 Receive {PolicyTypes.Charged} at clerk/self attempt 1"],
            Script.SeenOf("self-1"));
    }

    [Fact]
    public async Task AnAgentsScheduleOccurrencesAreItsOwnAndArentInterceptedNorWhenTheyreRedriven()
    {
        // The interceptor would deny the planner's occurrences, were they intercepted.
        Script.Incoming["occurrences"] = incoming => incoming.Event.Type == ScheduleTriggered.TypeName ? Interception.Deny("No occurrences.") : Interception.Proceed;
        var planner = new AgentId("planner", "occurrences");
        Cluster.Hooks.HoldOf("soon").TrySetResult();
        Cluster.Hooks.HoldOf("doomed").TrySetResult();
        Cluster.Hooks.FailingSchedules["doomed"] = -1;

        await Cluster.Agents.SendAsync(planner, new Plan("once", "soon", DateTimeOffset.UtcNow.AddSeconds(1)), CancellationToken);
        await Cluster.Agents.SendAsync(planner, new Plan("once", "doomed", DateTimeOffset.UtcNow.AddSeconds(1)), CancellationToken);

        Assert.StartsWith("soon ", Assert.Single(await Eventually.ReadAsync(() => Planner().GetTriggeredAsync(), triggered => triggered.Length > 0, cancellationToken: CancellationToken)), StringComparison.Ordinal);

        // An occurrence that the planner couldn't handle is dead-lettered, and redriven once it can: still its own.
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(planner, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Cluster.Hooks.FailingSchedules.TryRemove("doomed", out _);
        Assert.True(await DeadLetters.RedriveAsync(planner, letter.Id, CancellationToken));
        var triggered = await Eventually.ReadAsync(() => Planner().GetTriggeredAsync(), triggered => triggered.Length == 2, cancellationToken: CancellationToken);
        Assert.StartsWith("doomed ", triggered[1], StringComparison.Ordinal);
        Assert.DoesNotContain(Script.SeenOf("occurrences"), entry => entry.Contains(ScheduleTriggered.TypeName, StringComparison.Ordinal));

        IPlannerProbe Planner() => Cluster.Client.GetGrain<IPlannerProbe>("occurrences");
    }

    [Fact]
    public async Task WhatInterceptorsDropOrDenyEndsTheSpanOfItsOperationSo()
    {
        using var spans = new SpanRecorder();
        using var metrics = new MetricRecorder(Cluster.Test);
        var clerk = new AgentId("clerk", "spans");
        Script.Outgoing["spans-deny"] = _ => Interception.Deny("Blocked card.");
        Script.Outgoing["spans-drop"] = _ => Interception.Drop("Not worth it.");
        Script.Incoming["spans-in-deny"] = _ => Interception.Deny("Stolen card.");
        Script.Incoming["spans-in-drop"] = _ => Interception.Drop("Seen it.");
        Script.Incoming["spans-ask"] = incoming => incoming.IsRequest ? Interception.Deny("not today") : Interception.Proceed;
        ActivityContext root;
        using (var test = spans.StartTrace())
        {
            root = test.Context;
            await Assert.ThrowsAsync<OperationDeniedException>(() => Cluster.Agents.SendAsync(clerk, new Charged("spans-deny", 10m), CancellationToken).AsTask());
            await Cluster.Agents.SendAsync(clerk, new Charged("spans-drop", 10m), CancellationToken);
            await Cluster.Agents.SendAsync(clerk, new Charged("spans-in-deny", 10m), CancellationToken);
            await Cluster.Agents.SendAsync(clerk, new Charged("spans-in-drop", 10m), CancellationToken);
            await Assert.ThrowsAsync<AgentRequestException>(() => Cluster.Agents.AskAsync<GetLog, string[]>(new AgentId("clerk", "spans-ask"), new GetLog(), CancellationToken).AsTask());
        }

        // The client's four sends, one denied and one dropped; the clerk's handling of the two that it got, one denied, and
        // dead-lettered, and one dropped; and an ask that the clerk denies, which is the asker's error and not the clerk's:
        // each span's kind, outcome, dead letter's reason, status and error.
        string[] expected =
        [
            "Producer|||Error|Oagents.OperationDeniedException",
            "Producer|dropped||Unset|",
            "Producer|||Unset|",
            "Producer|||Unset|",
            "Consumer|dead_lettered|denied|Error|denied",
            "Consumer|dropped||Unset|",
            "Client|denied||Error|Oagents.AgentRequestException",
            "Server|denied||Unset|",
        ];
        Assert.Equal(
            expected.Order(StringComparer.Ordinal),
            (await spans.WaitAsync(root.TraceId, 8))
                .Select(span => string.Join('|', span.Kind, Tag(span, "oagents.outcome"), Tag(span, "oagents.dead_letter.reason"), span.Status, Tag(span, "error.type")))
                .Order(StringComparer.Ordinal));

        // What was denied or dropped as it went out wasn't published.
        Assert.Equal(2, metrics.Of("oagents.events.published", ("oagents.agent.type", string.Empty), ("oagents.event.type", PolicyTypes.Charged)).Length);

        static string? Tag(Activity span, string name) => span.GetTagItem(name)?.ToString();
    }

    private static AgentEvent Charge(string card, string? tenant, string? then = null) =>
        AgentEvent.Create(Guid.NewGuid().ToString(), PolicyTypes.Charged, "urn:contoso:till", new Charged(card, 10m, then), TestJsonContext.Default.Charged) with { TenantId = tenant };

    private IClerkProbe Clerk(string key) => Cluster.Client.GetGrain<IClerkProbe>(key);

    private IVaultProbe Vault(string key) => Cluster.Client.GetGrain<IVaultProbe>(key);
}
