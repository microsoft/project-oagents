using Marketing.Contracts;
using Microsoft.Extensions.AI;
using Oagents;
using Orleans.Durable.Journaling;

namespace Marketing.Agents;

/// <summary>
/// Drafts the campaign article from the brief, and revises it after each rejection, up to <see cref="MaxRevisions"/>
/// revisions; then finalizes the revision that the auditor approves, or escalates the last one to a person.
/// </summary>
[Agent(MarketingAgents.Writer)]
public sealed class WriterAgent(AgentContext context, IChatClient model) : Agent(context), IHandle<CampaignRequested>, IHandle<ArticleAudited>
{
    /// <summary>The most revisions that the writer makes: when the auditor rejects the last one too, the writer escalates it.</summary>
    public const int MaxRevisions = 3;

    /// <summary>What the writer asks the model to do.</summary>
    public const string Instructions =
        "You are the writer of Contoso's marketing team. Write the article that launches the campaign in the user's brief: " +
        "one paragraph of plain text, without a headline, of at most 120 words. When the auditor rejects your article, " +
        "rewrite it to resolve every finding, and answer with the whole new article.";

    private readonly IDurableValue<Manuscript?> _manuscript = context.State.GetOrAddValue<Manuscript?>("manuscript");

    /// <summary>Drafts the first revision of a newly requested campaign's article.</summary>
    /// <param name="request">The campaign's request.</param>
    /// <param name="context">The event's context.</param>
    /// <returns>A task that completes when the draft is staged.</returns>
    [Subscribe]
    public async ValueTask HandleAsync(CampaignRequested request, EventContext context)
    {
        // A campaign starts once: a request for one that the writer drafts already changes nothing.
        if (_manuscript.Value is not null)
        {
            return;
        }

        var text = await WriteAsync(request.Brief, [], context.CancellationToken);
        _manuscript.Value = new Manuscript(request.Brief, [new Revision(text)], Settled: false);
        context.Publish(new ArticleDrafted(request.CampaignId, 1, text));
    }

    /// <summary>Finalizes an approved revision, or revises a rejected one, or escalates the last one that the auditor rejects.</summary>
    /// <param name="audit">The audit of a revision.</param>
    /// <param name="context">The event's context.</param>
    /// <returns>A task that completes when the outcome is staged.</returns>
    [Subscribe]
    public async ValueTask HandleAsync(ArticleAudited audit, EventContext context)
    {
        // Only the audit of the latest revision counts, once: any other is stale, or delivered again.
        if (_manuscript.Value is not { Settled: false } manuscript || audit.Revision != manuscript.Revisions.Count)
        {
            return;
        }

        var current = manuscript.Revisions[^1];
        if (audit.Approved)
        {
            _manuscript.Value = manuscript with { Settled = true };
            context.Publish(new ArticleFinalized(audit.CampaignId, audit.Revision, current.Text));
            return;
        }

        IReadOnlyList<Revision> rejected = [.. manuscript.Revisions.SkipLast(1), current with { Findings = audit.Findings }];
        if (audit.Revision >= MaxRevisions)
        {
            _manuscript.Value = manuscript with { Revisions = rejected, Settled = true };
            context.Publish(new ArticleEscalated(audit.CampaignId, audit.Revision, current.Text, audit.Findings));
            return;
        }

        var text = await WriteAsync(manuscript.Brief, rejected, context.CancellationToken);
        _manuscript.Value = manuscript with { Revisions = [.. rejected, new Revision(text)] };
        context.Publish(new ArticleDrafted(audit.CampaignId, audit.Revision + 1, text));
    }

    // The conversation so far: the brief, then each rejected revision with the auditor's findings.
    private async Task<string> WriteAsync(string brief, IReadOnlyList<Revision> rejected, CancellationToken cancellationToken)
    {
        List<ChatMessage> conversation = [new(ChatRole.System, Instructions), new(ChatRole.User, brief)];
        foreach (var revision in rejected)
        {
            var findings = string.Concat((revision.Findings ?? []).Select(finding => $"\n- {finding}"));
            conversation.Add(new(ChatRole.Assistant, revision.Text));
            conversation.Add(new(ChatRole.User, $"The auditor rejected the article:{findings}\nRewrite it to resolve every finding."));
        }

        var response = await model.GetResponseAsync(conversation, cancellationToken: cancellationToken);
        return response.Text;
    }
}

/// <summary>The writer's state: the campaign's brief, and its article's revisions.</summary>
/// <param name="Brief">The campaign's brief.</param>
/// <param name="Revisions">The article's revisions, the first first.</param>
/// <param name="Settled">Whether the writer finalized or escalated the latest revision, and so makes no more.</param>
public sealed record Manuscript(string Brief, IReadOnlyList<Revision> Revisions, bool Settled);

/// <summary>A revision of the article.</summary>
/// <param name="Text">The article.</param>
/// <param name="Findings">The auditor's findings, once it rejects the revision.</param>
public sealed record Revision(string Text, IReadOnlyList<string>? Findings = null);
