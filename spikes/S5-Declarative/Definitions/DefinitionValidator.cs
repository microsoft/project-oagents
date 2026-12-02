using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Spikes.Declarative.Definitions;

/// <summary>A problem with a definition, at a line and column of its source.</summary>
[GenerateSerializer, Immutable, Alias("oagents.spike.s5.definition-error.v1")]
public sealed record DefinitionError(
    [property: Id(0)] string Source,
    [property: Id(1)] int Line,
    [property: Id(2)] int Column,
    [property: Id(3)] string Path,
    [property: Id(4)] string Message)
{
    public override string ToString() => Path.Length == 0 ? $"{Source}:{Line}:{Column}: {Message}" : $"{Source}:{Line}:{Column}: {Path}: {Message}";
}

/// <summary>A valid definition: the model, its canonical JSON (RFC 8785) and the SHA-256 digest of that JSON.</summary>
public sealed record ValidatedDefinition(AgentResource Resource, string CanonicalJson, string Digest);

public sealed record ValidationResult(ValidatedDefinition? Definition, IReadOnlyList<DefinitionError> Errors)
{
    public bool IsValid => Definition is not null;
}

/// <summary>
/// Validates a definition the way the registry, a CLI or an MCP tool would: YAML, then the published JSON Schema, then
/// references to what the runtime provides. Errors name the line, the column and the property, and say how to fix them.
/// Valid definitions are canonicalized and digested, so equal content gets equal digests however it was formatted.
/// </summary>
public sealed partial class DefinitionValidator(RuntimeCatalog catalog, DefinitionLimits limits)
{
    private static readonly Lazy<JsonSchema> Schema = new(() => JsonSchema.FromText(DefinitionSchemas.AgentSchemaText));
    private static readonly Lazy<JsonObject> SchemaDocument = new(() => DefinitionSchemas.AgentSchema);

    public DefinitionValidator(RuntimeCatalog catalog)
        : this(catalog, new DefinitionLimits())
    {
    }

    public ValidationResult Validate(string text, string source = "definition.yaml")
    {
        YamlDefinition document;
        try
        {
            document = YamlDefinitionReader.Read(text, limits);
        }
        catch (YamlDefinitionException exception)
        {
            return Failed(new DefinitionError(source, exception.Position.Line, exception.Position.Column, "", exception.Message));
        }

        using var json = JsonDocument.Parse(document.Root?.ToJsonString() ?? "null");
        var errors = new Errors(source, document);
        var results = Schema.Value.Evaluate(json.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List, IncludeApplicatorErrors = false });
        if (!results.IsValid)
        {
            foreach (var node in (results.Details ?? []).Where(node => node.Errors is { Count: > 0 }))
            {
                foreach (var (keyword, message) in node.Errors!)
                {
                    DescribeSchemaError(errors, keyword, message, node.EvaluationPath.ToString(), node.InstanceLocation.ToString(), document);
                }
            }

            return Failed(errors);
        }

        AgentResource resource;
        try
        {
            resource = json.RootElement.Deserialize(DefinitionJsonContext.Default.AgentResource)!;
        }
        catch (JsonException exception)
        {
            errors.Add(PointerOf(exception.Path), exception.Message);
            return Failed(errors);
        }

        CheckReferences(resource, errors);
        if (errors.Count > 0)
        {
            return Failed(errors);
        }

