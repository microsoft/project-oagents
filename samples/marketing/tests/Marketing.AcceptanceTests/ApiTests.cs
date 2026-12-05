using System.Net;
using System.Net.Http.Json;
using Marketing.AcceptanceTests.Targets;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests;

/// <summary>
/// The sample's API answers what the scenarios don't ask: a brief without text, and a campaign that it doesn't have. It runs
/// against the targets that have the API, selected by <c>MARKETING_TARGET</c>.
/// </summary>
public sealed class ApiTests
{
    [Fact]
    public async Task TheApiRefusesABriefWithoutTextAndFindsNoCampaignThatItDoesntHave()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var kind = MarketingTargets.Selected;
        if (kind == MarketingTargetKind.InProcess)
        {
            Assert.Skip("The InProcess target has no API: select one that has, such as MARKETING_TARGET=Aspire.");
        }

        if (MarketingTargets.UnavailableReason(kind) is { } reason)
        {
            Assert.Skip(reason);
        }

        await using var target = await MarketingTargets.StartAsync(kind, cancellationToken);
        var api = Assert.IsAssignableFrom<HttpTarget>(target).Api;

        using var blank = await api.PostAsJsonAsync("/api/campaigns", new CampaignSubmission(" "), MarketingJsonContext.Default.CampaignSubmission, cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);

        // A campaign that no one submitted, and an id that no campaign can have.
        foreach (var campaignId in new[] { "no-such-campaign", "%01" })
        {
            using var campaign = await api.GetAsync(new Uri($"/api/campaigns/{campaignId}", UriKind.Relative), cancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, campaign.StatusCode);
        }
    }
}
