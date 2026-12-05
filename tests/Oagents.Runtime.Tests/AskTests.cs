using System.Diagnostics;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Asks: direct requests that agents answer from their state, between their events' turns, at most once, changing nothing.
/// </summary>
public sealed class AskTests(AgentClusterFixture fixture) : IClassFixture<AgentClusterFixture>
{
    private const string Answered = "oagents.requests.answered";

    private AgentCluster Cluster => fixture.Cluster;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AClientAsksAnAgentWhichAnswersFromTheStateItsEventsLeft()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var tally = new AgentId("tally", "client");
        await Cluster.Agents.SendAsync(tally, new Tallied(3), CancellationToken);
        await Cluster.Agents.SendAsync(tally, new Tallied(4), CancellationToken);

        // A request isn't ordered with the events sent before it: ask until the answer shows them.
        var view = await Eventually.ReadAsync(() => TallyOf(Cluster, tally), view => view.Count == 2, cancellationToken: CancellationToken);
        Assert.Equal(new TallyView(7, 2), view);
        var writes = Cluster.Journals.Of(tally).Writes.Count;

        var asker = await Cluster.Agents.AskAsync<WhoAsked, AskerView>(tally, new WhoAsked(), CancellationToken);

        Assert.Equal(new AskerView(Caller: null, "oagents://test/client", CausationId: null, CorrelationId: null, TenantId: null, Subject: null), asker);
        Assert.Equal(view, await TallyOf(Cluster, tally));
        Assert.Equal(writes, Cluster.Journals.Of(tally).Writes.Count);
        Assert.Single(metrics.Of(Answered, ("oagents.agent.type", "tally"), ("oagents.request.type", AskTypes.WhoAsked), ("oagents.outcome", "answered")));
        Assert.NotEmpty(metrics.Of("oagents.request.duration", ("oagents.agent.type", "tally"), ("oagents.request.type", AskTypes.GetTally), ("oagents.outcome", "answered")));
        Assert.NotEmpty(metrics.Of("oagents.request.wait", ("oagents.agent.type", "tally"), ("oagents.request.type", AskTypes.GetTally)));
    }

    [Fact]
    public async Task AnAgentAsksFromItsHandlerCausedByTheEventItHandles()
    {
        var asker = new AgentId("asker", "a1");
        var relayed = AgentEvent.Create(Guid.NewGuid().ToString(), AskTypes.Relayed, "oagents://test/gateway", new Relayed("asked"), TestJsonContext.Default.Relayed) with
        {
            Subject = "campaign-1",
            CorrelationId = "order-7",
            TenantId = "contoso",
        };

        await Cluster.Agents.SendAsync(asker, relayed, CancellationToken);

        // The handler kept the answer in its state, which commits with its turn.
        var answers = await Eventually.ReadAsync(
            () => Cluster.Agents.AskAsync<GetAnswers, AskerView[]>(asker, new GetAnswers(), CancellationToken).AsTask(),
            answers => answers.Length > 0,
            cancellationToken: CancellationToken);
        Assert.Equal([new AskerView("asker/a1", "oagents://test/asker/a1", relayed.Id, "order-7", "contoso", Subject: null)], answers);
    }

    [Fact]
    public async Task AnAgentAsksFromItsRequestHandlerCausedByTheRequest()
    {
        var answer = await Cluster.Agents.AskAsync<Misbehave, string>(new AgentId("rogue", "chain"), new Misbehave("ask", Tally: "chained"), CancellationToken);

        // The tally saw the rogue ask, caused by the client's request, whose id starts the correlation.
        Assert.Equal("rogue/chain True True", answer);
    }

    [Fact]
    public async Task ARequestWaitsForTheHandlerThatRunsAndReadsTheStateItLeaves()
    {
        var tally = new AgentId("tally", "waits");
        var hold = await HoldAsync(tally, 5, "waits");

        var asked = TallyOf(Cluster, tally);
        await Eventually.ReadAsync(() => Task.FromResult(WaitingAt(Cluster, tally)), waiting => waiting == 1, cancellationToken: CancellationToken);
        Assert.False(asked.IsCompleted);

        hold.SetResult();
        Assert.Equal(new TallyView(5, 1), await asked.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken));
        Assert.Equal(0, WaitingAt(Cluster, tally));
    }

    [Fact]
    public async Task AnInterleavedRequestAnswersWhileAHandlerWaitsWithTheStateBeforeIt()
    {
        var tally = new AgentId("tally", "peek");
        await Cluster.Agents.SendAsync(tally, new Tallied(2), CancellationToken);
        await Eventually.ReadAsync(() => TallyOf(Cluster, tally), view => view.Count == 1, cancellationToken: CancellationToken);
        var hold = await HoldAsync(tally, 5, "peek");

        Assert.Equal(new TallyView(2, 1), await Cluster.Agents.AskAsync<PeekTally, TallyView>(tally, new PeekTally(), CancellationToken));

        hold.SetResult();
        Assert.Equal(new TallyView(7, 2), await Eventually.ReadAsync(() => TallyOf(Cluster, tally), view => view.Count == 2, cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task AnInterleavedRequestStagesNothingInTheTurnThatItInterleavesWith()
    {
        var tally = new AgentId("tally", "staging");
        var hold = await HoldAsync(tally, 1, "staging");

        var failed = await Assert.ThrowsAsync<AgentRequestException>(
            () => Cluster.Agents.AskAsync<PeekTally, TallyView>(tally, new PeekTally(Stage: true), CancellationToken).AsTask());

        Assert.Equal(AgentRequestFailure.Failed, failed.Failure);
        Assert.EndsWith(
            "System.InvalidOperationException: Agent 'tally/staging' is answering a request, which only reads: the agent's event handlers stage events.",
            failed.Message,
            StringComparison.Ordinal);
        hold.SetResult();
        Assert.Equal(new TallyView(1, 1), await Eventually.ReadAsync(() => TallyOf(Cluster, tally), view => view.Count == 1, cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task ARequestHandlerOnlyReadsTheAgentsStateAndStagesNoEvents()
    {
        var rogue = new AgentId("rogue", "reads");
        Assert.Equal("0 0", await MisbehaveAsync(rogue, "read"));
        var writes = Cluster.Journals.Of(rogue).Writes.Count;

        foreach (var (how, message) in new[]
        {
            ("change", "A request handler only reads the agent's state: the agent's event handlers change it."),
            ("add", "A request handler only reads the agent's state: the agent's event handlers change it."),
            ("publish", "Agent 'rogue/reads' is answering a request, which only reads: the agent's event handlers stage events."),
            ("send", "Agent 'rogue/reads' is answering a request, which only reads: the agent's event handlers stage events."),
        })
        {
            var failed = await Assert.ThrowsAsync<AgentRequestException>(() => MisbehaveAsync(rogue, how));
            Assert.Equal((AgentRequestFailure.Failed, rogue, AskTypes.Misbehave), (failed.Failure, failed.Agent, failed.RequestType));
            Assert.EndsWith($"System.InvalidOperationException: {message}", failed.Message, StringComparison.Ordinal);
        }

        // Nothing that the handlers tried reached the state, or the journal.
        Assert.Equal("0 0", await MisbehaveAsync(rogue, "read"));
        Assert.Equal(writes, Cluster.Journals.Of(rogue).Writes.Count);
        Assert.Empty(await Cluster.Test.DeadLetters.GetAsync(rogue, CancellationToken));
    }

    [Fact]
    public async Task ARequestHandlerThatThrowsFailsItsAskAndTheAgentGoesOn()
    {
        var rogue = new AgentId("rogue", "throws");

        var failed = await Assert.ThrowsAsync<AgentRequestException>(() => MisbehaveAsync(rogue, "throw"));
        var self = await Assert.ThrowsAsync<AgentRequestException>(() => MisbehaveAsync(rogue, "ask-self"));

        Assert.Equal(AgentRequestFailure.Failed, failed.Failure);
        Assert.Matches(
            "^Agent 'rogue/throws' failed to answer request '[^']+' of type 'com\\.contoso\\.asks\\.misbehavior-requested\\.v1': System\\.InvalidOperationException: The rogue refuses\\.$",
            failed.Message);
        Assert.Equal(AgentRequestFailure.Failed, self.Failure);
        Assert.Contains("System.InvalidOperationException: Agent 'rogue/throws' can't ask itself", self.Message, StringComparison.Ordinal);
        Assert.Equal("0 0", await MisbehaveAsync(rogue, "read"));
    }

    [Fact]
    public async Task ARequestOfATypeThatTheAgentDoesntAnswerHasNoHandler()
    {
        var rogue = new AgentId("rogue", "unasked");

        var refused = await Assert.ThrowsAsync<AgentRequestException>(() => TallyOf(Cluster, rogue));

        Assert.Equal((AgentRequestFailure.NoHandler, rogue, AskTypes.GetTally), (refused.Failure, refused.Agent, refused.RequestType));
        Assert.Contains("its class doesn't implement IHandleRequest<GetTally, TallyView>", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestOrAResponseThatDoesntReadIsUnreadable()
    {
        var tally = new AgentId("tally", "unreadable");
        var extension = Cluster.Client.GetGrain<IAgentRequestsExtension>(Cluster.Resolver.GetGrainId(tally));
        AgentEvent Request(string type, string json) => new()
        {
            Id = Guid.NewGuid().ToString(),
            Type = type,
            Source = "oagents://test/client",
            DataContentType = AgentEvent.JsonContentType,
            Data = System.Text.Encoding.UTF8.GetBytes(json),
        };

        var garbage = await extension.AskAsync([0xFF, 0x01], CancellationToken);
        var unknown = await extension.AskAsync(AgentEventProtobufFormat.Serialize(Request("com.contoso.asks.unknown-requested.v1", "{}")), CancellationToken);
        var malformed = await extension.AskAsync(AgentEventProtobufFormat.Serialize(Request(AskTypes.GetTally, "[1]")), CancellationToken);

        Assert.All(new[] { garbage, unknown, malformed }, answer => Assert.Equal((AgentAnswerKind.Unreadable, null), (answer.Kind, answer.Response)));
        Assert.Contains("isn't an event in the CloudEvents protobuf format", garbage.Reason!, StringComparison.Ordinal);
        Assert.Contains("of type 'com.contoso.asks.unknown-requested.v1', which isn't a request type where the agent runs", unknown.Reason!, StringComparison.Ordinal);
        Assert.Contains("has a payload that isn't a GetTally", malformed.Reason!, StringComparison.Ordinal);

        // The rogue writes a receipt that its type's own checks reject where it's read.
        var rogue = new AgentId("rogue", "receipts");
        Assert.Equal("r-7", (await Cluster.Agents.AskAsync<GetReceipt, Receipt>(rogue, new GetReceipt("r-7"), CancellationToken)).Number);
        var unread = await Assert.ThrowsAsync<AgentRequestException>(() => Cluster.Agents.AskAsync<GetReceipt, Receipt>(rogue, new GetReceipt(string.Empty), CancellationToken).AsTask());
        Assert.Equal(AgentRequestFailure.Unreadable, unread.Failure);
        Assert.Contains("with a response that isn't a Receipt", unread.Message, StringComparison.Ordinal);
        Assert.NotNull(unread.InnerException);
    }

    [Fact]
    public async Task AnAskerThatCancelsCancelsItsRequestWhereverItIs()
    {
        using var metrics = new MetricRecorder(Cluster.Test);

        // A request that waits for the agent's turn leaves the line.
        var tally = new AgentId("tally", "cancelled");
        var hold = await HoldAsync(tally, 1, "cancelled");
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken))
        {
            var asked = Cluster.Agents.AskAsync<GetTally, TallyView>(tally, new GetTally(), waiting.Token).AsTask();
            await Eventually.ReadAsync(() => Task.FromResult(WaitingAt(Cluster, tally)), count => count == 1, cancellationToken: CancellationToken);
            await waiting.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asked);
            Assert.Equal(0, await Eventually.ReadAsync(() => Task.FromResult(WaitingAt(Cluster, tally)), count => count == 0, cancellationToken: CancellationToken));
        }

        hold.SetResult();

        // A request handler sees the cancellation, long before the request's deadline.
        var rogue = new AgentId("rogue", "cancelled");
        using (var answering = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken))
        {
            answering.CancelAfter(TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cluster.Agents.AskAsync<Misbehave, string>(rogue, new Misbehave("wait"), answering.Token).AsTask());
        }

        var cancelled = await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of(Answered, ("oagents.outcome", "cancelled")).Select(measurement => measurement.Tag("oagents.agent.type")).Order(StringComparer.Ordinal).ToArray()),
            agentTypes => agentTypes.Length == 2,
            timeout: TimeSpan.FromSeconds(10),
            cancellationToken: CancellationToken);
        Assert.Equal(["rogue", "tally"], cancelled);
    }

    [Fact]
    public async Task AFailedTurnFencesTheRequestsThatWaitUntilTheAgentRecovers()
    {
        var tally = new AgentId("tally", "fenced");
        var hold = await HoldAsync(tally, 5, "fenced", fail: true);
        var asked = TallyOf(Cluster, tally);
        await Eventually.ReadAsync(() => Task.FromResult(WaitingAt(Cluster, tally)), waiting => waiting == 1, cancellationToken: CancellationToken);

        // The handler changes the tally, then throws: the waiting request mustn't read the change, which the restart discards,
        // so its handler doesn't run.
        hold.SetResult();
        var fenced = await Assert.ThrowsAsync<AgentRequestException>(() => asked);
        Assert.Equal(AgentRequestFailure.Unavailable, fenced.Failure);
        Assert.Equal("Agent 'tally/fenced' is recovering from a failed turn: ask again.", fenced.Message);
        Assert.Equal(0, Cluster.Hooks.AttemptsOf("tally-read", "fenced"));

        // The retry tallies the amount once, from the state that the agent recovered from its journal.
        Assert.Equal(new TallyView(5, 1), await Eventually.ReadAsync(() => TallyOf(Cluster, tally), view => view.Count == 1, timeout: TimeSpan.FromSeconds(30), cancellationToken: CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInterleavedRequestThatATurnFailsUnderIsUnavailable(bool check)
    {
        var key = check ? "failed-under-checked" : "failed-under";
        var tally = new AgentId("tally", key);
        var hold = await HoldAsync(tally, 5, key, fail: true);
        var peeked = Cluster.Agents.AskAsync<PeekTally, TallyView>(tally, new PeekTally(Wait: $"peek {key}", Check: check), CancellationToken).AsTask();
        await Cluster.Hooks.HoldingOf($"peek {key}").Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);

        // The handler changes the tally, then throws, while the peek waits: then the peek reads the change, which the
        // restart discards, or, checking it, throws; either way its answer is withheld.
        hold.SetResult();
        await Eventually.ReadAsync(() => Task.FromResult(Activation(tally)?.Fenced ?? false), fenced => fenced, cancellationToken: CancellationToken);
        Cluster.Hooks.HoldOf($"peek {key}").SetResult();

        var fenced = await Assert.ThrowsAsync<AgentRequestException>(() => peeked);
        Assert.Equal(AgentRequestFailure.Unavailable, fenced.Failure);
        Assert.Equal($"Agent 'tally/{key}' is recovering from a failed turn: ask again.", fenced.Message);
    }

    [Fact]
    public async Task OnlySoManyInterleavedRequestsRunAtOnce()
    {
        var tally = new AgentId("tally", "peeked-at");
        var running = Enumerable.Range(0, AgentContext.MaxInterleavedRequests)
            .Select(_ => Cluster.Agents.AskAsync<PeekTally, TallyView>(tally, new PeekTally(Wait: "peeked-at"), CancellationToken).AsTask())
            .ToList();
        await Eventually.ReadAsync(() => Task.FromResult(Activation(tally)?.Interleaving ?? 0), count => count == AgentContext.MaxInterleavedRequests, cancellationToken: CancellationToken);

        var refused = await Assert.ThrowsAsync<AgentRequestException>(() => Cluster.Agents.AskAsync<PeekTally, TallyView>(tally, new PeekTally(), CancellationToken).AsTask());

        Assert.Equal(AgentRequestFailure.Unavailable, refused.Failure);
        Assert.Equal($"Agent 'tally/peeked-at' runs {AgentContext.MaxInterleavedRequests} interleaved requests already: ask again later.", refused.Message);
        Cluster.Hooks.HoldOf("peeked-at").SetResult();
        Assert.All(await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken), view => Assert.Equal(new TallyView(0, 0), view));
        Assert.Equal(0, await Eventually.ReadAsync(() => Task.FromResult(Activation(tally)?.Interleaving ?? -1), count => count == 0, cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task OnlySoManyRequestsWaitForAnAgentsTurn()
    {
        var tally = new AgentId("tally", "crowded");
        var hold = await HoldAsync(tally, 1, "crowded");
        var waiting = Enumerable.Range(0, AgentContext.MaxWaitingRequests).Select(_ => TallyOf(Cluster, tally)).ToList();
        await Eventually.ReadAsync(() => Task.FromResult(WaitingAt(Cluster, tally)), count => count == AgentContext.MaxWaitingRequests, cancellationToken: CancellationToken);

        var refused = await Assert.ThrowsAsync<AgentRequestException>(() => TallyOf(Cluster, tally));

        Assert.Equal(AgentRequestFailure.Unavailable, refused.Failure);
        Assert.Equal($"Agent 'tally/crowded' has {AgentContext.MaxWaitingRequests} requests waiting for its turn already: ask again later.", refused.Message);
        hold.SetResult();
        Assert.All(await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken), view => Assert.Equal(new TallyView(1, 1), view));
    }

    [Fact]
    public async Task ARequestTypeIsAskedNeverPublishedNorSent()
    {
        var publish = await Assert.ThrowsAsync<ArgumentException>(() => Cluster.Agents.PublishAsync(new GetTally(), "subject", CancellationToken).AsTask());
        var send = await Assert.ThrowsAsync<ArgumentException>(() => Cluster.Agents.SendAsync(new AgentId("tally", "sent"), new GetTally(), CancellationToken).AsTask());

        Assert.All([publish, send], refused => Assert.Contains($"is of request type '{AskTypes.GetTally}', which agents ask with AskAsync, never publish nor send", refused.Message, StringComparison.Ordinal));

        // An agent that publishes one can never handle its event.
        var rogue = new AgentId("rogue", "strayed");
        await Cluster.Agents.SendAsync(rogue, new Strayed("stray"), CancellationToken);
        var letter = Assert.Single(await Eventually.ReadAsync(() => Cluster.Test.DeadLetters.GetAsync(rogue, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Contains("can never handle event", letter.Reason, StringComparison.Ordinal);
        Assert.Contains($"is of request type '{AskTypes.GetTally}'", letter.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARequestTypeMustBeRegisteredWithItsResponseWhereItsAsked()
    {
        var tally = new AgentId("tally", "unregistered");

        var unregistered = await Assert.ThrowsAsync<InvalidOperationException>(() => Cluster.Agents.AskAsync<Reminded, string>(tally, new Reminded("?"), CancellationToken).AsTask());
        var mismatched = await Assert.ThrowsAsync<InvalidOperationException>(() => Cluster.Agents.AskAsync<GetTally, string>(tally, new GetTally(), CancellationToken).AsTask());

        Assert.StartsWith("Oagents.Runtime.Tests.Agents.Reminded isn't a request type", unregistered.Message, StringComparison.Ordinal);
        Assert.Equal($"Request type '{AskTypes.GetTally}' is answered with a Oagents.Runtime.Tests.Agents.TallyView, not a System.String.", mismatched.Message);
    }

    internal static Task<TallyView> TallyOf(AgentCluster cluster, AgentId tally) =>
        cluster.Agents.AskAsync<GetTally, TallyView>(tally, new GetTally(), CancellationToken).AsTask();

    // How many requests wait for an agent's turn, read from its activation.
    internal static int WaitingAt(AgentCluster cluster, AgentId agent) => Activation(cluster, agent)?.Waiting ?? -1;

    internal static IAskedAgent? Activation(AgentCluster cluster, AgentId agent) =>
        cluster.Cluster.TryGetGrainContext(cluster.Resolver.GetGrainId(agent), out var activation) ? activation.GrainInstance as IAskedAgent : null;

    // Sends the tally an amount whose handler waits for the hold: it returns once the handler waits, with the hold to release.
    internal static async Task<TaskCompletionSource> HoldAsync(AgentCluster cluster, AgentId tally, int amount, string hold, bool fail = false)
    {
        await cluster.Agents.SendAsync(tally, new Tallied(amount, hold, fail), CancellationToken);
        await cluster.Hooks.HoldingOf(hold).Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);
        return cluster.Hooks.HoldOf(hold);
    }

    private Task<TaskCompletionSource> HoldAsync(AgentId tally, int amount, string hold, bool fail = false) => HoldAsync(Cluster, tally, amount, hold, fail);

    private IAskedAgent? Activation(AgentId agent) => Activation(Cluster, agent);

    private Task<string> MisbehaveAsync(AgentId rogue, string how) =>
        Cluster.Agents.AskAsync<Misbehave, string>(rogue, new Misbehave(how), CancellationToken).AsTask();
}

/// <summary>Asks' deadlines, in a cluster whose silos expect answers within 3 seconds: so requests give up within 2.7.</summary>
public sealed class AskDeadlineTests(ShortResponseTimeoutClusterFixture fixture) : IClassFixture<ShortResponseTimeoutClusterFixture>
{
    private AgentCluster Cluster => fixture.Cluster;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARequestThatGetsNoTurnBeforeItsDeadlineIsUnavailable()
    {
        var tally = new AgentId("tally", "late");
        var hold = await AskTests.HoldAsync(Cluster, tally, 1, "late");
        var started = Stopwatch.GetTimestamp();

        var late = await Assert.ThrowsAsync<AgentRequestException>(() => AskTests.TallyOf(Cluster, tally));

        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
        Assert.Equal(AgentRequestFailure.Unavailable, late.Failure);
        Assert.Contains("didn't get a turn for request", late.Message, StringComparison.Ordinal);
        Assert.Equal(0, AskTests.WaitingAt(Cluster, tally));
        hold.SetResult();
        Assert.Equal(new TallyView(1, 1), await AskTests.TallyOf(Cluster, tally));
    }

    [Fact]
    public async Task ARequestHandlerThatDoesntAnswerBeforeItsDeadlineIsCancelled()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var started = Stopwatch.GetTimestamp();

        var late = await Assert.ThrowsAsync<AgentRequestException>(
            () => Cluster.Agents.AskAsync<Misbehave, string>(new AgentId("rogue", "late"), new Misbehave("wait"), CancellationToken).AsTask());

        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10));
        Assert.Equal(AgentRequestFailure.Unavailable, late.Failure);
        Assert.Contains("didn't answer request", late.Message, StringComparison.Ordinal);

        // The handler stops as cancelled, if a moment after its request gave up on it, and then has the agent's turn no more.
        Assert.Equal(0.0, await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of("oagents.requests.overdue", ("oagents.agent.type", "rogue")).Sum(measurement => measurement.Value)),
            overdue => overdue == 0,
            cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task ARequestHandlerThatReturnsLateKeepsTheAgentsTurnUntilItDoes()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var rogue = new AgentId("rogue", "returns-late");
        var linger = Cluster.Hooks.HoldOf("linger returns-late");
        double Overdue() => metrics.Of("oagents.requests.overdue", ("oagents.agent.type", "rogue")).Sum(measurement => measurement.Value);
        try
        {
            // The handler waits for the test, whatever its token says: its request gives up on it.
            var late = await Assert.ThrowsAsync<AgentRequestException>(() => AskAsync(rogue, "linger"));
            Assert.Equal(AgentRequestFailure.Unavailable, late.Failure);
            Assert.Contains("didn't answer request", late.Message, StringComparison.Ordinal);
            Assert.Equal(1.0, Overdue());

            // It keeps the agent's turn, so the agent's events wait for it.
            await Cluster.Agents.SendAsync(rogue, new Tallied(3), CancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
            Assert.DoesNotContain(Cluster.Journals.Of(rogue).Entries, entry => entry.State == "changes");
        }
        finally
        {
            linger.TrySetResult();
        }

        // Once it returns, within another deadline, the agent goes on.
        Assert.Equal("3 0", await Eventually.ReadAsync(() => AskAsync(rogue, "read"), answer => answer == "3 0", cancellationToken: CancellationToken));
        Assert.Equal(0.0, Overdue());
    }

    [Fact]
    public async Task ARequestHandlerThatDoesntReturnRestartsItsAgent()
    {
        var rogue = new AgentId("rogue", "stuck");
        var stuck = Cluster.Hooks.HoldOf("linger stuck");
        try
        {
            await Cluster.Agents.SendAsync(rogue, new Tallied(2), CancellationToken);
            Assert.Equal("2 0", await Eventually.ReadAsync(() => AskAsync(rogue, "read"), answer => answer == "2 0", cancellationToken: CancellationToken));
            var activation = AskTests.Activation(Cluster, rogue);

            var late = await Assert.ThrowsAsync<AgentRequestException>(() => AskAsync(rogue, "linger"));
            Assert.Equal(AgentRequestFailure.Unavailable, late.Failure);

            // Another deadline later, the runtime restarts the agent: the request that waits for its turn then stops waiting,
            // about 1.2 seconds after it started and 1.5 before its own deadline, and the next activation answers from the
            // journal.
            await Task.Delay(TimeSpan.FromSeconds(1.5), CancellationToken);
            var started = Stopwatch.GetTimestamp();
            var restarting = await Assert.ThrowsAsync<AgentRequestException>(() => AskAsync(rogue, "read"));
            Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(2));
            Assert.Equal(AgentRequestFailure.Unavailable, restarting.Failure);
            Assert.Matches(
                "^Agent 'rogue/stuck' is restarting, since the handler of request '[^']+' didn't return after the request gave up on it: ask again\\.$",
                restarting.Message);
            Assert.Equal("2 0", await Eventually.ReadAsync(() => AskAsync(rogue, "read"), answer => answer == "2 0", cancellationToken: CancellationToken));
            Assert.NotNull(activation);
            Assert.NotSame(activation, AskTests.Activation(Cluster, rogue));
        }
        finally
        {
            stuck.TrySetResult();
        }
    }

    private Task<string> AskAsync(AgentId rogue, string how) =>
        Cluster.Agents.AskAsync<Misbehave, string>(rogue, new Misbehave(how), CancellationToken).AsTask();
}

/// <summary>A silo that stops gracefully answers the requests that wait for its agents' turns, rather than holding its stop.</summary>
public sealed class AskStoppingTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASiloThatStopsAnswersTheRequestsWaitingForItsAgentsAtOnce()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 2);
        var tally = new AgentId("tally", "stopping");
        var hold = await AskTests.HoldAsync(cluster, tally, 1, "stopping");
        try
        {
            var asked = AskTests.TallyOf(cluster, tally);
            await Eventually.ReadAsync(() => Task.FromResult(AskTests.WaitingAt(cluster, tally)), waiting => waiting == 1, cancellationToken: CancellationToken);
            var started = Stopwatch.GetTimestamp();

            var stopping = cluster.Test.StopSiloHostingAsync(tally, CancellationToken);
            var unavailable = await Assert.ThrowsAsync<AgentRequestException>(() => asked);

            Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(10));
            Assert.Equal(AgentRequestFailure.Unavailable, unavailable.Failure);
            Assert.Matches("^Agent 'tally/stopping' is stopping, so it didn't answer request '[^']+': ask again\\.$", unavailable.Message);
            await stopping;
        }
        finally
        {
            hold.TrySetResult();
        }
    }
}
