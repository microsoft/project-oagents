using Marketing.Agents;
using Marketing.Api;
using Marketing.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;
using Oagents;
using Oagents.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

// Orleans' membership, through which the client finds the silos' gateways, finds Redis by the name that the AppHost gives it;
// and the campaign boards' updates come on NATS.
builder.AddKeyedRedisClient("redis");
builder.UseOrleansClient(client => client
    .AddOagents(options => options.AddMarketing())
    .AddNatsEphemeralTopics(nats => nats.Url = builder.Configuration.GetConnectionString("nats")
        ?? throw new InvalidOperationException("The API needs NATS' connection string, 'nats', which the AppHost gives it.")));

// The legacy front end's hub, and the relay that brings each page what the agents do with its briefs: the API is healthy
// once the relay watches.
builder.Services.AddSignalR();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<CampaignRelay>();
builder.Services.AddHostedService(services => services.GetRequiredService<CampaignRelay>());
builder.Services.AddHealthChecks().AddCheck<CampaignRelay>("relay");

// The front end's page connects to the hub from the front end's origin, which the AppHost gives; in development, from any local
// origin too, such as the front end's own development server's.
var frontEnd = builder.Configuration["Marketing:FrontEndOrigin"];
builder.Services.AddCors(cors => cors.AddDefaultPolicy(policy => policy
    .SetIsOriginAllowed(origin => string.Equals(origin, frontEnd, StringComparison.OrdinalIgnoreCase) || (builder.Environment.IsDevelopment() && IsLocal(origin)))
    .AllowAnyHeader()
    .AllowAnyMethod()));

// The API's bodies are in the contracts' JSON, as the agents keep the campaign's view.
builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.TypeInfoResolverChain.Insert(0, MarketingJsonContext.Default));

var app = builder.Build();
app.MapDefaultEndpoints();
app.UseCors();
app.MapHub<ArticleHub>("/articlehub");

// Submits a campaign's brief: the request goes on the new campaign's topic, to its writer and its board, once the cluster has it.
app.MapPost("/api/campaigns", async Task<Results<Accepted<SubmittedCampaign>, ValidationProblem>> (
    CampaignSubmission submission, IAgentClient agents, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(submission.Brief))
    {
        return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["brief"] = ["A campaign needs a brief."] });
    }

    var campaignId = Guid.NewGuid().ToString("N");
    await agents.PublishAsync(new CampaignRequested(campaignId, submission.Brief), campaignId, cancellationToken);
    return TypedResults.Accepted($"/api/campaigns/{campaignId}", new SubmittedCampaign(campaignId));
});

// Reads a campaign as its board shows it: not found until the board has the campaign's request.
app.MapGet("/api/campaigns/{campaignId}", async Task<Results<Ok<CampaignView>, NotFound>> (
    string campaignId, IAgentClient agents, CancellationToken cancellationToken) =>
    AgentId.IsValidKey(campaignId)
        && await agents.AskAsync<GetCampaign, CampaignView?>(new AgentId(MarketingAgents.CampaignBoard, campaignId), new GetCampaign(), cancellationToken) is { } view
        ? TypedResults.Ok(view)
        : TypedResults.NotFound());

app.Run();

static bool IsLocal(string origin) => Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback;
