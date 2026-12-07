using System.Text.Json;
using Celly.Providers;
using Celly.Types;
using Celly.Values;

namespace Oagents.Expressions.Internal;

/// <summary>What a schema, or a part of one, holds, as the evaluator types and converts it.</summary>
internal enum SchemaKind
{
    /// <summary>Anything: no schema, or one the evaluator doesn't type, such as one with <c>anyOf</c> or more than one type.</summary>
    Any,

    /// <summary>An object with declared properties: a struct type.</summary>
    Object,

    /// <summary>An object without declared properties: a map from strings.</summary>
    Map,
    Array,
    String,
    Integer,
    Number,
    Boolean,

    /// <summary>A string with <c>format: date-time</c>.</summary>
    Timestamp,
}

/// <summary>A variable's schema, or a part of it: how to type it for the checker, and how to convert its JSON.</summary>
/// <remarks>Nodes form a graph, since a schema can refer to itself with <c>$ref</c>; they don't change once declared.</remarks>
internal sealed class SchemaNode
{
    // A reference that takes null where its target doesn't reads the target's node through this one, which may not be
    // complete yet when the target is an ancestor.
    private readonly SchemaNode? _target;

    public SchemaNode()
    {
    }

    private SchemaNode(SchemaNode target)
    {
        _target = target;
        Nullable = true;
    }

    public static SchemaNode AnyValue { get; } = new() { Kind = SchemaKind.Any, Nullable = true };

    public SchemaKind Kind
    {
        get => _target?.Kind ?? field;
        set => field = value;
    }

    /// <summary>Whether the schema takes null too, which makes its type <c>dyn</c>, so that an expression can compare it with null.</summary>
    public bool Nullable { get; set; }

    /// <summary>An object's declared properties.</summary>
    public IReadOnlyDictionary<string, SchemaNode> Properties
    {
        get => _target?.Properties ?? field;
        set => field = value;
    } = new Dictionary<string, SchemaNode>();

    /// <summary>An array's items.</summary>
    public SchemaNode? Items
    {
        get => _target is null ? field : _target.Items;
        set => field = value;
    }

    /// <summary>A map's values, and an object's other properties: its <c>additionalProperties</c>.</summary>
    public SchemaNode? Values
    {
        get => _target is null ? field : _target.Values;
        set => field = value;
    }

    /// <summary>The values that a string's schema lists (<c>enum</c>), as System.Text.Json writes an enum's names.</summary>
    public IReadOnlyList<string>? Names
    {
        get => _target is null ? field : _target.Names;
        set => field = value;
    }

    /// <summary>
    /// Whether a number may be written as a string, as System.Text.Json writes the schema of a contract that reads numbers
    /// from strings (<c>JsonSerializerDefaults.Web</c>): a string type beside the number's, with a pattern.
    /// </summary>
    public bool NumbersFromStrings
    {
        get => _target?.NumbersFromStrings ?? field;
        set => field = value;
    }

    /// <summary>The type that the checker knows it by.</summary>
    public CelType Type
    {
        get => Nullable ? CelType.Dyn : field;
        set => field = value;
    } = CelType.Dyn;

    /// <summary>This schema's node, taking null too.</summary>
    public SchemaNode OrNull() => Nullable ? this : new(this);
}

/// <summary>
/// Types variables by their JSON Schemas, for Celly's checker: an object with properties becomes a struct type that the
/// checker knows the fields of, named by its path from its variable, as Kubernetes types the CEL rules of a custom resource
/// by its OpenAPI schema. At runtime an object is a map, so a field that's declared but absent is an error as the
/// expression is evaluated, unless it asks <c>has()</c> first.
/// </summary>
internal sealed class SchemaTypes : ITypeProvider
{
    private readonly Dictionary<string, SchemaNode> _structs = new(StringComparer.Ordinal);

    /// <summary>Types a variable by its schema document; a <c>$ref</c> resolves within the document.</summary>
    public SchemaNode Declare(string variable, JsonElement schema) => new Reader(this, schema).Read(schema, "#", $"oagents.{variable}");

    public CelValue? FindIdent(string name) => null;

    public CelType? FindStructType(string name) => _structs.ContainsKey(name) ? CelType.Struct(name) : null;

