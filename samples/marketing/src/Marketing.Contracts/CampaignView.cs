using System.Text.Json.Serialization;

namespace Marketing.Contracts;

/// <summary>Where a campaign stands, derived from the content of its <see cref="CampaignView"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CampaignStatus>))]
public enum CampaignStatus
{
    /// <summary>No final article yet, and the current revision has no open findings.</summary>
    Drafting,

    /// <summary>The audit of the current revision has findings.</summary>
    Revising,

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
    string? ImageUri,
    string? SocialPost)
{
    /// <summary>Starts the view of a newly requested campaign.</summary>
    public static CampaignView Start(CampaignRequested requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        return new(requested.CampaignId, requested.Brief, CampaignStatus.Drafting, null, [], null, null);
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
            ArticleDrafted drafted when Article is { } current && (current.Final || drafted.Revision < current.Revision) => this,
            ArticleDrafted drafted => this with { Article = new ArticleView(drafted.Revision, drafted.Text, Final: false) },
            ArticleAudited audited => this with
            {
                Audits = [.. Audits.Where(a => a.Revision != audited.Revision)
                    .Append(new AuditView(audited.Revision, audited.Approved, audited.Findings))
                    .OrderBy(a => a.Revision)],
            },
            ArticleFinalized finalized => this with { Article = new ArticleView(finalized.Revision, finalized.Text, Final: true) },
            ImageCreated image => this with { ImageUri = image.ImageUri },
            SocialPostDrafted post => this with { SocialPost = post.Text },
            _ => this,
        };

        return next with { Status = next.DeriveStatus() };
    }

    private CampaignStatus DeriveStatus() => Article switch
    {
        { Final: true } when ImageUri is not null && SocialPost is not null => CampaignStatus.Ready,
        { Final: true } => CampaignStatus.Finalized,
        { } article when Audits.Any(a => a.Revision == article.Revision && !a.Approved) => CampaignStatus.Revising,
        _ => CampaignStatus.Drafting,
    };
}
