using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Oagents.Generators;

/// <summary>
/// Checks the names that code writes as constants, which the runtime would reject when it runs: event type names (D20,
/// OAG0008), their prefixes (OAG0009), agent types (OAG0010), schedules' names (OAG0027) and cron expressions (OAG0028); and
/// whether an event type that code defines ends in a past-tense verb (OAG0011).
/// </summary>
/// <remarks>
/// It reads Oagents' attributes, <c>[EventType]</c>, <c>[Subscribe]</c>, <c>[Agent]</c> and <c>[Schedule]</c>, and the
/// arguments of Oagents' APIs, which name their parameters by convention: <c>eventType</c>, <c>prefix</c>, <c>agentType</c>
/// and <c>cron</c>, the <c>type</c> of <c>AgentId</c> and of <c>TopicId</c>, and the <c>name</c> of the schedule that
/// <c>AgentSchedules.Set</c> and <c>OagentsOptions.AddSchedule</c> set. It doesn't read the arguments of predicates, which
/// return a bool for any string, such as <c>EventTypeName.IsValid</c> and <c>IDeclarativeAgentTypes.Contains</c>, nor the
/// type of an <c>AgentEvent</c>, which can be any CloudEvents type.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NamesAnalyzer : DiagnosticAnalyzer
{
    // SubscriptionKind.Prefix, whose value is journaled and never changes.
    private const int PrefixKind = 1;

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [Descriptors.InvalidEventType, Descriptors.InvalidPrefix, Descriptors.InvalidAgentType, Descriptors.NotPastTense, Descriptors.InvalidScheduleName, Descriptors.InvalidCron];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        // The generated registrations repeat the attributes' names: each is reported once, where code writes it.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            var symbols = new Symbols(start.Compilation);
            start.RegisterSymbolAction(context => AnalyzeAttributes(context, symbols), SymbolKind.NamedType);
            start.RegisterOperationAction(context => AnalyzeArguments(context, symbols), OperationKind.Invocation, OperationKind.ObjectCreation);
        });
    }

    private static void AnalyzeAttributes(SymbolAnalysisContext context, Symbols symbols)
    {
        foreach (var attribute in context.Symbol.GetAttributes())
        {
            // A schedule's two arguments are its name and its cron expression.
            if (Same(attribute.AttributeClass, symbols.ScheduleAttribute))
            {
                var arguments = attribute.ConstructorArguments;
                if (arguments.Length == 2 && arguments.All(argument => argument.Kind == TypedConstantKind.Primitive))
                {
                    Check(context.ReportDiagnostic, NameKind.ScheduleName, arguments[0].Value as string ?? string.Empty, ArgumentLocation(attribute, 0, "name", context.CancellationToken));
                    Check(context.ReportDiagnostic, NameKind.Cron, arguments[1].Value as string ?? string.Empty, ArgumentLocation(attribute, 1, "cron", context.CancellationToken));
                }

                continue;
            }

            // Only Oagents' attributes, whose one argument is the name, rather than every attribute of every type.
            var kind = attribute.AttributeClass switch
            {
                var attributeClass when Same(attributeClass, symbols.EventTypeAttribute) => NameKind.DefinedEventType,
                var attributeClass when Same(attributeClass, symbols.AgentAttribute) => NameKind.AgentType,
                var attributeClass when Same(attributeClass, symbols.SubscribeAttribute) =>
                    Names.Named(attribute, "Prefix") is true ? NameKind.Prefix : NameKind.EventType,
                _ => NameKind.None,
            };

            if (kind != NameKind.None && Names.Argument(attribute) is string named)
            {
                Check(context.ReportDiagnostic, kind, named, ArgumentLocation(attribute, 0, parameter: null, context.CancellationToken));
            }
        }
    }

    private static void AnalyzeArguments(OperationAnalysisContext context, Symbols symbols)
    {
        // An attribute's arguments are read from its symbol's attributes, with their named arguments.
        if (context.Operation.Parent is IAttributeOperation)
        {
            return;
        }

        var (method, arguments) = context.Operation switch
        {
            IInvocationOperation invocation => (invocation.TargetMethod, invocation.Arguments),
            IObjectCreationOperation { Constructor: { } constructor } creation => (constructor, creation.Arguments),
            _ => (null, ImmutableArray<IArgumentOperation>.Empty),
        };

        // A predicate answers for any string, such as EventTypeName.IsValidPrefix or IDeclarativeAgentTypes.Contains.
        if (method?.ContainingAssembly?.Name is not { } assembly
            || !assembly.StartsWith("Oagents.", StringComparison.Ordinal)
            || method.ReturnType.SpecialType == SpecialType.System_Boolean)
        {
            return;
        }

        foreach (var argument in arguments)
        {
            if (argument.ArgumentKind != ArgumentKind.DefaultValue
                && argument.Parameter is { } parameter
                && argument.Value.ConstantValue is { HasValue: true, Value: string name })
            {
                Check(context.ReportDiagnostic, KindOf(method, parameter, arguments, symbols), name, argument.Value.Syntax.GetLocation());
            }
        }
    }

    // What an argument names, from its parameter: by Oagents' convention, and for the two types whose parameter is "type".
    private static NameKind KindOf(IMethodSymbol method, IParameterSymbol parameter, ImmutableArray<IArgumentOperation> arguments, Symbols symbols) =>
        parameter.Name switch
        {
            // A subscription's "eventType" is a prefix when its kind is: when the kind isn't a constant, it could be either.
            "eventType" when method.MethodKind == MethodKind.Constructor && Same(method.ContainingType, symbols.Subscription) =>
                arguments.FirstOrDefault(argument => argument.Parameter?.Name == "kind")?.Value.ConstantValue is { HasValue: true, Value: int kind }
                    ? kind == PrefixKind ? NameKind.Prefix : NameKind.EventType
                    : NameKind.None,
            "eventType" when method.Name == "AddEventType" && Same(method.ContainingType, symbols.OagentsOptions) => NameKind.DefinedEventType,

            // A watch takes an event type, or a prefix of them, which ends with a dot.
            "eventType" when method.Name == "WatchAsync" && Same(method.ContainingType, symbols.AgentClient) => NameKind.EventTypeOrPrefix,
            "eventType" => NameKind.EventType,
            "prefix" => NameKind.Prefix,
            "agentType" => NameKind.AgentType,
            "cron" => NameKind.Cron,
            "name" when (method.Name == "Set" && Same(method.ContainingType, symbols.AgentSchedules))
                || (method.Name == "AddSchedule" && Same(method.ContainingType, symbols.OagentsOptions)) => NameKind.ScheduleName,
            "type" when method.MethodKind == MethodKind.Constructor && Same(method.ContainingType, symbols.AgentId) => NameKind.AgentType,
            "type" when method.MethodKind == MethodKind.Constructor && Same(method.ContainingType, symbols.TopicId) => NameKind.EventType,
            _ => NameKind.None,
        };

    private static void Check(Action<Diagnostic> report, NameKind kind, string name, Location location)
    {
        switch (kind)
        {
            case NameKind.EventType or NameKind.DefinedEventType when !OagentsNames.IsEventType(name):
                report(Diagnostic.Create(Descriptors.InvalidEventType, location, name));
                break;
            case NameKind.DefinedEventType when OagentsNames.NotPastTense(name) is { } word:
                report(Diagnostic.Create(Descriptors.NotPastTense, location, name, word));
                break;
            case NameKind.Prefix when !OagentsNames.IsPrefix(name):
            case NameKind.EventTypeOrPrefix when name.EndsWith(".", StringComparison.Ordinal) && !OagentsNames.IsPrefix(name):
                report(Diagnostic.Create(Descriptors.InvalidPrefix, location, name));
                break;
            case NameKind.EventTypeOrPrefix when !name.EndsWith(".", StringComparison.Ordinal) && !OagentsNames.IsEventType(name):
                report(Diagnostic.Create(Descriptors.InvalidEventType, location, name));
                break;
            case NameKind.AgentType when !OagentsNames.IsAgentType(name):
                report(Diagnostic.Create(Descriptors.InvalidAgentType, location, name));
                break;
            case NameKind.ScheduleName when !OagentsNames.IsScheduleName(name):
                report(Diagnostic.Create(Descriptors.InvalidScheduleName, location, name));
                break;
            case NameKind.Cron when OagentsNames.CronProblem(name) is { } problem:
                report(Diagnostic.Create(Descriptors.InvalidCron, location, name, problem));
                break;
        }
    }

    // An attribute's argument, where it's written: the one that names its parameter, as constructor arguments can, out of
    // their order, or else the one at its position; or the attribute.
    private static Location ArgumentLocation(AttributeData attribute, int index, string? parameter, CancellationToken cancellationToken) =>
        attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken) switch
        {
            AttributeSyntax { ArgumentList.Arguments: { } arguments } syntax =>
                (arguments.FirstOrDefault(argument => parameter is not null && argument.NameColon?.Name.Identifier.ValueText == parameter)
                    ?? (arguments.Count > index ? arguments[index] : null))?.Expression.GetLocation()
                ?? syntax.GetLocation(),
            { } syntax => syntax.GetLocation(),
            null => Location.None,
        };

    private static bool Same(ISymbol? symbol, ISymbol? other) => other is not null && SymbolEqualityComparer.Default.Equals(symbol, other);

    private enum NameKind
    {
        None,
        EventType,
        DefinedEventType,
        Prefix,
        EventTypeOrPrefix,
        AgentType,
        ScheduleName,
        Cron,
    }

    // The Oagents types whose names the analyzer reads, those the compilation has.
    private sealed class Symbols(Compilation compilation)
    {
        public INamedTypeSymbol? EventTypeAttribute { get; } = compilation.GetTypeByMetadataName("Oagents.EventTypeAttribute");

        public INamedTypeSymbol? AgentAttribute { get; } = compilation.GetTypeByMetadataName("Oagents.AgentAttribute");

        public INamedTypeSymbol? SubscribeAttribute { get; } = compilation.GetTypeByMetadataName("Oagents.SubscribeAttribute");

        public INamedTypeSymbol? ScheduleAttribute { get; } = compilation.GetTypeByMetadataName("Oagents.ScheduleAttribute");

        public INamedTypeSymbol? AgentSchedules { get; } = compilation.GetTypeByMetadataName("Oagents.AgentSchedules");

        public INamedTypeSymbol? Subscription { get; } = compilation.GetTypeByMetadataName("Oagents.Subscription");

        public INamedTypeSymbol? OagentsOptions { get; } = compilation.GetTypeByMetadataName("Oagents.Hosting.OagentsOptions");

        public INamedTypeSymbol? AgentId { get; } = compilation.GetTypeByMetadataName("Oagents.AgentId");

        public INamedTypeSymbol? TopicId { get; } = compilation.GetTypeByMetadataName("Oagents.TopicId");

        public INamedTypeSymbol? AgentClient { get; } = compilation.GetTypeByMetadataName("Oagents.IAgentClient");
    }
}
