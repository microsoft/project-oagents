using Celly.Ast;

namespace Oagents.Expressions.Internal;

/// <summary>
/// Which fields of each variable's value an expression selects: <c>tenantid</c> in <c>has(event.tenantid)</c>, and
/// <c>address</c> in <c>input.address.city</c>. A variable that it reads otherwise, whole, as by comparing it, indexing it or
/// passing it to a function, has no fields listed: null. A name that a comprehension or a binding gives a value of its own
/// isn't the variable there, but with a leading dot it is, as CEL resolves <c>.data</c> to the variable: which
/// <see cref="AstTools.ReferencedVariables"/> misses (expressions.md, Upstream, 5).
/// </summary>
internal static class Selections
{
    public static IReadOnlyDictionary<string, IReadOnlySet<string>?> Of(Expr expr, Func<string, bool> isVariable)
    {
        var selected = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        Walk(expr, []);
        return selected.ToDictionary(entry => entry.Key, entry => (IReadOnlySet<string>?)entry.Value, StringComparer.Ordinal);

        void Walk(Expr node, HashSet<string> bound)
        {
            switch (node)
            {
                case SelectExpr { Operand: IdentExpr operand } select when Free(operand, bound) is { } root:
                    Select(root, FieldOf(operand) ?? select.Field);
                    break;
                case IdentExpr ident when Free(ident, bound) is { } root:
                    if (FieldOf(ident) is { } field)
                    {
                        Select(root, field);
                    }
                    else
                    {
                        selected[root] = null;
                    }

                    break;
                case ComprehensionExpr comprehension:
                    Walk(comprehension.IterRange, bound);
                    Walk(comprehension.AccuInit, bound);
                    var inner = new HashSet<string>(bound, StringComparer.Ordinal) { comprehension.IterVar, comprehension.AccuVar };
                    if (comprehension.IterVar2 is { } second)
                    {
                        inner.Add(second);
                    }

                    Walk(comprehension.LoopCondition, inner);
                    Walk(comprehension.LoopStep, inner);
                    Walk(comprehension.Result, new HashSet<string>(bound, StringComparer.Ordinal) { comprehension.AccuVar });
                    break;
                default:
                    foreach (var child in AstTools.Children(node))
                    {
                        Walk(child, bound);
                    }

                    break;
            }
        }

        string? Free(IdentExpr ident, HashSet<string> bound) =>
            RootOf(ident) is var root && isVariable(root) && (ident.Name.StartsWith('.') || !bound.Contains(root)) ? root : null;

        void Select(string root, string field)
        {
            if (!selected.TryGetValue(root, out var fields))
            {
                selected[root] = new HashSet<string>(StringComparer.Ordinal) { field };
            }
            else
            {
                fields?.Add(field);
            }
        }
    }

    // A name can be qualified, as a.b, or absolute, as .a.
    private static string RootOf(IdentExpr ident)
    {
        var name = Unqualified(ident.Name);
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? name : name[..dot];
    }

    // The first field after the root of a qualified name: b in a.b.c.
    private static string? FieldOf(IdentExpr ident)
    {
        var name = Unqualified(ident.Name);
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            return null;
        }

        var rest = name[(dot + 1)..];
        var next = rest.IndexOf('.', StringComparison.Ordinal);
        return next < 0 ? rest : rest[..next];
    }

    private static string Unqualified(string name) => name.StartsWith('.') ? name[1..] : name;
}
