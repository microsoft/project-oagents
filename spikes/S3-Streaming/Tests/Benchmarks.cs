using System.Diagnostics;
using System.Globalization;
using System.Net.ServerSentEvents;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orleans.Durable.Tasks;
using Spikes.Streaming.Client;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;
using Spikes.Streaming.Hosting;

namespace Spikes.Streaming.Tests;

/// <summary>
/// The benchmark matrix behind FINDINGS.md. Opt in with <c>OAGENTS_S3_BENCH=1</c>; set <c>OAGENTS_S3_BENCH_OUT</c> to a file
/// path to write the table as Markdown too. Latency runs from the model producing a fragment to the client receiving it.
/// </summary>
public sealed partial class Benchmarks
{
    public enum Route
    {
        /// <summary>The model's stream straight to SSE, without a grain or a draft.</summary>
        Direct,

        /// <summary>A conversation's draft, through the gateway's resumable SSE endpoint.</summary>
        Native,

        /// <summary>A conversation's draft, through the gateway's AG-UI endpoint.</summary>
        AgUi,
    }

    private static readonly Dictionary<string, Scenario> Scenarios = new Scenario[]
    {
        new(Route.Direct, 1, 200, 20),
        new(Route.Native, 1, 200, 20),
        new(Route.AgUi, 1, 200, 20),
        new(Route.Direct, 10, 200, 20),
        new(Route.Native, 10, 200, 20),
        new(Route.AgUi, 10, 200, 20),
        new(Route.Direct, 100, 200, 20),
        new(Route.Native, 100, 200, 20),
        new(Route.AgUi, 100, 200, 20),
        new(Route.Direct, 1, 2000, 0),
        new(Route.Native, 1, 2000, 0),
        new(Route.AgUi, 1, 2000, 0),
        new(Route.Native, 10, 200, 20) { JournalLatencyMs = 5 },
        new(Route.Native, 10, 200, 20) { JournalEachFragment = true },
        new(Route.Native, 10, 200, 20) { JournalEachFragment = true, JournalLatencyMs = 5 },
    }.ToDictionary(scenario => scenario.Name);

