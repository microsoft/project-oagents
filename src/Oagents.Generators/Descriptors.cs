using Microsoft.CodeAnalysis;

namespace Oagents.Generators;

/// <summary>The diagnostics of Oagents' declarations, each documented in <c>docs/vnext/diagnostics.md</c>.</summary>
internal static class Descriptors
{
    private const string Category = "Oagents";
    private const string HelpLinks = "https://github.com/microsoft/project-oagents/blob/vNext/docs/vnext/diagnostics.md#";

    public static readonly DiagnosticDescriptor MisplacedSubscription = new(
        "OAG0001",
        "Subscription on neither an agent class nor one of its handlers",
        "[Subscribe] on '{0}' subscribes nothing: put it on a class that derives from Agent and has [Agent], or on its implementation of IHandle<TEvent>.HandleAsync",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0001");

    public static readonly DiagnosticDescriptor UnnamedEvents = new(
        "OAG0002",
        "Subscription that doesn't name its events",
        "[Subscribe] on '{0}' doesn't name the events it subscribes to: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0002");

    public static readonly DiagnosticDescriptor UnregistrablePayload = new(
        "OAG0003",
        "Event type on a type that can't be a payload",
        "'{0}' can't be the payload of event type '{1}', since {2}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0003");

    public static readonly DiagnosticDescriptor SharedEventType = new(
        "OAG0004",
        "Event type name of more than one payload type",
        "Event type '{0}' names more than one payload type, {1}, so none of them is registered: an event type has one payload type",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0004");

    public static readonly DiagnosticDescriptor SharedAgentType = new(
        "OAG0005",
        "Agent type of more than one agent class",
        "Agent type '{0}' is declared by more than one class, {1}: an agent type has one class",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0005");

    public static readonly DiagnosticDescriptor MissingContract = new(
        "OAG0006",
        "Event type without a JSON contract",
        "Event type '{0}' isn't registered, since no JSON context of its payload's assembly that this assembly can use lists '{1}': list it with [JsonSerializable] in a JsonSerializerContext of that assembly, public if other assemblies handle it, or register the event type in code in every process and suppress this warning here",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0006");

    public static readonly DiagnosticDescriptor AmbiguousContract = new(
        "OAG0007",
        "Event type with more than one JSON contract",
        "Event type '{0}' isn't registered, since more than one JSON context lists its payload '{1}', {2}: name one with [EventType(..., JsonContext = typeof(...))], or list it in one",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0007");

    public static readonly DiagnosticDescriptor InvalidEventType = new(
        "OAG0008",
        "Event type name that breaks the naming convention",
        "'{0}' isn't an event type name: use the reverse-DNS name of the organization that defines the event, a dot-separated name ending in a past-tense verb, and the major version, such as 'com.contoso.orders.placed.v1'",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0008");

    public static readonly DiagnosticDescriptor InvalidPrefix = new(
        "OAG0009",
        "Event type prefix that isn't whole segments",
        "'{0}' isn't a prefix of event type names: use whole, dot-separated segments of them, ending with a dot, such as 'com.contoso.orders.'",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0009");

    public static readonly DiagnosticDescriptor InvalidAgentType = new(
        "OAG0010",
        "Agent type that isn't a DNS subdomain",
        "'{0}' isn't an agent type: use a DNS subdomain of at most 63 characters, such as 'billing' or 'marketing.writer'",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0010");

    public static readonly DiagnosticDescriptor NotPastTense = new(
        "OAG0011",
        "Event type name that doesn't end in a past-tense verb",
        "Event type '{0}' ends in '{1}', which doesn't look like a past-tense verb: an event's name says what happened, such as 'com.contoso.orders.placed.v1'",
        Category,
        DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0011");

    public static readonly DiagnosticDescriptor AgentWithoutType = new(
        "OAG0012",
        "Agent class without [Agent]",
        "'{0}' derives from Agent, but has no [Agent] to name its agent type: add one, such as [Agent(\"billing\")], or make the class abstract",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0012");

    public static readonly DiagnosticDescriptor MisplacedAgentType = new(
        "OAG0013",
        "[Agent] on a class that can't be an agent",
        "[Agent] on '{0}' names no agent, since {1}: put it on a class that derives from Agent, and is neither abstract nor generic",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0013");

    public static readonly DiagnosticDescriptor HandlerLookAlike = new(
        "OAG0014",
        "Method that looks like a handler, but handles no events",
        "'{0}' handles no events, since '{1}' doesn't implement IHandle<{2}>: add the interface, or rename the method",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0014");

    public static readonly DiagnosticDescriptor SubscriptionWithoutHandler = new(
        "OAG0015",
        "Subscription to events that the agent can't handle",
        "Agent '{0}' subscribes to {1}, but handles none of their payloads, nor AgentEvent, so their events would be dead-lettered: add a handler, or correct the subscription",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0015");

    public static readonly DiagnosticDescriptor DurableStateFromServices = new(
        "OAG0016",
        "Agent that takes durable state from its services",
        "Agent '{0}' takes durable state, '{1}', from its services: the runtime doesn't see its changes, which commit even when the handler that makes them throws; take it from AgentContext.State",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0016");

    public static readonly DiagnosticDescriptor MissingResponseContract = new(
        "OAG0017",
        "Request type without a JSON contract for its response",
        "Request type '{0}' isn't registered, since no JSON context that this assembly can use lists its response '{1}', in the response's assembly or the request's: list it with [JsonSerializable] in a JsonSerializerContext of either, public if other assemblies answer the request, or register the request type in code with OagentsOptions.AddRequestType in every process and suppress this warning here",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0017");

    public static readonly DiagnosticDescriptor AmbiguousResponseContract = new(
        "OAG0018",
        "Request type with more than one JSON contract for its response",
        "Request type '{0}' isn't registered, since more than one JSON context lists its response '{1}', {2}, and none of them alone lists the request too: list the response in one, or name the request's context with its [EventType(..., JsonContext = typeof(...))], and list the response there",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0018");

    public static readonly DiagnosticDescriptor UnregisteredInterleave = new(
        "OAG0019",
        "[Interleave] that interleaves no requests",
        "[Interleave] on '{0}' interleaves no requests, since {1}",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0019");

    public static readonly DiagnosticDescriptor SharedRequestType = new(
        "OAG0020",
        "Request type answered with more than one response type",
        "Request type '{0}' is answered with more than one response type, {1}, so it isn't registered: a request type has one response type",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0020");

    public static readonly DiagnosticDescriptor UnnamedUpcast = new(
        "OAG0021",
        "Upcast from a payload type without an event type name",
        "'{0}' upcasts from '{1}', which has no [EventType] that names its event type, so the upcaster isn't registered: give '{1}' the earlier version's [EventType], since its events have that type",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0021");

    public static readonly DiagnosticDescriptor UnchainedUpcasts = new(
        "OAG0022",
        "Upcasts that don't make a chain of versions",
        "'{0}' isn't upcast, since {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0022");

    public static readonly DiagnosticDescriptor MigrationThatNeverRuns = new(
        "OAG0023",
        "State migration that never runs",
        "'{0}' never migrates the state of agent class '{1}', which keeps version 0 of its state: override StateVersion with the version that the migration migrates to",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0023");

    public static readonly DiagnosticDescriptor UnrecordedState = new(
        "OAG0024",
        "State that the source generator can't record",
        "'{0}' declares state that the Oagents source generator can't record, so the check of its JSON Schema doesn't cover it: {1}",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0024");

    public static readonly DiagnosticDescriptor MisplacedSchedule = new(
        "OAG0025",
        "Schedule on a class that isn't an agent class",
        "[Schedule] on '{0}' declares nothing: put it on a class that derives from Agent, has [Agent], and isn't abstract",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0025");

    public static readonly DiagnosticDescriptor SharedScheduleName = new(
        "OAG0026",
        "Schedule name declared more than once",
        "Agent type '{0}' declares schedule '{1}' more than once, so none of them is registered: an agent's schedules have a name each",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0026");

    public static readonly DiagnosticDescriptor InvalidScheduleName = new(
        "OAG0027",
        "Schedule name that the runtime refuses",
        "'{0}' isn't a schedule's name: use one of 1 to 256 characters, none of them control characters, and no surrogate without its pair",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0027");

    public static readonly DiagnosticDescriptor InvalidCron = new(
        "OAG0028",
        "Cron expression that isn't one",
        "'{0}' isn't a cron expression, since {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0028");

    public static readonly DiagnosticDescriptor SchedulesWithoutHandler = new(
        "OAG0029",
        "Agent class that declares schedules whose occurrences it doesn't handle",
        "Agent '{0}' declares schedules, but handles neither ScheduleTriggered nor AgentEvent, so its agents can't activate: implement IHandle<ScheduleTriggered>",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinks + "oag0029");
}
