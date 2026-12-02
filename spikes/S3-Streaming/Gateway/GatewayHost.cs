using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Durable.Journaling;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Hosting;

namespace Spikes.Streaming.Gateway;

/// <summary>
/// The gateway: an ASP.NET Core app which is an Orleans client of the cluster, as the design's stateless gateway pods are.
/// </summary>
public sealed class GatewayHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private GatewayHost(WebApplication app, Uri address)
    {
        _app = app;
        Address = address;
    }

    public Uri Address { get; }

    public static async Task<GatewayHost> StartAsync(IGrainFactory grains, StreamProbe probe, StreamingModel model, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(options => GatewayJson.Configure(options.SerializerOptions));
        builder.Services.AddSingleton(grains);
        builder.Services.AddSingleton(probe);
        builder.Services.AddSingleton(model);
        builder.Services.AddSingleton<ConversationReader>();
        var app = builder.Build();

        app.MapPost("/conversations/{id}/messages", SubmitAsync);
        app.MapGet("/conversations/{id}/events", ReadEvents);
        app.MapPost("/agui", RunAgUi);
        app.MapGet("/direct/{turnId}", StreamDirect);

        await app.StartAsync(cancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
        return new GatewayHost(app, new Uri(address));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static async Task<IResult> SubmitAsync(string id, UserMessage message, IGrainFactory grains) =>
        TypedResults.Accepted($"/conversations/{id}/events", await grains.GetGrain<IConversationGrain>(id).SubmitAsync(message));

    /// <summary>The conversation's log as SSE, from the start or from the client's <c>Last-Event-ID</c>.</summary>
    private static IResult ReadEvents(string id, HttpRequest request, ConversationReader reader, CancellationToken cancellationToken)
    {
        var from = ResumePosition.TryParse(request.Headers["Last-Event-ID"], out var position) ? position : ResumePosition.Start;
        return TypedResults.ServerSentEvents(Events(reader, id, from, cancellationToken));

        static async IAsyncEnumerable<SseItem<NativeEvent>> Events(
            ConversationReader reader, string id, ResumePosition from, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var (logEvent, position) in reader.ReadAsync(id, from, cancellationToken))
            {
                yield return new SseItem<NativeEvent>(NativeEvent.From(logEvent), NativeEvent.KindOf(logEvent.Kind)) { EventId = position.ToString() };
            }
        }
    }

    /// <summary>An AG-UI 1.0 run over HTTP + SSE: the input's last user message starts its turn, or attaches to it.</summary>
    private static IResult RunAgUi(RunAgentInput? input, IGrainFactory grains, ConversationReader reader, CancellationToken cancellationToken)
    {
        // Input which a run can't start from is refused before the stream, outside the protocol.
        if (input is not { ThreadId.Length: > 0, RunId.Length: > 0, Messages: not null })
        {
            return TypedResults.BadRequest("A RunAgentInput needs threadId, runId and messages.");
        }

        return TypedResults.ServerSentEvents(AgUiStreamAsync(input, grains, reader, cancellationToken));
    }

    private static async IAsyncEnumerable<string> AgUiStreamAsync(
        RunAgentInput input, IGrainFactory grains, ConversationReader reader, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return AgUiJson.Serialize(new RunStarted(input.ThreadId, input.RunId));
        string? turnId = null;
        Exception? failure = null;
        if (input.Messages.LastOrDefault(message => message.Role == "user") is { } last)
        {
            try
            {
                turnId = (await grains.GetGrain<IConversationGrain>(input.ThreadId).SubmitAsync(new UserMessage(last.Id, last.Text))).TurnId;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                failure = exception;
            }
        }

        var mapper = new AgUiRunMapper(input.ThreadId, input.RunId, turnId);
        if (failure is null)
        {
            var events = reader.ReadAsync(input.ThreadId, ResumePosition.Start, cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (!mapper.Finished)
                {
                    LogEvent<ConversationEntry> logEvent;
                    try
                    {
                        if (!await events.MoveNextAsync())
                        {
                            break;
                        }

                        logEvent = events.Current.Event;
                    }
                    catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        failure = exception;
                        break;
                    }

                    foreach (var agUiEvent in mapper.Map(logEvent))
                    {
                        yield return AgUiJson.Serialize(agUiEvent);
                    }
                }
            }
            finally
            {
                await events.DisposeAsync();
            }
        }

        if (!mapper.Finished)
        {
            foreach (var agUiEvent in mapper.Fail(failure?.Message ?? "The conversation ended.", "stream_failed"))
            {
                yield return AgUiJson.Serialize(agUiEvent);
            }
        }
    }

    /// <summary>The model's stream straight to SSE, without a grain or a draft: the baseline for streaming overhead.</summary>
    private static IResult StreamDirect(string turnId, StreamingModel model, CancellationToken cancellationToken)
    {
        return TypedResults.ServerSentEvents(Fragments(model, turnId, cancellationToken));

        static async IAsyncEnumerable<SseItem<NativeEvent>> Fragments(StreamingModel model, string turnId, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var options = new ChatOptions { AdditionalProperties = new() { [StreamingModel.TurnIdProperty] = turnId } };
            var position = 0;
            await foreach (var update in model.GetStreamingResponseAsync([], options, cancellationToken))
            {
                var fragment = ConversationEntry.Delta(turnId, update.Text);
                yield return new SseItem<NativeEvent>(new NativeEvent("draft-item", position++) { Item = fragment }, "draft-item");
            }

            yield return new SseItem<NativeEvent>(new NativeEvent("entry", 0) { Item = ConversationEntry.TurnEnded(turnId, TurnStatus.Completed) }, "entry");
        }
    }
}
