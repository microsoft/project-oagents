using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Oagents.Hosting;

/// <summary>Registers the event types and subscriptions that an assembly declares with attributes.</summary>
/// <remarks>The Oagents source generator implements this for each assembly, and names the class with <see cref="OagentsRegistrationsAttribute"/>.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IOagentsRegistrations
{
    /// <summary>Adds the assembly's event types and subscriptions to the options.</summary>
    /// <param name="options">The options.</param>
    void Register(OagentsOptions options);
}

/// <summary>Names the class that registers the event types and subscriptions that an assembly declares with attributes.</summary>
/// <remarks>The Oagents source generator adds this to each assembly with something to register.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false, Inherited = false)]
public sealed class OagentsRegistrationsAttribute : Attribute
{
    /// <summary>Names the class that registers the assembly's declarations.</summary>
    /// <param name="type">The class: an <see cref="IOagentsRegistrations"/> with a public parameterless constructor.</param>
    public OagentsRegistrationsAttribute([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        Type = type;
    }

    /// <summary>Gets the class that registers the assembly's declarations.</summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    public Type Type { get; }
}
