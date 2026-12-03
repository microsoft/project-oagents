using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Celly;
using Celly.Checking;
using Celly.Common;
using Celly.Extensions;
using Celly.Interpreter;
using Celly.Providers;
using Celly.Types;
using Celly.Values;

namespace Spikes.Expressions.Engines;

/// <summary>
/// CEL on Celly, type-checked against the variables' JSON Schemas: an object schema becomes a struct type whose fields the
/// checker knows, as Kubernetes types the CEL rules of a custom resource by its OpenAPI schema. At runtime an object is a
/// map, so a field that's absent is an error unless the expression tests it with <c>has()</c>, also as in Kubernetes.
/// </summary>
public sealed class CellyEngine(
    IReadOnlyList<CelLibrary>? libraries = null,
    bool crossTypeComparisons = true,
    IReadOnlyList<FunctionDecl>? functions = null,
    Action<Celly.Stdlib.FunctionRegistry>? implementations = null) : IExpressionEngine
{
    /// <summary>The extension libraries an Oagents environment would enable: strings, math, optionals, bindings and two-variable comprehensions.</summary>
    public static IReadOnlyList<CelLibrary> OagentsLibraries { get; } =
        [StringsLibrary.Instance, MathLibrary.Instance, OptionalsLibrary.Instance, BindingsLibrary.Instance, TwoVarComprehensionsLibrary.Instance];

    private readonly ConditionalWeakTable<Declarations, CelEnv> environments = [];

    public string Id => "celly";

    public string Package => $"Celly {JsonScalars.PackageVersion(typeof(CelEnv).Assembly)}";

    public Language Language => Language.Cel;

    public bool TypeChecks => true;

    public Limits Enforces => Limits.Iterations | Limits.Cancellation;

    public ICompiled Compile(string expression, Declarations declarations)
    {
        var environment = EnvironmentFor(declarations);
        try
        {
            var parsed = environment.Parse(expression);
            if (parsed.HasErrors || parsed.Ast is null)
            {
                return new FailedCompilation(expression, Diagnostics(parsed.Issues));
            }

            var checkedAst = environment.Check(parsed.Ast);
            if (checkedAst.HasErrors)
            {
                return new FailedCompilation(expression, Diagnostics(checkedAst.Issues));
            }

            return new Compiled(expression, declarations, environment, parsed.Ast, environment.Program(parsed.Ast));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new FailedCompilation(expression, [new Diagnostic(null, $"{exception.GetType().Name}: {exception.Message}")]);
        }
    }

    private CelEnv EnvironmentFor(Declarations declarations) => environments.GetValue(declarations, d =>
    {
        var provider = new SchemaTypeProvider();
        return CelEnv.Create(new CelEnvSettings
        {
            TypeProvider = provider,
            Adapter = PassThroughAdapter.Instance,
            Declarations = [.. d.Variables.Select(v => new VariableDecl(v.Key, provider.Register(v.Key, v.Value)))],
            FunctionDeclarations = [.. crossTypeComparisons ? CrossTypeNumericComparisons : [], .. functions ?? []],
            ConfigureFunctions = implementations,
            Libraries = libraries ?? OagentsLibraries,
        });
    });

    private static List<Diagnostic> Diagnostics(IEnumerable<CelIssue> issues) =>
        [.. issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => new Diagnostic(
            i.Location.Line > 0 ? new Position(i.Location.Line, i.Location.Column + 1) : null, i.Message))];

    /// <summary>
    /// Comparisons between int, uint and double, which CEL evaluates (its equality is heterogeneous) but its checker only
    /// accepts when they're declared. <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c> are what cel-go's
    /// <c>CrossTypeNumericComparisons</c> option and Kubernetes declare; Oagents also declares <c>==</c> and <c>!=</c>. Without
    /// them, <c>args.amount &gt; 500</c> and <c>args.amount == 750</c> don't compile when <c>amount</c> is a <c>number</c>.
    /// Arithmetic across types stays an error, as the specification says: <c>args.amount + 100</c> needs <c>100.0</c>.
    /// </summary>
    private static readonly IReadOnlyList<FunctionDecl> CrossTypeNumericComparisons = BuildCrossTypeComparisons();

    private static List<FunctionDecl> BuildCrossTypeComparisons()
    {
        (string Name, CelType Type)[] numeric = [("int64", CelType.Int), ("uint64", CelType.Uint), ("double", CelType.Double)];
        var declarations = new List<FunctionDecl>();
        foreach (var (op, name) in new[] { ("_<_", "less"), ("_<=_", "less_equals"), ("_>_", "greater"), ("_>=_", "greater_equals"), ("_==_", "equals"), ("_!=_", "not_equals") })
        {
            var overloads = new List<OverloadDecl>();
            foreach (var a in numeric)
            {
                foreach (var b in numeric.Where(b => b.Name != a.Name))
                {
                    overloads.Add(new OverloadDecl($"{name}_{a.Name}_{b.Name}", [a.Type, b.Type], CelType.Bool, false));
                }
            }

            declarations.Add(new FunctionDecl(op, overloads));
        }

        return declarations;
    }

    /// <summary>The worst-case cost of a compiled expression, before running it, given bounds on the sizes of its inputs.</summary>
    public static CostEstimate EstimateCost(ICompiled compiled, Func<string, SizeEstimate?> sizeOf)
    {
        var celly = (Compiled)compiled;
        return celly.Environment.EstimateCost(celly.Ast, new SizeHints(sizeOf));
    }

    private sealed class SizeHints(Func<string, SizeEstimate?> sizeOf) : ICostEstimator
    {
        public SizeEstimate? EstimateSize(string? path, CelType type) => path is null ? null : sizeOf(path);
    }

    private sealed class Compiled(string expression, Declarations declarations, CelEnv environment, Celly.Ast.CelAbstractSyntax ast, CelProgram program) : ICompiled
    {
        public string Expression => expression;

        public IReadOnlyList<Diagnostic> Errors => [];

        public CelEnv Environment => environment;

        public Celly.Ast.CelAbstractSyntax Ast => ast;

        public object Bind(JsonObject variables)
        {
            var bound = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (name, value) in variables)
            {
                bound[name] = ToCel(value, declarations.SchemaOf(name));
            }

            return new MapActivation(bound, PassThroughAdapter.Instance);
        }

        public Outcome Evaluate(object bound, Budget budget)
        {
            try
            {
                var limits = budget.MaxIterations == 0 && !budget.Cancellation.CanBeCanceled
                    ? EvalLimits.None
                    : new EvalLimits { MaxIterations = budget.MaxIterations, CancellationToken = budget.Cancellation };
                var value = program.Eval((IActivation)bound, limits);
                return value is ErrorValue or UnknownValue ? Outcome.Failed(value is ErrorValue error ? error.Message : "unknown") : Outcome.Ok(ToJson(value));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Outcome.Failed($"{exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    /// <summary>JSON to CEL values, by schema: a <c>number</c> is a double even when written <c>750</c>; a date-time is a timestamp.</summary>
    public static CelValue ToCel(JsonNode? node, TypeSchema schema)
    {
        if (JsonScalars.IsNull(node))
        {
            return NullValue.Instance;
        }

        switch (schema.Kind)
        {
            case SchemaKind.String:
                return StringValue.Of(node!.GetValue<string>());
            case SchemaKind.Integer:
                return IntValue.Of(JsonScalars.Integer(node!));
            case SchemaKind.Number:
                return DoubleValue.Of(JsonScalars.Number(node!));
            case SchemaKind.Boolean:
                return BoolValue.Of(node!.GetValue<bool>());
            case SchemaKind.Timestamp:
                var timestamp = JsonScalars.Timestamp(node!);
                var ticks = timestamp.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
                return TimestampValue.Of(Math.DivRem(ticks, TimeSpan.TicksPerSecond, out var remainder), (int)(remainder * 100));
            case SchemaKind.Array:
                return ListValue.Of([.. node!.AsArray().Select(item => ToCel(item, schema.Items ?? TypeSchema.AnyValue))]);
            case SchemaKind.Object or SchemaKind.Map:
                return MapValue.Build(node!.AsObject().Select(p => new KeyValuePair<CelValue, CelValue>(
                    StringValue.Of(p.Key),
                    ToCel(p.Value, schema.Kind == SchemaKind.Object
                        ? schema.Properties.GetValueOrDefault(p.Key, TypeSchema.AnyValue)
                        : schema.Values ?? TypeSchema.AnyValue))));
            default:
                return node switch
                {
                    JsonObject => ToCel(node, new TypeSchema { Kind = SchemaKind.Map }),
                    JsonArray => ToCel(node, new TypeSchema { Kind = SchemaKind.Array }),
                    _ => JsonScalars.Untyped(node!.AsValue()) switch
                    {
                        long integer => IntValue.Of(integer),
                        double number => DoubleValue.Of(number),
                        string text => StringValue.Of(text),
                        bool flag => BoolValue.Of(flag),
                        var other => throw new ArgumentException($"Unexpected value {other}"),
                    },
                };
        }
    }

    public static JsonNode? ToJson(CelValue value) => value switch
    {
        NullValue => null,
        BoolValue b => JsonValue.Create(b.Value),
        IntValue i => JsonValue.Create(i.Value),
        UintValue u => JsonValue.Create(u.Value),
        DoubleValue d => JsonValue.Create(d.Value),
        StringValue s => JsonValue.Create(s.Value),
        ListValue list => new JsonArray([.. list.Elements.Select(ToJson)]),
        MapValue map => ToJsonObject(map),
        OptionalValue optional => optional.ToNative() is CelValue inner ? ToJson(inner) : null,
        _ => value.ToNative() switch
        {
            DateTimeOffset timestamp => JsonValue.Create(JsonScalars.Rfc3339(timestamp)),
            DateTime dateTime => JsonValue.Create(JsonScalars.Rfc3339(new DateTimeOffset(dateTime, TimeSpan.Zero))),
            TimeSpan duration => JsonValue.Create($"{duration.TotalSeconds}s"),
            var native => JsonValue.Create(native?.ToString()),
        },
    };

    private static JsonObject ToJsonObject(MapValue map)
    {
        var json = new JsonObject();
        foreach (var key in map.Keys)
        {
            map.TryGet(key, out var value);
            json[key is StringValue s ? s.Value : key.ToString()!] = ToJson(value);
        }

        return json;
    }

    /// <summary>Values are converted to CEL values when they're bound, so the adapter only passes them through.</summary>
    private sealed class PassThroughAdapter : ITypeAdapter
    {
        public static PassThroughAdapter Instance { get; } = new();

        public CelValue NativeToValue(object? value) => value as CelValue ?? NativeTypeAdapter.Instance.NativeToValue(value);
    }

    /// <summary>Struct types for the object schemas, named after their path: <c>oagents.steps.audit</c>.</summary>
    private sealed class SchemaTypeProvider : ITypeProvider
    {
        private readonly Dictionary<string, TypeSchema> structs = new(StringComparer.Ordinal);

        public CelType Register(string path, TypeSchema schema)
        {
            if (schema.Nullable)
            {
                // A nullable value can be compared with null only as dyn; its fields are checked at runtime.
                return CelType.Dyn;
            }

            switch (schema.Kind)
            {
                case SchemaKind.Object:
                    var name = $"oagents.{path}";
                    structs[name] = schema;
                    foreach (var (field, fieldSchema) in schema.Properties)
                    {
                        Register($"{path}.{field}", fieldSchema);
                    }

                    return CelType.Struct(name);
                case SchemaKind.Map:
                    return CelType.Map(CelType.String, Register($"{path}.value", schema.Values ?? TypeSchema.AnyValue));
                case SchemaKind.Array:
                    return CelType.List(Register($"{path}.item", schema.Items ?? TypeSchema.AnyValue));
                case SchemaKind.String:
                    return CelType.String;
                case SchemaKind.Integer:
                    return CelType.Int;
                case SchemaKind.Number:
                    return CelType.Double;
                case SchemaKind.Boolean:
                    return CelType.Bool;
                case SchemaKind.Timestamp:
                    return CelType.Timestamp;
                default:
                    return CelType.Dyn;
            }
        }

        public CelValue? FindIdent(string name) => null;

        public CelType? FindStructType(string name) => structs.ContainsKey(name) ? CelType.Struct(name) : null;

        public CelType? FindStructFieldType(string messageName, string fieldName) =>
            structs.TryGetValue(messageName, out var schema) && schema.Properties.TryGetValue(fieldName, out var field)
                ? TypeOf($"{messageName["oagents.".Length..]}.{fieldName}", field)
                : null;

        public CelValue NewValue(string messageName, IReadOnlyList<KeyValuePair<string, CelValue>> fields) =>
            new ErrorValue($"'{messageName}' can't be constructed in an expression");

        private CelType TypeOf(string path, TypeSchema schema) => Register(path, schema);
    }
}
