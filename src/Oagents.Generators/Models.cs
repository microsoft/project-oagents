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

/// <summary>A JSON context of the compilation that its registrations can use, and the types it lists.</summary>
internal sealed record JsonContextDeclaration(string Context, EquatableArray<string> Listed);

/// <summary>An agent class: its agent type, and the payloads with <c>[EventType]</c> that it handles from other assemblies.</summary>
internal sealed record AgentDeclaration(string AgentType, string Class, string DisplayClass, LocationInfo? Location, EquatableArray<HandledPayload> Handled);

/// <summary>
/// A payload from another assembly that an agent handles, with the JSON contexts of its own assembly that list it, that the
/// compilation can use, and that its <c>[EventType]</c> allows.
/// </summary>
internal sealed record HandledPayload(string Type, string DisplayType, string EventType, EquatableArray<string> Contexts);

/// <summary>The subscriptions that one declaration's <c>[Subscribe]</c>s make, and their problems.</summary>
internal sealed record SubscriptionDeclarations(EquatableArray<SubscriptionModel> Subscriptions, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>A subscription, as <c>Oagents.Subscription</c>'s constructor takes it.</summary>
internal sealed record SubscriptionModel(string Kind, string EventType, string AgentType, string? Key, string? Tenant);

/// <summary>An event type to register: its name, its payload type, and the JSON context with its contract.</summary>
internal sealed record EventTypeRegistration(string EventType, string Type, string Context);

/// <summary>What the compilation registers, and the problems the generator found.</summary>
internal sealed record RegistrationsModel(
    Target Target,
    EquatableArray<EventTypeRegistration> EventTypes,
    EquatableArray<SubscriptionModel> Subscriptions,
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
