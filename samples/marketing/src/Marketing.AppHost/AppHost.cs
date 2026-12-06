using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// Redis keeps the cluster's membership and the agents' journals; NATS carries the campaign boards' updates for the UI.
var redis = builder.AddRedis("redis");
var nats = builder.AddNats("nats");

// The silos and the API take the cluster's name as theirs: its events' sources are oagents://marketing/{type}/{key}.
var oagents = builder.AddOagents("marketing")
    .WithClustering(redis)
    .WithJournals(redis)
    .WithNats(nats);

// Two silos host the agents: either can stop, and the other takes its campaigns over, their journals intact.
var silo = builder.AddDotnetProject("silo", "../Marketing.Silo/Marketing.Silo.csproj")
    .WithReference(oagents)
    .WithReplicas(2)
    .WithHttpHealthCheck("/health");

var api = builder.AddDotnetProject("api", "../Marketing.Api/Marketing.Api.csproj")
    .WithReference(oagents.AsClient())
    .WaitFor(silo)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

// The legacy front end, a Next.js app, connects to the API's hub, which lets in the front end's origin. It needs Node.js, and
// installs its packages with npm first; tests that go through the API leave it out, with Marketing:FrontEnd=false.
if (builder.Configuration.GetValue("Marketing:FrontEnd", defaultValue: true))
{
    var frontEnd = builder.AddNextJsApp("frontend", "../frontend")
        .WithNpm()
        .WithEndpoint("http", endpoint => endpoint.Port = 5302)
        .WithEnvironment("NEXT_PUBLIC_BACKEND_URI", api.GetEndpoint("http"))
        .WaitFor(api)
        .WithExternalHttpEndpoints();
    api.WithEnvironment("Marketing__FrontEndOrigin", frontEnd.GetEndpoint("http"));
}

builder.Build().Run();

/// <summary>The AppHost, which tests start with Aspire.Hosting.Testing.</summary>
public partial class Program;
