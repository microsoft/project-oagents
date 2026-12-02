using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Orleans.Configuration;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Durable.Messaging;
using Spikes.Kubernetes.Api;
using Spikes.Kubernetes.Conversation;
using Spikes.Kubernetes.Hosting;
using Spikes.Kubernetes.Workload;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;
using Spikes.Streaming.Hosting;
using StackExchange.Redis;

var builder = WebApplication.CreateSlimBuilder(args);
var settings = SiloSettings.From(builder.Configuration);
builder.Services.AddSingleton(settings);

// A stopping pod drains its silo: activations deactivate, Durable Jobs release their shards, the silo leaves membership.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = settings.ShutdownTimeout);
builder.Logging.AddFilter("Orleans", LogLevel.Warning);
builder.Logging.AddFilter("Orleans.Runtime.MembershipService", LogLevel.Information);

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
    silo.AddMessaging(options => options.MaxCapacity = settings.InboxCapacity);
    silo.AddDurableTasks();
    silo.Services.AddMessageType<FanOutEvent>(Subjects.FanOutEvent);
    silo.Services.Configure<JsonJournalOptions>(options => options
        .AddTypeInfoResolver(SpikeJsonContext.Default)
        .AddTypeInfoResolver(ConversationJsonContext.Default));
    if (settings.Rebalancer)
    {
        silo.AddActivationRebalancer();
    }
});

builder.Services.AddSingleton<SpikeMetrics>();
builder.Services.AddSingleton<StreamProbe>();
builder.Services.AddSingleton<IChatClient, ScriptedChatClient>();
builder.Services.AddSingleton<ConversationReader>();
builder.Services.ConfigureHttpJsonOptions(options => GatewayJson.Configure(options.SerializerOptions));
builder.Services.AddHealthChecks().AddCheck<SiloReadiness>("silo", tags: ["ready"]);

// Metrics leave through OTLP, to the OpenTelemetry Collector, and on to Prometheus.
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("oagents-silo", serviceInstanceId: settings.PodName))
    .WithMetrics(metrics =>
    {
        metrics.AddMeter("Microsoft.Orleans", SpikeMetrics.MeterName, "System.Runtime");
        if (!string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            metrics.AddOtlpExporter();
        }
    });

var app = builder.Build();

// A failed call answers with its exception's type and message, so the driver can tell a draining silo from a dead one.
app.UseExceptionHandler(errors => errors.Run(context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    return context.Response.WriteAsync($"{exception?.GetType().Name}: {exception?.Message}");
}));
app.MapHealthChecks("/healthz/live", new() { Predicate = _ => false });
app.MapHealthChecks("/healthz/ready", new() { Predicate = check => check.Tags.Contains("ready"), ResultStatusCodes = { [HealthStatus.Unhealthy] = 503 } });
app.MapClusterEndpoints();
app.MapFanOutEndpoints();
app.MapConversationEndpoints();
app.Run();
