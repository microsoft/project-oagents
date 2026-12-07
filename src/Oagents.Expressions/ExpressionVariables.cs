using System.Collections.ObjectModel;
using System.Text.Json;
using Celly;
using Celly.Checking;
using Oagents.Expressions.Internal;

namespace Oagents.Expressions;

/// <summary>
/// The variables that expressions may use, each with its JSON Schema (2020-12), such as an event type's
/// (<c>EventTypeInfo.Schema</c>): the environment that expressions compile in.
/// </summary>
/// <remarks>
/// <para>The schemas type the variables for CEL's checker, as Kubernetes types a custom resource's rules by its schema:</para>
/// <list type="bullet">
/// <item><description>
/// An object with <c>properties</c> is a struct type, named by its path, such as <c>oagents.input.address</c>. A field
/// that it doesn't declare is an error as an expression compiles; one that it declares but a value lacks is an error as
/// the expression is evaluated, unless it asks <c>has()</c> first. A property whose name isn't an identifier is selected
/// with backticks: <c>input.`first-name`</c>.
/// </description></item>
/// <item><description>An object without <c>properties</c> is a map from strings to its <c>additionalProperties</c>' type, or to <c>dyn</c>.</description></item>
/// <item><description>An array is a list of its <c>items</c>' type.</description></item>
/// <item><description>
/// <c>string</c> is string, and with <c>format: date-time</c> a timestamp; <c>integer</c> is int; <c>number</c> is
/// double, even for a value written <c>750</c>; and <c>boolean</c> is bool.
/// </description></item>
/// <item><description>
/// A schema that takes null too (<c>"type": ["string", "null"]</c>), and one with no single type, such as one with
/// <c>anyOf</c>, is <c>dyn</c>: an expression can compare its value with null, and its fields and operations are checked
/// as the expression is evaluated.
/// </description></item>
/// <item><description>A <c>$ref</c> within the schema has its target's type; one to another document is <c>dyn</c>.</description></item>
/// </list>
/// <para>Building the variables creates their environment: expressions that share them share it, so reuse them.</para>
/// </remarks>
public sealed class ExpressionVariables
{
    // CEL's reserved words, and the names of its types, which a variable would hide.
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "true", "false", "null", "in", "as", "break", "const", "continue", "else", "for", "function", "if", "import", "let",
        "loop", "package", "namespace", "return", "var", "void", "while",
        "bool", "bytes", "double", "int", "list", "map", "null_type", "string", "type", "uint",
    };

    /// <summary>Declares variables.</summary>
    /// <param name="schemas">Each variable's name, a CEL identifier, and its JSON Schema: an object, or <c>true</c> for any value.</param>
    /// <exception cref="ArgumentException">A name isn't an identifier, or is reserved, or declared twice; or a schema isn't one.</exception>
    public ExpressionVariables(IEnumerable<KeyValuePair<string, JsonElement>> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        var declared = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, schema) in schemas)
        {
            if (!IsIdentifier(name) || Reserved.Contains(name))
            {
                throw new ArgumentException($"'{name}' can't name a variable: a variable's name is a CEL identifier, of letters, digits and underscores, not starting with a digit, and not a reserved word or a type's name.", nameof(schemas));
            }

            if (schema.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
            {
                throw new ArgumentException($"The schema of variable '{name}' is {schema.ValueKind}, which isn't a JSON Schema: a schema is an object, or true or false.", nameof(schemas));
            }

            if (!declared.TryAdd(name, schema.Clone()))
            {
                throw new ArgumentException($"Variable '{name}' is declared twice.", nameof(schemas));
            }
        }

        Schemas = new ReadOnlyDictionary<string, JsonElement>(declared);
        var types = new SchemaTypes();
        Nodes = declared.ToDictionary(v => v.Key, v => types.Declare(v.Key, v.Value), StringComparer.Ordinal);
        Environment = CelEnv.Create(OagentsCel.Settings([.. Nodes.Select(v => new VariableDecl(v.Key, v.Value.Type))], types));
    }

    /// <summary>Gets an environment without variables, for expressions of constants alone.</summary>
    public static ExpressionVariables None { get; } = new([]);

    /// <summary>Gets each variable's schema, by its name.</summary>
    public IReadOnlyDictionary<string, JsonElement> Schemas { get; }

    /// <summary>Gets each variable's typed schema, by its name.</summary>
    internal IReadOnlyDictionary<string, SchemaNode> Nodes { get; }

    /// <summary>Gets the environment that compiles expressions with the variables.</summary>
    internal CelEnv Environment { get; }

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
