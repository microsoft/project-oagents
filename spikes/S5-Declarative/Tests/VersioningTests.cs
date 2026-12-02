using Spikes.Declarative.Agents;
using Spikes.Declarative.Hosting;
using Spikes.Declarative.Registry;
using Spikes.Streaming.Tests;

namespace Spikes.Declarative.Tests;

/// <summary>
/// The acceptance criteria of P0-07, and the behavior around them: definitions registered while the cluster runs, sessions
/// pinned to the version they started on, rollback, crashes, idempotent registration, canaries and migration.
/// </summary>
public sealed class VersioningTests
{
    private const string Translator = "translator";
    private const string French = "Translate the social media post into French. [model gpt-default, temperature 0.2, tools lookup-glossary, ";
    private const string FrenchAndGerman = "Translate the social media post into French and German. [model gpt-default, temperature 0.3, tools lookup-glossary,detect-language, ";
    private const string Post = "Our new running shoe is here!";

    [Fact]
    public async Task ASessionKeepsItsVersionWhenANewOneIsRegisteredAndNewSessionsGetTheNewOne()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        using var metrics = new MetricsProbe();

        // The silos started without knowing the agent type: it's registered while they run.
        var v1 = await cluster.RegisterExampleAsync(Examples.TranslatorV1);
        Assert.Equal((true, 1, true, new Rollout(1, null, 0)), (v1.Accepted, v1.Revision, v1.Created, v1.Rollout));
        var running = cluster.Agent(Translator, "campaign-1");
        var reply = await running.SendAsync(Post);
        Assert.Equal(1, reply.Revision);
        Assert.Equal(French + "0 earlier messages] " + Post, reply.Text);

        var v2 = await cluster.RegisterExampleAsync(Examples.TranslatorV2);
        Assert.Equal((true, 2, true, new Rollout(2, null, 0)), (v2.Accepted, v2.Revision, v2.Created, v2.Rollout));

        var stillV1 = await running.SendAsync("Made from ocean plastic.");
        Assert.Equal((1, v1.Digest), (stillV1.Revision, stillV1.Digest));
        Assert.StartsWith(French + "2 earlier messages]", stillV1.Text, StringComparison.Ordinal);

        var newSession = await cluster.Agent(Translator, "campaign-2").SendAsync(Post);
        Assert.Equal((2, v2.Digest), (newSession.Revision, newSession.Digest));
        Assert.Equal(FrenchAndGerman + "0 earlier messages] " + Post, newSession.Text);

