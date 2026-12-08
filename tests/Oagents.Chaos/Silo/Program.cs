using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Oagents.Chaos.Api;
using Oagents.Chaos.Hosting;
using Oagents.Hosting;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using StackExchange.Redis;

var builder = WebApplication.CreateSlimBuilder(args);
var settings = ChaosSettings.From(builder.Configuration);
builder.Services.AddSingleton(settings);

// A stopping pod drains its silo: activations deactivate, Durable Jobs release their shards, the silo leaves membership.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = settings.ShutdownTimeout);
builder.Logging.AddFilter("Orleans", LogLevel.Warning);
builder.Logging.AddFilter("Orleans.Runtime.MembershipService", LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

builder.UseOrleans(silo =>
{
    silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (settings.ClusterId, settings.ServiceId));
    silo.Configure<SiloOptions>(options => options.SiloName = settings.PodName);
    silo.ConfigureEndpoints(settings.PodIp, settings.SiloPort, settings.GatewayPort, listenOnAnyHostAddress: true);

    // Failure detection and the like can be tuned without a rebuild, e.g. Orleans__Membership__ProbeTimeout=00:00:02.
    silo.Services.Configure<ClusterMembershipOptions>(builder.Configuration.GetSection("Orleans:Membership"));

    silo.UseRedisClustering(options => options.ConfigurationOptions = ConfigurationOptions.Parse(settings.Redis));
    silo.AddRedisJournalStorage(options =>
    {
        options.ConfigurationOptions = ConfigurationOptions.Parse(settings.Redis);
        options.CompactionThresholdBytes = settings.JournalCompactionBytes;
    });
    silo.UseJournaledDurableJobs();
    silo.UseJsonJournalFormat(ChaosJsonContext.Default);
    silo.AddOagents();

    // At random, so that a disruption takes about a third of a run's agents, and most events cross silos. The default
    // placement activates an agent on its caller's silo, which put a run's sinks together with the source that first
    // sent them an event (spike S4).
    silo.Services.AddSingleton<PlacementStrategy, RandomPlacement>();
});

builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, ChaosJsonContext.Default));
builder.Services.AddHealthChecks().AddCheck<SiloReadiness>("silo", tags: ["ready"]);

var app = builder.Build();

// A failed call answers with its exception's type and message, so the driver can tell a draining silo from a dead one.
app.UseExceptionHandler(errors => errors.Run(context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    return context.Response.WriteAsync($"{exception?.GetType().Name}: {exception?.Message}");
}));
app.MapHealthChecks("/healthz/live", new() { Predicate = _ => false });
app.MapHealthChecks("/healthz/ready", new() { Predicate = check => check.Tags.Contains("ready"), ResultStatusCodes = { [HealthStatus.Unhealthy] = 503 } });
app.MapChaosEndpoints();
app.Run();
