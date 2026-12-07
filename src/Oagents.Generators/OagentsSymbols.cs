using Microsoft.CodeAnalysis;

namespace Oagents.Generators;

/// <summary>The Oagents types that a compilation uses, and what the generator reads from symbols with them.</summary>
internal sealed class OagentsSymbols
{
    private readonly INamedTypeSymbol _agent;
    private readonly INamedTypeSymbol _agentAttribute;
    private readonly INamedTypeSymbol _eventTypeAttribute;
    private readonly INamedTypeSymbol _handle;
    private readonly INamedTypeSymbol _handleRequest;
    private readonly INamedTypeSymbol _interleaveAttribute;
    private readonly INamedTypeSymbol _agentEvent;
    private readonly INamedTypeSymbol _upcastFrom;
    private readonly INamedTypeSymbol _agentState;

    private OagentsSymbols(
        INamedTypeSymbol agent,
        INamedTypeSymbol agentAttribute,
        INamedTypeSymbol eventTypeAttribute,
        INamedTypeSymbol handle,
        INamedTypeSymbol handleRequest,
        INamedTypeSymbol interleaveAttribute,
        INamedTypeSymbol agentEvent,
        INamedTypeSymbol upcastFrom,
        INamedTypeSymbol agentState)
    {
        _agent = agent;
        _agentAttribute = agentAttribute;
        _eventTypeAttribute = eventTypeAttribute;
        _handle = handle;
        _handleRequest = handleRequest;
        _interleaveAttribute = interleaveAttribute;
        _agentEvent = agentEvent;
        _upcastFrom = upcastFrom;
        _agentState = agentState;
    }

    /// <summary>Gets the compilation's Oagents types, or <see langword="null"/> if it doesn't reference the runtime.</summary>
    public static OagentsSymbols? From(Compilation compilation) =>
        compilation.GetTypeByMetadataName("Oagents.Agent") is { } agent
        && compilation.GetTypeByMetadataName("Oagents.AgentAttribute") is { } agentAttribute
        && compilation.GetTypeByMetadataName("Oagents.EventTypeAttribute") is { } eventTypeAttribute
        && compilation.GetTypeByMetadataName("Oagents.IHandle`1") is { } handle
        && compilation.GetTypeByMetadataName("Oagents.IHandleRequest`2") is { } handleRequest
        && compilation.GetTypeByMetadataName("Oagents.InterleaveAttribute") is { } interleaveAttribute
        && compilation.GetTypeByMetadataName("Oagents.AgentEvent") is { } agentEvent
        && compilation.GetTypeByMetadataName("Oagents.IUpcastFrom`2") is { } upcastFrom
        && compilation.GetTypeByMetadataName("Oagents.AgentState") is { } agentState
            ? new OagentsSymbols(agent, agentAttribute, eventTypeAttribute, handle, handleRequest, interleaveAttribute, agentEvent, upcastFrom, agentState)
            : null;

    /// <summary>Whether a type is an agent class that Orleans can activate: a concrete class that derives from <c>Agent</c>.</summary>
    public bool IsAgentClass(INamedTypeSymbol type) => type is { TypeKind: TypeKind.Class, IsAbstract: false } && DerivesFromAgent(type);

    /// <summary>
    /// Gets the kind of state that a method declares, if it's one of <c>AgentState</c>'s: <c>Value</c>, <c>Dictionary</c>,
    /// <c>List</c>, <c>Queue</c>, <c>Set</c> or <c>Log</c>, as <c>Oagents.StateKind</c> names them.
    /// </summary>
    public string? StateKindOf(IMethodSymbol method) =>
        SymbolEqualityComparer.Default.Equals(method.ContainingType, _agentState)
            ? method.Name switch
            {
                "GetOrAddValue" => "Value",
                "GetOrAddDictionary" => "Dictionary",
                "GetOrAddList" => "List",
                "GetOrAddQueue" => "Queue",
                "GetOrAddSet" => "Set",
                "GetOrAddLog" => "Log",
                _ => null,
            }
            : null;

    /// <summary>Whether a class is <c>Agent</c> itself.</summary>
    public bool IsAgentBase(INamedTypeSymbol type) => SymbolEqualityComparer.Default.Equals(type, _agent);

