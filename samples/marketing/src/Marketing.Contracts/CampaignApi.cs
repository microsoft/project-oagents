namespace Marketing.Contracts;

/// <summary>The body of <c>POST /api/campaigns</c>, which submits a campaign's brief.</summary>
/// <param name="Brief">The campaign's brief.</param>
public sealed record CampaignSubmission(string Brief);

/// <summary>The body of the API's <c>202 Accepted</c> answer to <c>POST /api/campaigns</c>.</summary>
/// <param name="CampaignId">The new campaign's id, which <c>GET /api/campaigns/{campaignId}</c> reads it by.</param>
public sealed record SubmittedCampaign(string CampaignId);
