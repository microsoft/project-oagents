var builder = DistributedApplication.CreateBuilder(args);

// Redis keeps the cluster's membership and the agents' journals.
var redis = builder.AddRedis("redis");

// The silos and the API take the cluster's name as theirs: its events' sources are oagents://marketing/{type}/{key}.
var oagents = builder.AddOagents("marketing")
    .WithClustering(redis)
    .WithJournals(redis);

// Two silos host the agents: either can stop, and the other takes its campaigns over, their journals intact.
var silo = builder.AddDotnetProject("silo", "../Marketing.Silo/Marketing.Silo.csproj")
    .WithReference(oagents)
    .WithReplicas(2)
    .WithHttpHealthCheck("/health");

builder.AddDotnetProject("api", "../Marketing.Api/Marketing.Api.csproj")
    .WithReference(oagents.AsClient())
    .WaitFor(silo)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

builder.Build().Run();

/// <summary>The AppHost, which tests start with Aspire.Hosting.Testing.</summary>
public partial class Program;
