using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Handlers that throw: retried in place, or rolled back and retried, and dead-lettered once their attempts run out, while
/// their agent goes on with its other events. The flaky agent's policy allows three attempts, a second apart.
/// </summary>
public sealed class ContainmentTests(AgentClusterFixture fixture) : IClassFixture<AgentClusterFixture>
{
    private AgentCluster Cluster => fixture.Cluster;

    private IDeadLetters DeadLetters => Cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AFailedHandlerIsRetriedLaterWhileItsAgentHandlesItsOtherEvents()
    {
        var flaky = new AgentId("flaky", "retry");
        await Cluster.Agents.SendAsync(flaky, new Reminded("fail-until-3"), CancellationToken);
        for (var i = 0; i < 5; i++)
        {
            await Cluster.Agents.SendAsync(flaky, new Reminded($"ok-{i}"), CancellationToken);
        }

        // The other events don't wait for the failed one, whose retries come a second or more apart.
        var handled = await Eventually.ReadAsync(() => Flaky("retry").GetHandledAsync(), handled => handled.Length >= 5, cancellationToken: CancellationToken);
        Assert.Equal(["ok-0 1", "ok-1 1", "ok-2 1", "ok-3 1", "ok-4 1"], handled.Order(StringComparer.Ordinal));

        handled = await Eventually.ReadAsync(() => Flaky("retry").GetHandledAsync(), handled => handled.Length == 6, cancellationToken: CancellationToken);
        Assert.Equal("fail-until-3 3", handled[^1]);
        var attempts = AttemptsAt("fail-until-3");
        Assert.Equal([1, 2, 3], attempts.Select(attempt => attempt.Attempt));

        // Each retry waits the policy's second, plus up to a quarter more at random.
        Assert.All(attempts.Zip(attempts.Skip(1)), pair => Assert.InRange((pair.Second.At - pair.First.At).TotalSeconds, 1.0, 3.0));
        Assert.Equal(1, Cluster.Hooks.AttemptsOf("flaky-activation", "retry"));
        Assert.Empty(await DeadLetters.GetAsync(flaky, CancellationToken));
    }

