using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Oagents.Runtime;

/// <summary>An event type's JSON Schema, or a response's or a piece of state's, as a document, and its id.</summary>
internal sealed record SchemaDocument(JsonElement Document, string Id);

/// <summary>
/// Generates the JSON Schemas of event types from their payloads' JSON contracts, with <see cref="JsonSchemaExporter"/>: so a
/// schema follows the contract's naming policy, number handling, nullability and converters, which only the contract knows.
/// Request types' responses, and agents' state, get theirs alike.
/// </summary>
/// <remarks>
/// A schema says what its writers write as well as what its readers take, which the schema compatibility check relies on, so
/// it adds what the exporter leaves out of that: that an object can hold properties it doesn't declare, as a dictionary of any
/// values, a <see cref="JsonObject"/> or a type with extension data can; that a property the contract leaves out when it's null
/// or its default isn't required; and the range of each number type, so that a change from one to another shows.
/// </remarks>
internal static class SchemaDocuments
{
    /// <summary>The dialect of every schema: JSON Schema 2020-12, which the exporter writes.</summary>
    public const string Dialect = "https://json-schema.org/draft/2020-12/schema";


    private static readonly JsonSchemaExporterOptions ExporterOptions = new()
    {
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = Complete,
    };

    // The numbers that each number type holds; a double holds every number that JSON's readers take. A bound beyond 2^53 is
    // written as the double it rounds to, which I-JSON, and so RFC 8785 in every language, takes: its canonical form is the same.
    private static readonly Dictionary<Type, (JsonValue Minimum, JsonValue Maximum)> Ranges = new()
    {
        [typeof(byte)] = (JsonValue.Create(byte.MinValue), JsonValue.Create(byte.MaxValue)),
        [typeof(sbyte)] = (JsonValue.Create(sbyte.MinValue), JsonValue.Create(sbyte.MaxValue)),
        [typeof(short)] = (JsonValue.Create(short.MinValue), JsonValue.Create(short.MaxValue)),
        [typeof(ushort)] = (JsonValue.Create(ushort.MinValue), JsonValue.Create(ushort.MaxValue)),
        [typeof(int)] = (JsonValue.Create(int.MinValue), JsonValue.Create(int.MaxValue)),
        [typeof(uint)] = (JsonValue.Create(uint.MinValue), JsonValue.Create(uint.MaxValue)),
        [typeof(long)] = (JsonValue.Create((double)long.MinValue), JsonValue.Create((double)long.MaxValue)),
        [typeof(ulong)] = (JsonValue.Create(ulong.MinValue), JsonValue.Create((double)ulong.MaxValue)),
        [typeof(Int128)] = (JsonValue.Create((double)Int128.MinValue), JsonValue.Create((double)Int128.MaxValue)),
        [typeof(UInt128)] = (JsonValue.Create(0), JsonValue.Create((double)UInt128.MaxValue)),
        [typeof(Half)] = (JsonValue.Create((double)Half.MinValue), JsonValue.Create((double)Half.MaxValue)),
        [typeof(float)] = (JsonValue.Create((double)float.MinValue), JsonValue.Create((double)float.MaxValue)),
        [typeof(decimal)] = (JsonValue.Create((double)decimal.MinValue), JsonValue.Create((double)decimal.MaxValue)),
    };

    /// <summary>
    /// Generates an event type's schema document: <c>$schema</c>, <c>$id</c>, and the event type's name as its <c>title</c>,
    /// then what the exporter writes for the payload's contract.
    /// </summary>
    /// <exception cref="InvalidOperationException">The exporter can't describe the contract, as one that preserves references.</exception>
    public static SchemaDocument Create(string eventType, JsonTypeInfo contract) =>
        Create(
            eventType,
            contract,
            nullable: false,
            exception => $"Event type '{eventType}' has no JSON Schema: the JSON contract of its payload, {contract.Type}, can't be described by one ({exception.Message}). Every event type has a schema, which other languages and declarative agents read its events by (ADR-0005): give the payload a contract that a schema describes, such as one that doesn't preserve references.");

    /// <summary>
    /// Generates the schema document of a request type's response: as an event type's, with <c>{request type} response</c> as
    /// its <c>title</c>. A response of a reference type can be null, which a handler can return.
    /// </summary>
    /// <exception cref="InvalidOperationException">The exporter can't describe the contract, as one that preserves references.</exception>
    public static SchemaDocument CreateResponse(string requestType, JsonTypeInfo contract) =>
        Create(
            ResponseTitle(requestType),
            contract,
            nullable: !contract.Type.IsValueType,
            exception => $"Request type '{requestType}' has no JSON Schema for its response: the JSON contract of {contract.Type} can't be described by one ({exception.Message}). Every request type has a schema for its response, which askers in any language read it by (ADR-0005): give the response a contract that a schema describes, such as one that doesn't preserve references.");

    /// <summary>Gets the title of the schema of a request type's response.</summary>
    public static string ResponseTitle(string requestType) => $"{requestType} response";

