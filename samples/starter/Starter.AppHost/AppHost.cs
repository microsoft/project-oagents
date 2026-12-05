var builder = DistributedApplication.CreateBuilder(args);

// Redis keeps the cluster's membership and the agents' journals; NATS carries the ephemeral topic that the API watches.
var redis = builder.AddRedis("redis");
var nats = builder.AddNats("nats").WithJetStream();

// The silos and the API take the cluster's name as theirs: its events' sources are oagents://starter/{type}/{key}.
var oagents = builder.AddOagents("starter")
    .WithClustering(redis)
    .WithJournals(redis)
    .WithNats(nats);

// Two silos host the agents: either can stop, and the other takes its agents over, their journals intact.
var silo = builder.AddDotnetProject("silo", "../Starter.Silo/Starter.Silo.csproj")
    .WithReference(oagents)
    .WithReplicas(2)
    .WithHttpHealthCheck("/health");

builder.AddDotnetProject("api", "../Starter.Api/Starter.Api.csproj")
    .WithReference(oagents.AsClient())
    .WaitFor(silo)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

builder.Build().Run();

/// <summary>The AppHost, which tests start with Aspire.Hosting.Testing.</summary>
public partial class Program;
