using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Oagents.Runtime;

/// <summary>What an agent does with an event or a request that it receives, after its policies and interceptors.</summary>
/// <param name="Decision">Proceed, with the event as it came or as an interceptor replaced it; drop; or deny.</param>
/// <param name="Event">The event that the handler gets.</param>
/// <param name="Reason">Why it's dropped or denied.</param>
/// <param name="By">What dropped or denied it: a policy's name, or an interceptor's type.</param>
internal readonly record struct Intake(InterceptionDecision Decision, AgentEvent Event, string? Reason, string? By);

/// <summary>
/// The process's interceptors and policies, which see what its agents and clients publish, send and ask, as they do, what its
/// agents receive, before their handlers, and the subscriptions made at run time. Interceptors run first on what goes out, in
/// the order they're registered, and policies last, nearest the wire, so that they judge the event as it's sent; on what comes
/// in, policies run first.
/// </summary>
internal sealed class Interceptions(AgentPolicies policies, IServiceProvider services, OagentsInstruments instruments, ILogger logger)
{
    // Resolved as the first operation needs them, since an interceptor can depend on what depends on the runtime, such as
    // IAgentClient.
    private IAgentInterceptor[]? _interceptors;

    public AgentPolicies Policies { get; } = policies;

    /// <summary>The logger for clients' operations: agents' go in their own categories.</summary>
    public ILogger Logger { get; } = logger;

    private IAgentInterceptor[] Interceptors
    {
        get
        {
            if (Volatile.Read(ref _interceptors) is { } interceptors)
            {
                return interceptors;
            }

            Interlocked.CompareExchange(ref _interceptors, [.. services.GetServices<IAgentInterceptor>()], null);
            return _interceptors;
        }
    }

    /// <summary>
    /// Has the interceptors, then the policies, decide on an event that an agent or a client publishes or sends.
    /// </summary>
    /// <returns>The event to go, as the interceptors changed it; null when one dropped it.</returns>
    /// <exception cref="OperationDeniedException">An interceptor or a policy denied it.</exception>
    /// <exception cref="InvalidOperationException">An interceptor replaced it with an event of another identity, or decided nothing.</exception>
    public AgentEvent? Outgoing(AgentOperations operation, AgentEvent @event, AgentId? sender, AgentId? receiver, AgentEvent? cause, ILogger logger)
    {
        var interceptors = Interceptors;
        if (interceptors.Length == 0 && (Policies.Operations & operation) == 0)
        {
            return @event;
        }

        var current = @event;
        foreach (var interceptor in interceptors)
        {
            var interception = interceptor.Outgoing(new OutgoingEvent(operation, current, sender, receiver, cause)) ?? throw NoDecision(interceptor, current);
            switch (interception.Decision)
            {
                case InterceptionDecision.Proceed:
                    continue;
                case InterceptionDecision.Replace:
                    current = Replaced(interceptor, current, interception.Event!);
                    Count(operation, InterceptionDecision.Replace, NameOf(interceptor), sender?.Type, current.Type);
                    continue;
                case InterceptionDecision.Drop when operation != AgentOperations.Ask:
                    Count(operation, InterceptionDecision.Drop, NameOf(interceptor), sender?.Type, current.Type);
                    InterceptionLog.OutgoingDropped(logger, NameOf(interceptor), Who(sender), PolicyVariables.NameOf(operation), current.Id, current.Type, interception.Reason!);
                    return null;
                default:
                    var reason = interception.Decision == InterceptionDecision.Drop
                        ? $"Interceptor '{NameOf(interceptor)}' dropped it, and an ask awaits its answer: {interception.Reason}"
                        : $"Interceptor '{NameOf(interceptor)}' denies it: {interception.Reason}";
                    throw Denied(operation, current, sender, receiver, NameOf(interceptor), reason, logger);
            }
        }

        if (Policies.Check(operation, current, sender, receiver, cause) is { } denial)
        {
            throw Denied(operation, current, sender, receiver, denial.Policy, denial.Reason, logger);
        }

        return current;
    }

