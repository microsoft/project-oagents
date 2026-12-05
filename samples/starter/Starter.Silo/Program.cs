using Oagents.Hosting;
using Orleans.Durable.Journaling.Json;
using Starter.Agents;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

// Orleans' membership and Orleans.Durable's journals find Redis by the name that the AppHost gives it.
builder.AddKeyedRedisClient("redis");

// The AppHost configures Orleans under "Orleans": the cluster, its membership, the journals, and this silo's endpoints.
builder.UseOrleans(silo => silo
    .UseJournaledDurableJobs()
    .UseJsonJournalFormat(GreetingsJsonContext.Default)
    .AddOagents(options => options.AddGreetings())
    .AddNatsEphemeralTopics(nats => nats.Url = builder.Configuration.GetConnectionString("nats")
        ?? throw new InvalidOperationException("The silo needs NATS' connection string, 'nats', which the AppHost gives it.")));

var app = builder.Build();
app.MapDefaultEndpoints();
app.Run();
