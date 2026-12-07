using Cel.Expr.Conformance.Test;
using Celly;
using Celly.Checking;
using Celly.Interpreter;
using Celly.Protobuf;
using Celly.Values;
using Oagents.Expressions.Internal;
using Decl = Cel.Expr.Decl;
using ExprValue = Cel.Expr.ExprValue;

namespace Oagents.Expressions.Tests.Conformance;

/// <summary>
/// cel-spec's conformance suite, vendored by <c>vendor.sh</c>: each test file's tests by id, <c>{file}/{section}/{test}</c>,
/// and how to run one in the Oagents CEL environment.
/// </summary>
internal static class ConformanceSuite
{
    private static readonly string Directory = Path.Combine(AppContext.BaseDirectory, "Conformance", "cel-spec");

    private static readonly Google.Protobuf.Reflection.FileDescriptor[] Messages =
    [
        global::Cel.Expr.Conformance.Proto2.TestAllTypesReflection.Descriptor,
        global::Cel.Expr.Conformance.Proto2.TestAllTypesExtensionsReflection.Descriptor,
        global::Cel.Expr.Conformance.Proto3.TestAllTypesReflection.Descriptor,
    ];

    // The suite's messages, with their enums as ints, as CEL has them by default; and as types of their own, which the
    // strong_* sections test.
    private static readonly ProtoTypeRegistry Registry = ProtoTypeRegistry.FromFiles(Messages);

    private static readonly ProtoTypeRegistry StrongEnums = ProtoTypeRegistry.FromFiles(strongEnums: true, Messages);

    private static readonly CelLibrary StrongEnumConversions = StrongEnums.CreateEnumConversionLibrary();

    private static readonly Lazy<IReadOnlyDictionary<string, SimpleTest>> Loaded = new(Load);

    /// <summary>Gets the suite's tests, by id.</summary>
    public static IReadOnlyDictionary<string, SimpleTest> Tests => Loaded.Value;

    /// <summary>Gets the cel-spec commit that the suite was vendored from.</summary>
    public static string Commit => File.ReadLines(Path.Combine(Directory, "VENDORED.txt")).Skip(1).First();

    /// <summary>Runs a test: parse, check unless it says not to, and evaluate unless it only checks.</summary>
    /// <returns>Null when the test passes, or what went wrong.</returns>
    public static string? Run(string id)
    {
        var test = Tests[id];
        var strong = id.Contains("/strong_", StringComparison.Ordinal);
        var registry = strong ? StrongEnums : Registry;
        var settings = OagentsCel.Settings(
            [.. test.TypeEnv.Where(d => d.DeclKindCase == Decl.DeclKindOneofCase.Ident).Select(d => new VariableDecl(d.Name, TypeConverter.ToCelType(d.Ident.Type)))],
            registry,
            registry,
            test.Container,
            [.. test.TypeEnv.Where(d => d.DeclKindCase == Decl.DeclKindOneofCase.Function).Select(Function)],
            test.DisableMacros);
        var environment = CelEnv.Create(strong ? WithLibrary(settings, StrongEnumConversions) : settings);

        var expectsError = test.ResultMatcherCase is SimpleTest.ResultMatcherOneofCase.EvalError or SimpleTest.ResultMatcherOneofCase.AnyEvalErrors;
        var parsed = environment.Parse(test.Expr);
        if (parsed.Ast is not { } ast)
        {
            return expectsError ? null : $"doesn't parse: {string.Join("; ", parsed.Issues)}";
        }

        if (!test.DisableCheck)
        {
            var check = environment.Check(ast);
            if (check.HasErrors)
            {
                return expectsError ? null : $"doesn't check: {string.Join("; ", check.Issues)}";
            }

            if (test.ResultMatcherCase == SimpleTest.ResultMatcherOneofCase.TypedResult && test.TypedResult.DeducedType is { } deduced)
            {
                var expected = TypeConverter.ToCelType(deduced);
                var actual = check.TypeOf(ast.Expr);
                if (!TypeSubstitution.StructuralEquals(expected, actual))
                {
                    return $"the checker deduces {actual}, not {expected}";
                }
            }
        }

        if (test.CheckOnly)
        {
            return null;
        }

        CelValue result;
        try
        {
            var bindings = new Dictionary<string, CelValue>(StringComparer.Ordinal);
            foreach (var (name, value) in test.Bindings)
            {
                if (value.KindCase != ExprValue.KindOneofCase.Value)
                {
                    return $"binds {name} to {value.KindCase}, which the harness doesn't";
                }

                bindings[name] = ValueConverter.ToCelValue(value.Value, registry);
            }

            result = OagentsCel.Plan(environment, ast).Eval(new ValueActivation(bindings));
        }
        catch (Exception exception)
        {
            return $"throws {exception.GetType().Name}: {exception.Message}";
        }

        return test.ResultMatcherCase switch
        {
            SimpleTest.ResultMatcherOneofCase.Value => Matching(ValueConverter.ToCelValue(test.Value, registry), result),
            SimpleTest.ResultMatcherOneofCase.TypedResult => Matching(ValueConverter.ToCelValue(test.TypedResult.Result, registry), result),
            SimpleTest.ResultMatcherOneofCase.EvalError or SimpleTest.ResultMatcherOneofCase.AnyEvalErrors =>
                result is ErrorValue ? null : $"gives {result}, not an error",
            SimpleTest.ResultMatcherOneofCase.Unknown or SimpleTest.ResultMatcherOneofCase.AnyUnknowns =>
                result is UnknownValue ? null : $"gives {result}, not an unknown",
            _ => Matching(BoolValue.True, result),
        };
    }