    /// <summary>Gets the title of the schema of an agent type's piece of state: the agent type and the state's name, a space apart.</summary>
    /// <remarks>An agent type is a DNS subdomain, without spaces, so the title names both.</remarks>
    public static string StateTitle(string agentType, string name) => $"{agentType} {name}";

    /// <summary>
    /// Generates the schema document of an agent type's piece of state: <c>$schema</c>, <c>$id</c>, the agent type and the
    /// state's name as its <c>title</c>, its kind in <see cref="StateKinds.Keyword"/>, and the state as a JSON document holds it.
    /// </summary>
    /// <remarks>
    /// A value is as its contract writes it, and takes null too where it's a reference type, which the value is until it's
    /// set; a list, a queue and a log are arrays of their items, in order, and a set one of unique items; and a dictionary is
    /// an array of its entries, each an object with its <c>key</c> and its <c>value</c>, as the JSON journal writes each
    /// with its contract. So the compatibility check compares each part with its own revisions', at a path that names it. A
    /// value of a reference type that holds itself keeps a copy of its schema in <c>$defs</c>, which its references point to,
    /// so that only the root takes null.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The exporter can't describe a contract, as one that preserves references.</exception>
    public static SchemaDocument CreateState(string agentType, string name, StateKind kind, JsonTypeInfo value, JsonTypeInfo? key)
    {
        var values = Export(value, Failure(value));
        JsonObject body;
        switch (kind)
        {
            case StateKind.Value when value.Type.IsValueType:
                body = values;
                break;
            case StateKind.Value when !Schemas(values).Any(schema => schema["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var target) && target == "#"):
                body = values;
                AddNull(body);
                break;
            case StateKind.Value:
                // A type that holds itself refers to the root, which takes null, as the value does until it's set, where the
                // type holding itself doesn't: so its references go to a copy of it in $defs, which doesn't.
                body = Nested(values, "/$defs/value");
                AddNull(body);
                body["$defs"] = new JsonObject { ["value"] = Nested(values, "/$defs/value") };
                break;
            case StateKind.Dictionary:
                ArgumentNullException.ThrowIfNull(key);
                var keys = Export(key, Failure(key));
                body = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["key"] = Nested(keys, "/items/properties/key"),
                            ["value"] = Nested(values, "/items/properties/value"),
                        },
                        ["required"] = new JsonArray("key", "value"),
                    },
                };
                break;
            default:
                body = new JsonObject { ["type"] = "array", ["items"] = Nested(values, "/items") };
                if (kind == StateKind.Set)
                {
                    body["uniqueItems"] = true;
                }

                break;
        }

        return Document(StateTitle(agentType, name), body, StateKinds.Name(kind));

