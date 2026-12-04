using Microsoft.CodeAnalysis;

namespace Oagents.Generators;

/// <summary>The Oagents types that a compilation uses, and what the generator reads from symbols with them.</summary>
internal sealed class OagentsSymbols
{
    private readonly INamedTypeSymbol _agent;
    private readonly INamedTypeSymbol _agentAttribute;
    private readonly INamedTypeSymbol _eventTypeAttribute;
    private readonly INamedTypeSymbol _handle;
    private readonly INamedTypeSymbol _agentEvent;

    private OagentsSymbols(INamedTypeSymbol agent, INamedTypeSymbol agentAttribute, INamedTypeSymbol eventTypeAttribute, INamedTypeSymbol handle, INamedTypeSymbol agentEvent)
    {
        _agent = agent;
        _agentAttribute = agentAttribute;
        _eventTypeAttribute = eventTypeAttribute;
        _handle = handle;
        _agentEvent = agentEvent;
    }

    /// <summary>Gets the compilation's Oagents types, or <see langword="null"/> if it doesn't reference the runtime.</summary>
    public static OagentsSymbols? From(Compilation compilation) =>
        compilation.GetTypeByMetadataName("Oagents.Agent") is { } agent
        && compilation.GetTypeByMetadataName("Oagents.AgentAttribute") is { } agentAttribute
        && compilation.GetTypeByMetadataName("Oagents.EventTypeAttribute") is { } eventTypeAttribute
        && compilation.GetTypeByMetadataName("Oagents.IHandle`1") is { } handle
        && compilation.GetTypeByMetadataName("Oagents.AgentEvent") is { } agentEvent
            ? new OagentsSymbols(agent, agentAttribute, eventTypeAttribute, handle, agentEvent)
            : null;

    /// <summary>Whether a type is an agent class that Orleans can activate: a concrete class that derives from <c>Agent</c>.</summary>
    public bool IsAgentClass(INamedTypeSymbol type) => type is { TypeKind: TypeKind.Class, IsAbstract: false } && DerivesFromAgent(type);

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
    /// Gets the payload type whose <c>IHandle&lt;T&gt;.HandleAsync</c> a method of an agent class implements, if any: itself,
    /// or by overriding the method that does, such as an abstract handler.
    /// </summary>
    public ITypeSymbol? PayloadOf(INamedTypeSymbol agent, IMethodSymbol method)
    {
        foreach (var contract in agent.AllInterfaces.Where(contract => SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, _handle)))
        {
            foreach (var member in contract.GetMembers("HandleAsync"))
            {
                // Roslyn finds the method that implements the interface, such as an abstract one, rather than the override that runs.
                var implementation = agent.FindImplementationForInterfaceMember(member);
                for (var current = method; current is not null; current = current.OverriddenMethod)
                {
                    if (SymbolEqualityComparer.Default.Equals(implementation, current))
                    {
                        return contract.TypeArguments[0];
                    }
                }
            }
        }

        return null;
    }

    private static string? Argument(ISymbol symbol, INamedTypeSymbol attributeClass) =>
        symbol.GetAttributes().FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeClass)) is { } attribute
            ? Names.Argument(attribute) as string
            : null;
}

/// <summary>How the generator names types: for code, and for messages.</summary>
internal static class Names
{
    public static string Code(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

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
