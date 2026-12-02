using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Spikes.Declarative.Definitions;

/// <summary>A 1-based line and column in a definition's source.</summary>
public readonly record struct SourcePosition(int Line, int Column);

/// <summary>Where a node of a definition came from.</summary>
/// <param name="Value">Where the node's value starts.</param>
/// <param name="Key">Where the key of the mapping entry that holds the node starts, if a mapping holds it.</param>
/// <param name="PlainScalar">The text of a plain (unquoted) scalar, which YAML typed by its content; null for any other node.</param>
public sealed record NodeSource(SourcePosition Value, SourcePosition? Key, string? PlainScalar)
{
    /// <summary>Where an editor shows the node: at its key if it has one.</summary>
    public SourcePosition Position => Key ?? Value;
}

/// <summary>A definition read from YAML: its JSON form, and the source of each node by JSON Pointer.</summary>
public sealed record YamlDefinition(JsonNode? Root, IReadOnlyDictionary<string, NodeSource> Sources);

/// <summary>Bounds on what a definition may be, so a hostile one can't exhaust the registry.</summary>
public sealed record DefinitionLimits
{
    public int MaxCharacters { get; init; } = 256 * 1024;

    public int MaxDepth { get; init; } = 32;
}

/// <summary>A definition that isn't valid YAML, or uses YAML that definitions don't allow.</summary>
public sealed class YamlDefinitionException(SourcePosition position, string message) : Exception(message)
{
    public SourcePosition Position { get; } = position;
}

/// <summary>
/// Reads one YAML document into JSON. Plain scalars are typed by the YAML 1.2 core schema, so <c>no</c> stays a
/// string while <c>1.10</c> is a number, as in any YAML 1.2 parser; quoted and block scalars are strings. Definitions are
/// data that may come from a coding agent, so anchors and aliases (which can expand exponentially), merge keys,
/// duplicate keys, tags other than YAML's own, and more than one document are rejected, and size and depth are bounded.
/// </summary>
public static partial class YamlDefinitionReader
{
    private const string CoreTagPrefix = "tag:yaml.org,2002:";

    public static YamlDefinition Read(string text, DefinitionLimits limits)
    {
        if (text.Length > limits.MaxCharacters)
        {
            throw new YamlDefinitionException(new(1, 1), $"The definition has {text.Length:N0} characters; the limit is {limits.MaxCharacters:N0}.");
        }

        var sources = new Dictionary<string, NodeSource>(StringComparer.Ordinal);
        var parser = new Parser(new StringReader(text));
        try
        {
            parser.Consume<StreamStart>();
            if (parser.Accept<StreamEnd>(out _))
            {
                throw new YamlDefinitionException(new(1, 1), "The definition is empty.");
            }

            parser.Consume<DocumentStart>();
            var root = ReadNode(parser, "", null, 0, sources, limits);
            parser.Consume<DocumentEnd>();
            if (parser.Accept<DocumentStart>(out var next))
            {
                throw new YamlDefinitionException(PositionOf(next.Start), "A definition is one YAML document, and this is a second one: register each definition on its own.");
            }

            parser.Consume<StreamEnd>();
            return new(root, sources);
        }
        catch (YamlException exception)
        {
            throw new YamlDefinitionException(PositionOf(exception.Start), $"Invalid YAML: {WithoutPosition(exception.Message)}");
        }
    }

    /// <summary>Escapes a property name as a JSON Pointer token (RFC 6901).</summary>
    public static string Token(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static JsonNode? ReadNode(
        IParser parser, string pointer, SourcePosition? key, int depth, Dictionary<string, NodeSource> sources, DefinitionLimits limits)
    {
        var current = parser.Current!;
        if (current is AnchorAlias alias)
        {
            throw new YamlDefinitionException(PositionOf(alias.Start), $"Aliases (*{alias.Value}) aren't allowed in definitions: write the value out.");
        }

        if (current is NodeEvent { Anchor.IsEmpty: false } anchored)
        {
            throw new YamlDefinitionException(PositionOf(anchored.Start), $"Anchors (&{anchored.Anchor}) aren't allowed in definitions.");
        }

        if (depth > limits.MaxDepth)
        {
            throw new YamlDefinitionException(PositionOf(current.Start), $"The definition nests deeper than {limits.MaxDepth} levels.");
        }

        switch (current)
        {
            case Scalar scalar:
                parser.MoveNext();
                var plain = scalar.Style == ScalarStyle.Plain && scalar.Tag.IsEmpty;
                sources[pointer] = new(PositionOf(scalar.Start), key, plain ? scalar.Value : null);
                return ScalarValue(scalar);

            case SequenceStart sequence:
                RejectTag(sequence, "seq");
                parser.MoveNext();
                sources[pointer] = new(PositionOf(sequence.Start), key, null);
                var array = new JsonArray();
                while (!parser.TryConsume<SequenceEnd>(out _))
                {
                    array.Add(ReadNode(parser, $"{pointer}/{array.Count}", null, depth + 1, sources, limits));
                }

                return array;

            case MappingStart mapping:
                RejectTag(mapping, "map");
                parser.MoveNext();
                sources[pointer] = new(PositionOf(mapping.Start), key, null);
                var properties = new JsonObject();
                var keys = new Dictionary<string, SourcePosition>(StringComparer.Ordinal);
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    if (parser.Current is not Scalar { Anchor.IsEmpty: true } name || (!name.Tag.IsEmpty && name.Tag.Value != CoreTagPrefix + "str"))
                    {
                        throw new YamlDefinitionException(PositionOf(parser.Current!.Start), "Mapping keys must be plain strings.");
                    }

                    parser.MoveNext();
                    var at = PositionOf(name.Start);
                    if (name is { Value: "<<", Style: ScalarStyle.Plain })
                    {
                        throw new YamlDefinitionException(at, "Merge keys (<<) aren't allowed in definitions.");
                    }

                    if (keys.TryGetValue(name.Value, out var first))
                    {
                        throw new YamlDefinitionException(at, $"Duplicate key '{name.Value}': line {first.Line} already sets it.");
                    }

                    keys[name.Value] = at;
                    properties[name.Value] = ReadNode(parser, $"{pointer}/{Token(name.Value)}", at, depth + 1, sources, limits);
                }

                return properties;

            default:
                throw new YamlDefinitionException(PositionOf(current.Start), $"Unexpected YAML: {current}.");
        }
    }

