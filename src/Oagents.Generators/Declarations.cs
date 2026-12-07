using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Oagents.Generators;

/// <summary>Reads the declarations that the generator registers, one at a time, into its models.</summary>
internal static class Declarations
{
    /// <summary>Reads a payload type with <c>[EventType]</c>.</summary>
    public static DeclaredEventType? EventType(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not INamedTypeSymbol type)
        {
            return null;
        }

        var attribute = context.Attributes[0];
        var eventType = Names.Argument(attribute) as string;
        var jsonContext = Names.Named(attribute, "JsonContext") is ITypeSymbol named ? Names.Code(named) : null;
        var location = LocationInfo.From(attribute, context.TargetNode, cancellationToken);
        var compilation = context.SemanticModel.Compilation;
        var reason = type switch
        {
            { IsStatic: true } => "it's static",
            { IsAbstract: true } => "it's abstract",
            _ when Names.IsGeneric(type) => "it's generic",
            _ when !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly) => "it's nested where its assembly's registrations can't reach it",
            _ => null,
        };

        return new DeclaredEventType(
            Names.Code(type),
            Names.Display(type),
            eventType,
            jsonContext,
            location,
            reason is null ? null : DiagnosticInfo.Create(Descriptors.UnregistrablePayload, location, Names.Display(type), eventType ?? string.Empty, reason));
    }

    /// <summary>Reads a JSON context that the compilation's registrations can use: the types it lists on one declaration.</summary>
    public static JsonContextDeclaration? JsonContext(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var compilation = context.SemanticModel.Compilation;
        if (context.TargetSymbol is not INamedTypeSymbol type
            || !JsonContracts.IsContext(type)
            || !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
        {
            return null;
        }

        return new JsonContextDeclaration(Names.Code(type), JsonContracts.Listed(context.Attributes).Select(Names.Key).ToEquatableArray());
    }

    /// <summary>
    /// Reads an agent class: its agent type, the payloads with <c>[EventType]</c> it handles or answers from other assemblies,
    /// and the requests it answers.
    /// </summary>
    public static AgentDeclaration? Agent(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var compilation = context.SemanticModel.Compilation;
        if (context.TargetSymbol is not INamedTypeSymbol type
            || OagentsSymbols.From(compilation) is not { } oagents
            || !oagents.IsAgentClass(type)
            || oagents.AgentType(type) is not { } agentType)
        {
            return null;
        }

        // An envelope isn't a request, and what doesn't compile, or can't be named where the registrations are, isn't registered.
        var answered = oagents.Requests(type)
            .Where(request =>
                request.Request is INamedTypeSymbol { TypeKind: not TypeKind.Error }
                && request.Response.TypeKind is not (TypeKind.Error or TypeKind.TypeParameter)
                && !oagents.IsEnvelope(request.Request))
            .ToList();

        // The earlier versions that the payloads it handles upcast from, which its events can be of too.
        var upcasts = oagents.Upcasts(oagents.HandledPayloads(type).Where(payload => payload.TypeKind != TypeKind.Error)).ToList();

        var handled = new List<HandledPayload>();
        foreach (var payload in oagents.HandledPayloads(type)
            .Concat(answered.Select(request => (INamedTypeSymbol)request.Request))
            .Concat(upcasts.Select(upcast => upcast.Previous))
            .Distinct(SymbolEqualityComparer.Default)
            .OfType<INamedTypeSymbol>())
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The compilation's own payloads are registered from their [EventType], with its own JSON contexts.
            if (!SymbolEqualityComparer.Default.Equals(payload.ContainingAssembly, compilation.Assembly) && oagents.EventType(payload) is { } eventType)
            {
                var named = oagents.EventTypeContext(payload) is { } jsonContext ? Names.Code(jsonContext) : null;
                var contexts = JsonContracts.InAssemblyOf(payload, compilation).Where(context => named is null || context == named).ToEquatableArray();
                handled.Add(new HandledPayload(Names.Code(payload), Names.Display(payload), eventType, contexts));
            }
        }

        var requests = new List<AnsweredRequest>();
        foreach (var (request, response, implementation) in answered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            requests.Add(new AnsweredRequest(
                Names.Code(request),
                Names.Display(request),
                oagents.EventType(request),
                oagents.EventTypeContext(request) is { } named ? Names.Code(named) : null,
                Names.Code(response),
                Names.Key(response),
                Names.Display(response),
                ResponseContracts((INamedTypeSymbol)request, response, compilation),
                implementation is not null && oagents.Interleaves(type, implementation)));
        }

        var location = context.TargetNode is ClassDeclarationSyntax declaration ? declaration.Identifier.GetLocation() : context.TargetNode.GetLocation();
        var (states, problems) = States(type, oagents, context.SemanticModel, cancellationToken);
        return new AgentDeclaration(
            agentType,
            Names.Code(type),
            Names.Display(type),
            LocationInfo.From(location),
            handled.OrderBy(payload => payload.Type, StringComparer.Ordinal).ToEquatableArray(),
            requests.OrderBy(request => request.Request, StringComparer.Ordinal).ThenBy(request => request.Response, StringComparer.Ordinal).ToEquatableArray(),
            upcasts
                .Select(upcast => new UpcastDeclaration(
                    Names.Code(upcast.Previous),
                    Names.Display(upcast.Previous),
                    oagents.EventType(upcast.Previous),
                    Names.Code(upcast.Next),
                    Names.Display(upcast.Next)))
                .OrderBy(upcast => upcast.Previous, StringComparer.Ordinal)
                .ThenBy(upcast => upcast.Next, StringComparer.Ordinal)
                .ToEquatableArray(),
            states,
            problems);
    }

    /// <summary>Reads the <c>[Subscribe]</c>s of an agent class or handler: their subscriptions, or why they make none.</summary>
    public static SubscriptionDeclarations Subscriptions(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var compilation = context.SemanticModel.Compilation;
        var oagents = OagentsSymbols.From(compilation);
        var (agent, handler) = context.TargetSymbol switch
        {
            INamedTypeSymbol type => (type, null),
            IMethodSymbol method => (method.ContainingType, method),
            _ => ((INamedTypeSymbol?)null, (IMethodSymbol?)null),
        };

        var agentType = oagents is not null && agent is not null && oagents.IsAgentClass(agent) ? oagents.AgentType(agent) : null;
        var payload = agentType is not null && handler is not null ? oagents!.PayloadOf(agent!, handler) : null;
        var placed = agentType is not null && (handler is null || payload is not null);

        var subscriptions = new List<SubscriptionModel>();
        var diagnostics = new List<DiagnosticInfo>();
        foreach (var attribute in context.Attributes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = LocationInfo.From(attribute, context.TargetNode, cancellationToken);
            var target = Names.Display(context.TargetSymbol);
            if (!placed)
            {
                diagnostics.Add(DiagnosticInfo.Create(Descriptors.MisplacedSubscription, location, target));
                continue;
            }

            var eventType = Names.Argument(attribute) as string;
            var prefix = Names.Named(attribute, "Prefix") is true;
            var key = Names.Named(attribute, "Key") as string;
            var tenant = Names.Named(attribute, "Tenant") as string;
            var problem = (handler, eventType, prefix) switch
            {
                (null, null, _) => "on an agent class, it takes an event type, or with Prefix = true a prefix",
                (not null, not null, _) or (not null, _, true) => "on a handler, it subscribes to the event type of the handler's payload, so it takes no event type or prefix",
                (not null, _, _) when oagents!.IsEnvelope(payload!) => "the handler takes any event, as an AgentEvent: subscribe its agent class to event types or a prefix instead",
                (not null, _, _) when oagents!.EventType(payload!) is null => $"the handler's payload, '{Names.Display(payload!)}', has no [EventType] that names its event type",
                _ when prefix && key is not null => "a prefix subscription routes each event to the agent whose key is the event's subject, so it takes no Key",
                _ => null,
            };

            if (problem is not null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Descriptors.UnnamedEvents, location, target, problem));
                continue;
            }

            subscriptions.Add(new SubscriptionModel(
                prefix ? "Prefix" : key is null ? "Type" : "Fixed",
                eventType ?? oagents!.EventType(payload!)!,
                agentType!,
                key,
                tenant));
        }

        return new SubscriptionDeclarations(subscriptions.ToEquatableArray(), diagnostics.ToEquatableArray());
    }

    /// <summary>Reads the <c>[Schedule]</c>s of an agent class: its schedules, or why they declare none.</summary>
    /// <remarks>The analyzer reports a name or an expression that the runtime refuses (OAG0027, OAG0028).</remarks>
    public static ScheduleDeclarations Schedules(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var oagents = OagentsSymbols.From(context.SemanticModel.Compilation);
        var agentType = oagents is not null && context.TargetSymbol is INamedTypeSymbol type && oagents.IsAgentClass(type) ? oagents.AgentType(type) : null;

        var schedules = new List<ScheduleModel>();
        var diagnostics = new List<DiagnosticInfo>();
        foreach (var attribute in context.Attributes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = LocationInfo.From(attribute, context.TargetNode, cancellationToken);
            if (agentType is null)
            {
                diagnostics.Add(DiagnosticInfo.Create(Descriptors.MisplacedSchedule, location, Names.Display(context.TargetSymbol)));
                continue;
            }

            var arguments = attribute.ConstructorArguments;
            if (arguments.Length == 2
                && arguments[0] is { Kind: TypedConstantKind.Primitive, Value: string name }
                && arguments[1] is { Kind: TypedConstantKind.Primitive, Value: string cron })
            {
                schedules.Add(new ScheduleModel(agentType, name, cron, Names.Named(attribute, "TimeZone") as string, location));
            }
        }

        return new ScheduleDeclarations(schedules.ToEquatableArray(), diagnostics.ToEquatableArray());
    }

    /// <summary>
    /// Reads the state that an agent class declares with <c>AgentState</c>'s <c>GetOrAdd</c> methods, in its own members and
    /// its base classes' in the compilation, with the type arguments that it gives them: each piece of state by its constant
    /// name, and what the generator can't record, which it reports.
    /// </summary>
    /// <remarks>
    /// Nested types' members aren't the agent's. A name that the runtime refuses, such as a reserved one, fails the agent's
    /// construction, and isn't recorded.
    /// </remarks>
    private static (EquatableArray<StateDeclaration> States, EquatableArray<DiagnosticInfo> Problems) States(
        INamedTypeSymbol agent,
        OagentsSymbols oagents,
        SemanticModel own,
        CancellationToken cancellationToken)
    {
        var compilation = own.Compilation;
        var declared = new Dictionary<string, (StateDeclaration State, string Identity, string Description)>(StringComparer.Ordinal);
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        var problems = new List<DiagnosticInfo>();
        void Report(LocationInfo? location, string reason) => problems.Add(DiagnosticInfo.Create(Descriptors.UnrecordedState, location, Names.Display(agent), reason));

        for (var current = agent; current is not null && !oagents.IsAgentBase(current); current = current.BaseType)
        {
            var typeArguments = TypeArguments(current);
            foreach (var reference in current.OriginalDefinition.DeclaringSyntaxReferences)
            {
                var declaration = reference.GetSyntax(cancellationToken);
                var model = declaration.SyntaxTree == own.SyntaxTree ? own : compilation.GetSemanticModel(declaration.SyntaxTree);
                foreach (var invocation in declaration
                    .DescendantNodes(node => node == declaration || node is not (BaseTypeDeclarationSyntax or DelegateDeclarationSyntax))
                    .OfType<InvocationExpressionSyntax>()
                    .Where(IsGetOrAdd))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method || oagents.StateKindOf(method) is not { } kind)
                    {
                        continue;
                    }

                    var location = LocationInfo.From(invocation.GetLocation());
                    var argument = invocation.ArgumentList.Arguments.Count == 1 ? invocation.ArgumentList.Arguments[0].Expression : null;
                    if (argument is null || model.GetConstantValue(argument, cancellationToken) is not { HasValue: true, Value: string name })
                    {
                        Report(location, "its name isn't a constant");
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith("orleans.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("oagents.", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var types = method.TypeArguments.Select(typeArgument => Substitute(typeArgument, typeArguments, compilation)).ToList();
                    if (types.Any(Contains(static part => part.TypeKind == TypeKind.Error)))
                    {
                        continue;
                    }

                    if (types.FirstOrDefault(Contains(static part => part is ITypeParameterSymbol)) is { } open)
                    {
                        Report(location, $"'{name}' holds '{Names.Display(open)}', which depends on a type parameter");
                        continue;
                    }

                    // The registrations are in a file and a class of their own, whose typeof can't name a file's own type, or one
                    // that only its class can see, and fails on one that's obsolete as an error: they allow the obsolete otherwise.
                    var unnameable = Contains(static part => part.TypeKind == TypeKind.Dynamic || part is INamedTypeSymbol { IsFileLocal: true } || IsObsoleteAsError(part));
                    if (types.FirstOrDefault(held => unnameable(held) || !compilation.IsSymbolAccessibleWithin(held, compilation.Assembly)) is { } hidden)
                    {
                        Report(location, $"'{name}' holds '{Names.Display(hidden)}', which the registrations, a class of their own, can't name");
                        continue;
                    }

                    var (key, value) = kind == "Dictionary" ? (types[0], types[1]) : (null, types[0]);
                    var state = new StateDeclaration(name, kind, Names.Code(value), key is null ? null : Names.Code(key), SuppressedBy(types));
                    var identity = $"{kind} {(key is null ? string.Empty : Names.Key(key))} {Names.Key(value)}";
                    var description = key is null ? $"a {KindName(kind)} of '{Names.Display(value)}'" : $"a dictionary of '{Names.Display(key)}' to '{Names.Display(value)}'";
                    if (!declared.TryGetValue(name, out var first))
                    {
                        declared.Add(name, (state, identity, description));
                    }
                    else if (first.Identity != identity && conflicted.Add(name))
                    {
                        Report(location, $"'{name}' is declared as {first.Description}, and as {description}, while a piece of state has one kind and one type");
                    }
                }
            }
        }

        return (
            declared.Values.Select(entry => entry.State).Where(state => !conflicted.Contains(state.Name)).OrderBy(state => state.Name, StringComparer.Ordinal).ToEquatableArray(),
            problems.ToEquatableArray());

        static bool IsGetOrAdd(InvocationExpressionSyntax invocation) =>
            invocation.Expression switch
            {
                MemberAccessExpressionSyntax { Name: GenericNameSyntax name } => name.Identifier.ValueText,
                MemberBindingExpressionSyntax { Name: GenericNameSyntax name } => name.Identifier.ValueText,
                GenericNameSyntax name => name.Identifier.ValueText,
                _ => null,
            } is { } method && method.StartsWith("GetOrAdd", StringComparison.Ordinal);

        static string KindName(string kind) => kind switch
        {
            "Value" => "value",
            "List" => "list",
            "Queue" => "queue",
            "Set" => "set",
            _ => "log",
        };

        static bool IsObsoleteAsError(ITypeSymbol type) =>
            type.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute"
                && attribute.ConstructorArguments.Length == 2
                && attribute.ConstructorArguments[1].Value is true);
    }

    // The diagnostics that naming types raises, which the registrations suppress, as the agent class does where it names them:
    // obsolete types' with an id of their own, and experimental ones', of the types, the types they're made of and nested in,
    // and their assemblies and modules. An obsolete type's without an id, CS0612 and CS0618, the registrations always suppress.
    private static EquatableArray<string> SuppressedBy(IEnumerable<ITypeSymbol> types)
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            Visit(type);
        }

        return ids.ToEquatableArray();

        void Visit(ITypeSymbol part)
        {
            switch (part)
            {
                case IArrayTypeSymbol array:
                    Visit(array.ElementType);
                    break;
                case INamedTypeSymbol named:
                    foreach (var typeArgument in named.TypeArguments)
                    {
                        Visit(typeArgument);
                    }

                    Collect(named.GetAttributes());
                    if (named.ContainingType is { } containing)
                    {
                        Visit(containing);
                    }
                    else
                    {
                        Collect(named.ContainingAssembly?.GetAttributes() ?? []);
                        Collect(named.ContainingModule?.GetAttributes() ?? []);
                    }

                    break;
            }
        }

        void Collect(IEnumerable<AttributeData> attributes)
        {
            foreach (var attribute in attributes)
            {
                var id = attribute.AttributeClass?.ToDisplayString() switch
                {
                    "System.ObsoleteAttribute" => Names.Named(attribute, "DiagnosticId") as string,
                    "System.Diagnostics.CodeAnalysis.ExperimentalAttribute" => Names.Argument(attribute) as string,
                    _ => null,
                };

                if (id is not null && SyntaxFacts.IsValidIdentifier(id))
                {
                    ids.Add(id);
                }
            }
        }
    }

    // The type arguments that a class, as its agent class derives from it, gives its own type parameters and its containing types'.
    private static Dictionary<ITypeParameterSymbol, ITypeSymbol> TypeArguments(INamedTypeSymbol type)
    {
        var arguments = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
        for (var current = type; current is not null; current = current.ContainingType)
        {
            for (var index = 0; index < current.TypeArguments.Length; index++)
            {
                arguments[current.OriginalDefinition.TypeParameters[index]] = current.TypeArguments[index];
            }
        }

        return arguments;
    }

    // A type as the agent class sees it, with its base class's type parameters replaced by the agent class's type arguments.
    private static ITypeSymbol Substitute(ITypeSymbol type, Dictionary<ITypeParameterSymbol, ITypeSymbol> arguments, Compilation compilation)
    {
        if (arguments.Count == 0)
        {
            return type;
        }

        switch (type)
        {
            case ITypeParameterSymbol parameter:
                return arguments.TryGetValue(parameter, out var argument) ? argument : parameter;
            case IArrayTypeSymbol array:
                return compilation.CreateArrayTypeSymbol(Substitute(array.ElementType, arguments, compilation), array.Rank);
            case INamedTypeSymbol { ContainingType.IsGenericType: true } nested:
                // A type nested in a generic one, such as a base class's own record: the same type, in the substituted one.
                var outer = (INamedTypeSymbol)Substitute(nested.ContainingType, arguments, compilation);
                var member = outer.GetTypeMembers(nested.Name, nested.Arity).FirstOrDefault();
                return member is null
                    ? nested
                    : nested.Arity == 0 ? member : member.Construct([.. nested.TypeArguments.Select(typeArgument => Substitute(typeArgument, arguments, compilation))]);
            case INamedTypeSymbol { TypeArguments.Length: > 0 } named:
                var substituted = named.TypeArguments.Select(typeArgument => Substitute(typeArgument, arguments, compilation)).ToArray();
                return substituted.SequenceEqual(named.TypeArguments, SymbolEqualityComparer.Default) ? named : named.OriginalDefinition.Construct(substituted);
            default:
                return type;
        }
    }

    // Whether a type, or one that it's made of, such as an array's element or a type argument, is of a kind.
    private static Func<ITypeSymbol, bool> Contains(Func<ITypeSymbol, bool> kind)
    {
        return Check;

        bool Check(ITypeSymbol type) => kind(type) || type switch
        {
            IArrayTypeSymbol array => Check(array.ElementType),
            INamedTypeSymbol named => named.TypeArguments.Any(Check) || (named.ContainingType is { } containing && Check(containing)),
            _ => false,
        };
    }

    /// <summary>
    /// Gets where a response's JSON contract can come from, in order: the contexts of its own assembly, an array's element's,
    /// then the request's, for a response of the framework's such as <c>string</c> or a list; and those of each that list
    /// the request. A response that the registrations can't name has none.
    /// </summary>
    private static EquatableArray<ContractSource> ResponseContracts(INamedTypeSymbol request, ITypeSymbol response, Compilation compilation)
    {
        if (!compilation.IsSymbolAccessibleWithin(response, compilation.Assembly))
        {
            return EquatableArray<ContractSource>.Empty;
        }

        var sources = new List<ContractSource>();
        var own = OwnAssembly(response);
        foreach (var assembly in new[] { own, request.ContainingAssembly }.Distinct(SymbolEqualityComparer.Default).OfType<IAssemblySymbol>())
        {
            sources.Add(SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly)
                ? new ContractSource(Local: true, EquatableArray<string>.Empty, EquatableArray<string>.Empty)
                : new ContractSource(Local: false, JsonContracts.InAssembly(assembly, response, compilation), JsonContracts.InAssembly(assembly, request, compilation)));
        }

        return sources.ToEquatableArray();

        static IAssemblySymbol? OwnAssembly(ITypeSymbol type) => type is IArrayTypeSymbol array ? OwnAssembly(array.ElementType) : type.ContainingAssembly;
    }
}
