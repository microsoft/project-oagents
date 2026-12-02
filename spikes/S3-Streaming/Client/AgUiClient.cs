using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Spikes.Streaming.Gateway;

namespace Spikes.Streaming.Client;

/// <summary>An AG-UI 1.0 client over HTTP + SSE: it posts a run's input and applies the run's events to its consumer.</summary>
public sealed class AgUiClient(HttpClient http, string threadId)
{
    public AgUiConsumer Consumer { get; } = new();

    /// <summary>Every event received, as sent, for schema validation.</summary>
    public List<string> RawEvents { get; } = [];

    public List<(AgUiEvent Event, long ReceivedAt)> Received { get; } = [];

    /// <summary>Runs with the messages the consumer holds, until the run ends or <paramref name="disconnectAfter"/> returns true.</summary>
    public async Task RunAsync(string runId, Func<AgUiEvent, bool>? disconnectAfter, CancellationToken cancellationToken)
    {
        var input = new RunAgentInput(
            threadId,
            runId,
            [.. Consumer.Messages.Select(message => new InputMessage(message.Id, message.Role, JsonSerializer.SerializeToElement(message.Content)))]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "agui") { Content = JsonContent.Create(input, options: AgUiJson.Options) };
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connection.Token);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(connection.Token);
        await foreach (var item in SseParser.Create(body).EnumerateAsync(connection.Token))
        {
            RawEvents.Add(item.Data);
            var agUiEvent = AgUiJson.Deserialize(item.Data);
            Received.Add((agUiEvent, Stopwatch.GetTimestamp()));
            Consumer.Apply(agUiEvent);
            if (disconnectAfter?.Invoke(agUiEvent) is true)
            {
                await connection.CancelAsync();
                Consumer.Truncate();
                return;
            }
        }

        if (Consumer.ActiveRun is not null)
        {
            Consumer.Truncate();
        }
    }

    /// <summary>The types of the events received, in order.</summary>
    public List<string> Types => [.. RawEvents.Select(TypeOf)];

    private static string TypeOf(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("type").GetString()!;
    }
}
