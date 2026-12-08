using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Celly.Stdlib;
using Celly.Values;

namespace Oagents.Expressions.Internal;

/// <summary>Converts JSON to CEL values by the variables' schemas, and CEL values back to JSON.</summary>
internal static class JsonValues
{
    /// <summary>
    /// A variable's JSON as a CEL value, by its schema: a <c>number</c> is a double even when it's written <c>750</c>, and a
    /// <c>date-time</c> string a timestamp. A property that's null where its schema doesn't take null counts as absent, as
    /// a missing one does.
    /// </summary>
    /// <remarks>
    /// A value with a part that doesn't match its schema is an error, which says where the part is, so that every expression
    /// that reads the variable fails. An error in the part's place would be missed by what compares a list or a map whole,
    /// as <c>==</c>, <c>!=</c>, <c>in</c> and <c>indexOf()</c> do, whose equality has no errors: so a rule could pass.
    /// </remarks>
    public static CelValue Bind(string variable, JsonElement json, SchemaNode schema)
    {
        var binder = new Binder(variable);
        var value = binder.ToCel(json, schema);
        return binder.Failure ?? value;
    }

    /// <summary>Converts one variable's value, keeping the path to the part it's converting for the error it may find.</summary>
    private sealed class Binder(string variable)
    {
        private readonly List<(string? Name, int Index)> _path = [];

        /// <summary>Gets the error for the first part that didn't match its schema, which fails the whole value.</summary>
        public ErrorValue? Failure { get; private set; }

        public CelValue ToCel(JsonElement json, SchemaNode schema)
        {
            if (json.ValueKind == JsonValueKind.Null)
            {
                return schema.Nullable ? NullValue.Instance : Mismatch(json, schema);
            }

            switch (schema.Kind)
            {
                case SchemaKind.Object when json.ValueKind == JsonValueKind.Object:
                    return Map(json, name => schema.Properties.GetValueOrDefault(name) ?? schema.Values ?? SchemaNode.AnyValue, schema.Properties);
                case SchemaKind.Map when json.ValueKind == JsonValueKind.Object:
                    return Map(json, _ => schema.Values ?? SchemaNode.AnyValue);
                case SchemaKind.Array when json.ValueKind == JsonValueKind.Array:
                    return List(json, schema.Items ?? SchemaNode.AnyValue);
                case SchemaKind.String when json.ValueKind == JsonValueKind.String:
                    return Text(json) is not { } text ? Error(NotUtf16)
                        : schema.Names is not { } names || names.Contains(text, StringComparer.Ordinal) ? StringValue.Of(text)
                        : Error("is a string that isn't one of the values that its schema lists");
                case SchemaKind.Timestamp when json.ValueKind == JsonValueKind.String:
                    return Timestamp(json);
                case SchemaKind.Integer when json.ValueKind == JsonValueKind.String && schema.NumbersFromStrings:
                    return Text(json) is { } digits && long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
                        ? IntValue.Of(parsed)
                        : Error("is a string that isn't an integer that CEL's int holds, where its schema has an integer");
                case SchemaKind.Number when json.ValueKind == JsonValueKind.String && schema.NumbersFromStrings:
                    return Text(json) is { } numeral && double.TryParse(numeral, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var real)
                        ? DoubleValue.Of(real)
                        : Error("is a string that isn't a number, where its schema has a number");
                case SchemaKind.Integer when json.ValueKind == JsonValueKind.Number:
                    return Integer(json) is { } integer ? IntValue.Of(integer) : Error("is a number that isn't an integer that CEL's int holds, where its schema has an integer");
                case SchemaKind.Number when json.ValueKind == JsonValueKind.Number:
                    return json.TryGetDouble(out var number) ? DoubleValue.Of(number) : Error("is a number beyond a double's range, where its schema has a number");
                case SchemaKind.Boolean when json.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    return BoolValue.Of(json.GetBoolean());
                case SchemaKind.Any:
                    return Untyped(json);
                default:
                    return Mismatch(json, schema);
            }
        }

