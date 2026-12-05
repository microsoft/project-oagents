using Marketing.Contracts;
using Microsoft.Extensions.AI;
using Oagents;
using Orleans.Durable.Journaling;

namespace Marketing.Agents;

/// <summary>Writes the social media post from the final article, once.</summary>
[Agent(MarketingAgents.CommunityManager)]
public sealed class CommunityManagerAgent(AgentContext context, IChatClient model) : Agent(context), IHandle<ArticleFinalized>
{
    /// <summary>What the community manager asks the model to do.</summary>
    public const string Instructions =
        "You are the community manager of Contoso's marketing team. Write the social media post that promotes the final " +
        "article: at most 280 characters, consistent with the article, and ending with the campaign's hashtags.";

    private readonly IDurableValue<bool> _drafted = context.State.GetOrAddValue<bool>("drafted");

    /// <summary>Writes the post.</summary>
    /// <param name="article">The final article.</param>
    /// <param name="context">The event's context.</param>
    /// <returns>A task that completes when the post is staged.</returns>
    [Subscribe]
    public async ValueTask HandleAsync(ArticleFinalized article, EventContext context)
    {
        if (_drafted.Value)
        {
            return;
        }

        ChatMessage[] conversation = [new(ChatRole.System, Instructions), new(ChatRole.User, article.Text)];
        var post = (await model.GetResponseAsync(conversation, cancellationToken: context.CancellationToken)).Text;
        _drafted.Value = true;
        context.Publish(new SocialPostDrafted(article.CampaignId, post));
    }
}
