using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Oagents.Generators;

/// <summary>
/// Checks agent classes: that they name their agent type (OAG0012, OAG0013), that their handlers are handlers (OAG0014),
/// that they can handle the events they subscribe to (OAG0015), that they keep their durable state where the runtime
/// sees its changes (OAG0016), that their <c>[Interleave]</c>s interleave requests (OAG0019), that their state
/// migrations run (OAG0023), and that they handle the occurrences of the schedules they declare (OAG0029).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AgentsAnalyzer : DiagnosticAnalyzer
{
    // The durable state that Orleans gives through services, which commits with the journal whatever the handler does.
    private static readonly string[] DurableStateTypes =
    [
        "Orleans.Durable.Journaling.IDurableValue`1",
        "Orleans.Durable.Journaling.IDurableDictionary`2",
        "Orleans.Durable.Journaling.IDurableList`1",
        "Orleans.Durable.Journaling.IDurableQueue`1",
        "Orleans.Durable.Journaling.IDurableSet`1",
        "Orleans.Durable.Journaling.IDurableLog`1",
        "Orleans.Durable.Journaling.IDurableTaskCompletionSource`1",
        "Orleans.Durable.Journaling.IDurableStateManager",
        "Orleans.Runtime.IPersistentState`1",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [
        Descriptors.AgentWithoutType,
        Descriptors.MisplacedAgentType,
        Descriptors.HandlerLookAlike,
        Descriptors.SubscriptionWithoutHandler,
        Descriptors.DurableStateFromServices,
        Descriptors.UnregisteredInterleave,
        Descriptors.MigrationThatNeverRuns,
        Descriptors.SchedulesWithoutHandler,
    ];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (OagentsSymbols.From(start.Compilation) is not { } oagents
                || start.Compilation.GetTypeByMetadataName("Oagents.EventContext") is not { } eventContext
                || start.Compilation.GetTypeByMetadataName("Oagents.SubscribeAttribute") is not { } subscribe)
            {
                return;
            }

            var durable = DurableStateTypes
                .Select(start.Compilation.GetTypeByMetadataName)
                .OfType<INamedTypeSymbol>()
                .ToImmutableHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            var schedules = Schedules.From(start.Compilation);
            start.RegisterSymbolAction(context => Analyze(context, oagents, eventContext, subscribe, durable, schedules), SymbolKind.NamedType);
        });
    }

    private static void Analyze(
        SymbolAnalysisContext context,
        OagentsSymbols oagents,
        INamedTypeSymbol eventContext,
        INamedTypeSymbol subscribe,
        ImmutableHashSet<INamedTypeSymbol> durable,
        Schedules? schedules)
    {
        if (context.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class } type)
        {
            return;
        }

        var isAgent = oagents.DerivesFromAgent(type);
        AnalyzeInterleaves(context, oagents, type, isAgent);
        var agentAttribute = oagents.AgentAttributeOf(type);
        if (agentAttribute is not null)
        {
            var reason = !isAgent ? "it doesn't derive from Agent" : type.IsAbstract ? "it's abstract" : Names.IsGeneric(type) ? "it's generic" : null;
            if (reason is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.MisplacedAgentType, AttributeLocation(agentAttribute, context.CancellationToken), Names.Display(type), reason));
            }
        }
        // A generic class can't be an agent (OAG0013), but it can be the base of one.
        else if (isAgent && !type.IsAbstract && !Names.IsGeneric(type))
        {
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.AgentWithoutType, type.Locations.FirstOrDefault(), Names.Display(type)));
        }

        if (!isAgent)
        {
            return;
        }

        foreach (var parameter in type.InstanceConstructors.SelectMany(constructor => constructor.Parameters))
        {
            if (parameter.Type is INamedTypeSymbol parameterType
                && (durable.Contains(parameterType.OriginalDefinition) || parameterType.AllInterfaces.Any(contract => durable.Contains(contract.OriginalDefinition))))
            {
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.DurableStateFromServices, parameter.Locations.FirstOrDefault(), Names.Display(type), parameter.Name));
            }
        }

        // An abstract agent's handlers can implement the interfaces of the classes that derive from it.
        if (type.IsAbstract)
        {
            return;
        }

        foreach (var method in type.GetMembers("HandleAsync").OfType<IMethodSymbol>())
        {
            if (method.Parameters.Length == 2
                && SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, eventContext)
                && oagents.PayloadOf(type, method) is null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    Descriptors.HandlerLookAlike, method.Locations.FirstOrDefault(), Names.Display(method), Names.Display(type), Names.Display(method.Parameters[0].Type)));
            }
        }

        // Only an agent class's subscriptions subscribe it: the generator reports the others (OAG0001).
        if (agentAttribute is not null)
        {
            AnalyzeSubscriptions(context, oagents, type, subscribe);
            AnalyzeMigration(context, oagents, type);
            if (schedules is not null)
            {
                AnalyzeSchedules(context, oagents, type, schedules);
            }
        }
    }

    // A class that declares schedules handles their occurrences, or every event, since its agents otherwise fail to activate.
    // IHandle<in TEvent> is contravariant: a handler of a type that the occurrence's payload or envelope converts to handles it.
    private static void AnalyzeSchedules(SymbolAnalysisContext context, OagentsSymbols oagents, INamedTypeSymbol type, Schedules schedules)
    {
        if (!type.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, schedules.Attribute))
            || oagents.HandlerPayloads(type).Any(payload => Converts(schedules.Triggered, payload) || Converts(schedules.Envelope, payload)))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Descriptors.SchedulesWithoutHandler, type.Locations.FirstOrDefault(), Names.Display(type)));

        bool Converts(ITypeSymbol source, ITypeSymbol payload) =>
            context.Compilation.ClassifyCommonConversion(source, payload) is { IsImplicit: true } conversion && (conversion.IsIdentity || conversion.IsReference);
    }

    // A migration that an agent class overrides, or inherits, runs only for a state version above 0, which the class or one of
    // its bases says by overriding StateVersion.
    private static void AnalyzeMigration(SymbolAnalysisContext context, OagentsSymbols oagents, INamedTypeSymbol type)
    {
        IMethodSymbol? migration = null;
        for (var current = type; current is not null && !oagents.IsAgentBase(current); current = current.BaseType)
        {
            if (current.GetMembers("StateVersion").OfType<IPropertySymbol>().Any(property => property.IsOverride))
            {
                return;
            }

            migration ??= current.GetMembers("MigrateState").OfType<IMethodSymbol>().FirstOrDefault(method => method is { IsOverride: true, Parameters.Length: 1 });
        }

        if (migration is not null)
        {
            var location = SymbolEqualityComparer.Default.Equals(migration.ContainingType, type) ? migration.Locations.FirstOrDefault() : type.Locations.FirstOrDefault();
            context.ReportDiagnostic(Diagnostic.Create(Descriptors.MigrationThatNeverRuns, location, Names.Display(migration), Names.Display(type)));
        }
    }

    // A subscription the agent can't handle: only when the analyzer knows every event that the agent can. A handler of a
    // payload without [EventType], such as AgentEvent or object, handles events whose names it doesn't know; and since
    // IHandle<in TEvent> is contravariant, so does a handler of a class that others can derive from, which takes their events.
    // The earlier versions that a handled payload upcasts from are handled too.
    private static void AnalyzeSubscriptions(SymbolAnalysisContext context, OagentsSymbols oagents, INamedTypeSymbol type, INamedTypeSymbol subscribe)
    {
        var handled = new List<string>();
        var payloads = new List<INamedTypeSymbol>();
        foreach (var payload in oagents.HandlerPayloads(type))
        {
            if (oagents.EventType(payload) is not { } eventType || payload is { TypeKind: TypeKind.Class, IsSealed: false })
            {
                return;
            }

            handled.Add(eventType);
            if (payload is INamedTypeSymbol named)
            {
                payloads.Add(named);
            }
        }

        handled.AddRange(oagents.Upcasts(payloads).Select(upcast => oagents.EventType(upcast.Previous)).OfType<string>());

        foreach (var attribute in type.GetAttributes().Where(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, subscribe)))
        {
            if (Names.Argument(attribute) is not string events)
            {
                continue;
            }

            // A name that isn't one is reported as such (OAG0008, OAG0009).
            var prefix = Names.Named(attribute, "Prefix") is true;
            if ((prefix ? OagentsNames.IsPrefix(events) : OagentsNames.IsEventType(events))
                && !handled.Any(eventType => prefix ? eventType.StartsWith(events, StringComparison.Ordinal) : eventType == events))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    Descriptors.SubscriptionWithoutHandler,
                    AttributeLocation(attribute, context.CancellationToken),
                    Names.Display(type),
                    prefix ? $"the event types that start with '{events}'" : $"'{events}'"));
            }
        }
    }

    // The generator registers an [Interleave] on an agent's request handler by its request's event type name.
    private static void AnalyzeInterleaves(SymbolAnalysisContext context, OagentsSymbols oagents, INamedTypeSymbol type, bool isAgent)
    {
        foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
        {
            if (oagents.InterleaveAttributeOf(method) is not { } attribute)
            {
                continue;
            }

            var request = isAgent ? oagents.RequestOf(type, method) : null;
            var reason = request is null
                ? "it doesn't answer requests: put it on an agent class's implementation of IHandleRequest<TRequest, TResponse>.HandleAsync"
                : oagents.EventType(request) is null
                    ? $"its request, '{Names.Display(request)}', has no [EventType] that names its request type: give it one, or register the interleaving in code with OagentsOptions.InterleaveRequests and suppress this warning here"
                    : null;
            if (reason is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(Descriptors.UnregisteredInterleave, AttributeLocation(attribute, context.CancellationToken), Names.Display(method), reason));
            }
        }
    }

    private static Location AttributeLocation(AttributeData attribute, CancellationToken cancellationToken) =>
        attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken).GetLocation() ?? Location.None;

    // The types of agents' declared schedules, if the compilation's runtime has them.
    private sealed record Schedules(INamedTypeSymbol Attribute, INamedTypeSymbol Triggered, INamedTypeSymbol Envelope)
    {
        public static Schedules? From(Compilation compilation) =>
            compilation.GetTypeByMetadataName("Oagents.ScheduleAttribute") is { } attribute
            && compilation.GetTypeByMetadataName("Oagents.ScheduleTriggered") is { } triggered
            && compilation.GetTypeByMetadataName("Oagents.AgentEvent") is { } envelope
                ? new Schedules(attribute, triggered, envelope)
                : null;
    }
}
