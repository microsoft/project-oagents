using Oagents.Runtime;
using Orleans.Metadata;

namespace Oagents;

/// <summary>Names the agent type of a code-defined agent class.</summary>
/// <remarks>
/// The runtime hosts each code-defined agent type on a grain type of its own, keyed by <see cref="AgentId.Key"/>, so a class
/// that derives from <see cref="Agent"/> needs this attribute. An agent type is either code-defined or declarative, never
/// both.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AgentAttribute : Attribute, IGrainTypeProviderAttribute
{
    /// <summary>Names the agent type of the class.</summary>
    /// <param name="type">
    /// The agent type: a DNS subdomain of at most <see cref="AgentId.MaxTypeLength"/> characters, such as <c>billing</c> or
    /// <c>marketing.writer</c>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="type"/> isn't an agent type.</exception>
    public AgentAttribute(string type)
    {
        if (!AgentId.IsValidType(type))
        {
            throw new ArgumentException(
                $"'{type}' isn't an agent type: use a DNS subdomain of at most {AgentId.MaxTypeLength} characters, such as 'billing' or 'marketing.writer'.",
                nameof(type));
        }

        Type = type;
    }

    /// <summary>Gets the agent type.</summary>
    public string Type { get; }

    /// <inheritdoc />
    GrainType IGrainTypeProviderAttribute.GetGrainType(IServiceProvider services, Type type) => AgentGrainTypes.CodeDefined(Type);
}