    public CelType? FindStructFieldType(string messageName, string fieldName) =>
        _structs.TryGetValue(messageName, out var node) && node.Properties.TryGetValue(fieldName, out var field) ? field.Type : null;

    public CelValue NewValue(string messageName, IReadOnlyList<KeyValuePair<string, CelValue>> fields) =>
        new ErrorValue($"'{messageName}' is the type of a variable's value, which an expression can't create; a map can be: {{'field': value}}");

    /// <summary>Reads one schema document, following the references within it.</summary>
    private sealed class Reader(SchemaTypes types, JsonElement document)
    {
        // The node of each location that's been read, by its JSON pointer, so that a reference to a location reuses its node,
        // and a schema that refers to itself, or to an ancestor, ends.
        private readonly Dictionary<string, SchemaNode> _read = new(StringComparer.Ordinal);

        // The patterns that System.Text.Json writes beside "string" for a number that its contract reads from a string: an
        // integer's; and a double's or a float's, and a decimal's. A union of a string and a number with another pattern is
        // what it says, a string or a number.
        private static readonly string[] IntegerPatterns = [@"^-?(?:0|[1-9]\d*)$"];

        private static readonly string[] NumberPatterns = [@"^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$", @"^-?(?:0|[1-9]\d*)(?:\.\d+)?$"];

        public SchemaNode Read(JsonElement schema, string pointer, string path)
        {
            if (_read.TryGetValue(pointer, out var known))
            {
                return known;
            }

            if (schema.ValueKind != JsonValueKind.Object)
            {
                // A boolean schema: true takes anything, and false nothing, which no value of the variable can be.
                return _read[pointer] = SchemaNode.AnyValue;
            }

            var (type, nullable, numbersFromStrings, names) = TypeOf(schema);
            if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
            {
                // A reference to a reference to this one, and so on, holds anything: nothing in the cycle says what.
                _read[pointer] = SchemaNode.AnyValue;
                var target = Resolve(reference.GetString()!);
                var referred = target is var (element, at) ? Read(element, at, path) : SchemaNode.AnyValue;
                return _read[pointer] = nullable ? referred.OrNull() : referred;
            }

            var node = new SchemaNode { Nullable = nullable, NumbersFromStrings = numbersFromStrings, Names = names };
            _read[pointer] = node;
            switch (type)
            {
                case "object" when schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object && properties.EnumerateObject().Any():
                    // The struct type comes first, so that a property that refers to this object, or to an ancestor, has its type.
                    // Its name is its path, unless another part of the schema has that path too: a property named "value"
                    // beside additionalProperties, or one named "a.b" beside "a" with a property "b".
                    var name = path;
                    for (var n = 2; types._structs.ContainsKey(name); n++)
                    {
                        name = $"{path}#{n}";
                    }

                    node.Kind = SchemaKind.Object;
                    node.Type = CelType.Struct(name);
                    types._structs[name] = node;
                    node.Properties = properties.EnumerateObject().ToDictionary(
                        p => p.Name,
                        p => Read(p.Value, $"{pointer}/properties/{Escape(p.Name)}", $"{name}.{p.Name}"),
                        StringComparer.Ordinal);
                    node.Values = Additional(schema, pointer, $"{name}.value");
                    return node;
                case "object":
                    node.Kind = SchemaKind.Map;
                    node.Values = Additional(schema, pointer, $"{path}.value") ?? SchemaNode.AnyValue;
                    node.Type = CelType.Map(CelType.String, node.Values.Type);
                    return node;
                case "array":
                    node.Kind = SchemaKind.Array;
                    node.Items = schema.TryGetProperty("items", out var items) ? Read(items, $"{pointer}/items", $"{path}.item") : SchemaNode.AnyValue;
                    node.Type = CelType.List(node.Items.Type);
                    return node;
                case "string" when schema.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String && format.ValueEquals("date-time"):
                    (node.Kind, node.Type) = (SchemaKind.Timestamp, CelType.Timestamp);
                    return node;
                case "string":
                    (node.Kind, node.Type) = (SchemaKind.String, CelType.String);
                    return node;
                case "integer":
                    (node.Kind, node.Type) = (SchemaKind.Integer, CelType.Int);
                    return node;
                case "number":
                    (node.Kind, node.Type) = (SchemaKind.Number, CelType.Double);
                    return node;
                case "boolean":
                    (node.Kind, node.Type) = (SchemaKind.Boolean, CelType.Bool);
                    return node;
                default:
                    (node.Kind, node.Nullable) = (SchemaKind.Any, true);
                    return node;
            }
        }

