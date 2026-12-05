using System.Text.Json.Serialization;
using Oagents;

namespace Marketing.Contracts;

/// <summary>
/// Asks a campaign's board, the <c>campaign-board</c> agent keyed by the campaign, for its <see cref="CampaignView"/>: or
/// <see langword="null"/> while the board has no request for the campaign.
/// </summary>
[EventType("com.contoso.marketing.campaign-view.requested.v1")]
public sealed record GetCampaign;

/// <summary>Where a campaign stands, derived from the content of its <see cref="CampaignView"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CampaignStatus>))]
public enum CampaignStatus
{
    /// <summary>No final article yet, and the current revision has no open findings.</summary>
    Drafting,

    /// <summary>The audit of the current revision has findings.</summary>
    Revising,

    /// <summary>The writer escalated: the auditor still rejected the last allowed revision, and a person has to decide.</summary>
    NeedsReview,

    /// <summary>The article is final; the image or the post is still missing.</summary>
    Finalized,

    /// <summary>Final article, image and post are all present.</summary>
    Ready,
}

/// <summary>The latest article revision.</summary>
public sealed record ArticleView(int Revision, string Text, bool Final);

/// <summary>The audit of one revision.</summary>
public sealed record AuditView(int Revision, bool Approved, IReadOnlyList<string> Findings);

/// <summary>
/// A campaign as the UI and the acceptance tests see it: a fold over the campaign's events.
/// <see cref="Apply"/> is idempotent and ignores stale drafts, so at-least-once delivery cannot change the result.
/// </summary>
public sealed record CampaignView(
    string CampaignId,
    string Brief,
    CampaignStatus Status,
    ArticleView? Article,
    IReadOnlyList<AuditView> Audits,
    bool Escalated,
    string? ImageUri,
    string? SocialPost)
{
    /// <summary>Starts the view of a newly requested campaign.</summary>
    public static CampaignView Start(CampaignRequested requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        return new(requested.CampaignId, requested.Brief, CampaignStatus.Drafting, null, [], false, null, null);
    }

    /// <summary>Returns the view after <paramref name="marketingEvent"/>; unknown event types leave it unchanged.</summary>
    public CampaignView Apply(IMarketingEvent marketingEvent)
    {
        ArgumentNullException.ThrowIfNull(marketingEvent);
        if (marketingEvent.CampaignId != CampaignId)
        {
            throw new ArgumentException(
                $"An event of campaign '{marketingEvent.CampaignId}' cannot be applied to campaign '{CampaignId}'.", nameof(marketingEvent));
        }

        var next = marketingEvent switch
        {
            ArticleDrafted drafted => WithDraft(drafted.Revision, drafted.Text),
            ArticleAudited audited => this with
            {
                Audits = [.. Audits.Where(a => a.Revision != audited.Revision)
                    .Append(new AuditView(audited.Revision, audited.Approved, audited.Findings))
                    .OrderBy(a => a.Revision)],
            },
            ArticleEscalated escalated => WithDraft(escalated.Revision, escalated.Text) with { Escalated = true },
            ArticleFinalized finalized => this with { Article = new ArticleView(finalized.Revision, finalized.Text, Final: true) },
            ImageCreated image => this with { ImageUri = image.ImageUri },
            SocialPostDrafted post => this with { SocialPost = post.Text },
            _ => this,
        };

        return next with { Status = next.DeriveStatus() };
    }

    // A final article, or a newer revision than the one being delivered, wins over a late or redelivered draft.
    private CampaignView WithDraft(int revision, string text) =>
        Article is { } current && (current.Final || revision < current.Revision)
            ? this
            : this with { Article = new ArticleView(revision, text, Final: false) };

    private CampaignStatus DeriveStatus() => Article switch
    {
        { Final: true } when ImageUri is not null && SocialPost is not null => CampaignStatus.Ready,
        { Final: true } => CampaignStatus.Finalized,
        _ when Escalated => CampaignStatus.NeedsReview,
        { } article when Audits.Any(a => a.Revision == article.Revision && !a.Approved) => CampaignStatus.Revising,
        _ => CampaignStatus.Drafting,
    };
}