    public static TheoryData<string> Matrix => [.. Scenarios.Keys];

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Theory(Timeout = 600_000)]
    [MemberData(nameof(Matrix))]
    public async Task Streaming(string scenario)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OAGENTS_S3_BENCH") == "1", "Benchmarks run with OAGENTS_S3_BENCH=1.");
        await RecordAsync(await RunAsync(Scenarios[scenario], TestContext.Current.CancellationToken));
    }

    private static async Task<Row> RunAsync(Scenario scenario, CancellationToken cancellationToken)
    {
        var setup = new StreamingSetup { JournalAppendLatency = TimeSpan.FromMilliseconds(scenario.JournalLatencyMs) };
        await using var cluster = await StreamingCluster.StartAsync(setup, cancellationToken);
        var conversations = Enumerable.Range(0, scenario.Streams).Select(index => new Conversation(cluster, $"conversation-{index}")).ToArray();

        // Each conversation's first turn warms it up; the measured turn is its second, as most turns are.
        await StreamAllAsync(conversations, scenario with { Fragments = 20 }, turn: 1, cancellationToken);
        cluster.Journal.Reset();
        var results = await StreamAllAsync(conversations, scenario, turn: 2, cancellationToken);
        var (appends, bytes) = (cluster.Journal.Appends, cluster.Journal.Bytes);

        var reply = new ModelScript(scenario.Fragments, TimeSpan.Zero).Text;
        Assert.All(results, result => Assert.Equal(reply, result.Text));
        var latencies = results.SelectMany(result => result.Fragments.Select(fragment =>
            Stopwatch.GetElapsedTime(cluster.Probe.ProducedAt(result.TurnId, fragment.Index), fragment.ReceivedAt).TotalMilliseconds));
        return new(
            scenario,
            results.Sum(result => result.Fragments.Count) / (double)(scenario.Streams * scenario.Fragments),
            Percentiles.Of(latencies),
            Percentiles.Of(results.Select(result => result.Duration.TotalSeconds)),
            appends / (double)scenario.Streams,
            bytes / 1024.0 / scenario.Streams);
    }

    /// <summary>Streams a turn in each conversation at once, and waits until every turn completed.</summary>
    private static async Task<StreamResult[]> StreamAllAsync(Conversation[] conversations, Scenario scenario, int turn, CancellationToken cancellationToken)
    {
        var script = new ModelScript(scenario.Fragments, TimeSpan.FromMilliseconds(scenario.DelayMs));
        var results = await Task.WhenAll(conversations.Select(conversation =>
        {
            var turnId = $"{conversation.Id}.message-{turn}";
            conversation.Cluster.Model.Script(turnId, script);
            return scenario.Route switch
            {
                Route.Direct => conversation.StreamDirectAsync(turnId, cancellationToken),
                Route.Native => conversation.StreamNativeAsync(turnId, scenario.JournalEachFragment, cancellationToken),
                _ => conversation.StreamAgUiAsync(turnId, turn, cancellationToken),
            };
        }));

        // A turn's last journal write completes its durable task, after its client received the reply.
        if (scenario.Route != Route.Direct)
        {
            await Task.WhenAll(conversations.Zip(results, async (conversation, result) =>
                await conversation.Cluster.Conversation(conversation.Id).GetDurableTask<TurnResult>(result.TurnId).WaitAsync(cancellationToken)));
        }

        return results;
    }

    private static int IndexOf(string fragment) => int.Parse(OneFragment().Match(fragment).Groups[1].ValueSpan, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^w(\d+) $")]
    private static partial Regex OneFragment();

    /// <summary>Prints the row, and appends it to the Markdown file in <c>OAGENTS_S3_BENCH_OUT</c>, with the environment and header first.</summary>
    private static async Task RecordAsync(Row row)
    {
        Output.WriteLine(Row.Header);
        Output.WriteLine(row.ToMarkdown());
        if (Environment.GetEnvironmentVariable("OAGENTS_S3_BENCH_OUT") is not { Length: > 0 } path)
        {
            return;
        }

        if (!File.Exists(path))
        {
            var environment =
                $"{RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {Environment.ProcessorCount} cores, {RuntimeInformation.FrameworkDescription}; " +
                "two in-process silos sharing a volatile journal store, and the gateway on loopback, in one process.";
            await File.WriteAllTextAsync(path, $"{environment}\n\n{Row.Header}\n");
        }

        await File.AppendAllTextAsync(path, row.ToMarkdown() + "\n");
    }

    /// <summary>A conversation and its clients, which keep their place across its turns.</summary>
    private sealed class Conversation(StreamingCluster cluster, string id)
    {
        private NativeStreamClient? _native;
        private AgUiClient? _agUi;

        public StreamingCluster Cluster => cluster;

        public string Id => id;

        public async Task<StreamResult> StreamDirectAsync(string turnId, CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            using var response = await cluster.Http.GetAsync($"direct/{turnId}", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            List<(int Index, long ReceivedAt)> fragments = [];
            var text = new StringBuilder();
            await foreach (var item in SseParser.Create(body).EnumerateAsync(cancellationToken))
            {
                var receivedAt = Stopwatch.GetTimestamp();
                if (JsonSerializer.Deserialize<NativeEvent>(item.Data, GatewayJson.Options) is { Kind: "draft-item", Item: { } fragment })
                {
                    fragments.Add((IndexOf(fragment.Text), receivedAt));
                    text.Append(fragment.Text);
                }
            }

            return new(turnId, fragments, Stopwatch.GetElapsedTime(started), text.ToString());
        }

        /// <summary>Reads on from where the client's previous connection left off, as an <c>EventSource</c> does.</summary>
        public async Task<StreamResult> StreamNativeAsync(string turnId, bool journalEachFragment, CancellationToken cancellationToken)
        {
            var client = _native ??= new NativeStreamClient(cluster.Http, id);
            var started = Stopwatch.GetTimestamp();
            var reading = client.ReadAsync(nativeEvent => NativeStreamClient.IsTurnEnd(nativeEvent, turnId), cancellationToken);
            await cluster.SubmitAsync(id, new UserMessage(turnId, "Write a tagline.") { JournalEachFragment = journalEachFragment }, cancellationToken);
            await reading;
            var fragments = journalEachFragment ? client.Entries(EntryKind.Delta, turnId) : client.DraftItems(turnId);
            return new(
                turnId,
                [.. fragments.Select(fragment => (IndexOf(fragment.Item!.Text), fragment.ReceivedAt))],
                Stopwatch.GetElapsedTime(started),
                Assert.Single(client.Entries(EntryKind.Assistant, turnId)).Item!.Text);
        }

        /// <summary>
        /// Runs with the conversation the consumer holds, so a later run restates it with a snapshot. Counts the content events
        /// which carry one fragment as streamed: a run sends the fragments its reader missed in one event with the commit, which
        /// counts as streamed only when it carries one fragment.
        /// </summary>
        public async Task<StreamResult> StreamAgUiAsync(string turnId, int turn, CancellationToken cancellationToken)
        {
            var client = _agUi ??= new AgUiClient(cluster.Http, id);
            client.Consumer.AddUserMessage(turnId, "Write a tagline.");
            var received = client.Received.Count;
            var started = Stopwatch.GetTimestamp();
            await client.RunAsync($"run-{turn}", null, cancellationToken);
            List<(int Index, long ReceivedAt)> fragments = [];
            foreach (var (agUiEvent, receivedAt) in client.Received.Skip(received))
            {
                if (agUiEvent is TextMessageContent { Delta: var delta } && OneFragment().IsMatch(delta))
                {
                    fragments.Add((IndexOf(delta), receivedAt));
                }
            }

            Assert.Equal("success", client.Consumer.Outcomes[^1]);
            return new(turnId, fragments, Stopwatch.GetElapsedTime(started), client.Consumer.Messages[^1].Content);
        }
    }

    private sealed record Scenario(Route Route, int Streams, int Fragments, int DelayMs)
    {
        /// <summary>Journal each fragment as a log entry, one write each, instead of drafting it.</summary>
        public bool JournalEachFragment { get; init; }

        public int JournalLatencyMs { get; init; }

        public string Name =>
            $"{RouteName}, {Streams} stream{(Streams == 1 ? "" : "s")}, {Fragments:N0} fragments {(DelayMs > 0 ? $"every {DelayMs} ms" : "unpaced")}" +
            (JournalEachFragment ? ", each journaled" : "") + (JournalLatencyMs > 0 ? $", {JournalLatencyMs} ms journal writes" : "");

        public string RouteName => Route switch
        {
            Route.Direct => "direct",
            Route.Native => "native SSE",
            _ => "AG-UI",
        };
    }

    /// <summary>What one stream delivered: when each fragment which arrived on its own arrived, and the reply it ended with.</summary>
    private sealed record StreamResult(string TurnId, List<(int Index, long ReceivedAt)> Fragments, TimeSpan Duration, string Text);

    /// <summary>Latency percentiles, by the nearest-rank method.</summary>
    private sealed record Percentiles(double P50, double P95, double P99, double Max)
    {
        public static Percentiles Of(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return sorted.Length == 0
                ? new(0, 0, 0, 0)
                : new(Rank(sorted, 0.50), Rank(sorted, 0.95), Rank(sorted, 0.99), sorted[^1]);

            static double Rank(double[] sorted, double p) => sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Length) - 1)];
        }
    }

    private sealed record Row(Scenario Scenario, double Streamed, Percentiles Latency, Percentiles TurnSeconds, double AppendsPerTurn, double KilobytesPerTurn)
    {
        public const string Header =
            "| Route | Streams | Fragments | Pacing | Fragments journaled | Journal write | Streamed | p50 ms | p95 ms | p99 ms | max ms | Turn p50 s | Turn max s | Journal appends/turn | Journal KB/turn |\n" +
            "|---|--:|--:|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|";

        public string ToMarkdown()
        {
            var direct = Scenario.Route == Route.Direct;
            return string.Create(CultureInfo.InvariantCulture,
                $"| {Scenario.RouteName} | {Scenario.Streams} | {Scenario.Fragments:N0} | {(Scenario.DelayMs > 0 ? $"{Scenario.DelayMs} ms" : "unpaced")} | " +
                $"{(direct ? "n/a" : Scenario.JournalEachFragment ? "each" : "none (drafts)")} | {Scenario.JournalLatencyMs} ms | {Streamed:P1} | " +
                $"{Latency.P50:F1} | {Latency.P95:F1} | {Latency.P99:F1} | {Latency.Max:F1} | {TurnSeconds.P50:F2} | {TurnSeconds.Max:F2} | " +
                $"{(direct ? "n/a" : $"{AppendsPerTurn:F1}")} | {(direct ? "n/a" : $"{KilobytesPerTurn:F1}")} |");
        }
    }
}
