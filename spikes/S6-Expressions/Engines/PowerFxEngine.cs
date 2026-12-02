using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.PowerFx;
using Microsoft.PowerFx.Types;

namespace Spikes.Expressions.Engines;

/// <summary>
/// Power Fx on <c>Microsoft.PowerFx.Interpreter</c>, configured as MAF's declarative workflows configure it: Power Fx V1
/// features, the default limits on expression length and call depth, and no side effects. The variables' JSON Schemas
/// become record types, so the checker knows every field; lists of scalars become single-column tables.
/// Unlike MAF, the engine is deterministic by default: durable workflows replay their conditions, so the functions whose
/// results change from one evaluation to the next are removed.
/// </summary>
public sealed class PowerFxEngine(int maximumExpressionLength = 1000, int maxCallDepth = 20, bool deterministic = true) : IExpressionEngine
{
    /// <summary>The built-in functions whose results differ between evaluations: <c>Rand()</c>, <c>Now()</c>, <c>GUID()</c> and the like.</summary>
    public static IReadOnlyList<string> NonDeterministicFunctions { get; } = ["Rand", "RandBetween", "Now", "Today", "GUID"];

    private readonly ConditionalWeakTable<Declarations, Environment> environments = [];

    public string Id => "powerfx";

    // The assemblies of the 1.8.1 package are stamped 1.99.0-local, so the version comes from Directory.Packages.props.
    public string Package => "Microsoft.PowerFx.Interpreter 1.8.1";

    public Language Language => Language.PowerFx;

    public bool TypeChecks => true;

    public Limits Enforces => Limits.Memory | Limits.Cancellation;

    public ICompiled Compile(string expression, Declarations declarations)
    {
        var environment = environments.GetValue(declarations, d => new Environment(d, maximumExpressionLength, maxCallDepth, deterministic));
        try
        {
            var check = environment.Engine.Check(expression, environment.Options, environment.Symbols);
            if (!check.IsSuccess)
            {
                return new FailedCompilation(expression, [.. check.Errors.Where(e => !e.IsWarning).Select(e =>
                    new Diagnostic(e.Span is { } span ? Position.FromOffset(expression, span.Min) : null, e.Message))]);
            }

            return new Compiled(expression, environment, check.GetEvaluator());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new FailedCompilation(expression, [new Diagnostic(null, $"{exception.GetType().Name}: {exception.Message}")]);
        }
    }

    private sealed class Environment
    {
        public Environment(Declarations declarations, int maximumExpressionLength, int maxCallDepth, bool deterministic)
        {
            var config = new PowerFxConfig(Features.PowerFxV1)
            {
                MaximumExpressionLength = maximumExpressionLength,
                MaxCallDepth = maxCallDepth,
            };

            // IsMatch, Match and MatchAll are off unless the host enables them, with a timeout for each match.
            config.EnableRegExFunctions(TimeSpan.FromSeconds(1), 100);
            Engine = deterministic ? new DeterministicEngine(config) : new RecalcEngine(config);
            Options = new ParserOptions { AllowsSideEffects = false, Culture = CultureInfo.InvariantCulture, MaxExpressionLength = maximumExpressionLength };
            Parameters = declarations.Variables.Aggregate(RecordType.Empty(), (record, v) => record.Add(v.Key, TypeOf(v.Value)));
            Symbols = ReadOnlySymbolTable.NewFromRecord(Parameters);
        }

        /// <summary>The variables as a symbol table: values for an evaluation must be bound to the table the check used.</summary>
        public ReadOnlySymbolTable Symbols { get; }

        public Engine Engine { get; }

        public ParserOptions Options { get; }

        public RecordType Parameters { get; }
    }

    /// <summary>
    /// <c>RecalcEngine</c> is sealed and its function table can only be replaced by a subclass, so the deterministic engine
    /// derives from <c>Engine</c>; the interpreter evaluates its checks all the same.
    /// </summary>
    private sealed class DeterministicEngine : Engine
    {
        public DeterministicEngine(PowerFxConfig config)
            : base(config)
        {
            var functions = SupportedFunctions.GetMutableCopyOfFunctions();
            foreach (var function in NonDeterministicFunctions)
            {
                functions.RemoveFunction(function);
            }

            SupportedFunctions = functions;
        }
    }

