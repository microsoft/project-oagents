using Celly;
using Celly.Ast;
using Celly.Checking;
using Celly.Stdlib;
using Celly.Types;
using Celly.Values;

namespace Oagents.Expressions.Internal;

/// <summary>
/// Kubernetes' list library, which models reach for (spike S6): <c>isSorted()</c>, <c>sum()</c>, <c>min()</c>, <c>max()</c>,
/// <c>indexOf()</c> and <c>lastIndexOf()</c>, declared and evaluated as <c>k8s.io/apiserver/pkg/cel/library/lists.go</c> does.
/// </summary>
internal static class KubernetesLists
{
    private static readonly CelType A = CelType.TypeParam("A");

    private static readonly (string Name, CelType Type)[] Comparable =
    [
        ("int", CelType.Int), ("uint", CelType.Uint), ("double", CelType.Double), ("bool", CelType.Bool),
        ("duration", CelType.Duration), ("timestamp", CelType.Timestamp), ("string", CelType.String), ("bytes", CelType.Bytes),
    ];

    private static readonly (string Name, CelType Type, CelValue Zero)[] Summable =
    [
        ("int", CelType.Int, IntValue.Of(0)), ("uint", CelType.Uint, UintValue.Of(0)),
        ("double", CelType.Double, DoubleValue.Of(0)), ("duration", CelType.Duration, DurationValue.Of(0, 0)),
    ];

    public static CelLibrary Library { get; } = new()
    {
        Name = "kubernetes.lists",
        FunctionDecls =
        [
            new FunctionDecl("isSorted", [.. Comparable.Select(t => new OverloadDecl($"list_{t.Name}_is_sorted_bool", [CelType.List(t.Type)], CelType.Bool, true))]),
            new FunctionDecl("sum", [.. Summable.Select(t => new OverloadDecl(SumOverload(t.Name), [CelType.List(t.Type)], t.Type, true))]),
            new FunctionDecl("max", [.. Comparable.Select(t => new OverloadDecl($"list_{t.Name}_max_{t.Name}", [CelType.List(t.Type)], t.Type, true))]),
            new FunctionDecl("min", [.. Comparable.Select(t => new OverloadDecl($"list_{t.Name}_min_{t.Name}", [CelType.List(t.Type)], t.Type, true))]),
            new FunctionDecl("indexOf", [new OverloadDecl("list_a_index_of_int", [CelType.List(A), A], CelType.Int, true)]),
            new FunctionDecl("lastIndexOf", [new OverloadDecl("list_a_last_index_of_int", [CelType.List(A), A], CelType.Int, true)]),
        ],
        Functions = Register,
    };

    /// <summary>
    /// The AST with each <c>sum()</c> of a list that the checker typed uint, double or duration calling that type's own sum,
    /// whose empty list gives the type's zero, as Kubernetes' overloads do: the runtime calls functions by their name alone,
    /// and an empty list doesn't say what it holds.
    /// </summary>
    public static CelAbstractSyntax TypeSums(CelAbstractSyntax ast)
    {
        if (ast.ReferenceMap is not { } references || !AstTools.CalledFunctions(ast.Expr).Contains("sum"))
        {
            return ast;
        }

        var typed = Rewrite(ast.Expr, call =>
            call is { Function: "sum", Target: not null, Args.Count: 0 }
            && references.TryGetValue(call.Id, out var reference)
            && reference.OverloadIds is [var overload]
            && Summable.FirstOrDefault(t => t.Name != "int" && SumOverload(t.Name) == overload) is { Name: { } name }
                ? TypedSum(name)
                : null);
        return ReferenceEquals(typed, ast.Expr) ? ast : new CelAbstractSyntax(typed, ast.SourceInfo);
    }

    private static string SumOverload(string type) => $"list_{type}_sum_{type}";

    // Names that an expression can't call: an identifier can't start with @.
    private static string TypedSum(string type) => $"@sum_{type}";

    private static void Register(FunctionRegistry registry)
    {
        registry.Register("isSorted", args => args is [ListValue list] ? IsSorted(list) : ErrorValue.NoSuchOverload());
        foreach (var (name, _, zero) in Summable)
        {
            registry.Register(name == "int" ? "sum" : TypedSum(name), args => args is [ListValue list] ? Sum(list, zero) : ErrorValue.NoSuchOverload());
        }

        registry.Register("max", args => args is [ListValue list] ? Extreme(list, "max", replaceWhen: -1) : ErrorValue.NoSuchOverload());
        registry.Register("min", args => args is [ListValue list] ? Extreme(list, "min", replaceWhen: 1) : ErrorValue.NoSuchOverload());

        // The strings library has indexOf() and lastIndexOf() for strings, which it registered first: those calls go to it.
        foreach (var (name, find) in new (string, Func<ListValue, CelValue, CelValue>)[] { ("indexOf", IndexOf), ("lastIndexOf", LastIndexOf) })
        {
            var strings = registry.Find(name);
            registry.Register(name, args => args is [ListValue list, var item] ? find(list, item) : strings?.Invoke(args) ?? ErrorValue.NoSuchOverload());
        }
    }

