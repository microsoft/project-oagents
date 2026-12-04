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
}
