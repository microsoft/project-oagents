using System.Net;
using System.Net.Http.Json;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests.Targets;

/// <summary>
/// The sample behind its API, as the UI uses it: <c>POST /api/campaigns</c> submits a brief, and
/// <c>GET /api/campaigns/{campaignId}</c> reads the campaign.
/// </summary>
/// <param name="api">The API's client.</param>
internal abstract class HttpTarget(HttpClient api) : IMarketingTarget
{
    /// <inheritdoc />
    public abstract ITargetChaos? Chaos { get; }

    /// <inheritdoc />
    public ITargetRecorder? Recorder => null;

    /// <summary>Gets the API's client.</summary>
    internal HttpClient Api { get; } = api;

    /// <inheritdoc />
    public async Task<string> SubmitBriefAsync(string brief, CancellationToken cancellationToken)
    {
        using var response = await Api.PostAsJsonAsync("/api/campaigns", new CampaignSubmission(brief), MarketingJsonContext.Default.CampaignSubmission, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Accepted)
        {
            throw new HttpRequestException($"The API answered the brief with {response.StatusCode}: {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }

        var submitted = await response.Content.ReadFromJsonAsync(MarketingJsonContext.Default.SubmittedCampaign, cancellationToken);
        return submitted?.CampaignId ?? throw new HttpRequestException("The API accepted the brief without the campaign's id.");
    }

    /// <inheritdoc />
    public async Task<CampaignView?> GetCampaignAsync(string campaignId, CancellationToken cancellationToken)
    {
        using var response = await Api.GetAsync(new Uri($"/api/campaigns/{Uri.EscapeDataString(campaignId)}", UriKind.Relative), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(MarketingJsonContext.Default.CampaignView, cancellationToken);
    }

    /// <inheritdoc />
    public abstract ValueTask DisposeAsync();
}
