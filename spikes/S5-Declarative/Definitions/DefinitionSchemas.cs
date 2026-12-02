using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;

namespace Spikes.Declarative.Definitions;

/// <summary>
/// How definitions map to JSON: camelCase names, no unknown properties, required properties required and non-nullable
/// properties non-null. The schema exporter reads the same contract.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(AgentResource))]
public sealed partial class DefinitionJsonContext : JsonSerializerContext;

/// <summary>
/// The published JSON Schema of the <c>Agent</c> kind, generated from <see cref="AgentResource"/> with
/// <see cref="JsonSchemaExporter"/>. The exporter maps types, required properties, nullability and
/// <c>additionalProperties: false</c>; this class adds what it leaves out: descriptions, patterns, ranges, lengths and constants.
/// </summary>
public static class DefinitionSchemas
{
    public const string FileName = "agent.oagents.io_v1alpha1.json";

    private static readonly Lazy<JsonObject> Agent = new(Build);

    /// <summary>A copy of the schema.</summary>
    public static JsonObject AgentSchema => (JsonObject)Agent.Value.DeepClone();

    /// <summary>The schema as published: indented, with a trailing newline.</summary>
    public static string AgentSchemaText =>
        Agent.Value.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";

    private static JsonObject Build()
    {
        var exported = DefinitionJsonContext.Default.AgentResource.GetJsonSchemaAsNode(new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = Annotate,
        });

        var schema = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = $"{AgentResource.AgentKind} ({AgentResource.CurrentApiVersion})",
        };
        foreach (var (name, value) in exported.AsObject().ToList())
        {
            exported.AsObject().Remove(name);
            schema[name] = value;
        }

        return schema;
    }

    private static JsonNode Annotate(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (schema is not JsonObject node)
        {
            return schema;
        }

        var property = context.PropertyInfo?.AttributeProvider as MemberInfo;
        var type = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
        var description = property?.GetCustomAttribute<DescriptionAttribute>()?.Description
            ?? type.GetCustomAttribute<DescriptionAttribute>()?.Description;
        if (description is not null)
        {
            if (node.ContainsKey("description"))
            {
                node["description"] = description;
            }
            else
            {
                node.Insert(0, "description", description);
            }
        }

        if (property is null)
        {
            return node;
        }

        if (property.GetCustomAttribute<SchemaConstAttribute>() is { } constant)
        {
            node["const"] = constant.Value;
        }

        if (property.GetCustomAttribute<RegularExpressionAttribute>() is { } pattern)
        {
            node["pattern"] = pattern.Pattern;
        }

        if (property.GetCustomAttribute<RangeAttribute>() is { } range)
        {
            node["minimum"] = JsonValue.Create(Convert.ToDouble(range.Minimum, CultureInfo.InvariantCulture));
            node["maximum"] = JsonValue.Create(Convert.ToDouble(range.Maximum, CultureInfo.InvariantCulture));
        }

        if (property.GetCustomAttribute<MinLengthAttribute>() is { } minLength)
        {
            node["minLength"] = minLength.Length;
        }

        if (property.GetCustomAttribute<MaxLengthAttribute>() is { } maxLength)
        {
            node["maxLength"] = maxLength.Length;
        }

        return node;
    }
}
