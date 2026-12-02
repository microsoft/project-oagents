using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Celly.Checking;
using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Tests;

/// <summary>
/// How each engine contains an expression that would take too long, allocate too much or crash the process. Definitions can
/// come from coding agents (design plan §7.3), so every expression the runtime evaluates must be bounded: one silo
/// evaluates the policies, filters and conditions of every agent it hosts.
/// </summary>
public sealed class LimitsTests(ITestOutputHelper output)
{
    private static readonly Declarations Inputs = Declarations.Parse(JsonNode.Parse("""
        { "input": { "type": "object", "properties": {
            "hashtags": { "type": "array", "items": { "type": "string" } },
            "brief": { "type": "string" },
            "text": { "type": "string" } } } }
        """)!.AsObject());

    /// <summary>Three nested comprehensions over one list of n items: n³ iterations.</summary>
    private const string CelBomb = "size(input.hashtags.map(a, input.hashtags.map(b, input.hashtags.map(c, a + b + c))))";

    private const string PowerFxBomb = "CountRows(ForAll(input.hashtags As a, ForAll(input.hashtags As b, ForAll(input.hashtags As c, a.Value & b.Value & c.Value))))";

    private static JsonObject Input(int items, int briefLength = 10, string text = "") => new()
    {
        ["input"] = new JsonObject
        {
            ["hashtags"] = new JsonArray([.. Enumerable.Range(0, items).Select(i => JsonValue.Create($"t{i}"))]),
            ["brief"] = new string('b', briefLength),
            ["text"] = text,
        },
    };

    private static (Outcome Outcome, TimeSpan Elapsed) Timed(ICompiled compiled, JsonObject input, Budget budget)
    {
        var bound = compiled.Bind(input);
        var stopwatch = Stopwatch.StartNew();
        var outcome = compiled.Evaluate(bound, budget);
        return (outcome, stopwatch.Elapsed);
    }

    [Fact]
    public void CellyStopsAComprehensionBombAtItsIterationBudget()
    {
        // 200³ = 8 million iterations, stopped after 100,000.
        var (outcome, elapsed) = Timed(AllEngines.Celly.Compile(CelBomb, Inputs), Input(200), new Budget { MaxIterations = 100_000 });
        output.WriteLine($"{elapsed.TotalMilliseconds:F0} ms: {outcome}");
        Assert.Contains("iteration budget exceeded", outcome.Error);
        Assert.True(elapsed < TimeSpan.FromSeconds(1), $"took {elapsed}");
    }

    [Fact]
    public void CellyNoticesCancellationOnlyEveryThousandComprehensions()
    {
        // The token is cancelled before evaluation starts, yet Celly checks it on every 1,024th iteration charge and goes on
        // after it sees it (UPSTREAM.md, Celly 2): a cancelled evaluation still runs part of its work.
        var compiled = AllEngines.Celly.Compile(CelBomb, Inputs);
        var (whole, wholeTime) = Timed(compiled, Input(120), Budget.None);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var (stopped, stoppedTime) = Timed(compiled, Input(120), new Budget { Cancellation = cancelled.Token });
        output.WriteLine($"uncancelled {wholeTime.TotalMilliseconds:F0} ms: {whole}; cancelled before it started {stoppedTime.TotalMilliseconds:F0} ms: {stopped}");
        Assert.Equal("operation cancelled", stopped.Error);
        Assert.True(stoppedTime > wholeTime / 50, $"cancelled in {stoppedTime}, a whole run takes {wholeTime}");
    }

    [Fact]
    public void PowerFxStopsAComprehensionBombByCancellationOrByPollingItsGovernor()
    {
        var compiled = AllEngines.PowerFx.Compile(PowerFxBomb, Inputs);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            var (outcome, elapsed) = Timed(compiled, Input(200), new Budget { Cancellation = deadline.Token });
            output.WriteLine($"cancelled after 100 ms: {elapsed.TotalMilliseconds:F0} ms: {outcome}");
            Assert.Contains("OperationCanceledException", outcome.Error);
            Assert.True(elapsed < TimeSpan.FromSeconds(2), $"took {elapsed}");
        }

