using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;

namespace Spikes.Streaming.Client;

/// <summary>
/// A client of the native SSE endpoint, which reconnects as a browser's <c>EventSource</c> does: by sending the ID of the
/// last event it received as <c>Last-Event-ID</c>.
/// </summary>
public sealed class NativeStreamClient(HttpClient http, string conversationId)
{
    public List<NativeEvent> Events { get; } = [];

    public string? LastEventId { get; private set; }

    public int Connections { get; private set; }

    /// <summary>Events received on each connection, in order.</summary>
    public List<List<NativeEvent>> ByConnection { get; } = [];

    /// <summary>Reads until <paramref name="disconnectAfter"/> returns true, then disconnects; returns whether the server ended the stream.</summary>
    public async Task<bool> ReadAsync(Func<NativeEvent, bool> disconnectAfter, CancellationToken cancellationToken)
    {
        Connections++;
        List<NativeEvent> connectionEvents = [];
        ByConnection.Add(connectionEvents);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"conversations/{conversationId}/events");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (LastEventId is { } lastEventId)
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connection.Token);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(connection.Token);
        var parser = SseParser.Create(body);
        await foreach (var item in parser.EnumerateAsync(connection.Token))
        {
            var nativeEvent = JsonSerializer.Deserialize<NativeEvent>(item.Data, GatewayJson.Options)! with { ReceivedAt = Stopwatch.GetTimestamp() };
            Events.Add(nativeEvent);
            connectionEvents.Add(nativeEvent);
            LastEventId = parser.LastEventId;
            if (disconnectAfter(nativeEvent))
            {
                await connection.CancelAsync();
                return false;
            }
        }

        return true;
    }

    public List<NativeEvent> DraftItems(string turnId) =>
        [.. Events.Where(nativeEvent => nativeEvent.Kind == "draft-item" && nativeEvent.Item?.TurnId == turnId)];

    public List<NativeEvent> Entries(EntryKind kind, string turnId) =>
        [.. Events.Where(nativeEvent => nativeEvent.Kind == "entry" && nativeEvent.Item?.Kind == kind && nativeEvent.Item.TurnId == turnId)];

    public bool HasTurnEnded(string turnId) => Entries(EntryKind.TurnEnded, turnId).Count > 0;

    public static bool IsTurnEnd(NativeEvent nativeEvent, string turnId) =>
        nativeEvent is { Kind: "entry", Item: { Kind: EntryKind.TurnEnded } item } && item.TurnId == turnId;
}
