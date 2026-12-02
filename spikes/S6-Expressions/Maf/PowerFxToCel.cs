using System.Globalization;
using System.Text;
using Microsoft.PowerFx;
using Microsoft.PowerFx.Syntax;

namespace Spikes.Expressions.Maf;

/// <summary>
/// Translates the Power Fx of MAF's declarative workflows into CEL: the expression half of importing MAF definitions
/// (ADR-0019, P4-08). It walks Power Fx's own syntax tree, so whatever Power Fx parses is translated or rejected with the
/// construct that has no translation, never misread. Power Fx has no static types for MAF's variables, so where the two
/// languages differ in meaning the translation keeps Power Fx's (case-insensitive text tests, real division, 1-based
/// positions) and records a note.
/// </summary>
public static class PowerFxToCel
{
    /// <summary>MAF's variable scopes, which stay names in CEL.</summary>
    public static IReadOnlySet<string> Scopes { get; } = new HashSet<string>(StringComparer.Ordinal) { "Local", "System", "Env", "Workflow", "inputs", "Topic", "Global" };

    /// <summary>MAF's message functions, which Oagents would provide under these names.</summary>
    public static IReadOnlyDictionary<string, string> MessageFunctions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["UserMessage"] = "userMessage",
        ["AgentMessage"] = "agentMessage",
        ["MessageText"] = "messageText",
    };

    public sealed record Translation(string PowerFx, string? Cel, string? Untranslated, IReadOnlyList<string> Notes)
    {
        public bool Translated => Cel is not null;
    }

    public static Translation Translate(string powerFx)
    {
        var parse = Engine.Parse(powerFx, Features.PowerFxV1, new ParserOptions { AllowsSideEffects = true, MaxExpressionLength = 100_000 });
        if (!parse.IsSuccess)
        {
            return new(powerFx, null, $"not valid Power Fx: {parse.Errors.First().Message}", []);
        }

        var writer = new Writer();
        try
        {
            return new(powerFx, writer.Expression(parse.Root, null), null, writer.Notes);
        }
        catch (NotSupportedException unsupported)
        {
            return new(powerFx, null, unsupported.Message, writer.Notes);
        }
    }

    private sealed class Writer
    {
        private readonly HashSet<string> bound = new(StringComparer.Ordinal);
        private int rows;

        public List<string> Notes { get; } = [];

        private void Note(string note)
        {
            if (!Notes.Contains(note))
            {
                Notes.Add(note);
            }
        }

        /// <param name="row">The variable of the row in scope inside a table function, whose fields Power Fx names bare.</param>
        public string Expression(TexlNode node, string? row) => node switch
        {
            BoolLitNode b => b.Value ? "true" : "false",
            StrLitNode s => Quote(s.Value),
            NumLitNode n => Number((decimal)n.ActualNumValue),
            DecLitNode d => Number(d.ActualDecValue),
            BlankNode => "null",
            FirstNameNode name => Name(name.Ident.Name.Value, row),
            DottedNameNode dotted => $"{Expression(dotted.Left, row)}.{Field(dotted.Right.Name.Value)}",
            UnaryOpNode { Op: UnaryOp.Not } not => $"!{Operand(not.Child, row)}",
            UnaryOpNode { Op: UnaryOp.Minus } minus => $"-{Operand(minus.Child, row)}",
            UnaryOpNode { Op: UnaryOp.Percent } percent => $"{Operand(percent.Child, row)} / 100.0",
            BinaryOpNode binary => Binary(binary, row),
            CallNode call => Call(call, row),
            RecordNode record => "{" + string.Join(", ", record.Ids.Zip(record.ChildNodes, (id, value) => $"{Quote(id.Name.Value)}: {Expression(value, row)}")) + "}",
            TableNode table => "[" + string.Join(", ", table.ChildNodes.Select(c => Expression(c, row))) + "]",
            StrInterpNode interpolation => interpolation.ChildNodes.Count == 0
                ? "\"\""
                : string.Join(" + ", interpolation.ChildNodes.Select(c => Text(c, row))),
            VariadicOpNode => throw new NotSupportedException("a chain of behavior formulas (;)"),
            _ => throw new NotSupportedException($"the syntax {node.Kind}"),
        };

        private string Name(string name, string? row) => name switch
        {
            "Value" or "ThisRecord" when row is not null => row,
            _ when Scopes.Contains(name) || bound.Contains(name) => name,
            _ when row is not null => $"{row}.{Field(name)}",
            _ => throw new NotSupportedException($"the name {name}, which isn't one of MAF's scopes"),
        };

        private static string Field(string name) =>
            name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_')
                ? name
                : throw new NotSupportedException($"the field name '{name}', which isn't a CEL identifier");

        /// <summary>An operand of an operator: parenthesized unless it's a name, a literal or a call.</summary>
        private string Operand(TexlNode node, string? row)
        {
            var text = Expression(node, row);
            return node is BinaryOpNode or UnaryOpNode || (node is CallNode call && call.Head.Name.Value is "If" or "And" or "Or" or "Not" or "IsBlank" or "Coalesce" or "Concatenate" or "Find")
                ? $"({text})"
                : text;
        }

        /// <summary>An operand of Power Fx's text operators, which convert numbers and booleans to text; CEL's + doesn't.</summary>
        private string Text(TexlNode node, string? row) => node switch
        {
            StrLitNode literal => Quote(literal.Value),
            BinaryOpNode { Op: BinaryOp.Concat } => Expression(node, row),
            CallNode { Head.Name.Value: "Concatenate" or "Upper" or "Lower" or "Trim" or "Text" } => Expression(node, row),
            _ => $"string({Expression(node, row)})",
        };

        private string Binary(BinaryOpNode node, string? row)
        {
            string Left() => Operand(node.Left, row);
            string Right() => Operand(node.Right, row);
            switch (node.Op)
            {
                case BinaryOp.And:
                    return $"{Left()} && {Right()}";
                case BinaryOp.Or:
                    return $"{Left()} || {Right()}";
                case BinaryOp.Equal:
                    return $"{Left()} == {Right()}";
                case BinaryOp.NotEqual:
                    return $"{Left()} != {Right()}";
                case BinaryOp.Less:
                    return $"{Left()} < {Right()}";
                case BinaryOp.LessEqual:
                    return $"{Left()} <= {Right()}";
                case BinaryOp.Greater:
                    return $"{Left()} > {Right()}";
                case BinaryOp.GreaterEqual:
                    return $"{Left()} >= {Right()}";
                case BinaryOp.Add:
                    return $"{Left()} + {Right()}";
                case BinaryOp.Mul:
                    return $"{Left()} * {Right()}";
                case BinaryOp.Div:
                    Note("Power Fx divides in decimals; the translation converts both sides to double");
                    return $"double({Expression(node.Left, row)}) / double({Expression(node.Right, row)})";
                case BinaryOp.Concat:
                    return $"{Text(node.Left, row)} + {Text(node.Right, row)}";
                case BinaryOp.In when node.Right is TableNode:
                    Note("Power Fx's in ignores case; CEL's doesn't");
                    return $"{Left()} in {Right()}";
                case BinaryOp.In when node.Right is StrLitNode or StrInterpNode:
                    Note("Power Fx's in ignores case; the translation lowers both sides");
                    return $"{Text(node.Right, row)}.lowerAscii().contains({Text(node.Left, row)}.lowerAscii())";
                case BinaryOp.Exactin when node.Right is TableNode:
                    return $"{Left()} in {Right()}";
                default:
                    throw new NotSupportedException($"the operator {node.Op}{(node.Op is BinaryOp.In or BinaryOp.Exactin ? " on something that may be text or a table" : "")}");
            }
        }

        private string Call(CallNode call, string? row)
        {
            var name = call.Head.Name.Value;
            var args = call.Args.ChildNodes;
            string Arg(int i) => Expression(args[i], row);
            string Op(int i) => Operand(args[i], row);
            switch (name)
            {
                case "If":
                    return If(args, 0, row);
                case "Not" when args.Count == 1:
                    return $"!{Op(0)}";
                case "And":
                    return string.Join(" && ", args.Select((_, i) => Op(i)));
                case "Or":
                    return string.Join(" || ", args.Select((_, i) => Op(i)));
                case "IsBlank" when args.Count == 1:
                    return Blank(args[0], row);
                case "IsEmpty" when args.Count == 1:
                    return $"size({Arg(0)}) == 0";
                case "Coalesce" when args.Count >= 1:
                    return Coalesce(args, 0, row);
                case "Upper" or "Lower" when args.Count == 1:
                    Note($"CEL's {(name == "Upper" ? "upperAscii" : "lowerAscii")} changes ASCII letters only");
                    return $"{Text(args[0], row)}.{(name == "Upper" ? "upperAscii" : "lowerAscii")}()";
                case "Trim" when args.Count == 1:
                    return $"{Text(args[0], row)}.trim()";
                case "Len" when args.Count == 1:
                    Note("Len counts UTF-16 units; size counts code points");
                    return $"size({Text(args[0], row)})";
                case "Text" when args.Count == 1:
                    return $"string({Arg(0)})";
                case "Value" when args.Count == 1:
                    return $"double({Arg(0)})";
                case "Mod" when args.Count == 2:
                    return $"{Op(0)} % {Op(1)}";
                case "Concatenate":
                    return string.Join(" + ", args.Select(a => Text(a, row)));
                case "Concat" when args.Count is 2 or 3 && IsTable(args[0]):
                    return $"{Table(args[0], row, out var r)}.map({r}, {Text(args[1], r)}).join({(args.Count == 3 ? Text(args[2], row) : "\"\"")})";
                case "Concat":
                    Note("Concat of text values is MAF Python's dialect: Power Fx rejects it, and the translation joins the texts");
                    return string.Join(" + ", args.Select(a => Text(a, row)));
                case "ForAll" when args.Count == 2:
                    return $"{Table(args[0], row, out var forRow)}.map({forRow}, {Expression(args[1], forRow)})";
                case "Filter" when args.Count >= 2:
                    return $"{Table(args[0], row, out var filterRow)}.filter({filterRow}, {string.Join(" && ", args.Skip(1).Select(a => Operand(a, filterRow)))})";
                case "CountRows" when args.Count == 1:
                    return $"size({Arg(0)})";
                case "CountIf" when args.Count >= 2:
                    return $"size({Table(args[0], row, out var countRow)}.filter({countRow}, {string.Join(" && ", args.Skip(1).Select(a => Operand(a, countRow)))}))";
                case "First" when args.Count == 1:
                    Note("First of an empty table is blank in Power Fx and an error in CEL");
                    return $"{Arg(0)}[0]";
                case "Last" when args.Count == 1:
                    Note("Last of an empty table is blank in Power Fx and an error in CEL");
                    return $"{Arg(0)}[size({Arg(0)}) - 1]";
                case "Search" when args.Count >= 3:
                    Note("Search ignores case; the translation lowers both sides");
                    var table = Table(args[0], row, out var searchRow);
                    var text = Text(args[1], row);
                    var columns = args.Skip(2).Select(c => c is FirstNameNode column ? $"{searchRow}.{Field(column.Ident.Name.Value)}" : throw new NotSupportedException("Search by a column that isn't named"));
                    return $"{table}.filter({searchRow}, {string.Join(" || ", columns.Select(c => $"string({c}).lowerAscii().contains({text}.lowerAscii())"))})";
                case "LookUp" when args.Count is 2 or 3:
                    Note("LookUp finding nothing is blank in Power Fx and an error in CEL");
                    var found = $"{Table(args[0], row, out var lookupRow)}.filter({lookupRow}, {Expression(args[1], lookupRow)})[0]";
                    return args.Count == 3 ? $"cel.bind({lookupRow}, {found}, {Expression(args[2], lookupRow)})" : found;
                case "Find" when args.Count == 2:
                    Note("Find counts from 1 and is blank when it finds nothing; the translation counts from 1 and gives 0");
                    return $"{Text(args[1], row)}.indexOf({Text(args[0], row)}) + 1";
                case "StartsWith" or "EndsWith" when args.Count == 2:
                    Note($"{name} ignores case in Power Fx; the translation lowers both sides");
                    return $"{Text(args[0], row)}.lowerAscii().{(name == "StartsWith" ? "startsWith" : "endsWith")}({Text(args[1], row)}.lowerAscii())";
                case "IsMatch" when args.Count == 2:
                    return $"{Text(args[0], row)}.matches({Text(args[1], row)})";
                case "Max" or "Min" when args.Count == 2:
                    return $"math.{(name == "Max" ? "greatest" : "least")}({Table(args[0], row, out var maxRow)}.map({maxRow}, {Expression(args[1], maxRow)}))";
                case "With" when args.Count == 2 && args[0] is RecordNode record:
                    return With(record, args[1], row);
                case var message when MessageFunctions.TryGetValue(message, out var oagents):
                    return $"{oagents}({string.Join(", ", args.Select(a => Expression(a, row)))})";
                default:
                    throw new NotSupportedException($"the function {name} with {args.Count} argument{(args.Count == 1 ? "" : "s")}");
            }
        }

        private string If(IReadOnlyList<TexlNode> args, int start, string? row) => (args.Count - start) switch
        {
            0 => "null",
            1 => Expression(args[start], row),
            _ => $"{Operand(args[start], row)} ? {Operand(args[start + 1], row)} : {(args.Count - start == 3 ? Operand(args[start + 2], row) : $"({If(args, start + 2, row)})")}",
        };

        /// <summary>Blank is a missing field, null or empty text; CEL needs has() for each step of a path.</summary>
        private string Blank(TexlNode node, string? row)
        {
            if (node is CallNode { Head.Name.Value: "Find" } find && find.Args.ChildNodes.Count == 2)
            {
                return $"!{Text(find.Args.ChildNodes[1], row)}.contains({Text(find.Args.ChildNodes[0], row)})";
            }

            var value = Expression(node, row);
            var path = new List<string>();
            for (var current = node; current is DottedNameNode dotted; current = dotted.Left)
            {
                path.Insert(0, Expression(current, row));
            }

            var present = string.Join(" && ", path.Select(p => $"has({p})"));
            return path.Count == 0
                ? $"({value} == null || {value} == \"\")"
                : $"!({present} && {value} != null && {value} != \"\")";
        }

        /// <summary>The first argument that isn't blank.</summary>
        private string Coalesce(IReadOnlyList<TexlNode> args, int start, string? row) => start == args.Count - 1
            ? Expression(args[start], row)
            : $"({Blank(args[start], row)}) ? ({Coalesce(args, start + 1, row)}) : {Operand(args[start], row)}";

        private string With(RecordNode record, TexlNode body, string? row)
        {
            var names = record.Ids.Select(id => id.Name.Value).ToList();
            var values = record.ChildNodes.Select(v => Expression(v, row)).ToList();
            foreach (var name in names)
            {
                bound.Add(Field(name));
            }

            var text = Expression(body, row);
            for (var i = names.Count - 1; i >= 0; i--)
            {
                text = $"cel.bind({names[i]}, {values[i]}, {text})";
            }

            return text;
        }

        private static bool IsTable(TexlNode node) =>
            node is TableNode or AsNode || (node is CallNode call && call.Head.Name.Value is "ForAll" or "Filter" or "Table" or "Search" or "Sequence" or "Sort");

        /// <summary>A table argument, and the variable its rows get: the As name if it has one.</summary>
        private string Table(TexlNode node, string? row, out string rowName)
        {
            if (node is AsNode alias)
            {
                rowName = Field(alias.Right.Name.Value);
                return Expression(alias.Left, row);
            }

            rowName = $"r{(rows++ == 0 ? "" : rows.ToString(CultureInfo.InvariantCulture))}";
            return Expression(node, row);
        }

        private static string Number(decimal value) =>
            value == decimal.Truncate(value) && Math.Abs(value) < long.MaxValue
                ? ((long)value).ToString(CultureInfo.InvariantCulture)
                : ((double)value).ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>A CEL string literal.</summary>
    public static string Quote(string text)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in text)
        {
            quoted.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => c.ToString(),
            });
        }

        return quoted.Append('"').ToString();
    }
}