        // Power Fx polls its governor several times per iteration, so polls bound the work like Celly's iterations.
        var (polled, pollTime) = Timed(compiled, Input(200), new Budget { MaxIterations = 100_000 });
        output.WriteLine($"100,000 polls: {pollTime.TotalMilliseconds:F0} ms: {polled}");
        Assert.Contains("polled its governor more than 100000 times", polled.Error);
        Assert.True(pollTime < TimeSpan.FromSeconds(1), $"took {pollTime}");
    }

    [Fact]
    public void PowerFxMemoryBudgetStopsALargeStringAtTheNextPoll()
    {
        // 200,000 copies of a 1,000-character brief: a 200-million-character string. Power Fx asks its governor before
        // allocating only in Substitute, so the budget is checked on polls, against what the thread has allocated.
        var compiled = AllEngines.PowerFx.Compile("Len(Concat(Sequence(200000), input.brief))", Inputs);
        var (outcome, elapsed) = Timed(compiled, Input(1, briefLength: 1000), new Budget { MaxMemoryBytes = 16 << 20 });
        output.WriteLine($"{elapsed.TotalMilliseconds:F0} ms: {outcome}");
        Assert.Contains("allocated more than 16777216 bytes", outcome.Error);
    }

    [Fact]
    public void PowerFxSequenceNeitherPollsNorObservesCancellation()
    {
        // Sequence(n) has no upper bound in the interpreter, and making and counting its rows polls nothing, so a deadline
        // only takes effect when it's done (UPSTREAM.md, Power Fx 2). Sequence(100000000) took 2.5 minutes in the spike.
        var compiled = AllEngines.PowerFx.Compile("CountRows(Sequence(3000000))", Inputs);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(10));
        var (outcome, elapsed) = Timed(compiled, Input(1), new Budget { Cancellation = deadline.Token, MaxMemoryBytes = 1 << 20 });
        output.WriteLine($"10 ms deadline: {elapsed.TotalMilliseconds:F0} ms: {outcome}");
        Assert.False(outcome.Succeeded);
        Assert.True(elapsed > TimeSpan.FromMilliseconds(200), $"stopped after {elapsed}");
    }

    [Fact]
    public void EveryEngineRunsTheBombButOnlyCellyAndPowerFxCanBoundIt()
    {
        foreach (var engine in AllEngines.List)
        {
            var compiled = engine.Compile(engine.Language == Language.Cel ? CelBomb : PowerFxBomb, Inputs);
            var (outcome, elapsed) = Timed(compiled, Input(40), Budget.None);
            output.WriteLine($"{engine.Id,-10} 64,000 iterations in {elapsed.TotalMilliseconds,5:F0} ms; enforces {engine.Enforces}");
            Assert.Equal("40", outcome.Value?.ToJsonString());
        }

        Assert.Equal(Limits.None, AllEngines.CelNet.Enforces);
        Assert.Equal(Limits.None, AllEngines.Telus.Enforces);
    }

    /// <summary>Size bounds by type, as JSON Schema's <c>maxItems</c> and <c>maxLength</c> (or a payload limit) would give them.</summary>
    private static SizeEstimate? TypeBounds(string path) => path.Contains("hashtags", StringComparison.Ordinal) || path.Contains("findings", StringComparison.Ordinal)
        ? new SizeEstimate(0, 100)
        : new SizeEstimate(0, 1000);

    [Fact]
    public void CellysStaticCostEstimateSeparatesTheBombFromEveryCorpusExpression()
    {
        var bomb = CellyEngine.EstimateCost(AllEngines.Celly.Compile(CelBomb, Inputs), TypeBounds);
        output.WriteLine($"bomb: {bomb.Min}..{bomb.Max}");
        Assert.True(bomb.Max > 1_000_000_000);

        var highest = 0UL;
        var unbounded = new List<string>();
        foreach (var @case in CorpusFile.All.Where(c => c.Cel is not null))
        {
            var cost = CellyEngine.EstimateCost(AllEngines.Celly.Compile(@case.Cel!, @case.Declarations), TypeBounds);
            output.WriteLine($"{@case.Id,-28} {cost.Min,4}..{(cost.IsUnbounded ? "unbounded" : cost.Max)}");
            if (cost.IsUnbounded)
            {
                unbounded.Add(@case.Id);
            }
            else
            {
                highest = Math.Max(highest, cost.Max);
            }
        }

        Assert.True(highest < 10_000_000, $"the costliest corpus expression is estimated at {highest}");

        // string() of an integer has no size bound in the estimate, so text built with it is unbounded (UPSTREAM.md, Celly 3).
        Assert.Equal(["value.audit-summary"], unbounded);
        var revision = CorpusFile.Get("value.audit-summary").Declarations;
        Assert.True(CellyEngine.EstimateCost(AllEngines.Celly.Compile("'revision ' + string(steps.audit.revision)", revision), TypeBounds).IsUnbounded);
        Assert.False(CellyEngine.EstimateCost(AllEngines.Celly.Compile("'revision ' + input.campaignId", revision), TypeBounds).IsUnbounded);

        // Without bounds on the inputs' sizes, any comprehension's cost is unbounded.
        Assert.True(CellyEngine.EstimateCost(AllEngines.Celly.Compile("input.hashtags.exists(h, h == 'x')", Inputs), _ => null).IsUnbounded);
    }

    [Fact]
    public void CellysEstimateTrustsTypeBoundsForBoundVariablesSoDoublingAStringLooksCheap()
    {
        // cel.bind doubles a 1,000-character brief 24 times: 16 billion characters, with no comprehension to count. The
        // estimator asks the host for the size of each bound variable, and a bound by type says 1,000 characters.
        var bindings = string.Concat(Enumerable.Range(0, 24).Select(i => $"cel.bind(v{i + 1}, v{i} + v{i}, "));
        var doubling = AllEngines.Celly.Compile($"cel.bind(v0, input.brief, {bindings}size(v24){new string(')', 24)})", Inputs);
        Assert.True(doubling.Succeeded);
        var estimate = CellyEngine.EstimateCost(doubling, TypeBounds);
        output.WriteLine($"doubling 24 times: {estimate.Min}..{estimate.Max}");
        Assert.True(estimate.Max < 100_000);

        // Without the bindings library, the expression doesn't compile.
        var withoutBindings = new CellyEngine([.. CellyEngine.OagentsLibraries.Where(l => l != Celly.Extensions.BindingsLibrary.Instance)]);
        Assert.False(withoutBindings.Compile(doubling.Expression, Inputs).Succeeded);
    }

    [Fact]
    public void RegularExpressionsRunInLinearTimeExceptInTelusCel()
    {
        // ^(a+)+$ against "aaa…a!" backtracks exponentially in a backtracking engine.
        foreach (var engine in AllEngines.List.Where(e => e.Id != "cel-telus"))
        {
            var compiled = engine.Compile(engine.Language == Language.Cel ? "input.text.matches('^(a+)+$')" : "IsMatch(input.text, \"^(a+)+$\")", Inputs);
            var (outcome, elapsed) = Timed(compiled, Input(1, text: new string('a', 30) + "!"), Budget.None);
            output.WriteLine($"{engine.Id,-10} 30 characters: {elapsed.TotalMilliseconds:F1} ms: {outcome}");
            Assert.Equal("false", outcome.Value?.ToJsonString());
            Assert.True(elapsed < TimeSpan.FromMilliseconds(500), $"{engine.Id} took {elapsed}");
        }

        var telus = AllEngines.Telus.Compile("input.text.matches('^(a+)+$')", Inputs);
        var times = new Dictionary<int, TimeSpan>();
        foreach (var length in new[] { 16, 18, 20, 22 })
        {
            times[length] = Timed(telus, Input(1, text: new string('a', length) + "!"), Budget.None).Elapsed;
            output.WriteLine($"cel-telus  {length} characters: {times[length].TotalMilliseconds:F1} ms");
        }

        // Each two more characters take about four times as long; at 30 characters it would be minutes.
        Assert.True(times[22] > times[18] * 4, $"18: {times[18]}, 22: {times[22]}");
    }

    public static TheoryData<string, int?> ProbeEngines => new()
    {
        { "celly", null },
        { "cel-net", null },
        { "cel-telus", null },
        { "powerfx", null },
        { "powerfx", 10_000_000 },
    };

    /// <summary>
    /// What happens to deeply nested expressions; <c>crashed</c> means the process died, which would take a silo with it.
    /// How deep a recursion goes before the stack overflows depends on the platform, so a run near the limit lists both
    /// outcomes: TELUS' 100,000-deep conditional overflows on macOS (arm64) and not on Linux (x64).
    /// </summary>
    private static readonly Dictionary<string, string> ExpectedNesting = new()
    {
        ["celly"] = "parens 10000: rejected; parens 100000: rejected; not 10000: evaluated; not 100000: evaluated; plus 10000: rejected; plus 100000: rejected; "
            + "and 10000: rejected; and 100000: rejected; conditional 10000: rejected; conditional 100000: rejected; list 10000: rejected; list 100000: rejected",
        ["cel-net"] = "parens 10000: rejected; parens 100000: rejected; not 10000: evaluated; not 100000: rejected; plus 10000: evaluated; plus 100000: rejected; "
            + "and 10000: evaluated; and 100000: rejected; conditional 10000: rejected; conditional 100000: rejected; list 10000: rejected; list 100000: rejected",
        ["cel-telus"] = "parens 10000: crashed; parens 100000: crashed; not 10000: evaluated; not 100000: evaluated; plus 10000: evaluated; plus 100000: crashed; "
            + "and 10000: evaluated; and 100000: evaluated; conditional 10000: evaluated; conditional 100000: crashed or evaluated; list 10000: crashed; list 100000: crashed",
        ["powerfx"] = "parens 10000: rejected; parens 100000: rejected; not 10000: rejected; not 100000: rejected; plus 10000: rejected; plus 100000: rejected; "
            + "and 10000: rejected; and 100000: rejected; conditional 10000: rejected; conditional 100000: rejected; list 10000: rejected; list 100000: rejected",
        ["powerfx, 10000000 characters"] = "parens 10000: rejected; parens 100000: rejected; not 10000: rejected; not 100000: rejected; plus 10000: evaluated; plus 100000: crashed; "
            + "and 10000: failed; and 100000: crashed; conditional 10000: rejected; conditional 100000: rejected; list 10000: rejected; list 100000: rejected",
    };

    [Theory]
    [MemberData(nameof(ProbeEngines))]
    public async Task DeeplyNestedExpressionsAreRejectedOrEvaluatedOrCrashTheProcess(string engineId, int? powerFxMaximumLength)
    {
        var shapes = new[] { "parens", "not", "plus", "and", "conditional", "list" };
        var runs = shapes.SelectMany(shape => new[] { 10_000, 100_000 }.Select(depth => (Shape: shape, Depth: depth))).ToList();
        using var concurrency = new SemaphoreSlim(Math.Max(2, Environment.ProcessorCount / 2));
        var results = await Task.WhenAll(runs.Select(async run =>
        {
            await concurrency.WaitAsync(TestContext.Current.CancellationToken);
            try
            {
                var arguments = new List<string> { engineId, run.Shape, run.Depth.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                if (powerFxMaximumLength is { } length)
                {
                    arguments.Add(length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                var (outcome, line) = await Probe(arguments, TestContext.Current.CancellationToken);
                return (run.Shape, run.Depth, Outcome: outcome, Line: line);
            }
            finally
            {
                concurrency.Release();
            }
        }));

        foreach (var result in results)
        {
            output.WriteLine($"{result.Shape,-12} {result.Depth,7}: {result.Line}");
        }

        var key = powerFxMaximumLength is { } max ? $"{engineId}, {max} characters" : engineId;
        var expected = ExpectedNesting[key].Split("; ").Select(e => e.Split(": ")).ToDictionary(e => e[0], e => e[1].Split(" or "));
        Assert.Equal(expected.Keys, results.Select(r => $"{r.Shape} {r.Depth}"));
        foreach (var result in results)
        {
            Assert.True(expected[$"{result.Shape} {result.Depth}"].Contains(result.Outcome), $"{result.Shape} {result.Depth}: {result.Line}; expected {string.Join(" or ", expected[$"{result.Shape} {result.Depth}"])}");
        }
    }

    /// <summary>Runs the probe with the runtime the tests run on, and classifies what happened.</summary>
    private static async Task<(string Outcome, string Line)> Probe(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(DotnetHost)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(ProbeAssembly);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = (await stdout).Trim();
        var error = await stderr;
        if (process.ExitCode != 0)
        {
            var overflow = error.Contains("Stack overflow", StringComparison.Ordinal);
            return ("crashed", $"crashed with exit code {process.ExitCode}{(overflow ? ": stack overflow" : $": {error.Split('\n')[0]}")}");
        }

        return (output.Split(' ')[0], output);
    }

    private static string DotnetHost =>
        Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    /// <summary>The probe's assembly, built next to this project: Probe/bin/{configuration}/{framework}.</summary>
    private static string ProbeAssembly
    {
        get
        {
            var configuration = typeof(LimitsTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
            var framework = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
            var probe = Path.Combine(SpikeFolder.Path, "Probe", "bin", configuration, framework, "Spikes.Expressions.Probe.dll");
            return File.Exists(probe) ? probe : throw new FileNotFoundException("Build the probe first.", probe);
        }
    }
}