        /// <summary>JSON without a schema, as CEL reads JSON into <c>dyn</c>: a number without a fraction or an exponent that an int holds is an int.</summary>
        private CelValue Untyped(JsonElement json) => json.ValueKind switch
        {
            JsonValueKind.Object => Map(json, _ => SchemaNode.AnyValue),
            JsonValueKind.Array => List(json, SchemaNode.AnyValue),
            JsonValueKind.String => Text(json) is { } text ? StringValue.Of(text) : Error(NotUtf16),
            JsonValueKind.Number when json.TryGetInt64(out var integer) => IntValue.Of(integer),
            JsonValueKind.Number => json.TryGetDouble(out var number) ? DoubleValue.Of(number) : Error("is a number beyond a double's range"),
            JsonValueKind.True => BoolValue.True,
            JsonValueKind.False => BoolValue.False,
            _ => NullValue.Instance,
        };

        /// <summary>An object, or a map; <paramref name="declared"/> are an object's properties.</summary>
        private CelValue Map(JsonElement json, Func<string, SchemaNode> schemaOf, IReadOnlyDictionary<string, SchemaNode>? declared = null)
        {
            var properties = new List<KeyValuePair<CelValue, CelValue>>();

            // Every name, the null properties' too, which count as absent: an object with a property twice, once null,
            // would otherwise give expressions its value, and a .NET handler, which reads the last, its null.
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in json.EnumerateObject())
            {
                if (Name(property) is not { } name)
                {
                    return Error("has a property whose name isn't valid UTF-16");
                }

                if (!names.Add(name))
                {
                    return Error("is an object with a property twice");
                }

                // A reader that ignores case, as JsonSerializerDefaults.Web does, takes such a property for the declared
                // one, and the last of them wins: so expressions would read one value, and a .NET handler another.
                if (declared is not null && !declared.ContainsKey(name) && declared.Keys.Any(d => string.Equals(d, name, StringComparison.OrdinalIgnoreCase)))
                {
                    return Error("has a property whose name differs from a declared one only in case");
                }

                var schema = schemaOf(name);
                if (property.Value.ValueKind == JsonValueKind.Null && !schema.Nullable)
                {
                    continue;
                }

                _path.Add((name, 0));
                properties.Add(new(StringValue.Of(name), ToCel(property.Value, schema)));
                _path.RemoveAt(_path.Count - 1);
                if (Failure is not null)
                {
                    return Failure;
                }
            }

            // The names are unique strings, which Celly takes; an error that it found otherwise is the value's.
            return MapValue.Build(properties) is var map and not ErrorValue ? map : Error("is an object that CEL can't hold");
        }

        private CelValue List(JsonElement json, SchemaNode items)
        {
            var list = new List<CelValue>(json.GetArrayLength());
            foreach (var item in json.EnumerateArray())
            {
                _path.Add((null, list.Count));
                list.Add(ToCel(item, items));
                _path.RemoveAt(_path.Count - 1);
                if (Failure is not null)
                {
                    return Failure;
                }
            }

            return ListValue.Of(list);
        }

        private const string NotUtf16 = "is a string that isn't valid UTF-16";

        private CelValue Timestamp(JsonElement json)
        {
            if (Text(json) is not { } text)
            {
                return Error(NotUtf16);
            }

            if (Rfc3339.Parse(text) is not { } timestamp)
            {
                return Error("is a string that isn't an RFC 3339 date-time, where its schema has a date-time");
            }

            return TimestampValue.Of(timestamp.Seconds, timestamp.Nanos) is ErrorValue ? Error("is a date-time beyond CEL's years 1 to 9999") : new TimestampValue(timestamp);
        }