    /// <summary>Has the interceptors, then the policies, decide on a request that an agent or a client asks.</summary>
    /// <returns>The request to go, as the interceptors changed it.</returns>
    /// <exception cref="OperationDeniedException">An interceptor or a policy denied it, or an interceptor dropped it.</exception>
    public AgentEvent Asking(AgentEvent request, AgentId? sender, AgentId receiver, AgentEvent? cause, ILogger logger) =>
        Outgoing(AgentOperations.Ask, request, sender, receiver, cause, logger)
        ?? throw new InvalidOperationException($"Request '{request.Id}' was dropped, which an ask is never: it's denied.");

    /// <summary>Has the policies, then the interceptors, decide on an event or a request that an agent receives.</summary>
    /// <exception cref="InvalidOperationException">An interceptor replaced it with an event of another identity, or decided nothing.</exception>
    public Intake Incoming(AgentEvent @event, AgentId receiver, bool isRequest, int attempt, ILogger logger)
    {
        var interceptors = Interceptors;
        if (interceptors.Length == 0 && (Policies.Operations & AgentOperations.Receive) == 0)
        {
            return new Intake(InterceptionDecision.Proceed, @event, null, null);
        }

        if (Policies.Check(AgentOperations.Receive, @event, sender: null, receiver, cause: null) is { } denial)
        {
            return Refused(@event, receiver, isRequest, denial.Policy, denial.Reason, logger);
        }

        var current = @event;
        var decision = InterceptionDecision.Proceed;
        foreach (var interceptor in interceptors)
        {
            var interception = interceptor.Incoming(new IncomingEvent(current, receiver, isRequest, attempt)) ?? throw NoDecision(interceptor, current);
            switch (interception.Decision)
            {
                case InterceptionDecision.Proceed:
                    continue;
                case InterceptionDecision.Replace:
                    current = Replaced(interceptor, current, interception.Event!);
                    decision = InterceptionDecision.Replace;
                    Count(AgentOperations.Receive, InterceptionDecision.Replace, NameOf(interceptor), receiver.Type, current.Type);
                    continue;
                case InterceptionDecision.Drop when !isRequest:
                    Count(AgentOperations.Receive, InterceptionDecision.Drop, NameOf(interceptor), receiver.Type, current.Type);
                    InterceptionLog.IncomingDropped(logger, NameOf(interceptor), receiver, current.Id, current.Source, current.Type, interception.Reason!);
                    return new Intake(InterceptionDecision.Drop, current, interception.Reason, NameOf(interceptor));
                default:
                    return Refused(
                        current,
                        receiver,
                        isRequest,
                        NameOf(interceptor),
                        interception.Decision == InterceptionDecision.Drop
                            ? $"Interceptor '{NameOf(interceptor)}' dropped it, and a request awaits its answer: {interception.Reason}"
                            : $"Interceptor '{NameOf(interceptor)}' denies it: {interception.Reason}",
                        logger);
            }
        }

        return new Intake(decision, current, null, null);
    }

    /// <summary>Has the policies decide on a subscription made at run time.</summary>
    /// <exception cref="OperationDeniedException">A policy denied it.</exception>
    public void Subscribing(Subscription subscription)
    {
        if (Policies.Check(subscription) is not { } denial)
        {
            return;
        }

        Count(AgentOperations.Subscribe, InterceptionDecision.Deny, denial.Policy, subscription.AgentType, subscription.EventType);
        var target = subscription.AgentKey is { } key ? $"agent '{new AgentId(subscription.AgentType, key)}'" : $"agent type '{subscription.AgentType}'";
        var message = $"This process can't subscribe {target} to '{subscription.EventType}'{(subscription.Tenant is { } tenant ? $" for tenant '{tenant}'" : string.Empty)}: {denial.Reason}";
        InterceptionLog.SubscriptionDenied(Logger, denial.Policy, message);
        throw new OperationDeniedException(message, denial.Policy);
    }

    private static string NameOf(IAgentInterceptor interceptor) => interceptor.GetType().FullName ?? interceptor.GetType().Name;

    private static string Who(AgentId? sender) => sender is { } agent ? $"agent '{agent}'" : "a client";

