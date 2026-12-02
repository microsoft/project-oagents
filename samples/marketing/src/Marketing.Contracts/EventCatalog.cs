namespace Marketing.Contracts;

/// <summary>The agents of the marketing sample, as named in the event catalog.</summary>
public static class MarketingAgents
{
    /// <summary>The user, through the sample's API.</summary>
    public const string User = "user";

    /// <summary>Drafts, revises and finalizes the campaign article.</summary>
    public const string Writer = "writer";

    /// <summary>Reviews each draft against brand and compliance rules.</summary>
    public const string Auditor = "auditor";

    /// <summary>Creates the campaign image.</summary>
    public const string GraphicDesigner = "graphic-designer";

    /// <summary>Writes the social media post.</summary>
    public const string CommunityManager = "community-manager";

    /// <summary>Folds the campaign's events into the <see cref="CampaignView"/>.</summary>
    public const string CampaignBoard = "campaign-board";
}

/// <summary>One event type: its CloudEvents type, payload, producer and consumers.</summary>
public sealed record EventDescriptor(string Type, Type PayloadType, string Producer, IReadOnlyList<string> Consumers);

/// <summary>The event catalog. Events travel on topic (type, source = campaign id).</summary>
public static class EventCatalog
{
    /// <summary>The v1 catalog: the events of the golden scenario.</summary>
    public static IReadOnlyList<EventDescriptor> V1 { get; } =
    [
        new("marketing.campaign.requested.v1", typeof(CampaignRequested), MarketingAgents.User,
            [MarketingAgents.Writer, MarketingAgents.CampaignBoard]),
        new("marketing.article.drafted.v1", typeof(ArticleDrafted), MarketingAgents.Writer,
            [MarketingAgents.Auditor, MarketingAgents.CampaignBoard]),
        new("marketing.article.audited.v1", typeof(ArticleAudited), MarketingAgents.Auditor,
            [MarketingAgents.Writer, MarketingAgents.CampaignBoard]),
        new("marketing.article.finalized.v1", typeof(ArticleFinalized), MarketingAgents.Writer,
            [MarketingAgents.GraphicDesigner, MarketingAgents.CommunityManager, MarketingAgents.CampaignBoard]),
        new("marketing.image.created.v1", typeof(ImageCreated), MarketingAgents.GraphicDesigner,
            [MarketingAgents.CampaignBoard]),
        new("marketing.social-post.drafted.v1", typeof(SocialPostDrafted), MarketingAgents.CommunityManager,
            [MarketingAgents.CampaignBoard]),
    ];
}
