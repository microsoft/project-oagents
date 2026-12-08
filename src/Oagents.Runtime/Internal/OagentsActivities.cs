using System.Diagnostics;
using System.Reflection;
using Oagents.Hosting;

namespace Oagents.Runtime;

/// <summary>
/// Oagents' spans, on the <c>Oagents.Runtime</c> activity source, with OpenTelemetry's messaging attributes: the events that
/// agents' turns and clients publish and send, the requests that they ask, and agents' handling of events and answering of
/// requests.
/// </summary>
/// <remarks>
/// <para>
/// An event that the runtime creates from a payload carries its creation context in its <c>traceparent</c>: the span that
/// publishes, sends or asks it, or else the current span, or else its cause's context. An event passed in its envelope is
/// never changed, since its bytes stand for its identity, so it keeps its own context, which its span links to.
/// </para>
/// <para>
/// The span of an agent's handling of an event, or of its answer to a request, is a child of the event's creation context,
/// which it also links to, as the messaging conventions have it: so the events that a chain of agents' turns cause are one
/// trace, which branches where an event goes to several agents. The runtime's own agents, which carry stream topics' events
/// and the journal tap's, have no spans.
/// </para>
/// </remarks>
internal static class OagentsActivities
{
    // The operations, as spans name them: their messaging.operation.name.
    public const string Publish = "publish";
    public const string Send = "send";
    public const string Ask = "ask";
    public const string Handle = "handle";
    public const string Answer = "answer";

    public const string SystemTag = "messaging.system";
    public const string OperationNameTag = "messaging.operation.name";
    public const string OperationTypeTag = "messaging.operation.type";
    public const string DestinationTag = "messaging.destination.name";
    public const string MessageIdTag = "messaging.message.id";
    public const string ConversationIdTag = "messaging.message.conversation_id";
    public const string ErrorTypeTag = "error.type";
    public const string AgentKeyTag = "oagents.agent.key";
    public const string TargetTypeTag = "oagents.target.type";
    public const string TargetKeyTag = "oagents.target.key";
    public const string EventSourceTag = "oagents.event.source";
    public const string TenantTag = "oagents.tenant.id";
    public const string AttemptTag = "oagents.attempt";

    /// <summary>The messaging system that the spans name: <c>oagents</c>.</summary>
    public const string System = "oagents";