        private SchemaNode? Additional(JsonElement schema, string pointer, string path) =>
            schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object
                ? Read(additional, $"{pointer}/additionalProperties", path)
                : null;

        /// <summary>
        /// The schema's one type, and whether it takes null too: <c>"type": ["string", "null"]</c> is a nullable string. A schema
        /// with more than one other type, or none that it states or implies, holds anything. But for what System.Text.Json
        /// writes: a number that may be written as a string (<c>"type": ["string", "integer"]</c> with a <c>pattern</c>, and
        /// a double's named values beside it in <c>anyOf</c>) is a number; and an <c>enum</c> of strings, a string of those.
        /// </summary>
        private static (string? Type, bool Nullable, bool NumbersFromStrings, IReadOnlyList<string>? Names) TypeOf(JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object)
            {
                return (null, false, false, null);
            }

            var (names, nullName) = Enum(schema);
            if (schema.TryGetProperty("type", out var type))
            {
                if (type.ValueKind == JsonValueKind.String)
                {
                    return (type.GetString(), type.ValueEquals("null"), false, type.ValueEquals("string") ? names : null);
                }

                if (type.ValueKind == JsonValueKind.Array)
                {
                    var named = type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList();
                    var nullable = named.Remove("null");
                    if (named.Count == 1)
                    {
                        return (named[0], nullable, false, named[0] == "string" ? names : null);
                    }

                    if (named.Count == 2 && named.Remove("string") && named[0] is "integer" or "number"
                        && schema.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String
                        && (named[0] == "integer" ? IntegerPatterns : NumberPatterns).Contains(pattern.GetString(), StringComparer.Ordinal))
                    {
                        return (named[0], nullable, true, null);
                    }

                    return (null, nullable, false, null);
                }
            }

            if (names is not null)
            {
                return ("string", nullName, false, names);
            }

            // A double whose contract reads NaN and the infinities: { "anyOf": [{ "type": ["string", "number"], "pattern": … }, { "enum": ["NaN", …] }] }.
            if (schema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array && anyOf.GetArrayLength() == 2
                && TypeOf(anyOf[0]) is ("number", var orNull, true, null)
                && Enum(anyOf[1]) is ({ } literals, false) && literals.All(l => l is "NaN" or "Infinity" or "-Infinity"))
            {
                return ("number", orNull, true, null);
            }

            if (schema.TryGetProperty("properties", out _) && !schema.TryGetProperty("anyOf", out _) && !schema.TryGetProperty("oneOf", out _))
            {
                return ("object", false, false, null);
            }

            return (null, false, false, null);
        }

        /// <summary>The strings of an <c>enum</c> of strings, and whether it lists null too; none for an enum with other values.</summary>
        private static (IReadOnlyList<string>? Names, bool Null) Enum(JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("enum", out var values) || values.ValueKind != JsonValueKind.Array)
            {
                return (null, false);
            }

            var names = new List<string>();
            var hasNull = false;
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    names.Add(value.GetString()!);
                }
                else if (value.ValueKind == JsonValueKind.Null)
                {
                    hasNull = true;
                }
                else
                {
                    return (null, false);
                }
            }

            return names.Count > 0 ? (names, hasNull) : (null, false);
        }

        /// <summary>The location that a reference within the document points to: <c>#</c>, or <c>#/$defs/node</c>; null for any other.</summary>
        private (JsonElement Element, string Pointer)? Resolve(string reference)
        {
            if (!reference.StartsWith('#') || (reference.Length > 1 && reference[1] != '/'))
            {
                return null;
            }

            var element = document;
            var pointer = "#";
            foreach (var encoded in reference.Length > 1 ? reference[2..].Split('/') : [])
            {
                var segment = Uri.UnescapeDataString(encoded).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(segment, out var child))
                {
                    element = child;
                }
                else if (element.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index) && index >= 0 && index < element.GetArrayLength())
                {
                    element = element[index];
                }
                else
                {
                    return null;
                }

                pointer += "/" + Escape(segment);
            }

            return (element, pointer);
        }

        private static string Escape(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }
}