    public static FormulaType TypeOf(TypeSchema schema) => schema.Kind switch
    {
        SchemaKind.Object => RecordOf(schema),
        SchemaKind.Array when schema.Items is { Kind: SchemaKind.Object } items => RecordOf(items).ToTable(),
        SchemaKind.Array => TableType.Empty().Add("Value", TypeOf(schema.Items ?? TypeSchema.AnyValue)),
        SchemaKind.String => FormulaType.String,
        SchemaKind.Integer or SchemaKind.Number => FormulaType.Decimal,
        SchemaKind.Boolean => FormulaType.Boolean,
        SchemaKind.Timestamp => FormulaType.DateTime,
        _ => FormulaType.UntypedObject,
    };

    private static RecordType RecordOf(TypeSchema schema) =>
        schema.Properties.Aggregate(RecordType.Empty(), (record, p) => record.Add(p.Key, TypeOf(p.Value)));

    private sealed class Compiled(string expression, Environment environment, IExpressionEvaluator evaluator) : ICompiled
    {
        public string Expression => expression;

        public IReadOnlyList<Diagnostic> Errors => [];

        public object Bind(JsonObject variables) =>
            FormulaValueJSON.FromJson(JsonSerializer.SerializeToElement(variables), environment.Parameters, numberIsFloat: false);

        public Outcome Evaluate(object bound, Budget budget)
        {
            try
            {
                var runtime = new RuntimeConfig(ReadOnlySymbolValues.NewFromRecord(environment.Symbols, (RecordValue)bound));
                if (budget.MaxMemoryBytes > 0 || budget.MaxIterations > 0)
                {
                    runtime.AddService<Governor>(new BudgetGovernor(budget));
                }

                var result = evaluator.EvalAsync(budget.Cancellation, runtime).GetAwaiter().GetResult();

                return result is ErrorValue error
                    ? Outcome.Failed(string.Join("; ", error.Errors.Select(e => e.Message)))
                    : Outcome.Ok(ToJson(result));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return Outcome.Failed($"{exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// The governor Power Fx polls while it evaluates, about once per step. Power Fx asks it before allocating only in
    /// <c>Substitute</c>, so memory is measured as Power Fx's own sandbox tests measure it: the bytes the evaluating thread
    /// has allocated, checked at each poll. Evaluation is synchronous, so it stays on one thread.
    /// </summary>
    private sealed class BudgetGovernor(Budget budget) : Governor
    {
        private readonly long start = GC.GetAllocatedBytesForCurrentThread();
        private long polls;

        private long Allocated => GC.GetAllocatedBytesForCurrentThread() - start;

        public override void CanAllocateBytes(long allocateBytes)
        {
            if (budget.MaxMemoryBytes > 0 && Allocated + allocateBytes > budget.MaxMemoryBytes)
            {
                throw new InvalidOperationException($"the evaluation would allocate more than {budget.MaxMemoryBytes} bytes");
            }
        }

        public override void Poll()
        {
            budget.Cancellation.ThrowIfCancellationRequested();
            if (budget.MaxMemoryBytes > 0 && Allocated > budget.MaxMemoryBytes)
            {
                throw new InvalidOperationException($"the evaluation allocated more than {budget.MaxMemoryBytes} bytes");
            }

            if (budget.MaxIterations > 0 && ++polls > budget.MaxIterations)
            {
                throw new InvalidOperationException($"the evaluation polled its governor more than {budget.MaxIterations} times");
            }
        }
    }

    public static JsonNode? ToJson(FormulaValue value) => value switch
    {
        BlankValue => null,
        BooleanValue b => JsonValue.Create(b.Value),
        DecimalValue d => JsonValue.Create(d.Value),
        NumberValue n => JsonValue.Create(n.Value),
        StringValue s => JsonValue.Create(s.Value),
        DateTimeValue t => JsonValue.Create(JsonScalars.Rfc3339(new DateTimeOffset(DateTime.SpecifyKind(t.GetConvertedValue(TimeZoneInfo.Utc), DateTimeKind.Utc)))),
        DateValue d => JsonValue.Create(d.GetConvertedValue(TimeZoneInfo.Utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        RecordValue record => new JsonObject(record.Fields.Select(f => KeyValuePair.Create(f.Name, ToJson(f.Value)))),
        TableValue table when table.Type.FieldNames.SequenceEqual(["Value"]) =>
            new JsonArray([.. table.Rows.Select(row => row.IsValue ? ToJson(row.Value.GetField("Value")) : null)]),
        TableValue table => new JsonArray([.. table.Rows.Select(row => row.IsValue ? ToJson(row.Value) : null)]),
        _ => JsonValue.Create(value.ToObject()?.ToString()),
    };
}
