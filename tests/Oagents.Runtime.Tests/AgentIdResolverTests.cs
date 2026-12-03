using Oagents.Runtime.Tests.Hosting;

namespace Oagents.Runtime.Tests;

/// <summary>How agent ids map to grains: code-defined types to grain types of their own, declarative ones to one generic type.</summary>
public sealed class AgentIdResolverTests
{
    [Fact]
    public async Task EachKindOfAgentTypeMapsToItsGrainAndBack()
    {
        var declarative = new DeclarativeTypes();
        await using var cluster = await AgentCluster.StartAsync(TestContext.Current.CancellationToken, declarative);
        var resolver = cluster.Resolver;

        // A code-defined agent's grain is its class's grain type, keyed by the agent's key.
        var billing = resolver.GetGrainId(new AgentId("billing", "tenant-a/acme"));
        Assert.Equal(("oagents.agent.billing", "tenant-a/acme"), (billing.Type.ToString(), billing.Key.ToString()));
        Assert.True(resolver.TryGetAgentId(billing, out var agent));
        Assert.Equal(new AgentId("billing", "tenant-a/acme"), agent);

        // Every declarative agent shares one grain type, keyed by the id's string form.
        declarative.Types.Add("translator");
        var translator = resolver.GetGrainId(new AgentId("translator", "session-1"));
        Assert.Equal(("oagents.declarative-agent", "translator/session-1"), (translator.Type.ToString(), translator.Key.ToString()));
        Assert.True(resolver.TryGetAgentId(translator, out agent));
        Assert.Equal(new AgentId("translator", "session-1"), agent);

        // A type is one kind or the other; an unknown type is neither; a grain that hosts no agent maps to none.
        declarative.Types.Add("billing");
        Assert.Throws<InvalidOperationException>(() => resolver.GetGrainId(new AgentId("billing", "acme")));
        Assert.Throws<ArgumentException>(() => resolver.GetGrainId(new AgentId("nobody", "acme")));
        Assert.Throws<ArgumentException>(() => resolver.GetGrainId(default));
        Assert.False(resolver.TryGetAgentId(GrainId.Create("someone.elses.grain", "acme"), out _));
        Assert.False(resolver.TryGetAgentId(GrainId.Create("oagents.declarative-agent", "no-slash"), out _));
    }

    private sealed class DeclarativeTypes : IDeclarativeAgentTypes
    {
        public HashSet<string> Types { get; } = [];

        public bool Contains(string agentType) => Types.Contains(agentType);
    }
}
