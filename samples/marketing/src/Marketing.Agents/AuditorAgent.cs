using Marketing.Contracts;
using Microsoft.Extensions.AI;
using Oagents;
using Orleans.Durable.Journaling;

namespace Marketing.Agents;

/// <summary>Reviews each revision of the campaign article against Contoso's brand and compliance rules, once.</summary>
[Agent(MarketingAgents.Auditor)]
public sealed class AuditorAgent(AgentContext context, IChatClient model) : Agent(context), IHandle<ArticleDrafted>
{
    /// <summary>What the auditor asks the model to do.</summary>
    public const string Instructions =
        "You are the auditor of Contoso's marketing team. Review the campaign article against Contoso's brand and compliance " +
        "rules: it makes no unsubstantiated superlative or absolute claims, no claims about competitors, and no environmental " +
        "or health promises that it doesn't back up. Approve the article if it breaks none of them, with no findings; " +
        "otherwise reject it, with one finding for each claim that breaks a rule, which says the rule and how to fix it.";

    private readonly IDurableValue<int> _audited = context.State.GetOrAddValue<int>("audited");

    /// <summary>Audits a revision.</summary>
    /// <param name="draft">The revision.</param>
    /// <param name="context">The event's context.</param>
    /// <returns>A task that completes when the audit is staged.</returns>
    [Subscribe]
    public async ValueTask HandleAsync(ArticleDrafted draft, EventContext context)
    {
        // A revision is audited once: an older one, or one delivered again, isn't.
        if (draft.Revision <= _audited.Value)
        {
            return;
        }

        ChatMessage[] conversation = [new(ChatRole.System, Instructions), new(ChatRole.User, draft.Text)];
        var verdict = (await model.GetResponseAsync<Audit>(conversation, MarketingAgentsJsonContext.Default.Options, cancellationToken: context.CancellationToken)).Result;

        // An approved revision has no findings: a verdict that approves one with findings doesn't approve it.
        _audited.Value = draft.Revision;
        context.Publish(new ArticleAudited(draft.CampaignId, draft.Revision, verdict.Approved && verdict.Findings.Count == 0, verdict.Findings));
    }
}

/// <summary>The auditor's verdict on a revision, as the model answers it.</summary>
/// <param name="Approved">Whether the revision breaks no rule.</param>
/// <param name="Findings">A finding for each claim that breaks a rule: none for an approved revision.</param>
public sealed record Audit(bool Approved, IReadOnlyList<string> Findings);