        // Each new session asked the registry once; the pinned session's second turn didn't ask.
        Assert.Equal(2, metrics.Sum(DeclarativeMeter.Resolutions, (DeclarativeMeter.AgentType, Translator)));
        Assert.Equal(2, metrics.Sum(DeclarativeMeter.Turns, (DeclarativeMeter.AgentType, Translator), (DeclarativeMeter.Revision, 1)));
        Assert.Equal(1, metrics.Sum(DeclarativeMeter.Turns, (DeclarativeMeter.AgentType, Translator), (DeclarativeMeter.Revision, 2)));
    }

    [Fact]
    public async Task RollingBackGivesNewSessionsTheEarlierVersionAndLeavesRunningSessionsAlone()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        var registry = cluster.Registry(Translator);
        await cluster.RegisterExampleAsync(Examples.TranslatorV1);
        var onV1 = cluster.Agent(Translator, "campaign-1");
        await onV1.SendAsync(Post);
        await cluster.RegisterExampleAsync(Examples.TranslatorV2);
        var onV2 = cluster.Agent(Translator, "campaign-2");
        await onV2.SendAsync(Post);

        Assert.Equal(new Rollout(1, null, 0), await registry.ActivateAsync(1));

        var afterRollback = await cluster.Agent(Translator, "campaign-3").SendAsync(Post);
        Assert.Equal(1, afterRollback.Revision);
        Assert.StartsWith(French, afterRollback.Text, StringComparison.Ordinal);
        Assert.Equal(1, (await onV1.SendAsync(Post)).Revision);
        Assert.Equal(2, (await onV2.SendAsync(Post)).Revision);

        // Registering v2's content again rolls forward to its revision; it adds no version.
        var forward = await cluster.RegisterExampleAsync(Examples.TranslatorV2);
        Assert.Equal((true, 2, false, new Rollout(2, null, 0)), (forward.Accepted, forward.Revision, forward.Created, forward.Rollout));
        Assert.Equal(2, (await cluster.Agent(Translator, "campaign-4").SendAsync(Post)).Revision);
        Assert.Equal([1, 2], (await registry.DescribeAsync()).Versions.Select(version => version.Revision));
    }

    [Fact]
    public async Task PinsAndTheRegistrySurviveDeactivationAndSiloCrashes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(3, cancellationToken);
        using var metrics = new MetricsProbe();
        var registry = cluster.Registry(Translator);
        await cluster.RegisterExampleAsync(Examples.TranslatorV1);
        var session = cluster.Agent(Translator, "campaign-1");
        await session.SendAsync(Post);
        await cluster.RegisterExampleAsync(Examples.TranslatorV2);

        // Deactivated, the session comes back from its journal on v1, without asking the registry.
        await session.DeactivateAsync();
        await Poll.UntilAsync(() => cluster.HostOf(session) is null, TimeSpan.FromSeconds(10), cancellationToken);
        Assert.Equal(1, (await session.SendAsync(Post)).Revision);

        // Crash the session's silo, and the registry's if it's another one: both recover from their journals.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var crashed = await cluster.KillHostOfAsync(session, cancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine($"killed {crashed.SiloAddress} after {clock.ElapsedMilliseconds} ms; registry on {cluster.HostOf(registry)?.SiloAddress}");
        if (cluster.HostOf(registry) is not null)
        {
            var second = await cluster.KillHostOfAsync(registry, cancellationToken);
            TestContext.Current.TestOutputHelper?.WriteLine($"killed {second.SiloAddress} after {clock.ElapsedMilliseconds} ms");
        }

        var recovered = await session.SendAsync(Post);
        Assert.Equal(1, recovered.Revision);
        Assert.NotEqual(crashed.SiloAddress.ToString(), recovered.Silo);
        Assert.Equal(1, metrics.Sum(DeclarativeMeter.Resolutions, (DeclarativeMeter.AgentType, Translator)));
        Assert.Equal(6, (await session.GetPinAsync())!.HistoryCount);

        var view = await registry.DescribeAsync();
        Assert.Equal([1, 2], view.Versions.Select(version => version.Revision));
        Assert.Equal(new Rollout(2, null, 0), view.Rollout);
        Assert.Equal(2, (await cluster.Agent(Translator, "campaign-2").SendAsync(Post)).Revision);
    }

    [Fact]
    public async Task ContentIsVersionedOnceHoweverItIsFormattedAndAVersionLabelNamesOneContent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        var v1 = await cluster.RegisterExampleAsync(Examples.TranslatorV1);

        // Other comments, key order, quoting and flow style: the same content, so the same digest and revision.
        var reformatted = await cluster.RegisterAsync(
            """
            # The same translator, written differently.
            kind: "Agent"
            apiVersion: 'oagents.io/v1alpha1'
            spec:
              tools: [{function: {ref: lookup-glossary}}]
              model: {options: {temperature: 0.20}, ref: gpt-default}
              instructions: "Translate the social media post into French.\nKeep the brand's voice, its hashtags and its links.\n"
              description: Localizes the campaign's social media post.
            metadata: {labels: {app.kubernetes.io/version: "1.0.0"}, name: translator}
            """,
            "reformatted.yaml");
        Assert.Equal((true, 1, false, v1.Digest), (reformatted.Accepted, reformatted.Revision, reformatted.Created, reformatted.Digest));

        // Whitespace in the instructions is content: '|-' drops their final newline. Version 1.0.0 already names other content.
        var stripped = Examples.Read(Examples.TranslatorV1).Replace("instructions: |", "instructions: |-", StringComparison.Ordinal);
        var relabel = await cluster.RegisterAsync(stripped, "stripped.yaml");
        Assert.False(relabel.Accepted);
        Assert.Equal(
            $"stripped.yaml:1:1: metadata.labels[\"app.kubernetes.io/version\"]: version 1.0.0 already labels revision 1 ({v1.Digest}), whose content differs: label this content with a new version.",
            Assert.Single(relabel.Errors).ToString());

        var bumped = await cluster.RegisterAsync(stripped.Replace("1.0.0", "1.0.1", StringComparison.Ordinal), "stripped.yaml");
        Assert.Equal((true, 2, true), (bumped.Accepted, bumped.Revision, bumped.Created));
        Assert.NotEqual(v1.Digest, bumped.Digest);
        Assert.Equal(["1.0.0", "1.0.1"], (await cluster.Registry(Translator).DescribeAsync()).Versions.Select(version => version.VersionLabel));
    }

    [Fact]
    public async Task ConcurrentRegistrationsOfOneContentCreateOneVersion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);

        // Five contents, each registered four times at once, as an operator and the API might race.
        var registrations = await Task.WhenAll(Enumerable.Range(0, 20).Select(index => cluster.RegisterAsync(
            $$"""
            apiVersion: oagents.io/v1alpha1
            kind: Agent
            metadata: {name: translator}
            spec: {instructions: "Translate the post into language {{index % 5}}."}
            """,
            $"translator-{index}.yaml")));

        Assert.All(registrations, registration => Assert.True(registration.Accepted));
        Assert.Equal(5, registrations.Count(registration => registration.Created));
        Assert.All(registrations.GroupBy(registration => registration.Digest), sameContent => Assert.Single(sameContent.Select(registration => registration.Revision).Distinct()));
        Assert.Equal([1, 2, 3, 4, 5], (await cluster.Registry(Translator).DescribeAsync()).Versions.Select(version => version.Revision));
    }

    [Fact]
    public async Task ASessionStartsWithItsFirstCommittedTurn()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        await cluster.RegisterExampleAsync(Examples.TranslatorV1);
        var session = cluster.Agent(Translator, "campaign-1");

        // The first turn fails before it commits, so nothing is pinned...
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync($"{ScriptedChatClient.Fail} {Post}"));
        Assert.Null(await session.GetPinAsync());

        // ...and the session starts on the version that's active when a turn first succeeds.
        await cluster.RegisterExampleAsync(Examples.TranslatorV2);
        Assert.Equal(2, (await session.SendAsync(Post)).Revision);
    }

    [Fact]
    public async Task ACanaryGivesAStableShareOfNewSessionsTheNewVersion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        var registry = cluster.Registry(Translator);
        await cluster.RegisterExampleAsync(Examples.TranslatorV1);

        // Registered without activation, v2 waits: new sessions still get v1.
        var staged = await cluster.RegisterExampleAsync(Examples.TranslatorV2, activate: false);
        Assert.Equal((2, new Rollout(1, null, 0)), (staged.Revision, staged.Rollout));
        Assert.Equal(1, (await cluster.Agent(Translator, "before-canary").SendAsync(Post)).Revision);

        Assert.Equal(new Rollout(1, 2, 20), await registry.StartCanaryAsync(2, 20));
        var keys = Enumerable.Range(0, 1_000).Select(index => $"campaign-{index}").ToList();
        var first = (await Task.WhenAll(keys.Select(registry.ResolveAsync))).Select(version => version!.Revision).ToList();
        var second = (await Task.WhenAll(keys.Select(registry.ResolveAsync))).Select(version => version!.Revision).ToList();
        Assert.Equal(first, second);
        Assert.Equal(keys.Select(key => DefinitionRegistryGrain.BucketOf(key) < 20 ? 2 : 1), first);
        Assert.InRange(first.Count(revision => revision == 2), 150, 250);

        // Sessions pin what the registry gives their key. Each silo builds each version's agent once, not once per session.
        var sessions = await Task.WhenAll(keys.Take(50).Select(key => cluster.Agent(Translator, key).SendAsync(Post)));
        Assert.Equal(first.Take(50), sessions.Select(reply => reply.Revision));
        Assert.InRange(cluster.AgentBuilds, 2, 4);

        Assert.Equal(new Rollout(2, null, 0), await registry.PromoteCanaryAsync());
        Assert.Equal(2, (await cluster.Agent(Translator, "after-promotion").SendAsync(Post)).Revision);
        Assert.Equal(1, (await cluster.Agent(Translator, "before-canary").SendAsync(Post)).Revision);

        // An aborted canary gives every new session the stable version again.
        await registry.StartCanaryAsync(1, 50);
        Assert.Equal(new Rollout(2, null, 0), await registry.AbortCanaryAsync());
        Assert.All(await Task.WhenAll(keys.Select(registry.ResolveAsync)), version => Assert.Equal(2, version!.Revision));
    }

    [Fact]
    public async Task MigratingASessionMovesItToTheActiveVersionWithItsHistory()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        await cluster.RegisterExampleAsync(Examples.TranslatorV1);
        var session = cluster.Agent(Translator, "campaign-1");
        await session.SendAsync(Post);
        await session.SendAsync("Made from ocean plastic.");
        await cluster.RegisterExampleAsync(Examples.TranslatorV2);

        Assert.Equal((1, 4), await Pin(session));
        var migrated = await session.MigrateAsync();
        Assert.Equal((2, 4), (migrated.Revision, migrated.HistoryCount));

        var reply = await session.SendAsync("Available today.");
        Assert.Equal(2, reply.Revision);
        Assert.Equal(FrenchAndGerman + "4 earlier messages] Available today.", reply.Text);

        static async Task<(int, int)> Pin(IDeclarativeAgentGrain session) =>
            await session.GetPinAsync() is { } pin ? (pin.Revision, pin.HistoryCount) : default;
    }

    [Fact]
    public async Task EveryAgentTypeRunsOnOneGrainTypeAndMetricsTellThemApart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        using var metrics = new MetricsProbe();
        await cluster.RegisterExampleAsync(Examples.TranslatorV1);
        var hashtags = await cluster.RegisterAsync(
            """
            apiVersion: oagents.io/v1alpha1
            kind: Agent
            metadata:
              name: marketing.hashtag-writer
            spec:
              instructions: Suggest three hashtags for the post.
            """,
            "hashtag-writer.yaml");
        Assert.True(hashtags.Accepted);

        var translator = cluster.Agent(Translator, "campaign-1");
        var writer = cluster.Agent("marketing.hashtag-writer", "campaign-1");
        await translator.SendAsync(Post);
        var reply = await writer.SendAsync(Post);
        Assert.Equal("Suggest three hashtags for the post. [model gpt-default, temperature default, tools none, 0 earlier messages] " + Post, reply.Text);

        // Orleans sees one grain type; Oagents' metrics carry the agent type.
        Assert.Equal(translator.GetGrainId().Type, writer.GetGrainId().Type);
        Assert.Equal(1, metrics.Sum(DeclarativeMeter.Turns, (DeclarativeMeter.AgentType, Translator)));
        Assert.Equal(1, metrics.Sum(DeclarativeMeter.Turns, (DeclarativeMeter.AgentType, "marketing.hashtag-writer")));
    }

    [Fact]
    public async Task UnknownTypesInvalidKeysAndInvalidDefinitionsFailClearly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);

        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => cluster.Agent("ghost", "campaign-1").SendAsync(Post));
        Assert.Equal("No agent type 'ghost' is registered, or none of its revisions is active.", unknown.Message);
        Assert.Throws<ArgumentException>(() => cluster.Agent("Ghost", "campaign-1"));
        Assert.Equal(new AgentKey("translator", "tenant-a/campaign-1"), AgentKey.Parse("translator/tenant-a/campaign-1"));
        foreach (var invalid in new[] { "translator", "/campaign-1", "translator/", "a..b/campaign-1", "translator-/campaign-1" })
        {
            Assert.Throws<ArgumentException>(() => AgentKey.Parse(invalid));
        }

        // The registration API rejects an invalid definition; so does the registry itself, if it's called directly.
        var invalidDefinition = Examples.Read(Examples.TranslatorV1).Replace("temperature: 0.2", "temperature: 2.5", StringComparison.Ordinal);
        const string TooHot = "translator.yaml:16:20: spec.model.options.temperature: must be at most 2, but is 2.5.";
        Assert.Equal(TooHot, Assert.Single((await cluster.RegisterAsync(invalidDefinition, "translator.yaml")).Errors).ToString());
        Assert.Equal(TooHot, Assert.Single((await cluster.Registry(Translator).RegisterAsync(invalidDefinition, "translator.yaml", true)).Errors).ToString());
        var misnamed = await cluster.Registry("other").RegisterAsync(Examples.Read(Examples.TranslatorV1), "translator.yaml", true);
        Assert.Equal("translator.yaml:1:1: metadata.name: 'translator' can't be registered as 'other'.", Assert.Single(misnamed.Errors).ToString());
        Assert.Empty((await cluster.Registry(Translator).DescribeAsync()).Versions);
    }
}
