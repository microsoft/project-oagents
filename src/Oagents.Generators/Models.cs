using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Oagents.Generators;

// The generator's models: values, with no symbols or syntax, so that its pipeline caches them between compilations. Types
// are named twice, for code (global::Contoso.Orders.OrderPlaced) and for messages (Contoso.Orders.OrderPlaced).

/// <summary>What the generator generates for: whether the compilation can use Oagents' registrations, and the class's name.</summary>
internal sealed record Target(bool HasRuntime, string ClassName);

/// <summary>
/// A payload type with <c>[EventType]</c> that the compilation declares, with the JSON context its attribute names, if any,
/// or why it can't be registered.
/// </summary>
internal sealed record DeclaredEventType(string Type, string DisplayType, string? EventType, string? JsonContext, LocationInfo? Location, DiagnosticInfo? Problem);

/// <summary>A JSON context of the compilation that its registrations can use, and the types it lists, as they are at run time.</summary>
internal sealed record JsonContextDeclaration(string Context, EquatableArray<string> Listed);

/// <summary>
/// An agent class: its agent type, the payloads with <c>[EventType]</c> that it handles or answers from other assemblies, or
/// that what it handles upcasts from, the requests it answers, the upcasts that lead to what it handles, and the state it
/// declares, with the problems of the state that it declares and the generator can't record.
/// </summary>
internal sealed record AgentDeclaration(
    string AgentType,
    string Class,
    string DisplayClass,
    LocationInfo? Location,
    EquatableArray<HandledPayload> Handled,
    EquatableArray<AnsweredRequest> Requests,
    EquatableArray<UpcastDeclaration> Upcasts,
    EquatableArray<StateDeclaration> States,
    EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>
/// A piece of state that an agent class declares with <c>AgentState</c>: its name, its kind as <c>Oagents.StateKind</c> names
/// it, the type it holds, and a dictionary's key type, as the registrations name them; and the diagnostics that naming its
/// types raises, of obsolete and experimental types, which the registrations suppress.
/// </summary>
internal sealed record StateDeclaration(string Name, string Kind, string ValueType, string? KeyType, EquatableArray<string> Suppressed);

/// <summary>
/// A payload from another assembly that an agent handles, or that one it handles upcasts from, with the JSON contexts of its
/// own assembly that list it, that the compilation can use, and that its <c>[EventType]</c> allows.
/// </summary>
internal sealed record HandledPayload(string Type, string DisplayType, string EventType, EquatableArray<string> Contexts);

/// <summary>
/// An upcast that leads to a payload an agent handles: an earlier version, with its event type name if its <c>[EventType]</c>
/// names one, and the version that implements <c>IUpcastFrom</c> for it.
/// </summary>
internal sealed record UpcastDeclaration(string Previous, string DisplayPrevious, string? PreviousEventType, string Next, string DisplayNext);

/// <summary>
/// A request type that an agent answers: the request, its event type name and the JSON context of its contract if its
/// <c>[EventType]</c> names them, the response, where the response's JSON contract can come from, in order, and whether the
/// agent answers it while it handles an event.
/// </summary>
internal sealed record AnsweredRequest(
    string Request,
    string DisplayRequest,
    string? EventType,
    string? RequestContext,
    string Response,
    string ResponseKey,
    string DisplayResponse,
    EquatableArray<ContractSource> ResponseContracts,
    bool Interleave);

/// <summary>
/// An assembly whose JSON contexts can have a response's contract: the compilation's own, whose contexts the registrations
/// find, or another's, with those of its contexts that the compilation can use that list the response, and that list the
/// request.
/// </summary>
internal sealed record ContractSource(bool Local, EquatableArray<string> Contexts, EquatableArray<string> RequestContexts);

/// <summary>The subscriptions that one declaration's <c>[Subscribe]</c>s make, and their problems.</summary>
internal sealed record SubscriptionDeclarations(EquatableArray<SubscriptionModel> Subscriptions, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>A subscription, as <c>Oagents.Subscription</c>'s constructor takes it.</summary>
internal sealed record SubscriptionModel(string Kind, string EventType, string AgentType, string? Key, string? Tenant);

/// <summary>The schedules that one declaration's <c>[Schedule]</c>s declare, and their problems.</summary>
internal sealed record ScheduleDeclarations(EquatableArray<ScheduleModel> Schedules, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>A schedule that an agent class declares, as <c>OagentsOptions.AddSchedule</c> takes it, and where.</summary>
internal sealed record ScheduleModel(string AgentType, string Name, string Cron, string? TimeZone, LocationInfo? Location);

/// <summary>A schedule to register: its agent type, its name, its cron expression and its time zone.</summary>
internal sealed record ScheduleRegistration(string AgentType, string Name, string Cron, string? TimeZone);

/// <summary>An event type to register: its name, its payload type, and the JSON context with its contract.</summary>
internal sealed record EventTypeRegistration(string EventType, string Type, string Context);

/// <summary>A request type to register: its payload type, its response type, and the JSON context with the response's contract.</summary>
internal sealed record RequestTypeRegistration(string Request, string Response, string Context);

/// <summary>An upcaster to register: the earlier version's payload type, and the next version's, which implements <c>IUpcastFrom</c>.</summary>
internal sealed record UpcasterRegistration(string Previous, string Next);

/// <summary>A request type that an agent type answers while it handles an event.</summary>
internal sealed record InterleaveRegistration(string AgentType, string RequestType);

/// <summary>A piece of an agent type's state to register: its name, its kind, the type it holds, and a dictionary's key type.</summary>
internal sealed record StateRegistration(string AgentType, string Name, string Kind, string ValueType, string? KeyType);

/// <summary>What the compilation registers, and the problems the generator found.</summary>
internal sealed record RegistrationsModel(
    Target Target,
    EquatableArray<EventTypeRegistration> EventTypes,
    EquatableArray<RequestTypeRegistration> RequestTypes,
    EquatableArray<UpcasterRegistration> Upcasters,
    EquatableArray<InterleaveRegistration> Interleaves,
    EquatableArray<SubscriptionModel> Subscriptions,
    EquatableArray<ScheduleRegistration> Schedules,
    EquatableArray<StateRegistration> States,
    EquatableArray<string> Suppressed,
    EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>Where a diagnostic goes, without the syntax tree it was found in.</summary>
internal sealed record LocationInfo(string FilePath, TextSpan TextSpan, LinePositionSpan LineSpan)
{
    /// <summary>
    /// Locates the diagnostic in the compilation's syntax tree, so that the compiler applies the tree's <c>#pragma</c>
    /// directives and the file's severities to it.
    /// </summary>
    public Location ToLocation(Compilation compilation) =>
        compilation.SyntaxTrees.FirstOrDefault(tree => tree.FilePath == FilePath) is { } tree
            ? Location.Create(tree, TextSpan)
            : Location.Create(FilePath, TextSpan, LineSpan);

    public static LocationInfo? From(Location? location) =>
        location?.SourceTree is { } tree ? new LocationInfo(tree.FilePath, location.SourceSpan, location.GetLineSpan().Span) : null;

    public static LocationInfo? From(AttributeData attribute, SyntaxNode fallback, CancellationToken cancellationToken) =>
        From((attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken) ?? fallback).GetLocation());
}

/// <summary>A diagnostic, as a value.</summary>
internal sealed record DiagnosticInfo(DiagnosticDescriptor Descriptor, LocationInfo? Location, EquatableArray<string> Arguments)
{
    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, LocationInfo? location, params string[] arguments) =>
        new(descriptor, location, arguments.ToEquatableArray());

    public Diagnostic ToDiagnostic(Compilation compilation) =>
        Diagnostic.Create(Descriptor, Location?.ToLocation(compilation) ?? Microsoft.CodeAnalysis.Location.None, [.. Arguments]);
}