    /// <summary>Whether a class derives from <c>Agent</c>, abstract or not.</summary>
    public bool DerivesFromAgent(INamedTypeSymbol type)
    {
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(baseType, _agent))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gets a class's <c>[Agent]</c>, if it has one.</summary>
    public AttributeData? AgentAttributeOf(INamedTypeSymbol type) =>
        type.GetAttributes().FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _agentAttribute));

    /// <summary>Gets the agent type that a class's <c>[Agent]</c> names.</summary>
    public string? AgentType(INamedTypeSymbol type) => Argument(type, _agentAttribute);

    /// <summary>Gets the event type name that a payload type's <c>[EventType]</c> names.</summary>
    public string? EventType(ITypeSymbol type) => Argument(type, _eventTypeAttribute);

    /// <summary>Gets the JSON context that a payload type's <c>[EventType]</c> names for its contract, if any.</summary>
    public ITypeSymbol? EventTypeContext(ITypeSymbol type) =>
        type.GetAttributes().FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _eventTypeAttribute)) is { } attribute
            ? Names.Named(attribute, "JsonContext") as ITypeSymbol
            : null;

    /// <summary>Whether a type is the envelope, <c>AgentEvent</c>, which an agent handles for any event.</summary>
    public bool IsEnvelope(ITypeSymbol type) => SymbolEqualityComparer.Default.Equals(type, _agentEvent);

    /// <summary>Gets the payload types of an agent's handlers: each <c>IHandle&lt;T&gt;</c>'s, but the envelope.</summary>
    public IEnumerable<INamedTypeSymbol> HandledPayloads(INamedTypeSymbol agent) =>
        HandlerPayloads(agent).OfType<INamedTypeSymbol>().Where(payload => !IsEnvelope(payload));

    /// <summary>Gets the type arguments of every <c>IHandle&lt;T&gt;</c> that an agent implements, the envelope's included.</summary>
    public IEnumerable<ITypeSymbol> HandlerPayloads(INamedTypeSymbol agent) =>
        agent.AllInterfaces
            .Where(contract => SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, _handle))
            .Select(contract => contract.TypeArguments[0]);

    /// <summary>
    /// Gets the upcasts that lead to payload types, through the earlier versions that each upcasts from: each
    /// <c>IUpcastFrom&lt;TPrevious, TSelf&gt;</c> that a payload type implements for itself, and those of its earlier
    /// versions, once each.
    /// </summary>
    public IEnumerable<(INamedTypeSymbol Previous, INamedTypeSymbol Next)> Upcasts(IEnumerable<INamedTypeSymbol> payloads)
    {
        var visited = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<INamedTypeSymbol>(payloads);
        while (pending.Count > 0)
        {
            var next = pending.Dequeue();
            if (!visited.Add(next))
            {
                continue;
            }

            foreach (var contract in next.AllInterfaces)
            {
                // TSelf is the payload type itself: an interface implemented for another type is that type's upcaster.
                if (SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, _upcastFrom)
                    && SymbolEqualityComparer.Default.Equals(contract.TypeArguments[1], next)
                    && contract.TypeArguments[0] is INamedTypeSymbol { TypeKind: not TypeKind.Error } previous)
                {
                    yield return (previous, next);
                    pending.Enqueue(previous);
                }
            }
        }
    }

    /// <summary>
    /// Gets the payload type whose <c>IHandle&lt;T&gt;.HandleAsync</c> a method of an agent class implements, if any: itself,
    /// or by overriding the method that does, such as an abstract handler.
    /// </summary>
    public ITypeSymbol? PayloadOf(INamedTypeSymbol agent, IMethodSymbol method) => ImplementedBy(agent, method, _handle)?.TypeArguments[0];

    /// <summary>
    /// Gets the requests an agent answers: each <c>IHandleRequest&lt;TRequest, TResponse&gt;</c>'s type arguments, and the
    /// method that implements its <c>HandleAsync</c>, if Roslyn finds one.
    /// </summary>
    public IEnumerable<(ITypeSymbol Request, ITypeSymbol Response, IMethodSymbol? Implementation)> Requests(INamedTypeSymbol agent) =>
        agent.AllInterfaces
            .Where(contract => SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, _handleRequest))
            .Select(contract => (
                contract.TypeArguments[0],
                contract.TypeArguments[1],
                (IMethodSymbol?)contract.GetMembers("HandleAsync").Select(agent.FindImplementationForInterfaceMember).OfType<IMethodSymbol>().FirstOrDefault()));

    /// <summary>
    /// Gets the request type whose <c>IHandleRequest&lt;TRequest, TResponse&gt;.HandleAsync</c> a method of an agent class
    /// implements, if any: itself, or by overriding the method that does.
    /// </summary>
    public ITypeSymbol? RequestOf(INamedTypeSymbol agent, IMethodSymbol method) => ImplementedBy(agent, method, _handleRequest)?.TypeArguments[0];

    /// <summary>Gets a method's <c>[Interleave]</c>, if it has one.</summary>
    public AttributeData? InterleaveAttributeOf(IMethodSymbol method) =>
        method.GetAttributes().FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _interleaveAttribute));

    /// <summary>
    /// Whether an agent answers a request while it handles an event: the method that implements the request's
    /// <c>HandleAsync</c>, or one of the agent's that overrides it, has <c>[Interleave]</c>.
    /// </summary>
    public bool Interleaves(INamedTypeSymbol agent, IMethodSymbol implementation)
    {
        for (var type = agent; type is not null; type = type.BaseType)
        {
            foreach (var method in type.GetMembers(implementation.Name).OfType<IMethodSymbol>())
            {
                if (InterleaveAttributeOf(method) is not null && Overrides(method, implementation))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // The interface of a generic definition, such as IHandle<T>, whose HandleAsync a method of an agent class implements.
    private static INamedTypeSymbol? ImplementedBy(INamedTypeSymbol agent, IMethodSymbol method, INamedTypeSymbol definition)
    {
        foreach (var contract in agent.AllInterfaces.Where(contract => SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, definition)))
        {
            foreach (var member in contract.GetMembers("HandleAsync"))
            {
                // Roslyn finds the method that implements the interface, such as an abstract one, rather than the override that runs.
                if (agent.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation && Overrides(method, implementation))
                {
                    return contract;
                }
            }
        }

        return null;
    }

    // Whether a method is another, or overrides it.
    private static bool Overrides(IMethodSymbol method, IMethodSymbol other)
    {
        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(current, other))
            {
                return true;
            }
        }

        return false;
    }

    private static string? Argument(ISymbol symbol, INamedTypeSymbol attributeClass) =>
        symbol.GetAttributes().FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeClass)) is { } attribute
            ? Names.Argument(attribute) as string
            : null;
}

