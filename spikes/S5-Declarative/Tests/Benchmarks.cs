using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Json.Schema;
using Spikes.Declarative.Agents;
using Spikes.Declarative.Definitions;
using Spikes.Declarative.Hosting;
using Spikes.Declarative.Registry;
using Spikes.Streaming.Tests;

namespace Spikes.Declarative.Tests;

/// <summary>
/// The measurements behind FINDINGS.md. Opt in with <c>OAGENTS_S5_BENCH=1</c>; set <c>OAGENTS_S5_OUT</c> to a file path to
/// append the tables as Markdown too.
/// </summary>
public sealed class Benchmarks
{
    private const string Translator = "translator";

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Fact]
    public void Validation()
    {
        SkipUnlessEnabled();
        var text = Examples.Read(Examples.TranslatorV2);
        var validator = new DefinitionValidator(new RuntimeCatalog());
        var schema = JsonSchema.FromText(DefinitionSchemas.AgentSchemaText);
        var options = new EvaluationOptions { OutputFormat = OutputFormat.List, IncludeApplicatorErrors = false };
        var limits = new DefinitionLimits();
        const int Iterations = 5_000;

        var read = Mean(Iterations, () => YamlDefinitionReader.Read(text, limits));
        var json = JsonDocument.Parse(YamlDefinitionReader.Read(text, limits).Root!.ToJsonString());
        var evaluate = Mean(Iterations, () => schema.Evaluate(json.RootElement, options));
        var deserialize = Mean(Iterations, () => json.RootElement.Deserialize(DefinitionJsonContext.Default.AgentResource));
        var resource = json.RootElement.Deserialize(DefinitionJsonContext.Default.AgentResource)!;
        var digest = Mean(Iterations, () => DefinitionValidator.DigestOf(JsonCanonicalizer.Canonicalize(JsonSerializer.SerializeToElement(resource, DefinitionJsonContext.Default.AgentResource))));
        var whole = Mean(Iterations, () => validator.Validate(text));
        var canonical = validator.Validate(text).Definition!.CanonicalJson;

        Record(
            "Validating a definition",
            $"translator v2: {Encoding.UTF8.GetByteCount(text):N0} bytes of YAML, {Encoding.UTF8.GetByteCount(canonical):N0} bytes of canonical JSON. Mean of {Iterations:N0} runs on one thread, after a warm-up.",
            "| Stage | Mean µs |\n|---|--:|\n" +
            $"| Read the YAML | {read:F1} |\n| Evaluate the JSON Schema | {evaluate:F1} |\n| Deserialize | {deserialize:F1} |\n" +
            $"| Canonicalize and digest | {digest:F1} |\n| **All, with reference checks** | **{whole:F1}** |");
    }

    [Fact(Timeout = 600_000)]
    public async Task Registration()
    {
        SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        const int Count = 500;
        var template = Examples.Read(Examples.TranslatorV1).Replace("    app.kubernetes.io/version: 1.0.0\n", "", StringComparison.Ordinal).Replace("  labels:\n", "", StringComparison.Ordinal);
        string Content(int index) => template.Replace("into French.", $"into French ({index}).", StringComparison.Ordinal);

        await cluster.RegisterAsync(Content(-1), "warm-up.yaml");
        var created = await TimeEachAsync(Count, async index => Assert.True((await cluster.RegisterAsync(Content(index), "translator.yaml")).Created));
        var unchanged = await TimeEachAsync(Count, async index => Assert.False((await cluster.RegisterAsync(Content(index), "translator.yaml")).Created));

        Record(
            "Registering a definition",
            $"{Count:N0} registrations one after another through the registration API (validate, then the definition's registry validates again and journals), on two silos with an in-memory journal.",
            "| Registration | p50 ms | p95 ms | p99 ms | max ms |\n|---|--:|--:|--:|--:|\n" +
            $"| New content | {Percentiles(created)} |\n| Content already registered | {Percentiles(unchanged)} |");
    }

    [Fact(Timeout = 900_000)]
    public async Task Sessions()
    {
        SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        using var metrics = new MetricsProbe();
        await cluster.RegisterExampleAsync(Examples.TranslatorV2);
        const int Count = 2_000;
        const int InFlight = 64;
        var sessions = Enumerable.Range(0, Count).Select(index => cluster.Agent(Translator, $"campaign-{index}")).ToArray();
        await cluster.Agent(Translator, "warm-up").SendAsync("Warm up.");

        cluster.Journal.Reset();
        var resolutionsBefore = metrics.Sum(DeclarativeMeter.Resolutions);
        var (first, firstElapsed) = await TimeAllAsync(sessions, InFlight, session => session.SendAsync("Our new running shoe is here!"), cancellationToken);
        var (firstAppends, firstBytes) = (cluster.Journal.Appends, cluster.Journal.Bytes);
        var firstResolutions = metrics.Sum(DeclarativeMeter.Resolutions) - resolutionsBefore;

        cluster.Journal.Reset();
        var (second, secondElapsed) = await TimeAllAsync(sessions, InFlight, session => session.SendAsync("Made from ocean plastic."), cancellationToken);
        var (secondAppends, secondBytes) = (cluster.Journal.Appends, cluster.Journal.Bytes);

        await Task.WhenAll(sessions.Select(session => session.DeactivateAsync()));
        await Poll.UntilAsync(() => sessions.All(session => cluster.HostOf(session) is null), TimeSpan.FromMinutes(1), cancellationToken);
        resolutionsBefore = metrics.Sum(DeclarativeMeter.Resolutions);
        var (reactivated, reactivatedElapsed) = await TimeAllAsync(sessions, InFlight, session => session.SendAsync("Available today."), cancellationToken);
        var reactivationResolutions = metrics.Sum(DeclarativeMeter.Resolutions) - resolutionsBefore;

        var canonical = (await cluster.Registry(Translator).GetAsync(1))!.CanonicalJson;
        var pin = JsonSerializer.SerializeToUtf8Bytes(new PinnedDefinition(Translator, 1, "sha256:" + new string('0', 64), canonical, DateTimeOffset.UtcNow), DeclarativeJournalContext.Default.PinnedDefinition);
        Record(
            "Sessions of one agent type",
            $"{Count:N0} sessions of translator v2, {InFlight} turns in flight, on two silos with an in-memory journal and an instant scripted model.",
            "| Turn | Turns/s | p50 ms | p95 ms | p99 ms | max ms | Registry lookups | Journal appends/turn | Journal bytes/turn |\n|---|--:|--:|--:|--:|--:|--:|--:|--:|\n" +
            $"| First: look up the version, pin it, run the turn | {Count / firstElapsed.TotalSeconds:N0} | {Percentiles(first)} | {firstResolutions:N0} | {(double)firstAppends / Count:F2} | {(double)firstBytes / Count:N0} |\n" +
            $"| Second, on the active session | {Count / secondElapsed.TotalSeconds:N0} | {Percentiles(second)} | 0 | {(double)secondAppends / Count:F2} | {(double)secondBytes / Count:N0} |\n" +
            $"| Third, after deactivation: recover from the journal | {Count / reactivatedElapsed.TotalSeconds:N0} | {Percentiles(reactivated)} | {reactivationResolutions:N0} | | |\n\n" +
            $"The pinned definition is {Encoding.UTF8.GetByteCount(canonical):N0} bytes of canonical JSON, and {pin.Length:N0} bytes as a journaled value.");
    }

    [Fact(Timeout = 900_000)]
    public async Task RegistryLookups()
    {
        SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(2, cancellationToken);
        await cluster.RegisterExampleAsync(Examples.TranslatorV2);
        const int Callers = 8;
        const int PerCaller = 25_000;
        const int InFlightPerCaller = 32;

        var rows = new StringBuilder();
        foreach (var readOnly in new[] { true, false, true, false })
        {
            var clock = Stopwatch.StartNew();
            var latencies = (await Task.WhenAll(Enumerable.Range(0, Callers).Select(caller =>
                cluster.Client.GetGrain<IRegistryLoadGrain>(caller).ResolveManyAsync(Translator, PerCaller, InFlightPerCaller, readOnly)))).SelectMany(batch => batch).ToList();
            rows.Append(CultureInfo.InvariantCulture, $"| {(readOnly ? "`[ReadOnly]`: lookups interleave" : "Exclusive: one lookup at a time")} | {latencies.Count / clock.Elapsed.TotalSeconds:N0} | {Percentiles(latencies)} |\n");
        }

        Record(
            "Lookups in one registry",
            $"{Callers} stateless worker grains in the cluster each make {PerCaller:N0} lookups of one agent type, {InFlightPerCaller} at a time: {Callers * InFlightPerCaller} in flight. Each mode ran twice, alternating.",
            "| Lookup | Lookups/s | p50 ms | p95 ms | p99 ms | max ms |\n|---|--:|--:|--:|--:|--:|\n" + rows);
    }

    private static void SkipUnlessEnabled() =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OAGENTS_S5_BENCH") == "1", "Benchmarks run with OAGENTS_S5_BENCH=1.");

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

    private static async Task<List<double>> TimeEachAsync(int count, Func<int, Task> action)
    {
        var latencies = new List<double>(count);
        for (var index = 0; index < count; index++)
        {
            var started = Stopwatch.GetTimestamp();
            await action(index);
            latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return latencies;
    }

    private static async Task<(List<double> Latencies, TimeSpan Elapsed)> TimeAllAsync<T>(
        IReadOnlyList<T> items, int inFlight, Func<T, Task> action, CancellationToken cancellationToken)
    {
        var latencies = new double[items.Count];
        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, items.Count), new ParallelOptions { MaxDegreeOfParallelism = inFlight, CancellationToken = cancellationToken }, async (index, _) =>
        {
            var started = Stopwatch.GetTimestamp();
            await action(items[index]);
            latencies[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        });
        return ([.. latencies], clock.Elapsed);
    }

    private static string Percentiles(List<double> latencies)
    {
        latencies.Sort();
        double Rank(double percentile) => latencies[Math.Min(latencies.Count - 1, (int)Math.Ceiling(percentile * latencies.Count) - 1)];
        return string.Create(CultureInfo.InvariantCulture, $"{Rank(0.50):F2} | {Rank(0.95):F2} | {Rank(0.99):F2} | {latencies[^1]:F2}");
    }

    private static void Record(string title, string setup, string table)
    {
        var machine = $"{RuntimeInformation.OSDescription}, {Environment.ProcessorCount} cores, .NET {Environment.Version}.";
        var text = $"### {title}\n\n{setup} {machine}\n\n{table}\n\n";
        Output.WriteLine(text);
        if (Environment.GetEnvironmentVariable("OAGENTS_S5_OUT") is { Length: > 0 } path)
        {
            File.AppendAllText(path, text);
        }
    }
}
