using Marketing.Contracts;

namespace Marketing.Api;

/// <summary>A message of the legacy front end's hub: the user's brief, or what an agent did with it.</summary>
/// <param name="UserId">The page's session, which the front end names.</param>
/// <param name="Message">What's said: a brief, an article, an audit, the image's URI or the post.</param>
/// <param name="Agent">
/// Who says it, to the user: <see cref="FrontEndMessages.Writer"/>, <see cref="FrontEndMessages.Auditor"/>,
/// <see cref="FrontEndMessages.GraphicDesigner"/> or <see cref="FrontEndMessages.CommunityManager"/>.
/// </param>
public sealed record FrontEndMessage(string UserId, string Message, string Agent);

/// <summary>The legacy front end's messages for what a campaign's view shows that an earlier one didn't.</summary>
public static class FrontEndMessages
{
    /// <summary>The writer, whose messages the front end shows as the chat's.</summary>
    public const string Writer = "Chat";

    /// <summary>The auditor.</summary>
    public const string Auditor = "Auditor";

    /// <summary>The graphic designer, whose message is the image's URI.</summary>
    public const string GraphicDesigner = "GraphicDesigner";

    /// <summary>The community manager, whose message is the social media post.</summary>
    public const string CommunityManager = "CommunityManager";

    /// <summary>
    /// The messages for what <paramref name="after"/> shows that <paramref name="before"/> didn't, in the order that it
    /// happened: the audits of earlier revisions, the new revision, its audit, the article's outcome, then the image and the
    /// post. A view has the latest revision only, so a revision between the two views goes unmentioned.
    /// </summary>
    /// <param name="userId">The page's session.</param>
    /// <param name="before">The view that the page has, or <see langword="null"/> for none.</param>
    /// <param name="after">The view to show.</param>
    /// <returns>The messages.</returns>
    public static IEnumerable<FrontEndMessage> Between(string userId, CampaignView? before, CampaignView after)
    {
        ArgumentNullException.ThrowIfNull(after);
        var shown = before?.Audits.Select(audit => audit.Revision).ToHashSet() ?? [];
        var audits = after.Audits.Where(audit => !shown.Contains(audit.Revision)).ToList();
        var revision = after.Article?.Revision ?? int.MaxValue;
        foreach (var audit in audits.Where(audit => audit.Revision < revision))
        {
            yield return Audited(userId, audit);
        }

        if (after.Article is { } article && before?.Article?.Revision != article.Revision)
        {
            yield return new(userId, article.Text, Writer);
        }

        foreach (var audit in audits.Where(audit => audit.Revision >= revision))
        {
            yield return Audited(userId, audit);
        }

        if (after.Article is { Final: true } final && before?.Article is not { Final: true })
        {
            yield return new(userId, $"Revision {final.Revision} is final: the graphic designer and the community manager take it from here.", Writer);
        }

        if (after.Escalated && before is not { Escalated: true })
        {
            yield return new(userId, $"The auditor still rejects revision {after.Article?.Revision}, the last that I may write: a person has to review the campaign.", Writer);
        }

        if (after.ImageUri is { } image && before?.ImageUri is null)
        {
            yield return new(userId, image, GraphicDesigner);
        }

        if (after.SocialPost is { } post && before?.SocialPost is null)
        {
            yield return new(userId, post, CommunityManager);
        }
    }

    private static FrontEndMessage Audited(string userId, AuditView audit) => new(
        userId,
        audit.Approved ? $"Revision {audit.Revision} is approved." : $"Revision {audit.Revision}: {string.Join(" ", audit.Findings)}",
        Auditor);
}
