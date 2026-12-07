using Celly;
using Celly.Ast;
using Celly.Checking;
using Celly.Extensions;
using Celly.Parsing;
using Celly.Types;
using Celly.Values;

namespace Oagents.Expressions.Internal;

/// <summary>
/// Celly's math library, but for <c>math.greatest()</c> and <c>math.least()</c> of one argument that isn't a list literal:
/// Celly's macros put it in a list, so that of a list variable they fail as they're evaluated (spike S6, UPSTREAM.md, Celly 1).
/// Here, as in cel-go, one argument is passed as it is, and the functions take a number as well as a list of them.
/// </summary>
internal static class MathFix
{
    private static readonly Macro Greatest = new("greatest", Macro.VarArg, receiverStyle: true, (context, target, args) => Expand(context, target, args, "greatest", "math.@max"));

    private static readonly Macro Least = new("least", Macro.VarArg, receiverStyle: true, (context, target, args) => Expand(context, target, args, "least", "math.@min"));

    public static CelLibrary Library { get; } = new()
    {
        Name = MathLibrary.Instance.Name,
        Macros = [.. MathLibrary.Instance.Macros.Where(m => m.Function is not ("greatest" or "least")), Greatest, Least],
        FunctionDecls = [.. MathLibrary.Instance.FunctionDecls.Select(Widen)],
        Functions = registry =>
        {
            MathLibrary.Instance.Functions?.Invoke(registry);
            foreach (var name in new[] { "math.@max", "math.@min" })
            {
                var list = registry.Find(name)!;
                registry.Register(name, args => args is [IntValue or UintValue or DoubleValue] ? args[0] : list(args));
            }
        },
        VariableDecls = MathLibrary.Instance.VariableDecls,
    };

    private static Expr? Expand(IMacroContext context, Expr? target, IReadOnlyList<Expr> args, string name, string function)
    {
        if (target is not IdentExpr { Name: "math" })
        {
            return null;
        }

        return args.Count switch
        {
            0 => context.ReportError($"math.{name}() requires at least one argument"),
            1 => context.NewGlobalCall(function, args[0]),
            _ => context.NewGlobalCall(function, context.NewList([.. args])),
        };
    }

    private static FunctionDecl Widen(FunctionDecl declaration) => declaration.Name is "math.@max" or "math.@min"
        ? new FunctionDecl(
            declaration.Name,
            [
                .. declaration.Overloads,
                .. new[] { CelType.Int, CelType.Uint, CelType.Double }.Select(type =>
                    new OverloadDecl($"oagents_{declaration.Name[5..]}_{type}", [type], type, false)),
            ])
        : declaration;
}
