using Marketing.Contracts;
using Microsoft.Extensions.AI;
using Oagents;
using Orleans.Durable.Journaling;

namespace Marketing.Agents;

/// <summary>Creates the campaign image from the final article, once.</summary>
[Agent(MarketingAgents.GraphicDesigner)]
public sealed class GraphicDesignerAgent(AgentContext context, IChatClient model) : Agent(context), IHandle<ArticleFinalized>
{
    /// <summary>The image of every campaign until stage 2 brings the image generation tool (SCENARIO.md, deterministic mode).</summary>
    public const string PlaceholderImage = "placeholder:campaign-image";

    /// <summary>What the graphic designer asks the model to do.</summary>
    public const string Instructions =
        "You are the graphic designer of Contoso's marketing team. Write the prompt for the campaign image of the final " +
        "article: one sentence, for an image model, that describes the image's subject, setting and style.";

    private readonly IDurableValue<bool> _created = context.State.GetOrAddValue<bool>("created");

    /// <summary>Creates the image.</summary>
    /// <param name="article">The final article.</param>
    /// <param name="context">The event's context.</param>
    /// <returns>A task that completes when the image is staged.</returns>
    [Subscribe]
    public async ValueTask HandleAsync(ArticleFinalized article, EventContext context)
    {
        if (_created.Value)
        {
            return;
        }

        ChatMessage[] conversation = [new(ChatRole.System, Instructions), new(ChatRole.User, article.Text)];
        var prompt = (await model.GetResponseAsync(conversation, cancellationToken: context.CancellationToken)).Text;
        _created.Value = true;
        context.Publish(new ImageCreated(article.CampaignId, PlaceholderImage, prompt));
    }
}
