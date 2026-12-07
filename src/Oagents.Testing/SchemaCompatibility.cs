using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Oagents.Runtime;

namespace Oagents.Testing;

/// <summary>Which readers a change to an event type's schema leaves unable to read which events.</summary>
internal enum CompatibilityDirection
{
    /// <summary>The current revision's readers can't read events of a recorded revision.</summary>
    Backward,

    /// <summary>A recorded revision's readers can't read the current revision's events.</summary>
    Forward,
}

/// <summary>Why readers of one schema revision can't read some events of another: where in the events, and what.</summary>
internal sealed record SchemaIncompatibility(CompatibilityDirection Direction, string Path, string Reason);

/// <summary>
/// Checks that two revisions of an event type's JSON Schema are compatible both ways: that the current revision's readers read
/// every event of the recorded revision, and the recorded revision's readers every event of the current one. Both happen while
/// the two revisions run side by side, and while events of either wait in inboxes, streams and dead letters.
/// </summary>
/// <remarks>
/// <para>
/// The schemas are the event-type registry's, which describe what a payload's JSON contract writes as well as what it reads:
/// so a schema serves as both what its writers write and what its readers take. A property that a schema requires is one its
/// writers always write, and its readers need; and an object without <c>additionalProperties</c> holds only the properties it
/// declares, which readers that know others ignore. A number that the contract reads from a string too
/// (<c>["string", "integer"]</c> with the string's pattern) may be written as a string too, as <c>WriteAsString</c> does:
/// the schema can't tell, so the check assumes it is.
/// </para>
/// <para>
/// It knows the keywords that the exporter writes, and the bounds that constrain lengths, sizes and ranges. Any other keyword
/// that differs between the revisions counts as incompatible, since it can't tell; annotations, such as <c>description</c> and
/// <c>default</c>, don't count.
/// </para>
/// </remarks>
internal static partial class SchemaCompatibility
{
    // Keywords that annotate, and constrain nothing. A state's kind, which a state's document's root has, is checked apart,
    // before the schemas are compared: it would otherwise differ where a reference to the root meets a schema written out.
    private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$anchor", "$comment", "$defs", "definitions", "title", "description", "default", "examples",
        "deprecated", "readOnly", "writeOnly", "contentMediaType", SchemaGenerations.Keyword, StateKinds.Keyword,
    };

    // Keywords that the check knows.
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "$ref", "type", "enum", "const", "anyOf", "properties", "required", "additionalProperties", "items", "format", "pattern",
        "contentEncoding", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "minLength", "maxLength", "minItems",
        "maxItems", "uniqueItems", "minProperties", "maxProperties",
    };

    private static readonly string[] AllTypes = ["null", "boolean", "object", "array", "number", "string"];

    // The exporter's patterns for numbers that a contract reads from strings, each matching all that the ones before it match:
    // an integer's, a decimal's, and a floating-point number's.
    private static readonly string[] NumberPatterns =
    [
        @"^-?(?:0|[1-9]\d*)$",
        @"^-?(?:0|[1-9]\d*)(?:\.\d+)?$",
        @"^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$",
    ];

    /// <summary>Compares a recorded revision of a schema with the current one, both ways.</summary>
    /// <param name="recorded">The recorded revision's schema document.</param>
    /// <param name="current">The current revision's schema document.</param>
    /// <param name="data">What the schemas describe, as the reasons name it: <c>events</c>, or an agent's <c>state</c>.</param>
    /// <returns>Why readers of either can't read events of the other: none when they're compatible.</returns>
    /// <exception cref="FormatException">A schema refers to a part of a document that isn't there.</exception>
    public static IReadOnlyList<SchemaIncompatibility> Compare(JsonElement recorded, JsonElement current, string data = "events")
    {
        var problems = new List<SchemaIncompatibility>();
        new Check(recorded, current, CompatibilityDirection.Backward, data).Run(problems);
        new Check(current, recorded, CompatibilityDirection.Forward, data).Run(problems);
        return problems;
    }

    /// <summary>Whether readers of one schema read every event that another's writers write.</summary>
    private sealed class Check(JsonElement writerRoot, JsonElement readerRoot, CompatibilityDirection direction, string data)
    {
        private string Events => direction == CompatibilityDirection.Backward ? $"the recorded revision's {data}" : $"this revision's {data}";

        private string Readers => direction == CompatibilityDirection.Backward ? "this revision's readers" : "the recorded revision's readers";

        public void Run(List<SchemaIncompatibility> problems) => Readable(new(writerRoot, "#"), new(readerRoot, "#"), "$", problems, []);

        private void Readable(Node writer, Node reader, string path, List<SchemaIncompatibility> problems, HashSet<(string Writer, string Reader)> visited)
        {
            writer = Resolve(writer, writerRoot);
            reader = Resolve(reader, readerRoot);

            // A recursive schema refers back to where it started: what holds there, holds.
            if (!visited.Add((writer.Pointer, reader.Pointer)))
            {
                return;
            }

            void Add(string reason) => problems.Add(new(direction, path, reason));

            if (TakesAnything(reader.Schema) || writer.Schema.ValueKind == JsonValueKind.False)
            {
                return;
            }

            if (reader.Schema.ValueKind == JsonValueKind.False)
            {
                Add($"{Readers} take no value here, and {Events} can hold one");
                return;
            }

            if (TakesAnything(writer.Schema))
            {
                Add($"{Events} can hold any JSON value here, and {Readers} take only some");
                return;
            }

            var w = writer.Schema;
            var r = reader.Schema;
            if (w.TryGetProperty("anyOf", out var writerForms))
            {
                // Each of the writer's forms, such as each derived type of a polymorphic payload, must be readable.
                for (var form = 0; form < writerForms.GetArrayLength(); form++)
                {
                    var merged = Merge(writer, writerRoot, form);
                    Readable(merged, reader, path + FormLabel(merged.Schema, form), problems, visited);
                }

                return;
            }

            if (r.TryGetProperty("anyOf", out _))
            {
                ReadableByAForm(writer, reader, path, problems, visited);
                return;
            }

            var writes = Types(w);
            var takes = Types(r);
            foreach (var type in writes.Where(type => !Takes(takes, type)).Order(StringComparer.Ordinal))
            {
                Add($"{Events} can hold {Describe(type)}, which {Readers} don't take");
            }

            CheckValues(w, r, takes, Add);
            if (writes.Contains("string"))
            {
                CheckStrings(w, r, Add);
            }

            if (writes.Contains("integer") || writes.Contains("number"))
            {
                CheckNumbers(w, r, Add);
            }

            if (writes.Contains("object"))
            {
                CheckObjects(writer, reader, path, problems, visited);
            }

            if (writes.Contains("array"))
            {
                CheckBound(w, r, "minItems", lower: true, "items", Add);
                CheckBound(w, r, "maxItems", lower: false, "items", Add);
                if (IsTrue(r, "uniqueItems") && !IsTrue(w, "uniqueItems"))
                {
                    Add($"{Readers} take only arrays without duplicates, and {Events} can hold duplicates");
                }

                Readable(Child(writer, "items") ?? Anything(writer, "items"), Child(reader, "items") ?? Anything(reader, "items"), path + "[*]", problems, visited);
            }

            foreach (var keyword in KeywordsOf(w).Union(KeywordsOf(r)).Where(keyword => !Known.Contains(keyword)).Order(StringComparer.Ordinal))
            {
                if (Canonical(w, keyword) != Canonical(r, keyword))
                {
                    Add($"'{keyword}' differs between the revisions, which this check can't judge");
                }
            }
        }

        // A reader with several forms reads an event if one of its forms does: for a polymorphic payload, the form with the
        // event's discriminator.
        private void ReadableByAForm(Node writer, Node reader, string path, List<SchemaIncompatibility> problems, HashSet<(string Writer, string Reader)> visited)
        {
            var forms = Enumerable.Range(0, reader.Schema.GetProperty("anyOf").GetArrayLength()).Select(form => Merge(reader, readerRoot, form)).ToList();
            if (Discriminator(writer.Schema, forms) is { } discriminator)
            {
                var matching = forms.Where(form => ConstOf(form.Schema, discriminator.Name) == discriminator.Value).ToList();
                if (matching.Count == 0)
                {
                    problems.Add(new(direction, Member(path, discriminator.Name), $"{Events} can hold {discriminator.Value}, a form that {Readers} don't know"));
                    return;
                }

                forms = matching;
            }

            List<SchemaIncompatibility>? closest = null;
            foreach (var form in forms)
            {
                var trial = new List<SchemaIncompatibility>();
                var tried = new HashSet<(string Writer, string Reader)>(visited);
                Readable(writer, form, path, trial, tried);
                if (trial.Count == 0)
                {
                    visited.UnionWith(tried);
                    return;
                }

                if (closest is null || trial.Count < closest.Count)
                {
                    closest = trial;
                }
            }

            if (forms.Count > 1)
            {
                problems.Add(new(direction, path, $"{Events} can take a form that none of {Readers}' forms takes; the closest differs as follows"));
            }

            problems.AddRange(closest!);
        }

        private void CheckValues(JsonElement w, JsonElement r, HashSet<string> takes, Action<string> add)
        {
            if (Values(r) is not { } taken)
            {
                return;
            }

            if (Values(w) is not { } written)
            {
                add($"{Readers} take only {string.Join(", ", taken.Order(StringComparer.Ordinal))}, and {Events} can hold other values");
                return;
            }

            // A value whose type the readers don't take is reported with its type.
            foreach (var value in written.Order(StringComparer.Ordinal).Where(value => !taken.Contains(value) && Takes(takes, TypeOf(JsonElementOf(value)))))
            {
                add($"{Events} can hold {value}, which {Readers} don't take");
            }
        }

        private void CheckStrings(JsonElement w, JsonElement r, Action<string> add)
        {
            foreach (var (keyword, what) in (ReadOnlySpan<(string, string)>)[("format", "in the format"), ("contentEncoding", "encoded as"), ("pattern", "that match")])
            {
                if (r.TryGetProperty(keyword, out var taken) && Canonical(w, keyword) != Canonical(r, keyword) && !(keyword == "pattern" && NumbersWithin(w, r)))
                {
                    add($"{Readers} take only strings {what} {taken.GetRawText()}, and {Events} can hold other strings");
                }
            }

            CheckBound(w, r, "minLength", lower: true, "characters", add);
            CheckBound(w, r, "maxLength", lower: false, "characters", add);
        }

        private void CheckNumbers(JsonElement w, JsonElement r, Action<string> add)
        {
            var (writerLow, writerLowExclusive) = Limit(w, "minimum", "exclusiveMinimum", lower: true);
            var (readerLow, readerLowExclusive) = Limit(r, "minimum", "exclusiveMinimum", lower: true);
            if (readerLow is { } low && (writerLow is not { } written || written < low || (written == low && readerLowExclusive && !writerLowExclusive)))
            {
                add($"{Readers} take only numbers {(readerLowExclusive ? "above" : "from")} {Format(low)}, and {Events} can hold smaller ones");
            }

            var (writerHigh, writerHighExclusive) = Limit(w, "maximum", "exclusiveMaximum", lower: false);
            var (readerHigh, readerHighExclusive) = Limit(r, "maximum", "exclusiveMaximum", lower: false);
            if (readerHigh is { } high && (writerHigh is not { } writtenHigh || writtenHigh > high || (writtenHigh == high && readerHighExclusive && !writerHighExclusive)))
            {
                add($"{Readers} take only numbers {(readerHighExclusive ? "below" : "up to")} {Format(high)}, and {Events} can hold larger ones");
            }
        }

        private void CheckObjects(Node writer, Node reader, string path, List<SchemaIncompatibility> problems, HashSet<(string Writer, string Reader)> visited)
        {
            var w = writer.Schema;
            var r = reader.Schema;
            var written = Properties(writer);
            var read = Properties(reader);
            var writerRequires = Required(w);
            foreach (var name in Required(r).Where(name => !writerRequires.Contains(name)).Order(StringComparer.Ordinal))
            {
                problems.Add(new(direction, Member(path, name), $"{Readers} need it, and {Events} can lack it"));
            }

            // An object without additionalProperties holds the properties it declares; a reader without it ignores others.
            var readerExtra = Child(reader, "additionalProperties");
            foreach (var (name, property) in written)
            {
                if (read.TryGetValue(name, out var readProperty))
                {
                    Readable(property, readProperty, Member(path, name), problems, visited);
                }
                else if (readerExtra is { } extra)
                {
                    Readable(property, extra, Member(path, name), problems, visited);
                }
            }

            if (Child(writer, "additionalProperties") is { } writerExtra && writerExtra.Schema.ValueKind != JsonValueKind.False)
            {
                foreach (var (name, readProperty) in read.Where(property => !written.ContainsKey(property.Key)))
                {
                    Readable(writerExtra, readProperty, Member(path, name), problems, visited);
                }

                if (readerExtra is { } extra)
                {
                    Readable(writerExtra, extra, path + ".*", problems, visited);
                }
            }

            void Add(string reason) => problems.Add(new(direction, path, reason));
            CheckBound(w, r, "minProperties", lower: true, "properties", Add);
            CheckBound(w, r, "maxProperties", lower: false, "properties", Add);
        }

        // A bound of a length or a size: a reader's lower bound must be at or below the writer's, and its upper bound at or above.
        private void CheckBound(JsonElement w, JsonElement r, string keyword, bool lower, string unit, Action<string> add)
        {
            if (!r.TryGetProperty(keyword, out var taken) || !taken.TryGetDouble(out var bound))
            {
                return;
            }

            var written = w.TryGetProperty(keyword, out var writerBound) && writerBound.TryGetDouble(out var value) ? value : (double?)null;
            if (lower ? !(written >= bound) : !(written <= bound))
            {
                add($"{Readers} take {(lower ? "at least" : "at most")} {Format(bound)} {unit} ({keyword}), and {Events} can hold {(lower ? "fewer" : "more")}");
            }
        }

        private static Node Resolve(Node node, JsonElement root)
        {
            for (var hops = 0; node.Schema.ValueKind == JsonValueKind.Object && node.Schema.TryGetProperty("$ref", out var reference); hops++)
            {
                if (hops == 64 || reference.GetString() is not { } pointer || !pointer.StartsWith('#'))
                {
                    throw new FormatException($"The schema refers to '{reference.GetRawText()}' from {node.Pointer}, which isn't a part of the same document that this check can find.");
                }

                node = new(Navigate(root, pointer), pointer);
            }

            return node;
        }

        private static JsonElement Navigate(JsonElement root, string pointer)
        {
            var current = root;
            foreach (var segment in pointer.Length > 1 ? Uri.UnescapeDataString(pointer[1..]).Split('/')[1..] : [])
            {
                var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                current = current.ValueKind switch
                {
                    JsonValueKind.Object when current.TryGetProperty(name, out var child) => child,
                    JsonValueKind.Array when int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < current.GetArrayLength() => current[index],
                    _ => throw new FormatException($"The schema refers to '{pointer}', which isn't in the document."),
                };
            }

            return current;
        }

        // One form of a schema with several: the form's keywords on top of the schema's own, with their properties and their
        // required properties together, as the exporter writes a polymorphic payload.
        private static Node Merge(Node node, JsonElement root, int index)
        {
            var form = Resolve(new(node.Schema.GetProperty("anyOf")[index], $"{node.Pointer}/anyOf/{index}"), root);
            var merged = new JsonObject();
            foreach (var property in node.Schema.EnumerateObject().Where(property => property.Name != "anyOf"))
            {
                merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }

            if (form.Schema.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in form.Schema.EnumerateObject())
                {
                    var value = JsonNode.Parse(property.Value.GetRawText());
                    switch (property.Name)
                    {
                        case "properties" when merged["properties"] is JsonObject properties && value is JsonObject added:
                            foreach (var (name, schema) in added.ToList())
                            {
                                added.Remove(name);
                                properties[name] = schema;
                            }

                            break;
                        case "required" when merged["required"] is JsonArray required && value is JsonArray added:
                            var names = required.Select(name => name!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                            foreach (var name in added.Select(name => name!.GetValue<string>()).Where(names.Add).ToList())
                            {
                                required.Add(JsonValue.Create(name));
                            }

                            break;
                        default:
                            merged[property.Name] = value;
                            break;
                    }
                }
            }

            // A pointer of its own, which no reference can reach: '|' never appears in the exporter's pointers.
            return new(ToElement(merged), $"{node.Pointer}/anyOf/{index}|merged");
        }

        // The property whose constant tells the writer's form apart, which some form of the reader's has too.
        private static (string Name, string Value)? Discriminator(JsonElement writer, List<Node> forms)
        {
            foreach (var property in writer.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object ? properties.EnumerateObject() : default)
            {
                if (property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("const", out var value)
                    && forms.Any(form => ConstOf(form.Schema, property.Name) is not null))
                {
                    return (property.Name, JsonCanonicalizer.Canonicalize(value));
                }
            }

            return null;
        }

        private static string FormLabel(JsonElement form, int index)
        {
            foreach (var property in form.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object ? properties.EnumerateObject() : default)
            {
                if (property.Value.ValueKind == JsonValueKind.Object && property.Value.TryGetProperty("const", out var value))
                {
                    return $"<{property.Name}={JsonCanonicalizer.Canonicalize(value)}>";
                }
            }

            return $"<form {index}>";
        }

        private static string? ConstOf(JsonElement schema, string property) =>
            schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            && properties.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("const", out var constant)
                ? JsonCanonicalizer.Canonicalize(constant)
                : null;

        private static Dictionary<string, Node> Properties(Node node) =>
            node.Schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
                ? properties.EnumerateObject().ToDictionary(
                    property => property.Name,
                    property => new Node(property.Value, $"{node.Pointer}/properties/{Escape(property.Name)}"),
                    StringComparer.Ordinal)
                : new(StringComparer.Ordinal);

        private static HashSet<string> Required(JsonElement schema) =>
            schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
                ? required.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!).ToHashSet(StringComparer.Ordinal)
                : new(StringComparer.Ordinal);

        private static Node? Child(Node node, string keyword) =>
            node.Schema.TryGetProperty(keyword, out var child) ? new Node(child, $"{node.Pointer}/{keyword}") : null;

        private static Node Anything(Node node, string keyword) => new(JsonElementOf("true"), $"{node.Pointer}/{keyword}");
    }

    /// <summary>A schema where it is in its document: its JSON pointer tells it apart from others, for recursion.</summary>
    private readonly record struct Node(JsonElement Schema, string Pointer);

    // The types that a schema's writers write, or its readers take.
    private static HashSet<string> Types(JsonElement schema)
    {
        HashSet<string> types;
        if (schema.TryGetProperty("type", out var type))
        {
            types = type.ValueKind == JsonValueKind.Array
                ? [.. type.EnumerateArray().Select(item => item.GetString() ?? string.Empty)]
                : [type.GetString() ?? string.Empty];
        }
        else if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            types = [.. values.EnumerateArray().Select(TypeOf)];
        }
        else if (schema.TryGetProperty("const", out var value))
        {
            types = [TypeOf(value)];
        }
        else
        {
            types = [.. AllTypes];
        }

        return types;
    }

    private static bool Takes(HashSet<string> types, string type) => types.Contains(type) || (type == "integer" && types.Contains("number"));

    // Whether the numbers that one of the exporter's patterns for numbers in strings matches all match the other's: an
    // integer's are a decimal's, and a decimal's are any number's.
    private static bool NumbersWithin(JsonElement writer, JsonElement reader) =>
        writer.TryGetProperty("pattern", out var written) && reader.TryGetProperty("pattern", out var taken)
        && Array.IndexOf(NumberPatterns, written.GetString()) is var inner and >= 0
        && Array.IndexOf(NumberPatterns, taken.GetString()) is var outer && inner <= outer;

    private static string TypeOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => value.TryGetInt64(out _) || (value.TryGetDouble(out var number) && double.IsInteger(number)) ? "integer" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        JsonValueKind.Object => "object",
        _ => "array",
    };

    private static string Describe(string type) => type switch
    {
        "null" => "null",
        "integer" => "an integer",
        "array" => "an array",
        "object" => "an object",
        _ => $"a {type}",
    };

    // The values that a schema allows, in their canonical form, if it allows only some.
    private static HashSet<string>? Values(JsonElement schema) =>
        schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Select(value => JsonCanonicalizer.Canonicalize(value)).ToHashSet(StringComparer.Ordinal)
            : schema.TryGetProperty("const", out var value) ? [JsonCanonicalizer.Canonicalize(value)] : null;

    private static bool TakesAnything(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.True || (schema.ValueKind == JsonValueKind.Object && KeywordsOf(schema).All(Annotations.Contains));

    private static IEnumerable<string> KeywordsOf(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object ? schema.EnumerateObject().Select(property => property.Name).Where(name => !Annotations.Contains(name)) : [];

    private static string? Canonical(JsonElement schema, string keyword) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(keyword, out var value) ? JsonCanonicalizer.Canonicalize(value) : null;

    private static bool IsTrue(JsonElement schema, string keyword) => schema.TryGetProperty(keyword, out var value) && value.ValueKind == JsonValueKind.True;

    // The tighter of a schema's inclusive and exclusive limits on one side, if it has either.
    private static (double? Limit, bool Exclusive) Limit(JsonElement schema, string inclusive, string exclusive, bool lower)
    {
        double? limit = schema.TryGetProperty(inclusive, out var value) && value.TryGetDouble(out var number) ? number : null;
        var isExclusive = false;
        if (schema.TryGetProperty(exclusive, out var exclusiveValue) && exclusiveValue.TryGetDouble(out var exclusiveNumber)
            && (limit is not { } current || (lower ? exclusiveNumber >= current : exclusiveNumber <= current)))
        {
            (limit, isExclusive) = (exclusiveNumber, true);
        }

        return (limit, isExclusive);
    }

    private static string Format(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    // A property in a path: $.name, or $['name'] when the name isn't a plain one.
    private static string Member(string path, string name) => PlainName().IsMatch(name) ? $"{path}.{name}" : $"{path}['{name.Replace("'", "\\'", StringComparison.Ordinal)}']";

    private static JsonElement JsonElementOf(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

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

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_-]*$")]
    private static partial Regex PlainName();
}