    private static void RejectTag(NodeEvent node, string allowed)
    {
        if (!node.Tag.IsEmpty && node.Tag.Value != CoreTagPrefix + allowed)
        {
            throw new YamlDefinitionException(PositionOf(node.Start), $"The tag {AsWritten(node.Tag.Value)} isn't allowed in definitions.");
        }
    }

    private static JsonNode? ScalarValue(Scalar scalar)
    {
        var value = scalar.Value;
        if (!scalar.Tag.IsEmpty)
        {
            var tag = scalar.Tag.Value;
            return tag switch
            {
                "!" or CoreTagPrefix + "str" => JsonValue.Create(value),
                CoreTagPrefix + "null" when IsNull(value) => null,
                CoreTagPrefix + "bool" when Boolean(value) is { } boolean => JsonValue.Create(boolean),
                CoreTagPrefix + "int" or CoreTagPrefix + "float" when Number(scalar) is { } number => number,
                _ => throw new YamlDefinitionException(PositionOf(scalar.Start), $"The tag {AsWritten(tag)} isn't allowed here, or doesn't fit '{value}'."),
            };
        }

        if (scalar.Style != ScalarStyle.Plain)
        {
            return JsonValue.Create(value);
        }

        if (IsNull(value))
        {
            return null;
        }

        return Boolean(value) is { } flag ? JsonValue.Create(flag) : Number(scalar) ?? JsonValue.Create(value);
    }

    private static bool IsNull(string value) => value is "" or "~" or "null" or "Null" or "NULL";

    private static bool? Boolean(string value) => value switch
    {
        "true" or "True" or "TRUE" => true,
        "false" or "False" or "FALSE" => false,
        _ => null,
    };

    private static JsonNode? Number(Scalar scalar)
    {
        var value = scalar.Value;
        if (Integer().IsMatch(value))
        {
            return long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
                ? JsonValue.Create(integer)
                : JsonValue.Create(double.Parse(value, CultureInfo.InvariantCulture));
        }

        if (value.StartsWith("0o", StringComparison.Ordinal) && Octal().IsMatch(value))
        {
            return JsonValue.Create(Convert.ToInt64(value[2..], 8));
        }

        if (value.StartsWith("0x", StringComparison.Ordinal) && Hexadecimal().IsMatch(value))
        {
            return JsonValue.Create(long.Parse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
        }

        if (Float().IsMatch(value))
        {
            return JsonValue.Create(double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture));
        }

        if (NotANumber().IsMatch(value))
        {
            throw new YamlDefinitionException(PositionOf(scalar.Start), $"'{value}' is a YAML number that JSON can't represent; quote it if it's text.");
        }

        return null;
    }

    private static SourcePosition PositionOf(Mark mark) => new((int)mark.Line, (int)mark.Column);

    /// <summary>A tag as YAML writes it: the parser expands <c>!!</c> to YAML's own prefix.</summary>
    private static string AsWritten(string tag) => tag.StartsWith(CoreTagPrefix, StringComparison.Ordinal) ? "!!" + tag[CoreTagPrefix.Length..] : tag;

    private static string WithoutPosition(string message) => PositionPrefix().Replace(message, "");

    [GeneratedRegex("^[-+]?[0-9]+$")]
    private static partial Regex Integer();

    [GeneratedRegex("^0o[0-7]+$")]
    private static partial Regex Octal();

    [GeneratedRegex("^0x[0-9a-fA-F]+$")]
    private static partial Regex Hexadecimal();

    [GeneratedRegex("^[-+]?(\\.[0-9]+|[0-9]+(\\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex Float();

    [GeneratedRegex("^([-+]?\\.(inf|Inf|INF)|\\.(nan|NaN|NAN))$")]
    private static partial Regex NotANumber();

    [GeneratedRegex("^\\(Line: \\d+, Col: \\d+, Idx: \\d+\\) - \\(Line: \\d+, Col: \\d+, Idx: \\d+\\): ")]
    private static partial Regex PositionPrefix();
}
