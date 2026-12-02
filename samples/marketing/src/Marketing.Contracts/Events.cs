namespace Marketing.Contracts;

/// <summary>An event of the marketing sample. Every event belongs to one campaign, which is also its topic source.</summary>
public interface IMarketingEvent
{
    /// <summary>The campaign the event belongs to.</summary>
    string CampaignId { get; }
}

/// <summary>A user asks for a campaign; this starts the scenario.</summary>
public sealed record CampaignRequested(string CampaignId, string Brief) : IMarketingEvent;

/// <summary>The writer produced a revision of the campaign article.</summary>
public sealed record ArticleDrafted(string CampaignId, int Revision, string Text) : IMarketingEvent;

/// <summary>The auditor reviewed a revision. An approved revision has no findings.</summary>
public sealed record ArticleAudited(string CampaignId, int Revision, bool Approved, IReadOnlyList<string> Findings) : IMarketingEvent;

/// <summary>The writer finalized a revision: the one the auditor approved, or (from stage 2) one a person accepted after an escalation.</summary>
public sealed record ArticleFinalized(string CampaignId, int Revision, string Text) : IMarketingEvent;

/// <summary>
/// The auditor still rejected the last revision the writer may produce, so the writer hands the campaign to a person:
/// no image or post is made. From stage 2, the person finalizes the revision anyway or cancels the campaign.
/// </summary>
public sealed record ArticleEscalated(string CampaignId, int Revision, string Text, IReadOnlyList<string> Findings) : IMarketingEvent;

/// <summary>The graphic designer created the campaign image from the final article.</summary>
public sealed record ImageCreated(string CampaignId, string ImageUri, string Prompt) : IMarketingEvent;

/// <summary>The community manager wrote the social media post from the final article.</summary>
public sealed record SocialPostDrafted(string CampaignId, string Text) : IMarketingEvent;
