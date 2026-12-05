using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Oagents;
using Oagents.Hosting;
using Starter.Agents;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

// Orleans' membership, through which the client finds the silos' gateways, finds Redis by the name that the AppHost gives it.
builder.AddKeyedRedisClient("redis");
builder.UseOrleansClient(client => client
    .AddOagents(options => options.AddGreetings())
    .AddNatsEphemeralTopics(nats => nats.Url = builder.Configuration.GetConnectionString("nats")
        ?? throw new InvalidOperationException("The API needs NATS' connection string, 'nats', which the AppHost gives it.")));

var app = builder.Build();
app.MapDefaultEndpoints();

// Asks the greeter of a name to greet it. Once the cluster has the request, it's handled, whichever silo stops meanwhile.
app.MapPost("/greetings/{name}", async (string name, IAgentClient agents, CancellationToken cancellationToken) =>
{
    await agents.SendAsync(new AgentId("greeter", name), new GreetingRequested(name), cancellationToken);
    return TypedResults.Accepted("/greetings");
});

// Streams the greetings as they're made, as server-sent events: "ready" once the watch has begun, then each greeting.
app.MapGet("/greetings", (IAgentClient agents, CancellationToken cancellationToken) =>
    TypedResults.ServerSentEvents(WatchAsync(agents, cancellationToken)));

app.Run();

static async IAsyncEnumerable<SseItem<string>> WatchAsync(IAgentClient agents, [EnumeratorCancellation] CancellationToken cancellationToken)
{
    await using var watch = await agents.WatchAsync(GreetingEvents.Greeted, cancellationToken);
    yield return new SseItem<string>("watching", "ready");
    await foreach (var @event in watch.WithCancellation(cancellationToken))
    {
        if (@event.GetData(GreetingsJsonContext.Default.Greeted) is { } greeted)
        {
            yield return new SseItem<string>(JsonSerializer.Serialize(greeted, GreetingsJsonContext.Default.Greeted), "greeted");
        }
    }
}
