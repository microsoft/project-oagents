namespace Oagents;

/// <summary>
/// Sees what agents and clients publish, send and ask, as they do, and what agents receive, before their handlers; and lets
/// each through, changes it, drops it or denies it: for authorization, redaction, enrichment and rate limits.
/// </summary>
/// <remarks>
/// <para>
/// Register interceptors as services, in silos and clients alike: <c>services.AddSingleton&lt;IAgentInterceptor, T&gt;()</c>.
/// They're resolved once, as the first operation needs them, and run on any thread, in the order they're registered; each
/// sees the event as the ones before it changed it. Policies (<see cref="AgentPolicy"/>) run nearest the wire: after the
/// interceptors on what goes out, so that they judge the event as it's sent, and before them on what comes in.
/// </para>
/// <para>
/// An interceptor decides at once, without awaiting: an agent's handler stages events as it calls them, and its turn
/// commits without waiting. What an agent sends itself, with <see cref="EventContext.Send{TEvent}(AgentId, TEvent)"/> or
/// <see cref="AgentContext.Schedule{TEvent}(TEvent, DateTimeOffset)"/>, and its schedules' occurrences, are its own, and
/// aren't intercepted where they're sent nor where they're received; nor are the runtime's own agents, which carry stream
/// topics' events. Each attempt at an event is intercepted as it's received, its retries' included.
/// </para>
/// <para>
/// Deny what's never allowed: an outbound denial that escapes an agent's handler dead-letters the event that it handles at
/// once, and an inbound one dead-letters the event. For what's allowed later, such as beyond a rate, throw instead: the
/// handler's event, or the event received, is retried, as after its handler's failure.
/// </para>
/// </remarks>
public interface IAgentInterceptor
{
    /// <summary>
    /// Decides on an event that an agent or a client is about to publish, send or ask: before it's staged in the agent's
    /// turn, or delivered by the client.
    /// </summary>
    /// <param name="outgoing">The event, and who sends it to whom.</param>
    /// <returns>
    /// <see cref="Interception.Proceed"/>; <see cref="Interception.Replace(AgentEvent)"/>, with the event changed;
    /// <see cref="Interception.Drop(string)"/>, so that it silently goes nowhere; or <see cref="Interception.Deny(string)"/>,
    /// so that the call throws <see cref="OperationDeniedException"/>. An ask that's dropped is denied, since it awaits its
    /// answer.
    /// </returns>
    Interception Outgoing(OutgoingEvent outgoing) => Interception.Proceed;

    /// <summary>Decides on an event or a request that an agent receives, before its handler.</summary>
    /// <param name="incoming">The event or the request, and the agent that receives it.</param>
    /// <returns>
    /// <see cref="Interception.Proceed"/>; <see cref="Interception.Replace(AgentEvent)"/>, so that the handler gets the
    /// changed event, while the agent's inbox keeps the event that came; <see cref="Interception.Drop(string)"/>, so that the
    /// event is done without its handler; or <see cref="Interception.Deny(string)"/>, so that the event is dead-lettered, or
    /// the request fails with <see cref="AgentRequestFailure.Denied"/>. A request that's dropped is denied. An exception
    /// fails the event's attempt, as its handler's would, or the request.
    /// </returns>
    Interception Incoming(IncomingEvent incoming) => Interception.Proceed;
}

/// <summary>What an interceptor decided about an event.</summary>
public enum InterceptionDecision
{
    /// <summary>The event goes on as it is.</summary>
    Proceed,

    /// <summary>The event goes on changed: <see cref="Interception.Event"/>.</summary>
    Replace,

    /// <summary>The event silently goes nowhere.</summary>
    Drop,

    /// <summary>The event is refused, for <see cref="Interception.Reason"/>.</summary>
    Deny,
}

/// <summary>An interceptor's decision about an event: let it through, changed or not, drop it, or deny it.</summary>
public sealed class Interception
{
    private Interception(InterceptionDecision decision, AgentEvent? @event, string? reason)
    {
        Decision = decision;
        Event = @event;
        Reason = reason;
    }

    /// <summary>Gets the decision that lets the event through as it is.</summary>
    public static Interception Proceed { get; } = new(InterceptionDecision.Proceed, null, null);

    /// <summary>Gets what the interceptor decided.</summary>
    public InterceptionDecision Decision { get; }

    /// <summary>Gets the changed event, for <see cref="InterceptionDecision.Replace"/>.</summary>
    public AgentEvent? Event { get; }

    /// <summary>Gets why the event is dropped or denied.</summary>
    public string? Reason { get; }

    /// <summary>Lets the event through changed: its data or attributes, such as redacted or enriched.</summary>
    /// <param name="event">The changed event, with the id, source and type of the one intercepted: they identify it.</param>
    /// <returns>The decision.</returns>
    public static Interception Replace(AgentEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        return new(InterceptionDecision.Replace, @event, null);
    }

    /// <summary>Drops the event: it silently goes nowhere, and an agent's inbox is done with it without its handler.</summary>
    /// <param name="reason">Why, for the logs.</param>
    /// <returns>The decision.</returns>
    public static Interception Drop(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(InterceptionDecision.Drop, null, reason);
    }

    /// <summary>Denies the event: the call that sends it throws, or the agent that receives it dead-letters it.</summary>
    /// <param name="reason">Why, for whoever it's denied.</param>
    /// <returns>The decision.</returns>
    public static Interception Deny(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(InterceptionDecision.Deny, null, reason);
    }
}

/// <summary>An event that an agent or a client is about to publish, send or ask.</summary>
public sealed class OutgoingEvent
{
    internal OutgoingEvent(AgentOperations operation, AgentEvent @event, AgentId? sender, AgentId? receiver, AgentEvent? cause)
    {
        Operation = operation;
        Event = @event;
        Sender = sender;
        Receiver = receiver;
        Cause = cause;
    }

    /// <summary>Gets what's done with the event: <see cref="AgentOperations.Publish"/>, <see cref="AgentOperations.Send"/> or <see cref="AgentOperations.Ask"/>.</summary>
    public AgentOperations Operation { get; }

    /// <summary>Gets the event: for an ask, the request.</summary>
    public AgentEvent Event { get; }

    /// <summary>Gets the agent that publishes, sends or asks; null for a client.</summary>
    public AgentId? Sender { get; }

    /// <summary>Gets the agent that the event is sent to, or asked; null for a publish, whose topic's subscribers get it.</summary>
    public AgentId? Receiver { get; }

    /// <summary>Gets the event or the request that the sending agent handles; null for a client.</summary>
    public AgentEvent? Cause { get; }
}

/// <summary>An event or a request that an agent receives, before its handler.</summary>
public sealed class IncomingEvent
{
    internal IncomingEvent(AgentEvent @event, AgentId receiver, bool isRequest, int attempt)
    {
        Event = @event;
        Receiver = receiver;
        IsRequest = isRequest;
        Attempt = attempt;
    }

    /// <summary>Gets the event, or the request.</summary>
    public AgentEvent Event { get; }

    /// <summary>Gets the agent that receives it.</summary>
    public AgentId Receiver { get; }

    /// <summary>Gets whether it's a request, which the agent answers, rather than an event, which it handles.</summary>
    public bool IsRequest { get; }

    /// <summary>Gets which attempt at the event this is, from 1: each retry is intercepted again. A request's is 1.</summary>
    public int Attempt { get; }
}
