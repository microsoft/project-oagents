using Marketing.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;
using Oagents;
using Oagents.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

// Orleans' membership, through which the client finds the silos' gateways, finds Redis by the name that the AppHost gives it.
builder.AddKeyedRedisClient("redis");
builder.UseOrleansClient(client => client.AddOagents());

// The API's bodies are in the contracts' JSON, as the agents keep the campaign's view.
builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.TypeInfoResolverChain.Insert(0, MarketingJsonContext.Default));

var app = builder.Build();
app.MapDefaultEndpoints();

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