    /// <summary>Gets the runtime's version, which its activity source and its meter report: without build metadata.</summary>
    public static string? Version { get; } =
        typeof(OagentsActivities).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];

    // After the version, which it reads as it's initialized.
    public static ActivitySource Source { get; } = new(OagentsTelemetry.ActivitySourceName, Version);

    /// <summary>
    /// Starts the span of an event that an agent's turn or a client publishes or sends, a child of the current span: an agent's
    /// turn creates the event, which goes when the turn commits, and a client sends it.
    /// </summary>
    /// <param name="operation"><see cref="Publish"/> or <see cref="Send"/>.</param>
    /// <param name="event">The event.</param>
    /// <param name="sender">The agent whose turn publishes or sends the event, or none for a client.</param>
    /// <param name="receiver">The agent that the event is sent to, or none for a publish.</param>
    /// <param name="created">
    /// Whether the runtime created the event from a payload, so that it carries the span: one passed in its envelope keeps its
    /// own creation context, which the span links to.
    /// </param>
    public static Activity? StartProducer(string operation, AgentEvent @event, AgentId? sender, AgentId? receiver, bool created)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        ActivityLink[]? links = !created && TryGetCreationContext(@event, out var own) ? [new(own)] : null;
        var span = Source.StartActivity(
            $"oagents.{operation} {@event.Type}",
            ActivityKind.Producer,
            parentContext: default,
            Tags(operation, sender is null ? "send" : "create", @event.Type, sender),
            links);
        if (span is { IsAllDataRequested: true })
        {
            SetEvent(span, @event, OagentsInstruments.EventTypeTag);
            span.SetTag(AgentKeyTag, sender?.Key);
            SetTarget(span, receiver);
        }

        return span;
    }

    /// <summary>Starts the span of a request that an agent or a client asks another agent, a child of the current span.</summary>
    public static Activity? StartAsk(AgentEvent request, AgentId? asker, AgentId target)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var span = Source.StartActivity($"oagents.ask {request.Type}", ActivityKind.Client, parentContext: default, Tags(Ask, "send", request.Type, asker));
        if (span is { IsAllDataRequested: true })
        {
            SetEvent(span, request, OagentsInstruments.RequestTypeTag);
            span.SetTag(AgentKeyTag, asker?.Key);
            SetTarget(span, target);
        }

        return span;
    }

    /// <summary>Starts the span of an agent's handling of an event, at one attempt, a child of the event's creation context.</summary>
    public static Activity? StartHandle(AgentId agent, AgentEvent @event, int attempt)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var span = StartFrom(@event, $"oagents.handle {agent.Type} {@event.Type}", ActivityKind.Consumer, Tags(Handle, "process", @event.Type, agent));
        if (span is { IsAllDataRequested: true })
        {
            SetEvent(span, @event, OagentsInstruments.EventTypeTag);
            span.SetTag(AgentKeyTag, agent.Key);
            span.SetTag(AttemptTag, attempt);
        }

        return span;
    }

    /// <summary>Starts the span of an agent's answer to a request, a child of the request's creation context: its ask's span.</summary>
    public static Activity? StartAnswer(AgentId agent, AgentEvent request)
    {
        if (!Source.HasListeners())
        {
            return null;
        }

        var span = StartFrom(request, $"oagents.answer {agent.Type} {request.Type}", ActivityKind.Server, Tags(Answer, "process", request.Type, agent));
        if (span is { IsAllDataRequested: true })
        {
            SetEvent(span, request, OagentsInstruments.RequestTypeTag);
            span.SetTag(AgentKeyTag, agent.Key);
        }

        return span;
    }

    /// <summary>
    /// Gives an event that the runtime created from a payload its creation context: the span that publishes, sends or asks it,
    /// or else the current span, in W3C's format; or else the context that it has, its cause's.
    /// </summary>
    public static AgentEvent Stamp(AgentEvent created, Activity? producer) =>
        (producer ?? Activity.Current) is { IdFormat: ActivityIdFormat.W3C, Id: { } traceParent } context
            ? created with { TraceParent = traceParent, TraceState = TraceStateOf(context.TraceStateString) }
            : created;

    /// <summary>Records how an operation ended where it didn't fail: such as completed, or dropped by an interceptor.</summary>
    public static void Ended(Activity? span, string outcome) => span?.SetTag(OagentsInstruments.OutcomeTag, outcome);

    /// <summary>Records an operation's failure: an error of the exception's type, with the exception.</summary>
    public static void Failed(Activity? span, Exception exception)
    {
        if (span is null)
        {
            return;
        }

        Error(span, exception.GetType().FullName ?? exception.GetType().Name, exception.Message);
        span.AddException(exception);
    }

    /// <summary>Records a failed attempt at an event, which the agent handles again later: an error.</summary>
    public static void Retried(Activity? span, HandlerFailure failure, Exception? exception)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag(OagentsInstruments.OutcomeTag, "retried");
        Error(span, failure.ErrorType, failure.Reason);
        if (exception is not null)
        {
            span.AddException(exception);
        }
    }

    /// <summary>
    /// Records an event that the agent dead-lettered, for a reason such as <c>no_handler</c>: an error, of the exception's type
    /// where one failed it, or else of the reason.
    /// </summary>
    public static void DeadLettered(Activity? span, string reason, string description, string? errorType = null, Exception? exception = null)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag(OagentsInstruments.OutcomeTag, "dead_lettered");
        span.SetTag(OagentsInstruments.ReasonTag, reason);
        Error(span, errorType ?? exception?.GetType().FullName ?? reason, description);
        if (exception is not null)
        {
            span.AddException(exception);
        }
    }

    /// <summary>
    /// Records a turn that ended without its outcome, as when it failed after its handler changed state: the agent restarts,
    /// which discards the turn, and handles the event again after its recovery.
    /// </summary>
    public static void Restarted(Activity? span, Exception exception)
    {
        span?.SetTag(OagentsInstruments.OutcomeTag, "restarted");
        Failed(span, exception);
    }

    /// <summary>
    /// Records how an agent's answer to a request ended: an error where the agent couldn't answer, as when its handler threw,
    /// it had no handler, or it was unavailable; but not where the request was at fault, unreadable or denied, or cancelled.
    /// </summary>
    public static void Answered(Activity? span, string outcome, string? reason)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag(OagentsInstruments.OutcomeTag, outcome);
        if (outcome is "failed" or "unavailable" or "no_handler" && span.Status != ActivityStatusCode.Error)
        {
            Error(span, outcome, reason);
        }
    }

    /// <summary>Records how a request that was asked ended: answered, or else why not, an error.</summary>
    public static void Asked(Activity? span, Exception? exception)
    {
        if (span is null)
        {
            return;
        }

        span.SetTag(OagentsInstruments.OutcomeTag, exception switch
        {
            null => "answered",
            AgentRequestException failed => failed.Failure switch
            {
                AgentRequestFailure.NoHandler => "no_handler",
                AgentRequestFailure.Unreadable => "unreadable",
                AgentRequestFailure.Unavailable => "unavailable",
                AgentRequestFailure.Denied => "denied",
                _ => "failed",
            },
            OperationDeniedException => "denied",
            OperationCanceledException => "cancelled",
            _ => "failed",
        });
        if (exception is not null)
        {
            Failed(span, exception);
        }
    }

    // A child of the event's creation context, if it has one, which it links to, as it does to the current span, if any: the
    // inbox hands an agent its events with none.
    private static Activity? StartFrom(AgentEvent @event, string name, ActivityKind kind, KeyValuePair<string, object?>[] tags)
    {
        if (!TryGetCreationContext(@event, out var creation))
        {
            return Source.StartActivity(name, kind, parentContext: default, tags);
        }

        ActivityLink[] links = Activity.Current is { } current ? [new(creation), new(current.Context)] : [new(creation)];
        return Source.StartActivity(name, kind, creation, tags, links);
    }

    private static bool TryGetCreationContext(AgentEvent @event, out ActivityContext context)
    {
        context = default;
        return @event.TraceParent is { } traceParent && ActivityContext.TryParse(traceParent, @event.TraceState, isRemote: true, out context);
    }

    // A trace state that an event can carry. W3C's is printable ASCII, and tabs only between its members, which become spaces;
    // an empty one, as OpenTelemetry leaves a request's that isn't valid, or one with other characters, is left out.
    private static string? TraceStateOf(string? traceState)
    {
        if (string.IsNullOrEmpty(traceState))
        {
            return null;
        }

        foreach (var c in traceState)
        {
            if (c is not ((>= ' ' and <= '~') or '\t'))
            {
                return null;
            }
        }

        return traceState.Replace('\t', ' ');
    }

    // What samplers see as a span starts: its operation and destination, and the type of its own agent, if it has one.
    private static KeyValuePair<string, object?>[] Tags(string operation, string operationType, string destination, AgentId? agent) =>
        agent is { } id
            ?
            [
                new(SystemTag, System),
                new(OperationNameTag, operation),
                new(OperationTypeTag, operationType),
                new(DestinationTag, destination),
                new(OagentsInstruments.AgentTypeTag, id.Type),
            ]
            :
            [
                new(SystemTag, System),
                new(OperationNameTag, operation),
                new(OperationTypeTag, operationType),
                new(DestinationTag, destination),
            ];

    private static void SetEvent(Activity span, AgentEvent @event, string typeTag)
    {
        span.SetTag(MessageIdTag, @event.Id);
        span.SetTag(ConversationIdTag, @event.CorrelationId);
        span.SetTag(typeTag, @event.Type);
        span.SetTag(EventSourceTag, @event.Source);
        span.SetTag(TenantTag, @event.TenantId);
    }

    private static void SetTarget(Activity span, AgentId? target)
    {
        if (target is { } id)
        {
            span.SetTag(TargetTypeTag, id.Type);
            span.SetTag(TargetKeyTag, id.Key);
        }
    }

    private static void Error(Activity span, string errorType, string? description)
    {
        span.SetStatus(ActivityStatusCode.Error, description);
        span.SetTag(ErrorTypeTag, errorType);
    }
}
