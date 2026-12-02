using System.Text.Json;
using Json.Schema;
using Orleans.Durable.Tasks;
using Spikes.Streaming.Client;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;
using Spikes.Streaming.Hosting;

namespace Spikes.Streaming.Tests;

/// <summary>
/// AG-UI 1.0 runs over HTTP + SSE. The binding has no resumption, so a client whose stream broke runs again; each run
/// restates the conversation as a snapshot, which a conforming consumer reconciles.
/// </summary>
public sealed class AgUiTests
{
    private const string SchemaUrl = "https://ag-ui.com/spec/1.0/schema.json";

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    [Fact(Timeout = 60_000)]
    public async Task ARunStreamsTheReplyAsOneConformingRun()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);

        var client = await RunAsync(cluster, "thread-1", cancellationToken);

        Assert.Equal(["success"], client.Consumer.Outcomes);
        var types = client.Types;
        Assert.Equal(["RUN_STARTED", "MESSAGES_SNAPSHOT", "TEXT_MESSAGE_START"], types[..3]);
        Assert.All(types[3..^2], type => Assert.Equal("TEXT_MESSAGE_CONTENT", type));
        Assert.Equal(["TEXT_MESSAGE_END", "RUN_FINISHED"], types[^2..]);
        await AssertConsumerHoldsTheConversationAsync(cluster, client, "thread-1");
        Output.WriteLine(string.Join(", ", types.Select(type => type.Replace("TEXT_MESSAGE_", "", StringComparison.Ordinal))));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunTruncatedMidMessageRunsAgainWithoutLossDuplicationOrASecondTurn(bool afterCommit)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);

        var client = await RunTruncatedAsync(cluster, "thread-1", afterCommit, cancellationToken);

        Assert.Equal(["truncated", "success"], client.Consumer.Outcomes);
        Assert.Equal(1, cluster.Model.CallsFor(TurnOf("thread-1")));
        await AssertConsumerHoldsTheConversationAsync(cluster, client, "thread-1");
        var rerun = client.Types[client.Types.LastIndexOf("RUN_STARTED")..];
        Assert.Equal(["RUN_STARTED", "MESSAGES_SNAPSHOT"], rerun[..2]);
        Assert.Equal(afterCommit ? 3 : 4, rerun.Count(type => type is "RUN_STARTED" or "MESSAGES_SNAPSHOT" or "TEXT_MESSAGE_START" or "RUN_FINISHED"));
        Output.WriteLine($"The second run: {string.Join(", ", rerun.Select(type => type.Replace("TEXT_MESSAGE_", "", StringComparison.Ordinal)))}");
    }

    [Fact(Timeout = 120_000)]
    public async Task ASiloCrashMidRunStaysInsideTheRunAndReplacesTheLostMessage()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);

        var client = await RunThroughACrashAsync(cluster, "thread-1", cancellationToken);

        Assert.Equal(["success"], client.Consumer.Outcomes);
        Assert.Equal(2, cluster.Model.CallsFor(TurnOf("thread-1")));
        var abandoned = Assert.Single(client.Consumer.CustomEvents);
        Assert.Equal(AgUiRunMapper.DraftAbandonedEvent, abandoned.Name);
        await AssertConsumerHoldsTheConversationAsync(cluster, client, "thread-1");

        // The lost message closes, a snapshot drops it, the custom event says why, then the replacement streams.
        var types = client.Types;
        var custom = types.IndexOf("CUSTOM");
        Assert.Equal(["TEXT_MESSAGE_END", "MESSAGES_SNAPSHOT", "CUSTOM", "TEXT_MESSAGE_START"], types[(custom - 2)..(custom + 2)]);
        Output.WriteLine($"Abandoned: {abandoned.Value}; the gateway read again: {string.Join(", ", cluster.Probe.Reattachments)}.");
    }

    [Fact(Timeout = 60_000)]
    public async Task AFailedTurnDropsItsPartialMessageAndEndsTheRunWithRunError()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);

        var client = await RunFailingAsync(cluster, "thread-1", cancellationToken);

        Assert.Equal(["error: injected failure before fragment 8"], client.Consumer.Outcomes);
        Assert.Equal(["TEXT_MESSAGE_END", "MESSAGES_SNAPSHOT", "CUSTOM", "RUN_ERROR"], client.Types[^4..]);
        await AssertConsumerHoldsTheConversationAsync(cluster, client, "thread-1");
        Assert.Equal(["user"], client.Consumer.Messages.Select(message => message.Role));
    }

    [Fact(Timeout = 60_000)]
    public async Task ACancelledTurnEndsTheRunAsCancelled()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);

        var client = await RunCancelledAsync(cluster, "thread-1", cancellationToken);

        Assert.Equal(["cancelled"], client.Consumer.Outcomes);
        Assert.Equal(["TEXT_MESSAGE_END", "MESSAGES_SNAPSHOT", "CUSTOM", "RUN_FINISHED"], client.Types[^4..]);
        await AssertConsumerHoldsTheConversationAsync(cluster, client, "thread-1");
    }

    [Fact(Timeout = 180_000)]
    public async Task EveryEventValidatesAgainstThePublishedSchema()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var schemaText = await TryFetchSchemaAsync(cancellationToken);
        Assert.SkipWhen(schemaText is null, $"The AG-UI 1.0 schema isn't reachable at {SchemaUrl}.");
        var schema = JsonSchema.FromText(schemaText);
        await using var cluster = await StreamingCluster.StartAsync(new(), cancellationToken);

        AgUiClient[] clients =
        [
            await RunAsync(cluster, "thread-1", cancellationToken),
            await RunTruncatedAsync(cluster, "thread-2", afterCommit: false, cancellationToken),
            await RunTruncatedAsync(cluster, "thread-3", afterCommit: true, cancellationToken),
            await RunFailingAsync(cluster, "thread-4", cancellationToken),
            await RunCancelledAsync(cluster, "thread-5", cancellationToken),
            await RunThroughACrashAsync(cluster, "thread-6", cancellationToken),
        ];

        var events = clients.SelectMany(client => client.RawEvents).ToList();
        var invalid = events.Select(json => (Json: json, Result: Validate(schema, json))).Where(validation => !validation.Result.IsValid).ToList();
        Assert.True(invalid.Count == 0, string.Join(Environment.NewLine, invalid.Select(validation => $"{validation.Json}: {Describe(validation.Result)}")));
        Output.WriteLine($"{events.Count} events of {events.Select(TypeOf).Distinct().Count()} types validate against {SchemaUrl}: {string.Join(", ", events.Select(TypeOf).Distinct())}.");
    }

    private static async Task<AgUiClient> RunAsync(StreamingCluster cluster, string threadId, CancellationToken cancellationToken)
    {
        var client = NewClient(cluster, threadId, new ModelScript(30, TimeSpan.FromMilliseconds(1)));
        await client.RunAsync("run-1", null, cancellationToken);
        return client;
    }

    /// <summary>The first run breaks after ten fragments; the second runs while the reply streams, or after it committed.</summary>
    private static async Task<AgUiClient> RunTruncatedAsync(StreamingCluster cluster, string threadId, bool afterCommit, CancellationToken cancellationToken)
    {
        var client = NewClient(cluster, threadId, new ModelScript(30, TimeSpan.FromMilliseconds(1)) { HoldBefore = 10 });
        var contents = 0;
        await client.RunAsync("run-1", agUiEvent => agUiEvent is TextMessageContent && ++contents == 10, cancellationToken);
        Assert.Equal(new ModelScript(10, TimeSpan.Zero).Text, client.Consumer.Messages[^1].Content);

        var hold = cluster.Model.HoldOf(TurnOf(threadId));
        if (afterCommit)
        {
            hold.Release();
            await cluster.Conversation(threadId).GetDurableTask<TurnResult>(TurnOf(threadId)).WaitAsync(cancellationToken);
            await client.RunAsync("run-2", null, cancellationToken);
            return client;
        }

        var restated = new TaskCompletionSource();
        var rerun = client.RunAsync("run-2", agUiEvent =>
        {
            if (agUiEvent is MessagesSnapshot)
            {
                restated.TrySetResult();
            }

            return false;
        }, cancellationToken);
        await restated.Task.WaitAsync(cancellationToken);
        hold.Release();
        await rerun;
        return client;
    }

    private static async Task<AgUiClient> RunThroughACrashAsync(StreamingCluster cluster, string threadId, CancellationToken cancellationToken)
    {
        var client = NewClient(cluster, threadId, new ModelScript(40, TimeSpan.FromMilliseconds(2)) { HoldBefore = 10, RetryHoldBefore = 0 });
        var tenth = new TaskCompletionSource();
        var contents = 0;
        var run = client.RunAsync("run-1", agUiEvent =>
        {
            if (agUiEvent is TextMessageContent && ++contents == 10)
            {
                tenth.TrySetResult();
            }

            return false;
        }, cancellationToken);
        await tenth.Task.WaitAsync(cancellationToken);

        // The first attempt stays held: a killed silo's code must not run on.
        var readers = cluster.Probe.ReadersStarted;
        await cluster.Cluster.KillSiloAsync(cluster.HostOf(cluster.Conversation(threadId))!, cancellationToken);
        await cluster.ReleaseRetryOnceReadAgainAsync(TurnOf(threadId), readers, cancellationToken);
        await run;
        return client;
    }

    private static async Task<AgUiClient> RunFailingAsync(StreamingCluster cluster, string threadId, CancellationToken cancellationToken)
    {
        var client = NewClient(cluster, threadId, new ModelScript(30, TimeSpan.FromMilliseconds(1)) { FailBefore = 8 });
        await client.RunAsync("run-1", null, cancellationToken);
        return client;
    }

    private static async Task<AgUiClient> RunCancelledAsync(StreamingCluster cluster, string threadId, CancellationToken cancellationToken)
    {
        var client = NewClient(cluster, threadId, new ModelScript(30, TimeSpan.FromMilliseconds(1)) { HoldBefore = 5 });
        var run = client.RunAsync("run-1", null, cancellationToken);
        await cluster.Model.HoldOf(TurnOf(threadId)).Reached.WaitAsync(cancellationToken);
        await cluster.Conversation(threadId).GetDurableTask<TurnResult>(TurnOf(threadId)).CancelAsync("stopped by the user", cancellationToken);
        await run;
        return client;
    }

    /// <summary>The ID of the thread's user message, which is its turn's ID.</summary>
    private static string TurnOf(string threadId) => $"{threadId}.message-1";

    /// <summary>A client whose consumer holds the user's message, which the first run's input carries.</summary>
    private static AgUiClient NewClient(StreamingCluster cluster, string threadId, ModelScript script)
    {
        cluster.Model.Script(TurnOf(threadId), script);
        var client = new AgUiClient(cluster.Http, threadId);
        client.Consumer.AddUserMessage(TurnOf(threadId), "Write a tagline.");
        return client;
    }

    /// <summary>The consumer holds exactly the conversation's committed messages: nothing lost, duplicated or left partial.</summary>
    private static async Task AssertConsumerHoldsTheConversationAsync(StreamingCluster cluster, AgUiClient client, string threadId)
    {
        var committed = await cluster.Conversation(threadId).GetMessagesAsync();
        Assert.Equal(
            committed.Select(entry => (entry.Id, entry.Kind == EntryKind.User ? "user" : "assistant", entry.Text)),
            client.Consumer.Messages.Select(message => (message.Id, message.Role, message.Content)));
    }

    private static async Task<string?> TryFetchSchemaAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            return await http.GetStringAsync(SchemaUrl, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private static EvaluationResults Validate(JsonSchema schema, string json)
    {
        using var document = JsonDocument.Parse(json);
        return schema.Evaluate(document.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
    }

    private static string Describe(EvaluationResults results) => string.Join("; ", (results.Details ?? [])
        .Where(detail => detail.Errors is { Count: > 0 })
        .SelectMany(detail => detail.Errors!.Select(error => $"{detail.InstanceLocation} {error.Key}: {error.Value}")));

    private static string TypeOf(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("type").GetString()!;
    }
}
