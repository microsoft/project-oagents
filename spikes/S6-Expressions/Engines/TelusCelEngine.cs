extern alias TelusCel;

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TelusCel::Cel;

namespace Spikes.Expressions.Engines;

/// <summary>
/// CEL on TELUS' <c>Cel</c>, the most downloaded .NET implementation. It compiles an expression into a delegate without
/// declarations or a type checker, so it finds only syntax errors before evaluation.
/// </summary>
public sealed partial class TelusCelEngine : IExpressionEngine
{
    private readonly CelEnvironment environment = new([], "");

    public string Id => "cel-telus";

    public string Package => $"Cel (TELUS) {JsonScalars.PackageVersion(typeof(CelEnvironment).Assembly)}";

    public Language Language => Language.Cel;

    public bool TypeChecks => false;

    public Limits Enforces => Limits.None;

    public ICompiled Compile(string expression, Declarations declarations)
    {
        try
        {
            return new Compiled(expression, declarations, environment.Compile(expression));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var at = LinePosition().Match(exception.Message);
            return new FailedCompilation(expression, [new Diagnostic(
                at.Success ? new Position(int.Parse(at.Groups[1].Value), int.Parse(at.Groups[2].Value) + 1) : null,
                exception.Message)]);
        }
    }

    [GeneratedRegex(@"Line (\d+):(\d+)")]
    private static partial Regex LinePosition();

    private sealed class Compiled(string expression, Declarations declarations, CelProgramDelegate program) : ICompiled
    {
        public string Expression => expression;

        public IReadOnlyList<Diagnostic> Errors => [];

        public object Bind(JsonObject variables) =>
            variables.ToDictionary(v => v.Key, v => ToNative(v.Value, declarations.SchemaOf(v.Key)), StringComparer.Ordinal);

        public Outcome Evaluate(object bound, Budget budget)
        {
            try
            {
                return Outcome.Ok(CelNetEngine.ToJson(program((IDictionary<string, object?>)bound!)));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Outcome.Failed(exception.Message);
            }
        }
    }

    private static object? ToNative(JsonNode? node, TypeSchema schema)
    {
        if (JsonScalars.IsNull(node))
        {
            return null;
        }

        return schema.Kind switch
        {
            SchemaKind.String => node!.GetValue<string>(),
            SchemaKind.Integer => JsonScalars.Integer(node!),
            SchemaKind.Number => JsonScalars.Number(node!),
            SchemaKind.Boolean => node!.GetValue<bool>(),
            SchemaKind.Timestamp => JsonScalars.Timestamp(node!),
            SchemaKind.Array => node!.AsArray().Select(i => ToNative(i, schema.Items ?? TypeSchema.AnyValue)).ToList(),
            SchemaKind.Object => node!.AsObject().ToDictionary(p => p.Key, p => ToNative(p.Value, schema.Properties.GetValueOrDefault(p.Key, TypeSchema.AnyValue))),
            SchemaKind.Map => node!.AsObject().ToDictionary(p => p.Key, p => ToNative(p.Value, schema.Values ?? TypeSchema.AnyValue)),
            _ => node switch
            {
                JsonObject o => o.ToDictionary(p => p.Key, p => ToNative(p.Value, TypeSchema.AnyValue)),
                JsonArray a => a.Select(i => ToNative(i, TypeSchema.AnyValue)).ToList(),
                _ => JsonScalars.Untyped(node!.AsValue()),
            },
        };
    }
}
