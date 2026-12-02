using System.Diagnostics;
using System.Runtime.InteropServices;
using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Tests;

/// <summary>
/// The measurements behind FINDINGS.md. Opt in with <c>OAGENTS_S6_BENCH=1</c>; set <c>OAGENTS_S6_OUT</c> to a file path to
/// append the tables as Markdown too.
/// </summary>
public sealed class Benchmarks
{
    /// <summary>From one comparison to a regular expression, a comprehension, and building an object.</summary>
    private static readonly string[] Representative =
        ["claims.fraud-review", "approval.credit-note", "filter.rejected-audit", "policy.invoke", "approval.social-post", "value.writer-input"];

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Fact]
    public void Compilation()
    {
        SkipUnlessEnabled();
        const int Iterations = 2_000;
        var rows = new List<string>();
        var totals = AllEngines.List.ToDictionary(e => e.Id, _ => 0.0);
        foreach (var @case in CorpusFile.All)
        {
            var cells = new List<string>();
            foreach (var engine in AllEngines.List)
            {
                if (@case.In(engine.Language) is not { } expression || !engine.Compile(expression, @case.Declarations).Succeeded)
                {
                    cells.Add("–");
                    continue;
                }

                var mean = Mean(Iterations, () => engine.Compile(expression, @case.Declarations));
                totals[engine.Id] += mean;
                cells.Add($"{mean:F1}");
            }

            if (Representative.Contains(@case.Id))
            {
                rows.Add($"| {@case.Id} | {string.Join(" | ", cells)} |");
            }
        }

        var count = CorpusFile.All.Count;
        rows.Add($"| **Mean of the corpus** | {string.Join(" | ", AllEngines.List.Select(e => $"**{totals[e.Id] / CountIn(e):F1}**"))} |");
        Record(
            "Compiling",
            $"Parse, type-check where the engine can, and plan; the environment for the variables is already built. Mean µs of {Iterations:N0} compilations after a warm-up; the last row averages the {count} cases each engine compiles.",
            $"| Case | {string.Join(" | ", AllEngines.List.Select(e => e.Id))} |\n|---|{string.Concat(AllEngines.List.Select(_ => "--:|"))}\n{string.Join("\n", rows)}");

        static int CountIn(IExpressionEngine engine) =>
            CorpusFile.All.Count(c => c.In(engine.Language) is { } text && engine.Compile(text, c.Declarations).Succeeded);
    }

    [Fact]
    public void Evaluation()
    {
        SkipUnlessEnabled();
        const int Iterations = 200_000;
        var times = new List<string>();
        var allocations = new List<string>();
        var binds = new List<string>();
        foreach (var id in Representative)
        {
            var @case = CorpusFile.Get(id);
            var time = new List<string>();
            var allocated = new List<string>();
            var bind = new List<string>();
            foreach (var engine in AllEngines.List)
            {
                var compiled = engine.Compile(@case.In(engine.Language)!, @case.Declarations);
                var input = @case.Examples[0].Input;
                var bound = compiled.Bind(input);
                Assert.True(JsonResults.Equal(@case.Examples[0].Expect, compiled.Evaluate(bound, Budget.None).Value), $"{engine.Id} {id}");
                time.Add($"{Mean(Iterations, () => compiled.Evaluate(bound, Budget.None)) * 1000:F0}");
                allocated.Add($"{AllocatedPerCall(Iterations / 10, () => compiled.Evaluate(bound, Budget.None)):N0}");
                bind.Add($"{Mean(Iterations / 10, () => compiled.Bind(input)):F2}");
            }

            times.Add($"| {id} | {string.Join(" | ", time)} |");
            allocations.Add($"| {id} | {string.Join(" | ", allocated)} |");
            binds.Add($"| {id} | {string.Join(" | ", bind)} |");
        }

        var header = $"| Case | {string.Join(" | ", AllEngines.List.Select(e => e.Id))} |\n|---|{string.Concat(AllEngines.List.Select(_ => "--:|"))}\n";
        Record("Evaluating", $"Each case's first example, already bound. Mean ns of {Iterations:N0} evaluations on one thread, after a warm-up.", header + string.Join("\n", times));
        Record("Allocating", "Bytes allocated per evaluation, as above.", header + string.Join("\n", allocations));
        Record("Binding", $"Converting the example's JSON variables into the engine's values, by their schemas. Mean µs of {Iterations / 10:N0} conversions.", header + string.Join("\n", binds));
    }

    [Fact]
    public void Throughput()
    {
        SkipUnlessEnabled();
        var @case = CorpusFile.Get("policy.invoke");
        var cells = new List<string>();
        foreach (var engine in AllEngines.List)
        {
            var compiled = engine.Compile(@case.In(engine.Language)!, @case.Declarations);
            var one = Rate(1, compiled, @case);
            var all = Rate(Environment.ProcessorCount, compiled, @case);
            cells.Add($"| {engine.Id} | {one:N0} | {all:N0} | {all / one:F1}× |");
        }

        Record(
            "Throughput",
            $"policy.invoke (an exists() over the caller's groups), evaluated for 2 s by 1 thread and by {Environment.ProcessorCount}; each thread binds its own variables once.",
            "| Engine | Evaluations/s, 1 thread | Evaluations/s, all cores | Scaling |\n|---|--:|--:|--:|\n" + string.Join("\n", cells));
    }

    private static double Rate(int threads, ICompiled compiled, Case @case)
    {
        var count = 0L;
        var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ =>
        {
            var bound = compiled.Bind(@case.Examples[0].Input);
            var local = 0L;
            while (Stopwatch.GetTimestamp() < until)
            {
                for (var i = 0; i < 1_000; i++)
                {
                    compiled.Evaluate(bound, Budget.None);
                }

                local += 1_000;
            }

            Interlocked.Add(ref count, local);
        });
        return count / 2.0;
    }

    private static void SkipUnlessEnabled() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OAGENTS_S6_BENCH") == "1", "Benchmarks run with OAGENTS_S6_BENCH=1.");

    private static double Mean(int iterations, Action action)
    {
        for (var i = 0; i < iterations / 10; i++)
        {
            action();
        }

        var clock = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            action();
        }

        return clock.Elapsed.TotalMicroseconds / iterations;
    }

    private static long AllocatedPerCall(int iterations, Action action)
    {
        action();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            action();
        }

        return (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
    }

    private static void Record(string title, string setup, string table)
    {
        var machine = $"{RuntimeInformation.OSDescription}, {Environment.ProcessorCount} cores, .NET {Environment.Version}.";
        var text = $"### {title}\n\n{setup} {machine}\n\n{table}\n\n";
        Output.WriteLine(text);
        if (Environment.GetEnvironmentVariable("OAGENTS_S6_OUT") is { Length: > 0 } path)
        {
            File.AppendAllText(path, text);
        }
    }
}