        var canonical = JsonCanonicalizer.Canonicalize(JsonSerializer.SerializeToElement(resource, DefinitionJsonContext.Default.AgentResource));
        return new(new(resource, canonical, DigestOf(canonical)), []);
    }

    public static string DigestOf(string canonicalJson) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));

    /// <summary>Formats a JSON Pointer as a path people read: <c>spec.tools[0].function.ref</c>.</summary>
    public static string PathOf(string pointer)
    {
        var path = new StringBuilder();
        foreach (var token in Tokens(pointer))
        {
            if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                path.Append(CultureInfo.InvariantCulture, $"[{index}]");
            }
            else if (Identifier().IsMatch(token))
            {
                path.Append(path.Length == 0 ? "" : ".").Append(token);
            }
            else
            {
                path.Append(CultureInfo.InvariantCulture, $"[\"{token}\"]");
            }
        }

        return path.ToString();
    }

    private void CheckReferences(AgentResource resource, Errors errors)
    {
        if (resource.Spec.Model?.Ref is { } model && !catalog.Models.Contains(model))
        {
            errors.Add("/spec/model/ref", Unknown("model", model, catalog.Models, "The runtime provides"));
        }

        var tools = resource.Spec.Tools ?? [];
        var available = catalog.Tools.Keys.Order(StringComparer.Ordinal).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < tools.Count; i++)
        {
            var name = tools[i].Function.Ref;
            if (!catalog.Tools.ContainsKey(name))
            {
                errors.Add($"/spec/tools/{i}/function/ref", Unknown("tool", name, available, "The runtime provides"));
            }
            else if (!seen.Add(name))
            {
                errors.Add($"/spec/tools/{i}/function/ref", $"the tool '{name}' is listed twice.");
            }
        }

        if (resource.Metadata.Labels?.GetValueOrDefault(ResourceMetadata.VersionLabel) is { } version && !SemanticVersion().IsMatch(version))
        {
            errors.Add(
                $"/metadata/labels/{YamlDefinitionReader.Token(ResourceMetadata.VersionLabel)}",
                $"'{version}' isn't a semantic version such as 1.2.0 (build metadata after '+' can't appear in a label).");
        }
    }

    private static void DescribeSchemaError(Errors errors, string keyword, string message, string schemaPath, string instancePath, YamlDefinition document)
    {
        var schema = Navigate(SchemaDocument.Value, schemaPath);
        var instance = Navigate(document.Root, instancePath);

        // A closed object's 'additionalProperties: false' rejects each property it doesn't declare.
        if (schemaPath.EndsWith("/additionalProperties", StringComparison.Ordinal) && schema is JsonValue closed && closed.GetValueKind() == JsonValueKind.False)
        {
            var name = Tokens(instancePath).Last();
            var allowed = (Navigate(SchemaDocument.Value, schemaPath[..^"/additionalProperties".Length]) as JsonObject)?["properties"] is JsonObject properties
                ? properties.Select(property => property.Key).ToList()
                : [];
            errors.Add(instancePath, Unknown("property", name, allowed, "Allowed here"), atKey: true);
            return;
        }

        switch (keyword)
        {
            case "type":
                var expected = schema?["type"] is JsonArray types
                    ? types.Select(type => (string)type!).Where(type => type != "null").ToList()
                    : [(string)schema!["type"]!];
                var actual = KindOf(instance);
                var hint = expected.Contains("string") && document.Sources.GetValueOrDefault(instancePath)?.PlainScalar is { } raw
                    ? $"; unquoted, YAML reads {raw} as {actual}, so quote it: \"{raw}\""
                    : "";
                errors.Add(instancePath, $"expected {string.Join(" or ", expected.Select(Article))}, but found {actual}{hint}.");
                break;

            case "required":
                var present = (instance as JsonObject)?.Select(property => property.Key).ToHashSet(StringComparer.Ordinal) ?? [];
                foreach (var missing in (schema?["required"] as JsonArray ?? []).Select(name => (string)name!).Where(name => !present.Contains(name)))
                {
                    errors.Add(instancePath, $"the required property '{missing}' is missing.", atKey: true);
                }

                break;

            case "const":
                errors.Add(instancePath, $"must be '{schema?["const"]}', not '{instance}'.");
                break;

            case "pattern":
                var rule = schema?["description"] is { } description ? $" {description}" : $" It must match {schema?["pattern"]}.";
                errors.Add(instancePath, $"'{instance}' isn't valid.{rule}");
                break;

            case "minimum":
                errors.Add(instancePath, $"must be at least {schema?["minimum"]}, but is {instance}.");
                break;

            case "maximum":
                errors.Add(instancePath, $"must be at most {schema?["maximum"]}, but is {instance}.");
                break;

            case "minLength":
                errors.Add(instancePath, (int)schema!["minLength"]! == 1 ? "must not be empty." : $"must have at least {schema["minLength"]} characters.");
                break;

            case "maxLength":
                errors.Add(instancePath, $"must have at most {schema?["maxLength"]} characters, but has {instance?.GetValue<string>().Length}.");
                break;

            default:
                errors.Add(instancePath, message);
                break;
        }
    }

    private static string KindOf(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "an object",
        JsonArray => "an array",
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            JsonValueKind.True or JsonValueKind.False => "a boolean",
            _ => "a value",
        },
        _ => "a value",
    };

    private static string Article(string type) => type switch
    {
        "object" or "array" or "integer" => $"an {type}",
        _ => $"a {type}",
    };

    private static JsonNode? Navigate(JsonNode? node, string pointer)
    {
        foreach (var token in Tokens(pointer))
        {
            node = node switch
            {
                JsonObject properties => properties[token],
                JsonArray items when int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < items.Count => items[index],
                _ => null,
            };
        }

        return node;
    }

    private static IEnumerable<string> Tokens(string pointer) =>
        pointer.Length == 0
            ? []
            : pointer[1..].Split('/').Select(token => token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));

    /// <summary>Converts a System.Text.Json path (<c>$.spec.tools[0]['a/b']</c>) to a JSON Pointer.</summary>
    private static string PointerOf(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        return string.Concat(JsonPathSegment().Matches(path).Select(match =>
            "/" + YamlDefinitionReader.Token(match.Groups["name"].Success ? match.Groups["name"].Value
                : match.Groups["quoted"].Success ? match.Groups["quoted"].Value
                : match.Groups["index"].Value)));
    }

    /// <summary>Says that a name is unknown, and suggests the closest known name if one is a typo away; otherwise lists them.</summary>
    private static string Unknown(string what, string name, IEnumerable<string> known, string listing)
    {
        var candidates = known.ToList();
        var closest = candidates
            .Select(candidate => (Candidate: candidate, Distance: Distance(name, candidate)))
            .Where(match => match.Distance <= (name.Length <= 4 ? 1 : 2))
            .OrderBy(match => match.Distance)
            .FirstOrDefault();
        return closest.Candidate is not null
            ? $"unknown {what} '{name}'; did you mean '{closest.Candidate}'?"
            : $"unknown {what} '{name}'. {listing}: {string.Join(", ", candidates)}.";
    }

    /// <summary>The optimal string alignment distance: insertions, deletions, substitutions and adjacent transpositions.</summary>
    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++)
        {
            d[i, 0] = i;
        }

        for (var j = 0; j <= b.Length; j++)
        {
            d[0, j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                {
                    d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
                }
            }
        }

        return d[a.Length, b.Length];
    }

    private static ValidationResult Failed(DefinitionError error) => new(null, [error]);

    private static ValidationResult Failed(Errors errors) => new(null, errors.Sorted());

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex Identifier();

    [GeneratedRegex("\\.(?<name>[^.\\[]+)|\\['(?<quoted>[^']*)'\\]|\\[(?<index>\\d+)\\]")]
    private static partial Regex JsonPathSegment();

    // Semantic Versioning 2.0.0, without build metadata: '+' can't appear in a Kubernetes label value.
    [GeneratedRegex("^(0|[1-9]\\d*)\\.(0|[1-9]\\d*)\\.(0|[1-9]\\d*)(-((0|[1-9]\\d*|\\d*[a-zA-Z-][0-9a-zA-Z-]*)(\\.(0|[1-9]\\d*|\\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?$")]
    private static partial Regex SemanticVersion();

    /// <summary>Collects errors, each placed where an editor would show its node.</summary>
    private sealed class Errors(string source, YamlDefinition document)
    {
        private readonly List<DefinitionError> _errors = [];

        public int Count => _errors.Count;

        /// <summary>Adds an error at the node's value, or at its key: where an unknown or missing property shows.</summary>
        public void Add(string pointer, string message, bool atKey = false)
        {
            var position = PositionOf(pointer, atKey);
            var error = new DefinitionError(source, position.Line, position.Column, PathOf(pointer), message);
            if (!_errors.Contains(error))
            {
                _errors.Add(error);
            }
        }

        public IReadOnlyList<DefinitionError> Sorted() => [.. _errors.OrderBy(error => error.Line).ThenBy(error => error.Column)];

        private SourcePosition PositionOf(string pointer, bool atKey)
        {
            while (true)
            {
                if (document.Sources.TryGetValue(pointer, out var node))
                {
                    return atKey ? node.Position : node.Value;
                }

                if (pointer.Length == 0)
                {
                    return new(1, 1);
                }

                pointer = pointer[..pointer.LastIndexOf('/')];
            }
        }
    }
}
