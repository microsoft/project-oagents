using System.Collections;
using System.Text.Json.Nodes;
using Cel.Checker;
using Cel.Extension;
using Cel.Tools;
using Google.Protobuf.WellKnownTypes;
using DeclType = Google.Api.Expr.V1Alpha1.Type;

namespace Spikes.Expressions.Engines;

/// <summary>
/// CEL on Cel.NET, a port of cel-go by way of cel-java. Objects are declared as <c>map(string, dyn)</c>: Cel.NET types
/// structs from protobuf descriptors or CLR classes, not from JSON Schemas, so field names and types are checked at runtime.
/// </summary>
public sealed class CelNetEngine : IExpressionEngine
{
    private readonly ScriptHost host = ScriptHost.NewBuilder().Build();

    public string Id => "cel-net";

    public string Package => $"Cel.NET {JsonScalars.PackageVersion(typeof(ScriptHost).Assembly)}";

    public Language Language => Language.Cel;

    public bool TypeChecks => true;

    public Limits Enforces => Limits.None;

    public ICompiled Compile(string expression, Declarations declarations)
    {
        try
        {
            var script = host.BuildScript(expression)
                .WithDeclarations([.. declarations.Variables.Select(v => Decls.NewVar(v.Key, DeclOf(v.Value)))])
                .WithLibraries(new StringsLib(), new MathLib())
                .Build();
            return new Compiled(expression, declarations, script);
        }
        catch (ScriptCreateException exception)
        {
            return new FailedCompilation(expression, [.. exception.Issues.Errors.Select(e =>
                new Diagnostic(e.Location.Line() > 0 ? new Position(e.Location.Line(), e.Location.Column() + 1) : null, e.Message))]);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new FailedCompilation(expression, [new Diagnostic(null, $"{exception.GetType().Name}: {exception.Message}")]);
        }
    }

    private static DeclType DeclOf(TypeSchema schema) => schema.Nullable ? Decls.Dyn : schema.Kind switch
    {
        SchemaKind.Object or SchemaKind.Map => Decls.NewMapType(Decls.String, Decls.Dyn),
        SchemaKind.Array => Decls.NewListType(DeclOf(schema.Items ?? TypeSchema.AnyValue)),
        SchemaKind.String => Decls.String,
        SchemaKind.Integer => Decls.Int,
        SchemaKind.Number => Decls.Double,
        SchemaKind.Boolean => Decls.Bool,
        SchemaKind.Timestamp => Decls.Timestamp,
        _ => Decls.Dyn,
    };

    private sealed class Compiled(string expression, Declarations declarations, Script script) : ICompiled
    {
        public string Expression => expression;

        public IReadOnlyList<Diagnostic> Errors => [];

        public object Bind(JsonObject variables) =>
            variables.ToDictionary(v => v.Key, v => ToNative(v.Value, declarations.SchemaOf(v.Key))!, StringComparer.Ordinal);

        public Outcome Evaluate(object bound, Budget budget)
        {
            try
            {
                return Outcome.Ok(ToJson(script.Execute<object>((IDictionary<string, object>)bound)));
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
            return NullValue.NullValue;
        }

        return schema.Kind switch
        {
            SchemaKind.String => node!.GetValue<string>(),
            SchemaKind.Integer => JsonScalars.Integer(node!),
            SchemaKind.Number => JsonScalars.Number(node!),
            SchemaKind.Boolean => node!.GetValue<bool>(),
            SchemaKind.Timestamp => Timestamp.FromDateTimeOffset(JsonScalars.Timestamp(node!)),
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

    internal static JsonNode? ToJson(object? value) => value switch
    {
        null or NullValue => null,
        bool b => JsonValue.Create(b),
        long l => JsonValue.Create(l),
        ulong u => JsonValue.Create(u),
        int i => JsonValue.Create((long)i),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        Timestamp t => JsonValue.Create(JsonScalars.Rfc3339(t.ToDateTimeOffset())),
        Duration d => JsonValue.Create($"{d.ToTimeSpan().TotalSeconds}s"),
        DateTimeOffset t => JsonValue.Create(JsonScalars.Rfc3339(t)),
        IDictionary map => ToJsonObject(map),
        IEnumerable list => new JsonArray([.. list.Cast<object?>().Select(ToJson)]),
        _ => JsonValue.Create(value.ToString()),
    };

    private static JsonObject ToJsonObject(IDictionary map)
    {
        var json = new JsonObject();
        foreach (DictionaryEntry entry in map)
        {
            json[entry.Key.ToString()!] = ToJson(entry.Value);
        }

        return json;
    }
}
