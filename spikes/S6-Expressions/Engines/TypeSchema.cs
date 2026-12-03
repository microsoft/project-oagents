using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spikes.Expressions.Engines;

public enum SchemaKind
{
    /// <summary>No schema, or one the engines can't type: <c>dyn</c> in CEL, <c>Dynamic</c> in Power Fx.</summary>
    Any,

    /// <summary>An object with declared properties.</summary>
    Object,

    /// <summary>An object with <c>additionalProperties</c> and no declared properties.</summary>
    Map,
    Array,
    String,
    Integer,
    Number,
    Boolean,

    /// <summary>A string with <c>format: date-time</c>.</summary>
    Timestamp,
}

/// <summary>The subset of JSON Schema that declares an expression's variables.</summary>
public sealed record TypeSchema
{
    private static readonly Dictionary<string, TypeSchema> NoProperties = [];

    public static TypeSchema AnyValue { get; } = new() { Kind = SchemaKind.Any };

    public required SchemaKind Kind { get; init; }

    /// <summary>Whether <c>null</c> is allowed: <c>type: [string, "null"]</c>.</summary>
    public bool Nullable { get; init; }

    public IReadOnlyDictionary<string, TypeSchema> Properties { get; init; } = NoProperties;

    public IReadOnlySet<string> Required { get; init; } = new HashSet<string>();

    /// <summary>The schema of an array's items.</summary>
    public TypeSchema? Items { get; init; }

    /// <summary>The schema of a map's values.</summary>
    public TypeSchema? Values { get; init; }

    public static TypeSchema Parse(JsonNode? node)
    {
        if (node is not JsonObject schema)
        {
            return AnyValue;
        }

        var nullable = false;
        string? type = null;
        switch (schema["type"])
        {
            case JsonValue value:
                type = value.GetValue<string>();
                break;
            case JsonArray types:
                var named = types.Select(t => t!.GetValue<string>()).ToList();
                nullable = named.Remove("null");
                type = named.Count == 1 ? named[0] : null;
                break;
        }

        type ??= schema.ContainsKey("properties") ? "object" : null;
        return type switch
        {
            "object" when schema["properties"] is JsonObject properties => new TypeSchema
            {
                Kind = SchemaKind.Object,
                Nullable = nullable,
                Properties = properties.ToDictionary(p => p.Key, p => Parse(p.Value), StringComparer.Ordinal),
                Required = (schema["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [],
            },
            "object" => new TypeSchema { Kind = SchemaKind.Map, Nullable = nullable, Values = Parse(schema["additionalProperties"]) },
            "array" => new TypeSchema { Kind = SchemaKind.Array, Nullable = nullable, Items = Parse(schema["items"]) },
            "string" when (string?)schema["format"] == "date-time" => new TypeSchema { Kind = SchemaKind.Timestamp, Nullable = nullable },
            "string" => new TypeSchema { Kind = SchemaKind.String, Nullable = nullable },
            "integer" => new TypeSchema { Kind = SchemaKind.Integer, Nullable = nullable },
            "number" => new TypeSchema { Kind = SchemaKind.Number, Nullable = nullable },
            "boolean" => new TypeSchema { Kind = SchemaKind.Boolean, Nullable = nullable },
            _ => AnyValue with { Nullable = nullable },
        };
    }

    /// <summary>A short rendering for prompts and reports: <c>{ revision: integer, approved: boolean }</c>.</summary>
    public string Describe() => Kind switch
    {
        SchemaKind.Object => "{ " + string.Join(", ", Properties.Select(p => $"{p.Key}{(Required.Contains(p.Key) ? "" : "?")}: {p.Value.Describe()}")) + " }",
        SchemaKind.Map => $"map of {Values?.Describe() ?? "any"}",
        SchemaKind.Array => $"list of {Items?.Describe() ?? "any"}",
        SchemaKind.Timestamp => "timestamp",
        SchemaKind.Any => "any",
        _ => Kind.ToString().ToLowerInvariant(),
    } + (Nullable ? " or null" : "");
}

/// <summary>The variables an expression may use, each with its schema.</summary>
public sealed class Declarations(IReadOnlyDictionary<string, TypeSchema> variables)
{
    public IReadOnlyDictionary<string, TypeSchema> Variables => variables;

    /// <summary>Reads <c>{ name: schema, … }</c>.</summary>
    public static Declarations Parse(JsonObject variables) =>
        new(variables.ToDictionary(v => v.Key, v => TypeSchema.Parse(v.Value), StringComparer.Ordinal));

    public TypeSchema SchemaOf(string variable) => variables.TryGetValue(variable, out var schema) ? schema : TypeSchema.AnyValue;
}

/// <summary>Reads JSON scalars by their schema, the same way for every engine.</summary>
public static class JsonScalars
{
    public static bool IsNull(JsonNode? node) => node is null || node.GetValueKind() == JsonValueKind.Null;

    public static long Integer(JsonNode node) =>
        node.AsValue().TryGetValue<long>(out var integer) ? integer : checked((long)Number(node));

    /// <summary>A JSON number as a double, whether the node holds a parsed element or a CLR long, int, double or decimal.</summary>
    public static double Number(JsonNode node) => node.AsValue() switch
    {
        var v when v.TryGetValue<double>(out var d) => d,
        var v when v.TryGetValue<long>(out var l) => l,
        var v when v.TryGetValue<int>(out var i) => i,
        var v when v.TryGetValue<decimal>(out var m) => (double)m,
        var v => double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture),
    };

    /// <summary>The NuGet version of the package an assembly came from: its informational version, without a commit.</summary>
    public static string PackageVersion(System.Reflection.Assembly assembly)
    {
        var version = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
            ?? assembly.GetName().Version!.ToString(3);
        return version.Split('+')[0];
    }

    public static DateTimeOffset Timestamp(JsonNode node) =>
        DateTimeOffset.Parse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>A number without a schema: an integer when it has no fraction, as CEL reads JSON in a <c>dyn</c> value.</summary>
    public static object Untyped(JsonValue value) => value.GetValueKind() switch
    {
        JsonValueKind.String => value.GetValue<string>(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetValue<long>(out var integer) => integer,
        JsonValueKind.Number when value.TryGetValue<int>(out var small) => (long)small,
        JsonValueKind.Number => Number(value),
        _ => throw new ArgumentException($"Unexpected JSON value {value.ToJsonString()}"),
    };

    public static string Rfc3339(DateTimeOffset timestamp) =>
        timestamp.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
}
