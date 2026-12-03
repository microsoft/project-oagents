using System.Reflection;
using Oagents.Hosting;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Keeps Oagents' public API to the Orleans.Durable types that application code may use (the Phase 0 review,
/// <c>docs/vnext/04-phase-0-review.md</c>, §3), so that an upstream change, or the D1-b fallback, stays inside Oagents.
/// </summary>
public sealed class PublicApiTests
{
    // Durable state collections and the changes a watch of a value yields, and in code-first workflows DurableTask<T>,
    // DurableSignal<T> and their combinators.
    private static readonly HashSet<string> Allowed =
    [
        "Orleans.Durable.Journaling.IDurableValue`1",
        "Orleans.Durable.Journaling.IDurableDictionary`2",
        "Orleans.Durable.Journaling.IDurableList`1",
        "Orleans.Durable.Journaling.IDurableQueue`1",
        "Orleans.Durable.Journaling.IDurableSet`1",
        "Orleans.Durable.Journaling.IDurableLog`1",
        "Orleans.Durable.Journaling.ValueChange`1",
        "Orleans.Durable.Tasks.DurableTask",
        "Orleans.Durable.Tasks.DurableTask`1",
        "Orleans.Durable.Tasks.DurableSignal`1",
    ];

    // Each Oagents package with a public API.
    private static readonly Assembly[] Packages = [typeof(AgentId).Assembly, typeof(OagentsOptions).Assembly];

    [Fact]
    public void OagentsPublicApiExposesOnlyTheOrleansDurableTypesApplicationsMayUse()
    {
        var exposed = Packages.SelectMany(assembly => assembly.GetTypes()).Where(IsVisibleOutside).SelectMany(SignatureTypes)
            .Where(IsOrleansDurable).Select(Name).Distinct().Order().ToArray();
        Assert.NotEmpty(exposed);
        Assert.All(exposed, name => Assert.Contains(name, Allowed));
    }

    [Fact]
    public void TheCheckFindsOrleansDurableTypesWhereverASignatureMentionsThem()
    {
        var leaky = new[] { typeof(LeakyBase), typeof(LeakyBase).GetNestedType("Nested", BindingFlags.NonPublic)!, typeof(LeakyGeneric<>) };
        Assert.All(leaky, type => Assert.True(IsVisibleOutside(type)));
        Assert.Equal(
            ["Orleans.Durable.Journaling.IDurableStateManager", "Orleans.Durable.Messaging.IInbox", "Orleans.Durable.Messaging.IMessagingDiagnostics", "Orleans.Durable.Messaging.IOutbox"],
            leaky.SelectMany(SignatureTypes).Where(IsOrleansDurable).Select(Name).Distinct().Order());
    }

    // A type that code outside its assembly can see: public, or nested as public or protected in such a type.
    private static bool IsVisibleOutside(Type type) =>
        type.IsPublic || ((type.IsNestedPublic || type.IsNestedFamily || type.IsNestedFamORAssem) && IsVisibleOutside(type.DeclaringType!));

    // Every type that the type's own public or protected signatures mention: base type, interfaces, generic constraints,
    // fields, properties, methods and events, with their generic arguments and element types.
    private static IEnumerable<Type> SignatureTypes(Type type)
    {
        const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var mentioned = new List<Type?> { type.BaseType };
        mentioned.AddRange(type.GetInterfaces());
        if (type.IsGenericTypeDefinition)
        {
            mentioned.AddRange(type.GetGenericArguments().SelectMany(argument => argument.GetGenericParameterConstraints()));
        }

        foreach (var member in type.GetMembers(Declared))
        {
            switch (member)
            {
                case FieldInfo field when field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly:
                    mentioned.Add(field.FieldType);
                    break;
                case PropertyInfo property when property.GetAccessors(nonPublic: true).Any(Visible):
                    mentioned.Add(property.PropertyType);
                    break;
                case MethodBase method when Visible(method):
                    mentioned.AddRange(method.GetParameters().Select(parameter => parameter.ParameterType));
                    if (method is MethodInfo info)
                    {
                        mentioned.Add(info.ReturnType);
                        if (info.IsGenericMethodDefinition)
                        {
                            mentioned.AddRange(info.GetGenericArguments().SelectMany(argument => argument.GetGenericParameterConstraints()));
                        }
                    }

                    break;
                case EventInfo @event when @event.AddMethod is { } add && Visible(add):
                    mentioned.Add(@event.EventHandlerType);
                    break;
            }
        }

        return mentioned.OfType<Type>().SelectMany(Unwrap);
    }

    private static bool Visible(MethodBase method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static IEnumerable<Type> Unwrap(Type type)
    {
        if (type.HasElementType)
        {
            foreach (var element in Unwrap(type.GetElementType()!))
            {
                yield return element;
            }

            yield break;
        }

        yield return type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        foreach (var argument in type.IsGenericType ? type.GetGenericArguments() : [])
        {
            foreach (var inner in Unwrap(argument))
            {
                yield return inner;
            }
        }
    }

    private static bool IsOrleansDurable(Type type) => type.Namespace?.StartsWith("Orleans.Durable", StringComparison.Ordinal) == true;

    private static string Name(Type type) => $"{type.Namespace}.{type.Name}";
}

/// <summary>Mentions an Orleans.Durable type in each kind of signature the check reads, and nowhere else.</summary>
public abstract class LeakyBase
{
    protected abstract IInbox Inbox { get; }

    public void Constrained<T>()
        where T : IOutbox
    {
    }

    protected sealed class Nested
    {
        public IMessagingDiagnostics? Diagnostics => null;
    }
}

/// <summary>Mentions an Orleans.Durable type in a type's generic constraint.</summary>
public abstract class LeakyGeneric<T>
    where T : IDurableStateManager;
