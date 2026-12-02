using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace Spikes.Declarative.Definitions;

/// <summary>
/// The <c>Agent</c> kind of <c>oagents.io/v1alpha1</c> (design plan §7.1), reduced to what the spike needs: instructions,
/// model options and tools that the runtime provides. Its JSON Schema is generated from these records, so the published
/// schema and the deserializer can't drift apart.
/// </summary>
[Description("An agent that Oagents runs from data: instructions, model options and the tools it may call.")]
public sealed record AgentResource
{
    public const string CurrentApiVersion = "oagents.io/v1alpha1";
    public const string AgentKind = "Agent";

    [Description("The version of the definition format.")]
    [SchemaConst(CurrentApiVersion)]
    public required string ApiVersion { get; init; }

    [Description("The kind of definition.")]
    [SchemaConst(AgentKind)]
    public required string Kind { get; init; }

    public required ResourceMetadata Metadata { get; init; }

    public required AgentSpec Spec { get; init; }
}

/// <summary>
/// The fields of Kubernetes' <c>ObjectMeta</c> that a definition may set, so that a custom resource and a definition
/// registered through the API have the same shape.
/// </summary>
[Description("The agent's name and labels.")]
public sealed record ResourceMetadata
{
    /// <summary>Labels a version with a semantic version; Kubernetes recommends this label for an application's version.</summary>
    public const string VersionLabel = "app.kubernetes.io/version";

    [Description("The agent type: lowercase letters, digits, '-' and '.', starting and ending with a letter or digit, at most 63 characters, such as 'translator' or 'marketing.writer'.")]
    [RegularExpression(AgentTypeName.Pattern)]
    [MaxLength(AgentTypeName.MaxLength)]
    public required string Name { get; init; }

    [Description("Labels. 'app.kubernetes.io/version' labels this content with a semantic version, which can't label other content later.")]
    public IReadOnlyDictionary<string, string>? Labels { get; init; }
}

[Description("What the agent does and how.")]
public sealed record AgentSpec
{
    [Description("What the agent does, for people and for other agents.")]
    public string? Description { get; init; }

    [Description("The system instructions.")]
    [MinLength(1)]
    public required string Instructions { get; init; }

    public ModelSpec? Model { get; init; }

    [Description("Tools the agent may call. Definitions name tools that the runtime provides; they never load code.")]
    public IReadOnlyList<ToolSpec>? Tools { get; init; }
}

[Description("The model the agent calls, and its options.")]
public sealed record ModelSpec
{
    [Description("A model that the runtime provides, by name.")]
    [RegularExpression(CatalogName.Pattern)]
    public string? Ref { get; init; }

    public ModelOptions? Options { get; init; }
}

[Description("Options passed to the model.")]
public sealed record ModelOptions
{
    [Description("The sampling temperature, from 0 to 2.")]
    [Range(0.0, 2.0)]
    public double? Temperature { get; init; }

    [Description("The most tokens a reply may have.")]
    [Range(1, 1_000_000)]
    public int? MaxOutputTokens { get; init; }
}

[Description("A tool the agent may call.")]
public sealed record ToolSpec
{
    public required FunctionToolRef Function { get; init; }
}

[Description("A function that the runtime provides.")]
public sealed record FunctionToolRef
{
    [Description("The function's name in the runtime's tool catalog.")]
    [RegularExpression(CatalogName.Pattern)]
    public required string Ref { get; init; }
}

/// <summary>Agent type names: Kubernetes object names (DNS subdomains), at most 63 characters so they fit a label value.</summary>
public static class AgentTypeName
{
    public const string Pattern = "^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$";
    public const int MaxLength = 63;
}

/// <summary>Names of the tools and models that the runtime provides: DNS labels.</summary>
public static class CatalogName
{
    public const string Pattern = "^[a-z0-9]([-a-z0-9]*[a-z0-9])?$";
}

/// <summary>Fixes a string property to one value in the generated schema (<c>const</c>).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SchemaConstAttribute(string value) : Attribute
{
    public string Value { get; } = value;
}
