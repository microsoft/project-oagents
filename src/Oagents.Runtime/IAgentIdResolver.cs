namespace Oagents.Runtime;

/// <summary>Maps agent ids to the grains that host them, and back.</summary>
/// <remarks>
/// <para>
/// A code-defined agent type has a grain type of its own (<see cref="AgentAttribute"/>), keyed by <see cref="AgentId.Key"/>.
/// Every declarative agent type shares one generic grain type, keyed by the id's string form, <c>{type}/{key}</c>. A type
/// name is either code-defined or declarative, never both.
/// </para>
/// </remarks>
public interface IAgentIdResolver
{
    /// <summary>Gets the grain that hosts an agent.</summary>
    /// <param name="agent">The agent.</param>
    /// <returns>The grain's id.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="agent"/> is the default id, or no agent class or declarative definition in the cluster has its type.
    /// </exception>
    /// <exception cref="InvalidOperationException">The agent's type is both code-defined and declarative.</exception>
    GrainId GetGrainId(AgentId agent);

    /// <summary>Gets the agent that a grain hosts.</summary>
    /// <param name="grainId">The grain's id.</param>
    /// <param name="agent">The agent, if the grain hosts one.</param>
    /// <returns><see langword="true"/> if the grain hosts an agent.</returns>
    bool TryGetAgentId(GrainId grainId, out AgentId agent);
}

/// <summary>Knows which agent types are declarative: defined at run time, and hosted on the generic declarative grain.</summary>
/// <remarks>The definition registry implements this; without one, no agent type is declarative.</remarks>
public interface IDeclarativeAgentTypes
{
    /// <summary>Whether <paramref name="agentType"/> is a declarative agent type.</summary>
    /// <param name="agentType">The agent type.</param>
    /// <returns><see langword="true"/> if it is.</returns>
    /// <remarks>The resolver calls this for every event it addresses, so it reads a local copy rather than calling a grain.</remarks>
    bool Contains(string agentType);
}

/// <summary>The grain interface of every agent, which <see cref="Agent"/> implements.</summary>
/// <remarks>
/// Orleans registers a grain class only if it implements a grain interface, and agents receive their events through Orleans'
/// messaging extension rather than through a grain interface of their own. Applications don't call this interface. Like
/// every interface and serialized type of Oagents', it has an alias, so that what Orleans writes names it whatever its CLR name.
/// </remarks>
[Alias("oagents.agent")]
public interface IAgentGrain : IGrainWithStringKey;