    private static CelValue IsSorted(ListValue list)
    {
        CelValue? previous = null;
        foreach (var item in list.Elements)
        {
            if (item is not IComparableValue)
            {
                return ErrorValue.NoSuchOverload();
            }

            if (previous is IComparableValue comparable)
            {
                var order = comparable.CompareTo(item);
                if (order is ErrorValue)
                {
                    return order;
                }

                if (order is IntValue { Value: > 0 })
                {
                    return BoolValue.False;
                }
            }

            previous = item;
        }

        return BoolValue.True;
    }

    private static CelValue Sum(ListValue list, CelValue zero)
    {
        CelValue? sum = null;
        foreach (var item in list.Elements)
        {
            if (item is not IAdder)
            {
                return ErrorValue.NoSuchOverload();
            }

            sum = sum is IAdder adder ? adder.Add(item) : item;
            if (sum is ErrorValue)
            {
                return sum;
            }
        }

        return sum ?? zero;
    }

    /// <summary>The greatest or least item: the first, replaced by each that the best so far compares to as <paramref name="replaceWhen"/>.</summary>
    private static CelValue Extreme(ListValue list, string name, long replaceWhen)
    {
        CelValue? best = null;
        foreach (var item in list.Elements)
        {
            if (item is not IComparableValue)
            {
                return ErrorValue.NoSuchOverload();
            }

            if (best is not IComparableValue comparable)
            {
                best = item;
                continue;
            }

            var order = comparable.CompareTo(item);
            if (order is ErrorValue)
            {
                return order;
            }

            if (order is IntValue { Value: var value } && value == replaceWhen)
            {
                best = item;
            }
        }

        return best ?? new ErrorValue($"{name} called on empty list");
    }

    private static CelValue IndexOf(ListValue list, CelValue item)
    {
        var elements = list.Elements;
        for (var i = 0; i < elements.Count; i++)
        {
            if (elements[i].EqualTo(item))
            {
                return IntValue.Of(i);
            }
        }

        return IntValue.Of(-1);
    }

    private static CelValue LastIndexOf(ListValue list, CelValue item)
    {
        var elements = list.Elements;
        for (var i = elements.Count - 1; i >= 0; i--)
        {
            if (elements[i].EqualTo(item))
            {
                return IntValue.Of(i);
            }
        }

        return IntValue.Of(-1);
    }

    /// <summary>The expression with the functions of some calls renamed, sharing the parts that don't change.</summary>
    private static Expr Rewrite(Expr expr, Func<CallExpr, string?> rename)
    {
        switch (expr)
        {
            case CallExpr call:
                var target = call.Target is null ? null : Rewrite(call.Target, rename);
                var args = RewriteAll(call.Args, rename);
                var function = rename(call) ?? call.Function;
                return ReferenceEquals(target, call.Target) && ReferenceEquals(args, call.Args) && function == call.Function
                    ? call
                    : new CallExpr(call.Id, target, function, args);
            case SelectExpr select:
                var operand = Rewrite(select.Operand, rename);
                return ReferenceEquals(operand, select.Operand) ? select : new SelectExpr(select.Id, operand, select.Field, select.TestOnly);
            case ListExpr list:
                var elements = RewriteAll(list.Elements, rename);
                return ReferenceEquals(elements, list.Elements) ? list : new ListExpr(list.Id, elements, list.OptionalIndices);
            case MapExpr map:
                var entries = map.Entries.Select(e => (Entry: e, Key: Rewrite(e.Key, rename), Value: Rewrite(e.Value, rename))).ToList();
                return entries.All(e => ReferenceEquals(e.Key, e.Entry.Key) && ReferenceEquals(e.Value, e.Entry.Value))
                    ? map
                    : new MapExpr(map.Id, [.. entries.Select(e => new MapEntry(e.Entry.Id, e.Key, e.Value, e.Entry.Optional))]);
            case StructExpr @struct:
                var fields = @struct.Fields.Select(f => (Field: f, Value: Rewrite(f.Value, rename))).ToList();
                return fields.All(f => ReferenceEquals(f.Value, f.Field.Value))
                    ? @struct
                    : new StructExpr(@struct.Id, @struct.MessageName, [.. fields.Select(f => new StructField(f.Field.Id, f.Field.Name, f.Value, f.Field.Optional))]);
            case ComprehensionExpr loop:
                Expr[] parts = [loop.IterRange, loop.AccuInit, loop.LoopCondition, loop.LoopStep, loop.Result];
                var rewritten = RewriteAll(parts, rename);
                return ReferenceEquals(rewritten, parts)
                    ? loop
                    : new ComprehensionExpr(loop.Id, loop.IterVar, loop.IterVar2, rewritten[0], loop.AccuVar, rewritten[1], rewritten[2], rewritten[3], rewritten[4]);
            default:
                return expr;
        }
    }

    private static IReadOnlyList<Expr> RewriteAll(IReadOnlyList<Expr> exprs, Func<CallExpr, string?> rename)
    {
        Expr[]? rewritten = null;
        for (var i = 0; i < exprs.Count; i++)
        {
            var expr = Rewrite(exprs[i], rename);
            if (!ReferenceEquals(expr, exprs[i]))
            {
                rewritten ??= [.. exprs];
                rewritten[i] = expr;
            }
        }

        return rewritten ?? exprs;
    }
}
