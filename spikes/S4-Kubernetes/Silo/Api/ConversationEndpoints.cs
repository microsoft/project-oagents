using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Spikes.Kubernetes.Hosting;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;

namespace Spikes.Kubernetes.Api;

/// <summary>
/// Spike S3's native streaming endpoints, co-hosted in the silo: submit a message, and read the conversation as SSE that
/// resumes from <c>Last-Event-ID</c>.
/// </summary>
public static class ConversationEndpoints
{
    public static void MapConversationEndpoints(this WebApplication app)
    {
        app.MapPost("/conversations/{id}/messages", async (string id, UserMessage message, IGrainFactory grains) =>
            TypedResults.Ok(await grains.GetGrain<IConversationGrain>(id).SubmitAsync(message)));
        app.MapGet("/conversations/{id}/messages", async (string id, IGrainFactory grains) =>
            TypedResults.Ok(await grains.GetGrain<IConversationGrain>(id).GetMessagesAsync()));
        app.MapGet("/conversations/{id}/events", StreamEventsAsync);
    }

    /// <summary>
    /// The conversation's log as SSE, as spike S3's native endpoint sends it, plus a comment line whenever nothing was sent
    /// for <see cref="SiloSettings.ClientKeepAlive"/>, or the <c>keepAliveSeconds</c> query parameter's interval, so proxies
    /// keep an idle stream open. ASP.NET Core's SSE result can't write comments, so the endpoint writes the stream itself.
    /// <c>X-Served-By</c> names the pod.
    /// </summary>
    private static async Task StreamEventsAsync(string id, HttpContext http, ConversationReader reader, SiloSettings settings)
    {
        var cancellationToken = http.RequestAborted;
        var from = ResumePosition.TryParse(http.Request.Headers["Last-Event-ID"], out var position) ? position : ResumePosition.Start;
        var keepAlive = double.TryParse(http.Request.Query["keepAliveSeconds"], CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : settings.ClientKeepAlive;
        var response = http.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Served-By"] = settings.PodName;
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await response.StartAsync(cancellationToken);

        var events = reader.ReadAsync(id, from, cancellationToken).GetAsyncEnumerator(cancellationToken);
        Task<bool>? next = null;
        try
        {
            while (true)
            {
                next = events.MoveNextAsync().AsTask();
                while (!await ArrivesWithinAsync(next, keepAlive))
                {
                    await WriteAsync(response, ": keep-alive\n\n", cancellationToken);
                }

                if (!await next)
                {
                    return;
                }

                var (logEvent, at) = events.Current;
                var data = JsonSerializer.Serialize(NativeEvent.From(logEvent), GatewayJson.Options);
                await WriteAsync(response, $"id: {at}\nevent: {NativeEvent.KindOf(logEvent.Kind)}\ndata: {data}\n\n", cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away.
        }
        finally
        {
            // A read still pending ends with the request's cancellation; an async iterator can't be disposed before then.
            if (next is not null)
            {
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await events.DisposeAsync();
        }
    }

    private static async Task WriteAsync(HttpResponse response, string text, CancellationToken cancellationToken)
    {
        await response.WriteAsync(text, cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    private static async Task<bool> ArrivesWithinAsync(Task<bool> next, TimeSpan timeout)
    {
        if (!next.IsCompleted)
        {
            await ((Task)next).WaitAsync(timeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        return next.IsCompleted;
    }
}