        Func<Exception, string> Failure(JsonTypeInfo contract) => exception =>
            $"Agent type '{agentType}' has state '{name}' without a JSON Schema: the JSON contract of {contract.Type} can't be described by one ({exception.Message}). Every piece of an agent's state has a schema, which tells whether a change needs a migration: give {contract.Type} a contract that a schema describes, such as one that doesn't preserve references.";
    }

    private static SchemaDocument Create(string title, JsonTypeInfo contract, bool nullable, Func<Exception, string> failure)
    {
        var body = Export(contract, failure);

        // The root takes null too, where it's typed. A type that refers to itself from within takes null there too, since a
        // reference to the root is one to this schema: a little more than the contract writes, never less.
        if (nullable)
        {
            AddNull(body);
        }

        return Document(title, body, kind: null);
    }

    // What the exporter writes for a contract, completed (see the class's remarks), as an object. A schema that takes any
    // value, or none, is a boolean, which can't hold a document's keywords.
    private static JsonObject Export(JsonTypeInfo contract, Func<Exception, string> failure)
    {
        JsonNode exported;
        try
        {
            exported = contract.GetJsonSchemaAsNode(ExporterOptions);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidOperationException(failure(exception), exception);
        }

        return exported switch
        {
            JsonObject schema => schema,
            JsonValue value when value.GetValueKind() == JsonValueKind.False => new JsonObject { ["not"] = new JsonObject() },
            _ => new JsonObject(),
        };
    }

    private static void AddNull(JsonObject schema)
    {
        switch (schema["type"])
        {
            case JsonValue type when type.GetValue<string>() != "null":
                schema["type"] = new JsonArray(type.GetValue<string>(), "null");
                break;
            case JsonArray types when !types.Any(type => type?.GetValue<string>() == "null"):
                types.Add(JsonValue.Create("null"));
                break;
        }
    }

    // A schema placed in a document at a JSON pointer: its references to its own parts, which the exporter writes as pointers
    // from its root, point there: such as "#" for a type that holds itself, and "#/properties/Current" for a property of a type
    // that another property has too.
    private static JsonObject Nested(JsonObject schema, string pointer)
    {
        var nested = (JsonObject)schema.DeepClone();
        foreach (var part in Schemas(nested).ToList())
        {
            if (part["$ref"] is JsonValue reference && reference.TryGetValue<string>(out var target) && target.StartsWith('#'))
            {
                part["$ref"] = "#" + pointer + target[1..];
            }
        }

        return nested;
    }

    // A schema and every schema in it: the subschemas of the keywords that take one, a list of them or an object of them,
    // whatever names the properties have; not the data of keywords such as const, enum, default and examples.
    private static IEnumerable<JsonObject> Schemas(JsonNode? node)
    {
        if (node is not JsonObject schema)
        {
            yield break;
        }

        yield return schema;
        foreach (var (keyword, value) in schema)
        {
            IEnumerable<JsonNode?> parts = keyword switch
            {
                "const" or "enum" or "default" or "examples" => [],
                "properties" or "patternProperties" or "dependentSchemas" or "$defs" or "definitions" => value is JsonObject members ? members.Select(member => member.Value) : [],
                "anyOf" or "allOf" or "oneOf" or "prefixItems" => value is JsonArray list ? list : [],
                _ => [value],
            };

            foreach (var part in parts.SelectMany(Schemas))
            {
                yield return part;
            }
        }
    }

    // A document: its dialect, its id, its title and, for a piece of state, its kind, then the schema's keywords.
    private static SchemaDocument Document(string title, JsonObject body, string? kind)
    {
        var document = new JsonObject { ["$schema"] = Dialect, ["title"] = title };
        if (kind is not null)
        {
            document[StateKinds.Keyword] = kind;
        }

        foreach (var (name, value) in body.ToList())
        {
            body.Remove(name);
            document[name] = value;
        }

        var id = SchemaIds.Of(ToElement(document));
        document.Insert(1, SchemaIds.IdProperty, id);
        return new SchemaDocument(ToElement(document), id);
    }

    // Adds to a schema what its writers can write that the exporter leaves out (see the class's remarks).
    private static JsonNode Complete(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (schema is not JsonObject node || node.ContainsKey("$ref"))
        {
            return schema;
        }

        var contract = context.TypeInfo;
        var type = Nullable.GetUnderlyingType(contract.Type) ?? contract.Type;
        if (!node.ContainsKey("additionalProperties")
            && (contract.Kind == JsonTypeInfoKind.Dictionary
                || type == typeof(JsonObject)
                || (contract.Kind == JsonTypeInfoKind.Object && contract.Properties.Any(property => property.IsExtensionData))))
        {
            node["additionalProperties"] = true;
        }

        if (contract.Kind == JsonTypeInfoKind.Object && node["required"] is JsonArray required)
        {
            var leftOut = contract.Properties
                .Where(property => MayBeLeftOut(property, contract.Options.DefaultIgnoreCondition))
                .Select(property => property.Name)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var name in required.Where(name => leftOut.Contains(name!.GetValue<string>())).ToList())
            {
                required.Remove(name);
            }

            if (required.Count == 0)
            {
                node.Remove("required");
            }
        }

        // An enum that the contract writes as a number holds its underlying type's numbers.
        var number = type.IsEnum && WritesIntegers(node) ? Enum.GetUnderlyingType(type) : type;
        if (Ranges.TryGetValue(number, out var range) && !node.ContainsKey("minimum") && !node.ContainsKey("maximum"))
        {
            node["minimum"] = range.Minimum.DeepClone();
            node["maximum"] = range.Maximum.DeepClone();
        }

        return node;
    }

    // Whether the contract can leave a property out: by the property's own [JsonIgnore], which comes first, a condition that a
    // contract's modifier set, or the options' default, when it's null or its default. A required member stays required, since
    // its readers need it whatever its writers do.
    private static bool MayBeLeftOut(JsonPropertyInfo property, JsonIgnoreCondition defaultCondition)
    {
        if (property.IsRequired)
        {
            return false;
        }

        var condition = property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: false).OfType<JsonIgnoreAttribute>().FirstOrDefault()?.Condition;
        return condition switch
        {
            JsonIgnoreCondition.WhenWritingNull => property.IsGetNullable,
            JsonIgnoreCondition.WhenWritingDefault or JsonIgnoreCondition.WhenWriting => true,
            null when property.ShouldSerialize is not null => true,
            null => defaultCondition == JsonIgnoreCondition.WhenWritingDefault || (defaultCondition == JsonIgnoreCondition.WhenWritingNull && property.IsGetNullable),
            _ => false,
        };
    }

    private static bool WritesIntegers(JsonObject node) => node["type"] switch
    {
        JsonValue type => type.GetValue<string>() == "integer",
        JsonArray types => types.Any(type => type?.GetValue<string>() == "integer"),
        _ => false,
    };

    private static JsonElement ToElement(JsonNode node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            node.WriteTo(writer);
        }

        using var parsed = JsonDocument.Parse(buffer.WrittenMemory);
        return parsed.RootElement.Clone();
    }
}
