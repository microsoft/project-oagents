using System.Reflection;
using Marketing.Contracts;
using Microsoft.AspNetCore.SignalR;
using Oagents;

namespace Marketing.Api;

/// <summary>
/// The legacy front end's hub, as it was: a page joins its session, and submits briefs; the <see cref="CampaignRelay"/> brings
/// it what the agents do with them.
/// </summary>
/// <param name="agents">The cluster's agents.</param>
public sealed class ArticleHub(IAgentClient agents) : Hub
{
    /// <summary>Where the front end's briefs come from, as their events' source says.</summary>
    public const string Source = "https://contoso.com/marketing/front-end";

    /// <summary>The longest that a page's session can be.</summary>
    public const int MaxUserIdLength = 256;

    private static readonly string Requested = typeof(CampaignRequested).GetCustomAttribute<EventTypeAttribute>()!.Name;

    /// <summary>Gets the group of a page's session, which the relay sends its campaigns' messages to.</summary>
    /// <param name="userId">The page's session.</param>
    /// <returns>The group's name.</returns>
    public static string GroupOf(string userId) => $"session/{userId}";

    /// <summary>Joins the page's session, whose campaigns' messages come to the page: again after it reconnects.</summary>
    /// <param name="userId">The page's session.</param>
    /// <returns>A task that completes once the page has joined.</returns>
    public Task ConnectToAgent(string userId) => Groups.AddToGroupAsync(Context.ConnectionId, GroupOf(Checked(userId)));

    /// <summary>
    /// Submits a message as a new campaign's brief, in the page's session: every event of the campaign carries it, so the
    /// relay knows whose campaign an update is.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>A task that completes once the cluster has the campaign's request.</returns>
    public async Task ProcessMessage(FrontEndMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var userId = Checked(message.UserId);
        if (string.IsNullOrWhiteSpace(message.Message))
        {
            throw new HubException("A campaign needs a brief.");
        }

        var campaignId = Guid.NewGuid().ToString("N");
        var brief = new CampaignRequested(campaignId, message.Message);
        var request = AgentEvent.Create(Guid.NewGuid().ToString("N"), Requested, Source, brief, MarketingJsonContext.Default.CampaignRequested) with
        {
            Subject = campaignId,
            SessionId = userId,
        };
        await agents.PublishAsync(request, Context.ConnectionAborted);
    }

    // The front end names a page's session with a new GUID.
    private static string Checked(string? userId) =>
        userId is { Length: > 0 and <= MaxUserIdLength } && !userId.Any(char.IsControl) && !string.IsNullOrWhiteSpace(userId)
            ? userId
            : throw new HubException($"A page needs a session: an id of at most {MaxUserIdLength} characters, without control characters.");
}