        /// <summary>
        /// A string's text; null for text that isn't valid UTF-16, such as an escaped lone surrogate, which System.Text.Json
        /// parses but won't return.
        /// </summary>
        private static string? Text(JsonElement json)
        {
            try
            {
                return json.GetString();
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>A property's name; null for one that isn't valid UTF-16.</summary>
        private static string? Name(JsonProperty property)
        {
            try
            {
                return property.Name;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private ErrorValue Mismatch(JsonElement json, SchemaNode schema)
        {
            var actual = json.ValueKind switch
            {
                JsonValueKind.Object => "an object",
                JsonValueKind.Array => "an array",
                JsonValueKind.String => "a string",
                JsonValueKind.Number => "a number",
                JsonValueKind.True or JsonValueKind.False => "a boolean",
                _ => "null",
            };
            var expected = schema.Kind switch
            {
                SchemaKind.Object or SchemaKind.Map => "an object",
                SchemaKind.Array => "an array",
                SchemaKind.String => "a string",
                SchemaKind.Timestamp => "a date-time",
                SchemaKind.Integer => "an integer",
                SchemaKind.Number => "a number",
                _ => "a boolean",
            };
            return Error($"is {actual}, where its schema has {expected}");
        }

        /// <summary>The value's error, which says where the part is, as an expression reads it: <c>input.items[2].price is a string, where its schema has a number</c>.</summary>
        private ErrorValue Error(string what)
        {
            if (Failure is not null)
            {
                return Failure;
            }

            var path = new StringBuilder(variable);
            foreach (var (name, index) in _path)
            {
                if (name is null)
                {
                    path.Append(CultureInfo.InvariantCulture, $"[{index}]");
                }
                else if (name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                {
                    path.Append('.').Append(name);
                }
                else
                {
                    path.Append(".`").Append(name).Append('`');
                }
            }

            return Failure = new ErrorValue(path.Append(' ').Append(what).ToString());
        }
    }

    /// <summary>An integer, written <c>750</c> or <c>750.0</c>, that an int64 holds.</summary>
    private static long? Integer(JsonElement json)
    {
        if (json.TryGetInt64(out var integer))
        {
            return integer;
        }

        // 2^63 is a double, which is just beyond the range of a long.
        return json.TryGetDouble(out var number) && Math.Floor(number) == number && number >= long.MinValue && number < 9223372036854775808.0
            ? (long)number
            : null;
    }

    /// <summary>
    /// A CEL value as JSON: bytes as base64, timestamps in RFC 3339, durations in seconds (<c>1.5s</c>), and doubles that
    /// JSON can't hold as <c>NaN</c>, <c>Infinity</c> and <c>-Infinity</c>, as protobuf's JSON writes them; a map's keys
    /// as strings; an optional as its value, or null; and a type as its name.
    /// </summary>
    public static JsonNode? ToJson(CelValue value) => value switch
    {
        NullValue => null,
        BoolValue b => JsonValue.Create(b.Value),
        IntValue i => JsonValue.Create(i.Value),
        UintValue u => JsonValue.Create(u.Value),
        DoubleValue d when double.IsFinite(d.Value) => JsonValue.Create(d.Value),
        DoubleValue d => JsonValue.Create(double.IsNaN(d.Value) ? "NaN" : d.Value > 0 ? "Infinity" : "-Infinity"),
        StringValue s => JsonValue.Create(s.Value),
        BytesValue b => JsonValue.Create(Convert.ToBase64String(b.Span)),
        TimestampValue t => JsonValue.Create(Rfc3339.Format(t.Data)),
        DurationValue d => JsonValue.Create(TimeFunctions.FormatDuration(d.Data)),
        ListValue list => new JsonArray([.. list.Elements.Select(ToJson)]),
        MapValue map => ToJsonObject(map),
        OptionalValue optional => optional.HasValue ? ToJson(optional.Value) : null,
        TypeValue type => JsonValue.Create(type.Value.Name),
        _ => JsonValue.Create(value.ToString()),
    };

    private static JsonObject ToJsonObject(MapValue map)
    {
        var json = new JsonObject();
        foreach (var key in map.Keys)
        {
            map.TryGet(key, out var value);
            var name = key switch
            {
                StringValue s => s.Value,
                IntValue i => i.Value.ToString(CultureInfo.InvariantCulture),
                UintValue u => u.Value.ToString(CultureInfo.InvariantCulture),
                BoolValue b => b.Value ? "true" : "false",
                _ => key.ToString()!,
            };

            // CEL's 1 and '1' are two keys, and JSON's one: the later wins.
            json[name] = ToJson(value);
        }

        return json;
    }
}
