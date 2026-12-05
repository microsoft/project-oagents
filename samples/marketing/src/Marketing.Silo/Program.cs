using Marketing.Agents;
using Marketing.Deterministic;
using Oagents.Hosting;
using Orleans.Durable.Journaling.Json;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

// Orleans' membership and Orleans.Durable's journals find Redis by the name that the AppHost gives it.
builder.AddKeyedRedisClient("redis");

// The deterministic mode's model answers the agents until stage 2 brings real ones. It takes its time, as a model does, so
// that each step of a campaign shows: a second to answer, unless Marketing:ModelLatency says otherwise.
builder.Services.AddSingleton(ScriptedModel.Create(builder.Configuration.GetValue("Marketing:ModelLatency", TimeSpan.FromSeconds(1))));

// The AppHost configures Orleans under "Orleans": the cluster, its membership, the journals, and this silo's endpoints.
builder.UseOrleans(silo => silo
    .UseJournaledDurableJobs()
    .UseJsonJournalFormat(MarketingAgentsJsonContext.Default)
    .AddOagents());

var app = builder.Build();
app.MapDefaultEndpoints();
app.Run();
