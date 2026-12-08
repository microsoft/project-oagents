namespace Oagents;

/// <summary>What agents and clients do with events, which interceptors see and policies govern.</summary>
[Flags]
public enum AgentOperations
{
    /// <summary>No operation.</summary>
    None = 0,

    /// <summary>An agent or a client publishes an event on its topic.</summary>
    Publish = 1,

    /// <summary>An agent or a client sends an event to an agent.</summary>
    Send = 2,

    /// <summary>An agent or a client asks an agent: a request.</summary>
    Ask = 4,

    /// <summary>
    /// An agent receives an event or a request, before its handler, at each attempt: from another agent, a client or a stream,
    /// whatever routed it there. Not what the agent sends itself, nor its schedules' occurrences, which are its own.
    /// </summary>
    Receive = 8,

    /// <summary>A process subscribes an agent type or agent at run time, through <see cref="ISubscriptions"/>.</summary>
    Subscribe = 16,

    /// <summary>Every operation.</summary>
    All = Publish | Send | Ask | Receive | Subscribe,
}