    [Fact]
    public async Task AHandlerThatAlwaysFailsDeadLettersOnlyItsEvent()
    {
        var flaky = new AgentId("flaky", "doomed");
        await Cluster.Agents.SendAsync(flaky, new Reminded("always"), CancellationToken);
        await Cluster.Agents.SendAsync(flaky, new Reminded("ok-a"), CancellationToken);
        await Cluster.Agents.SendAsync(flaky, new Reminded("ok-b"), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal((DeadLetterKind.Unhandled, flaky, null, 3), (letter.Kind, letter.Agent, letter.Receiver, letter.Attempts));
        Assert.Equal("always", letter.Event?.GetData(TestJsonContext.Default.Reminded)?.Note);
        Assert.Contains("at 3 attempt(s)", letter.Reason, StringComparison.Ordinal);
        Assert.Contains("Attempt 3 at always fails.", letter.Reason, StringComparison.Ordinal);
        Assert.Equal([1, 2, 3], AttemptsAt("always").Select(attempt => attempt.Attempt));
        Assert.Equal(["ok-a 1", "ok-b 1"], (await Flaky("doomed").GetHandledAsync()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task APermanentFailureIsDeadLetteredAtItsFirstAttempt()
    {
        var flaky = new AgentId("flaky", "permanent");
        await Cluster.Agents.SendAsync(flaky, new Reminded("permanent"), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal(1, letter.Attempts);
        Assert.Contains("can never handle event", letter.Reason, StringComparison.Ordinal);
        Assert.Contains("PermanentFailureException: permanent can never be handled.", letter.Reason, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromSeconds(1.5), CancellationToken);
        Assert.Equal([1], AttemptsAt("permanent").Select(attempt => attempt.Attempt));
    }

    [Fact]
    public async Task ARefusalWhereTheHandlerStagesAnEventDeadLettersItsEventAtOnce()
    {
        // Retrying can't change what the turn refused: two different events with one identity.
        var flaky = new AgentId("flaky", "stage-twice");
        await Cluster.Agents.SendAsync(flaky, new Reminded("stage-twice"), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal(1, letter.Attempts);
        Assert.Contains("can never handle event", letter.Reason, StringComparison.Ordinal);
        Assert.Contains("already staged a different event 'twin'", letter.Reason, StringComparison.Ordinal);
        await Task.Delay(TimeSpan.FromSeconds(1.5), CancellationToken);
        Assert.Equal([1], AttemptsAt("stage-twice").Select(attempt => attempt.Attempt));
        Assert.Empty(await Cluster.Client.GetGrain<IAuditProbe>("stage-twice").GetSeenAsync());
    }

    [Fact]
    public async Task AHandlersRetryPolicyComesBeforeItsAgentTypes()
    {
        // The flaky agent's handler of audits has a policy of its own: no retries.
        var flaky = new AgentId("flaky", "audited");
        await Cluster.Agents.SendAsync(flaky, new Audited("a-1"), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal(1, letter.Attempts);
        Assert.Contains("at 1 attempt(s)", letter.Reason, StringComparison.Ordinal);
        Assert.Contains("can't audit a-1", letter.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHandlerThatChangedStateBeforeItThrewIsRolledBackAndRetried()
    {
        var flaky = new AgentId("flaky", "dirty");
        await Cluster.Agents.SendAsync(flaky, new Reminded("dirty-fail-until-2"), CancellationToken);

        Assert.Equal(["dirty-fail-until-2 2"], await Eventually.ReadAsync(() => Flaky("dirty").GetHandledAsync(), handled => handled.Length > 0, cancellationToken: CancellationToken));
        Assert.Equal([1, 2], AttemptsAt("dirty-fail-until-2").Select(attempt => attempt.Attempt));

        // The first attempt's change never reached the journal: the runtime restarted the agent to discard it.
        Assert.Equal(0, await Flaky("dirty").GetChangesAsync());
        Assert.Equal(2, Cluster.Hooks.AttemptsOf("flaky-activation", "dirty"));
        Assert.Empty(await DeadLetters.GetAsync(flaky, CancellationToken));
    }

    [Fact]
    public async Task AChangeThatFailsPartwayIsRolledBack()
    {
        // The list journals its first item before the sequence fails for good.
        var flaky = new AgentId("flaky", "partway");
        await Cluster.Agents.SendAsync(flaky, new Reminded("partway"), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Contains("The second item can never be had.", letter.Reason, StringComparison.Ordinal);
        Assert.Equal(1, letter.Attempts);
        Assert.Empty(await Flaky("partway").GetPartwayAsync());
        Assert.Equal(2, Cluster.Hooks.AttemptsOf("flaky-activation", "partway"));
    }

    [Fact]
    public async Task AValueThatTheJournalCantWriteFailsWhereItsSetAndNotInTheAgentsWrite()
    {
        // JSON has no NaN, and the journal writes a value only when it commits: unchecked, the set would fail every write.
        var flaky = new AgentId("flaky", "unwritable");
        await Cluster.Agents.SendAsync(flaky, new Reminded("unwritable"), CancellationToken);
        await Cluster.Agents.SendAsync(flaky, new Reminded("ok-d"), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal(3, letter.Attempts);
        Assert.Contains("ArgumentException", letter.Reason, StringComparison.Ordinal);
        Assert.Equal(["ok-d 1"], await Flaky("unwritable").GetHandledAsync());

        // The set threw before it changed the value, so each attempt was retried in place.
        Assert.Equal(1, Cluster.Hooks.AttemptsOf("flaky-activation", "unwritable"));
    }

    [Fact]
    public async Task AHandlerThatAlwaysChangesStateBeforeItThrowsIsDeadLetteredWithNoChange()
    {
        var flaky = new AgentId("flaky", "dirty-doomed");
        await Cluster.Agents.SendAsync(flaky, new Reminded("dirty-always"), CancellationToken);
        await Cluster.Agents.SendAsync(flaky, new Reminded("ok-c"), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(
            () => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken));
        Assert.Equal(3, letter.Attempts);
        Assert.Equal([1, 2, 3], AttemptsAt("dirty-always").Select(attempt => attempt.Attempt));
        Assert.Equal(0, await Flaky("dirty-doomed").GetChangesAsync());
        Assert.Equal(4, Cluster.Hooks.AttemptsOf("flaky-activation", "dirty-doomed"));
        Assert.Equal(["ok-c 1"], await Flaky("dirty-doomed").GetHandledAsync());
    }

    [Fact]
    public async Task AnUnhandledDeadLetterIsRedrivenFromItsFirstAttempt()
    {
        var flaky = new AgentId("flaky", "redrive");
        await Cluster.Agents.SendAsync(flaky, new Reminded("always-redrive"), CancellationToken);
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));

        // Once what failed is fixed, the event is handled again, from its first attempt, and the dead letter is gone.
        Cluster.Hooks.Healed["always-redrive"] = true;
        Assert.True(await DeadLetters.RedriveAsync(flaky, letter.Id, CancellationToken));
        Assert.Empty(await DeadLetters.GetAsync(flaky, CancellationToken));
        Assert.Equal(["always-redrive 1"], await Eventually.ReadAsync(() => Flaky("redrive").GetHandledAsync(), handled => handled.Length > 0, cancellationToken: CancellationToken));
        Assert.Equal([1, 2, 3, 1], AttemptsAt("always-redrive").Select(attempt => attempt.Attempt));

        Assert.False(await DeadLetters.RedriveAsync(flaky, letter.Id, CancellationToken));
        Assert.False(await DeadLetters.RedriveAsync(flaky, "not\\an\\id", CancellationToken));
    }

    [Fact]
    public async Task ADiscardedDeadLetterIsGoneForGood()
    {
        var flaky = new AgentId("flaky", "discard");
        await Cluster.Agents.SendAsync(flaky, new Reminded("always-discard"), CancellationToken);
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(flaky, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));

        Assert.True(await DeadLetters.DiscardAsync(flaky, letter.Id, CancellationToken));
        Assert.Empty(await DeadLetters.GetAsync(flaky, CancellationToken));
        Assert.False(await DeadLetters.DiscardAsync(flaky, letter.Id, CancellationToken));
        Assert.False(await DeadLetters.RedriveAsync(flaky, letter.Id, CancellationToken));

        // It stays gone when the agent recovers its state from the journal.
        await Cluster.Cluster.DeactivateAsync(Flaky("discard"));
        Assert.Empty(await DeadLetters.GetAsync(flaky, CancellationToken));
        Assert.Empty(await Flaky("discard").GetHandledAsync());
    }

    [Fact]
    public async Task ADifferentEventWithTheIdentityOfOneNotDeliveredYetIsRefusedWhereItsStaged()
    {
        // The gated agent doesn't activate until the test opens its gate, so the first event stays in the sender's outbox.
        var conflicting = new AgentId("conflicting", "c-1");
        await Cluster.Agents.SendAsync(conflicting, new Reminded("a"), CancellationToken);
        Assert.Equal(["a"], await Eventually.ReadAsync(() => Conflicting("c-1").GetSentAsync(), sent => sent.Length > 0, cancellationToken: CancellationToken));

        // The next turn sends a different event with the same identity, which the agent refuses where the handler stages it:
        // retrying can't change that, so the event is dead-lettered at once, and nothing restarts the agent.
        await Cluster.Agents.SendAsync(conflicting, new Reminded("b"), CancellationToken);
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLetters.GetAsync(conflicting, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Equal(1, letter.Attempts);
        Assert.Contains("can never handle event", letter.Reason, StringComparison.Ordinal);
        Assert.Contains("sent a different event 'fixed'", letter.Reason, StringComparison.Ordinal);
        Assert.Equal(1, Cluster.Hooks.AttemptsOf("conflicting", "b"));

        // A handler can catch the refusal, and go on.
        await Cluster.Agents.SendAsync(conflicting, new Reminded("catch-c"), CancellationToken);
        Assert.Equal(["a", "refused catch-c"], await Eventually.ReadAsync(() => Conflicting("c-1").GetSentAsync(), sent => sent.Length > 1, cancellationToken: CancellationToken));
        Assert.Single(await DeadLetters.GetAsync(conflicting, CancellationToken));

        // Once the gated agent opens, the first event reaches it alone.
        Cluster.Hooks.Gate.TrySetResult();
        Assert.Equal([$"{EventTypes.Reminded} fixed"], await Eventually.ReadAsync(() => Gated("c-1").GetSeenAsync(), seen => seen.Length > 0, cancellationToken: CancellationToken));
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Single(await Gated("c-1").GetSeenAsync());
    }

    [Fact]
    public async Task ATurnThatFailsToCommitIsRolledBackAndDeadLettered()
    {
        // The agent schedules itself an event for an hour later, which its own inbox holds until then.
        var conflicting = new AgentId("conflicting", "c-2");
        await Cluster.Agents.SendAsync(conflicting, new Reminded("self-a"), CancellationToken);
        Assert.Equal(["self-a"], await Eventually.ReadAsync(() => Conflicting("c-2").GetSentAsync(), sent => sent.Length > 0, cancellationToken: CancellationToken));

        // The next turn schedules a different event with the same identity, which its inbox refuses as the turn commits.
        await Cluster.Agents.SendAsync(conflicting, new Reminded("self-b"), CancellationToken);
        var letter = Assert.Single(await Eventually.ReadAsync(
            () => DeadLetters.GetAsync(conflicting, CancellationToken).AsTask(), letters => letters.Count > 0, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken));
        Assert.Equal(2, letter.Attempts);
        Assert.Contains("couldn't send itself event 'fixed-self'", letter.Reason, StringComparison.Ordinal);
        Assert.Equal(2, Cluster.Hooks.AttemptsOf("conflicting", "self-b"));
        Assert.Equal(["self-a"], await Conflicting("c-2").GetSentAsync());
    }

    private (string Note, int Attempt, DateTimeOffset At)[] AttemptsAt(string note) =>
        [.. Cluster.Hooks.FlakyAttempts.Where(attempt => attempt.Note == note)];

    private IFlakyProbe Flaky(string key) => Cluster.Client.GetGrain<IFlakyProbe>(key);

    private IConflictingProbe Conflicting(string key) => Cluster.Client.GetGrain<IConflictingProbe>(key);

    private IGatedProbe Gated(string key) => Cluster.Client.GetGrain<IGatedProbe>(key);
}
