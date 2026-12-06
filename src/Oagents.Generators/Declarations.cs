using Microsoft.CodeAnalysis;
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
                .ToEquatableArray());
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