    // A replacement keeps the identity of the event it replaces: its source and id, which deliveries and dead letters name, and
    // its type, which routes and reads it.
    private static AgentEvent Replaced(IAgentInterceptor interceptor, AgentEvent current, AgentEvent replacement) =>
        replacement.Id == current.Id && replacement.Source == current.Source && replacement.Type == current.Type
            ? replacement
            : throw new InvalidOperationException(
                $"Interceptor '{NameOf(interceptor)}' replaced event '{current.Id}' from '{current.Source}' of type '{current.Type}' with event '{replacement.Id}' from '{replacement.Source}' of type '{replacement.Type}': a replacement keeps the id, the source and the type of the event that it replaces, which identify it.");

    private static InvalidOperationException NoDecision(IAgentInterceptor interceptor, AgentEvent @event) =>
        new($"Interceptor '{NameOf(interceptor)}' returned no decision on event '{@event.Id}' from '{@event.Source}': return Interception.Proceed to let it through.");

    private OperationDeniedException Denied(
        AgentOperations operation, AgentEvent @event, AgentId? sender, AgentId? receiver, string by, string reason, ILogger logger)
    {
        Count(operation, InterceptionDecision.Deny, by, sender?.Type, @event.Type);
        var whom = receiver is { } target ? $"agent '{target}' " : string.Empty;
        var what = $"{(operation == AgentOperations.Ask ? "request" : "event")} '{@event.Id}' of type '{@event.Type}'";
        var message = $"{(sender is { } agent ? $"Agent '{agent}'" : "The client")} can't {PolicyVariables.NameOf(operation)} {whom}{what}: {reason}";
        InterceptionLog.OutgoingDenied(logger, by, message);
        return new OperationDeniedException(message, by);
    }

    private Intake Refused(AgentEvent @event, AgentId receiver, bool isRequest, string by, string reason, ILogger logger)
    {
        Count(AgentOperations.Receive, InterceptionDecision.Deny, by, receiver.Type, @event.Type);
        InterceptionLog.IncomingDenied(logger, by, receiver, isRequest ? "request" : "event", @event.Id, @event.Source, @event.Type, reason);
        return new Intake(InterceptionDecision.Deny, @event, reason, by);
    }

    private void Count(AgentOperations operation, InterceptionDecision decision, string by, string? agentType, string eventType) =>
        instruments.Intercepted(PolicyVariables.NameOf(operation), decision, by, agentType, eventType);
}

/// <summary>What interceptors and policies refuse, in the agent's log category, or the runtime's for clients.</summary>
internal static partial class InterceptionLog
{
    [LoggerMessage(
        EventId = 1017,
        Level = LogLevel.Warning,
        Message = "{DeniedBy} denied agent {Agent} the {What} {EventId} from {Source} of type {EventType}: {Reason}")]
    public static partial void IncomingDenied(
        ILogger logger, string deniedBy, AgentId agent, string what, string eventId, string source, string eventType, string reason);

    [LoggerMessage(
        EventId = 1018,
        Level = LogLevel.Debug,
        Message = "{DroppedBy} dropped event {EventId} from {Source} of type {EventType} for agent {Agent}, which is done with it without its handler: {Reason}")]
    public static partial void IncomingDropped(
        ILogger logger, string droppedBy, AgentId agent, string eventId, string source, string eventType, string reason);

    [LoggerMessage(EventId = 1019, Level = LogLevel.Information, Message = "{DeniedBy} denied an operation: {Message}")]
    public static partial void OutgoingDenied(ILogger logger, string deniedBy, string message);

    [LoggerMessage(
        EventId = 1020,
        Level = LogLevel.Debug,
        Message = "{DroppedBy} dropped what {Sender} would {Operation}, event {EventId} of type {EventType}: {Reason}")]
    public static partial void OutgoingDropped(
        ILogger logger, string droppedBy, string sender, string operation, string eventId, string eventType, string reason);

    [LoggerMessage(EventId = 1021, Level = LogLevel.Information, Message = "{DeniedBy} denied a subscription: {Message}")]
    public static partial void SubscriptionDenied(ILogger logger, string deniedBy, string message);

    [LoggerMessage(
        EventId = 1022,
        Level = LogLevel.Warning,
        Message = "An interceptor failed on request {RequestId} from {Source} of type {RequestType} for agent {Agent}: the asker gets an AgentRequestException that says so.")]
    public static partial void RequestInterceptionFailed(ILogger logger, Exception exception, AgentId agent, string requestId, string source, string requestType);
}