    private static string? Matching(CelValue expected, CelValue actual) => Matches(expected, actual) ? null : $"gives {actual}, not {expected}";

    /// <summary>
    /// The suite's equality: of types as well as values, so that a uint isn't an int; of doubles bit for bit, but for NaN,
    /// which matches any NaN; and of maps whatever their order.
    /// </summary>
    private static bool Matches(CelValue expected, CelValue actual) => (expected, actual) switch
    {
        (NullValue, NullValue) => true,
        (BoolValue e, BoolValue a) => e.Value == a.Value,
        (IntValue e, IntValue a) => e.Value == a.Value,
        (UintValue e, UintValue a) => e.Value == a.Value,
        (DoubleValue e, DoubleValue a) => (double.IsNaN(e.Value) && double.IsNaN(a.Value)) || BitConverter.DoubleToInt64Bits(e.Value) == BitConverter.DoubleToInt64Bits(a.Value),
        (StringValue e, StringValue a) => e.Value == a.Value,
        (BytesValue e, BytesValue a) => e.Span.SequenceEqual(a.Span),
        (TypeValue e, TypeValue a) => e.Value.Name == a.Value.Name,
        (EnumValue e, EnumValue a) => e.EnumType.Name == a.EnumType.Name && e.Number == a.Number,
        (TimestampValue e, TimestampValue a) => e.Data == a.Data,
        (DurationValue e, DurationValue a) => e.Data == a.Data,
        (ProtoMessageValue e, ProtoMessageValue a) => e.EqualTo(a) || e.Message.Equals(a.Message),
        (ListValue e, ListValue a) => e.Elements.Count == a.Elements.Count && e.Elements.Zip(a.Elements).All(pair => Matches(pair.First, pair.Second)),
        (MapValue e, MapValue a) => e.Count == a.Count && e.Keys.All(key =>
            a.Keys.FirstOrDefault(k => Matches(key, k)) is { } match && e.TryGet(key, out var x) && a.TryGet(match, out var y) && Matches(x, y)),
        _ => false,
    };

    private static FunctionDecl Function(Decl declaration) => new(
        declaration.Name,
        [.. declaration.Function.Overloads.Select(o => new OverloadDecl(o.OverloadId, [.. o.Params.Select(TypeConverter.ToCelType)], TypeConverter.ToCelType(o.ResultType), o.IsInstanceFunction))]);

    private static CelEnvSettings WithLibrary(CelEnvSettings settings, CelLibrary library) => new()
    {
        Container = settings.Container,
        DisableMacros = settings.DisableMacros,
        EnableOptionalSyntax = settings.EnableOptionalSyntax,
        TypeProvider = settings.TypeProvider,
        Adapter = settings.Adapter,
        Declarations = settings.Declarations,
        FunctionDeclarations = settings.FunctionDeclarations,
        Libraries = [library, .. settings.Libraries],
    };

    private static Dictionary<string, SimpleTest> Load()
    {
        var tests = new Dictionary<string, SimpleTest>(StringComparer.Ordinal);
        foreach (var path in System.IO.Directory.EnumerateFiles(Path.Combine(Directory, "testdata"), "*.binpb").Order(StringComparer.Ordinal))
        {
            using var stream = File.OpenRead(path);
            var file = SimpleTestFile.Parser.ParseFrom(stream);
            foreach (var section in file.Section)
            {
                foreach (var test in section.Test)
                {
                    // A few sections have two tests of a name: the second is #2.
                    var id = $"{Path.GetFileNameWithoutExtension(path)}/{section.Name}/{test.Name}";
                    var unique = id;
                    for (var n = 2; tests.ContainsKey(unique); n++)
                    {
                        unique = $"{id}#{n}";
                    }

                    tests.Add(unique, test);
                }
            }
        }

        return tests;
    }
}
