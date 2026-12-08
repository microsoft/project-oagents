using Celly;
using Celly.Ast;
using Celly.Checking;
using Celly.Extensions;
using Celly.Providers;
using Celly.Types;

namespace Oagents.Expressions.Internal;

/// <summary>
/// The Oagents CEL environment (ADR-0006): the libraries, functions and declarations that the evaluator compiles
/// expressions in, and that the conformance tests run cel-spec's suite in, with protobuf's types instead of the schemas'.
/// </summary>
internal static class OagentsCel
{
    /// <summary>
    /// Strings, math, optionals, bindings and two-variable comprehensions, and Kubernetes' list functions. The strings
    /// library comes before Kubernetes' lists, which take <c>indexOf()</c> and <c>lastIndexOf()</c> over for lists.
    /// </summary>
    public static IReadOnlyList<CelLibrary> Libraries { get; } =
    [
        StringsLibrary.Instance,
        MathFix.Library,
        OptionalsLibrary.Instance,
        BindingsLibrary.Instance,
        TwoVarComprehensionsLibrary.Instance,
        KubernetesLists.Library,
    ];

    /// <summary>
    /// Comparisons between int, uint and double, which CEL evaluates, since its equality and ordering of numbers are
    /// heterogeneous, but which its checker accepts only when they're declared. <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and
    /// <c>&gt;=</c> are what cel-go's <c>CrossTypeNumericComparisons</c> and Kubernetes declare; Oagents also declares
    /// <c>==</c> and <c>!=</c>. Without them <c>input.amount &gt; 500</c> and <c>input.amount == 750</c> don't compile when
    /// <c>amount</c> is a <c>number</c>. Arithmetic across the types stays an error, as the specification says.
    /// </summary>
    public static IReadOnlyList<FunctionDecl> CrossTypeNumericComparisons { get; } = Comparisons();

    /// <summary>The settings of an environment with the given variables, types and, for the conformance tests, more.</summary>
    public static CelEnvSettings Settings(
        IReadOnlyList<VariableDecl> variables,
        ITypeProvider types,
        ITypeAdapter? adapter = null,
        string container = "",
        IReadOnlyList<FunctionDecl>? functions = null,
        bool disableMacros = false) => new()
        {
            Container = container,
            DisableMacros = disableMacros,
            EnableOptionalSyntax = true,
            TypeProvider = types,
            Adapter = adapter ?? NativeTypeAdapter.Instance,
            Declarations = variables,
            FunctionDeclarations = [.. CrossTypeNumericComparisons, .. functions ?? []],
            Libraries = Libraries,
        };

    /// <summary>Plans a checked expression, with Kubernetes' <c>sum()</c> of a list of doubles, uints or durations planned as that type's.</summary>
    public static CelProgram Plan(CelEnv environment, CelAbstractSyntax checkedAst) => environment.Program(KubernetesLists.TypeSums(checkedAst));

    private static List<FunctionDecl> Comparisons()
    {
        (string Name, CelType Type)[] numbers = [("int64", CelType.Int), ("uint64", CelType.Uint), ("double", CelType.Double)];
        var declarations = new List<FunctionDecl>();
        foreach (var (op, name) in new[] { ("_<_", "less"), ("_<=_", "less_equals"), ("_>_", "greater"), ("_>=_", "greater_equals"), ("_==_", "equals"), ("_!=_", "not_equals") })
        {
            declarations.Add(new FunctionDecl(op, [
                .. from a in numbers
                   from b in numbers
                   where a.Name != b.Name
                   select new OverloadDecl($"{name}_{a.Name}_{b.Name}", [a.Type, b.Type], CelType.Bool, false),
            ]));
        }

        return declarations;
    }
}
