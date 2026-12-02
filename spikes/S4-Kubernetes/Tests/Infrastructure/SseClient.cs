using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;

namespace Spikes.Kubernetes.Tests.Infrastructure;

/// <summary>
/// A client of a conversation's SSE stream which reconnects as a browser's <c>EventSource</c> does, with the last event
/// ID. It reads the stream line by line, so it also sees the comment lines that keep an idle stream open.
/// </summary>
public sealed class SseClient(HttpClient http, string conversation, Stopwatch clock)
{
    public List<(NativeEvent Event, TimeSpan At)> Events { get; } = [];

    public List<TimeSpan> KeepAlives { get; } = [];

    /// <summary>The pod which served each connection.</summary>
    public List<string> ServedBy { get; } = [];

    public string? LastEventId { get; private set; }

    /// <summary>
    /// Reads until <paramref name="until"/> returns true for an event, reconnecting whenever the stream breaks. Connects
    /// again until a pod other than <paramref name="avoid"/> serves the stream.
    /// </summary>
    public async Task ReadAsync(Func<NativeEvent, bool> until, CancellationToken cancellationToken, string? avoid = null, string query = "")
    {
        while (true)
        {
            try
            {
                using var response = await ConnectAsync(avoid, query, cancellationToken);
                if (await ReadStreamAsync(response, until, cancellationToken))
                {
                    return;
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is HttpRequestException or IOException)
            {
                // The stream broke: reconnect with the last event ID.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    /// <summary>Reads one connection until it ends, and reports when that was.</summary>
    public async Task<TimeSpan> ReadUntilClosedAsync(string query, CancellationToken cancellationToken)
    {
        using var response = await ConnectAsync(avoid: null, query, cancellationToken);
        try
        {
            await ReadStreamAsync(response, _ => false, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            // The proxy cut the response.
        }

        return clock.Elapsed;
    }

    public List<NativeEvent> DraftItems(string draftId) =>
        [.. Events.Select(entry => entry.Event).Where(nativeEvent => nativeEvent.Kind == "draft-item" && nativeEvent.DraftId == draftId)];

    private async Task<HttpResponseMessage> ConnectAsync(string? avoid, string query, CancellationToken cancellationToken)
    {
        while (true)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"conversations/{conversation}/events{query}");
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (LastEventId is { } lastEventId)
            {
                request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
            }

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var servedBy = response.Headers.TryGetValues("X-Served-By", out var values) ? values.Single() : "?";
            if (servedBy != avoid)
            {
                ServedBy.Add(servedBy);
                return response;
            }

            // Each connection goes to a pod kube-proxy picks: drop this one and try another.
            response.Dispose();
        }
    }

    private async Task<bool> ReadStreamAsync(HttpResponseMessage response, Func<NativeEvent, bool> until, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken), Encoding.UTF8);
        string? id = null;
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.StartsWith(':'))
            {
                KeepAlives.Add(clock.Elapsed);
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = line[4..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data.Append(line[6..]);
            }
            else if (line.Length == 0 && data.Length > 0)
            {
                var nativeEvent = JsonSerializer.Deserialize<NativeEvent>(data.ToString(), GatewayJson.Options)!;
                Events.Add((nativeEvent, clock.Elapsed));
                LastEventId = id ?? LastEventId;
                data.Clear();
                if (until(nativeEvent))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsTurnEnd(NativeEvent nativeEvent, string turnId) =>
        nativeEvent is { Kind: "entry", Item: { Kind: EntryKind.TurnEnded } item } && item.TurnId == turnId;
}
