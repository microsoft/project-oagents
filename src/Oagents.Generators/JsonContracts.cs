using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Oagents.Generators;

/// <summary>
/// Finds payloads' JSON contracts: the JSON contexts, classes that derive from <c>JsonSerializerContext</c>, that list them
/// with <c>[JsonSerializable]</c>.
/// </summary>
internal static class JsonContracts
{
    // The contexts of each referenced assembly, found once: the compiler shares a reference's symbols between compilations
    // while the reference stays the same.
    private static readonly ConditionalWeakTable<IAssemblySymbol, AssemblyContexts> s_referenced = new();

    /// <summary>Whether a class is a JSON context.</summary>
    public static bool IsContext(INamedTypeSymbol type)
    {
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (baseType is { Name: "JsonSerializerContext", ContainingNamespace: { Name: "Serialization", ContainingNamespace: { Name: "Json", ContainingNamespace: { Name: "Text", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } } })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Gets the types that some of a context's <c>[JsonSerializable]</c> attributes list.</summary>
    public static IEnumerable<ITypeSymbol> Listed(IEnumerable<AttributeData> attributes) =>
        attributes
            .Where(attribute => attribute.AttributeClass is { Name: "JsonSerializableAttribute", ContainingNamespace: { Name: "Serialization", ContainingNamespace: { Name: "Json", ContainingNamespace: { Name: "Text", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } } })
            .Select(attribute => Names.Argument(attribute) as ITypeSymbol)
            .OfType<ITypeSymbol>();

    /// <summary>Gets the contexts of a referenced payload's own assembly that list it, and that the compilation can use.</summary>
    public static EquatableArray<string> InAssemblyOf(INamedTypeSymbol payload, Compilation compilation) => InAssembly(payload.ContainingAssembly, payload, compilation);

    /// <summary>
    /// Gets the contexts of a referenced assembly that list a type, as it is at run time (<see cref="Names.Key"/>), and that
    /// the compilation can use.
    /// </summary>
    public static EquatableArray<string> InAssembly(IAssemblySymbol assembly, ITypeSymbol type, Compilation compilation)
    {
        var key = Names.Key(type);
        return s_referenced.GetValue(assembly, static assembly => new AssemblyContexts(Find(assembly)))
            .Contexts
            .Where(context => context.Listed.Contains(key) && compilation.IsSymbolAccessibleWithin(context.Type, compilation.Assembly))
            .Select(context => Names.Code(context.Type))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToEquatableArray();
    }

    private static ImmutableArray<AssemblyContext> Find(IAssemblySymbol assembly)
    {
        var found = ImmutableArray.CreateBuilder<AssemblyContext>();
        var namespaces = new Stack<INamespaceSymbol>([assembly.GlobalNamespace]);
        var types = new Stack<INamedTypeSymbol>();
        while (namespaces.Count > 0)
        {
            foreach (var member in namespaces.Pop().GetMembers())
            {
                if (member is INamespaceSymbol child)
                {
                    namespaces.Push(child);
                }
                else if (member is INamedTypeSymbol type)
                {
                    types.Push(type);
                }
            }

            while (types.Count > 0)
            {
                var type = types.Pop();
                if (type.TypeKind == TypeKind.Class && IsContext(type))
                {
                    found.Add(new AssemblyContext(type, [.. Listed(type.GetAttributes()).Select(Names.Key)]));
                }

                foreach (var nested in type.GetTypeMembers())
                {
                    types.Push(nested);
                }
            }
        }

        return found.ToImmutable();
    }

    private sealed record AssemblyContext(INamedTypeSymbol Type, ImmutableArray<string> Listed);

    private sealed class AssemblyContexts(ImmutableArray<AssemblyContext> contexts)
    {
        public ImmutableArray<AssemblyContext> Contexts { get; } = contexts;
    }
}