/// <summary>How the generator names types: for code, and for messages.</summary>
internal static class Names
{
    // Without nullable reference annotations, as the fully qualified format is, and with tuples as the ValueTuples they are.
    private static readonly SymbolDisplayFormat KeyFormat = SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.ExpandValueTuple);

    public static string Code(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    /// <summary>
    /// Gets what identifies a type at run time: types that differ only in nullable reference annotations or tuple element
    /// names, such as <c>string</c> and <c>string?</c>, are one.
    /// </summary>
    public static string Key(ITypeSymbol type) => type.ToDisplayString(KeyFormat);

    public static string Display(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    /// <summary>Gets the value of an attribute's one constructor argument, if it has one that isn't an array.</summary>
    /// <remarks>An array's value is in <see cref="TypedConstant.Values"/>: reading its <see cref="TypedConstant.Value"/> throws.</remarks>
    public static object? Argument(AttributeData attribute) =>
        attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Kind != TypedConstantKind.Array
            ? attribute.ConstructorArguments[0].Value
            : null;

    /// <summary>Gets the value of an attribute's named argument, if it sets it to one that isn't an array.</summary>
    public static object? Named(AttributeData attribute, string name)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == name)
            {
                return argument.Value.Kind == TypedConstantKind.Array ? null : argument.Value.Value;
            }
        }

        return null;
    }

    /// <summary>Whether a type, or a type it's nested in, is generic.</summary>
    public static bool IsGeneric(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsGenericType)
            {
                return true;
            }
        }

        return false;
    }
}
