using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Spikes.Expressions.Engines;

// Usage: Spikes.Expressions.Probe <engine> <shape> <depth> [<Power Fx maximum expression length>]
// Builds one deeply nested expression, compiles and evaluates it, and prints one line: what happened and how long it took.
// A stack overflow can't be caught in .NET: it ends the process, which is why the tests run each probe in a process of its own.
if (args.Length is < 3 or > 4)
{
    Console.Error.WriteLine("usage: Spikes.Expressions.Probe <engine> <shape> <depth> [<Power Fx maximum expression length>]");
    return 2;
}

var engine = args is [_, _, _, var length] && args[0] == "powerfx"
    ? new PowerFxEngine(maximumExpressionLength: int.Parse(length))
    : AllEngines.ById(args[0]);
var depth = int.Parse(args[2]);
var expression = Nesting.Build(args[1], depth, engine.Language);
var stopwatch = Stopwatch.StartNew();
var compiled = engine.Compile(expression, new Declarations(new Dictionary<string, TypeSchema>()));
if (!compiled.Succeeded)
{
    Console.WriteLine($"rejected {stopwatch.ElapsedMilliseconds} ms: {Flatten(compiled.Errors[0].Message)}");
    return 0;
}

var outcome = compiled.Evaluate([], Budget.None);
Console.WriteLine($"{(outcome.Succeeded ? "evaluated" : "failed")} {stopwatch.ElapsedMilliseconds} ms: {Flatten(outcome.ToString())}");
return 0;

static string Flatten(string text)
{
    var line = text.ReplaceLineEndings(" ");
    return line.Length > 200 ? line[..200] + "…" : line;
}

internal static class Nesting
{
    public static readonly string[] Shapes = ["parens", "not", "list", "plus", "and", "conditional"];

    /// <summary>An expression nested <paramref name="depth"/> times, in the given language.</summary>
    public static string Build(string shape, int depth, Language language) => shape switch
    {
        "parens" => Repeat("(", depth) + "1" + Repeat(")", depth),
        "not" => Repeat("!", depth) + "true",
        "list" => Repeat("[", depth) + "1" + Repeat("]", depth),
        "plus" => "1" + Repeat("+1", depth),
        "and" => "true" + Repeat(" && true", depth),
        "conditional" when language == Language.Cel => Repeat("false ? 0 : ", depth) + "1",
        "conditional" => Repeat("If(false, 0, ", depth) + "1" + Repeat(")", depth),
        _ => throw new ArgumentException($"Unknown shape '{shape}'; the shapes are {string.Join(", ", Shapes)}."),
    };

    private static string Repeat(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();
}
