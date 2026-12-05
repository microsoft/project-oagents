using Marketing.Contracts;
using Oagents;
using Orleans.Durable.Journaling;

namespace Marketing.Agents;

/// <summary>
/// Folds the campaign's events into its <see cref="CampaignView"/>, which it answers <see cref="GetCampaign"/> with: the view
/// that the UI shows and the acceptance tests read.
/// </summary>
[Agent(MarketingAgents.CampaignBoard)]
public sealed class CampaignBoardAgent(AgentContext context) : Agent(context),
    IHandle<CampaignRequested>,
    IHandle<ArticleDrafted>,
    IHandle<ArticleAudited>,
    IHandle<ArticleFinalized>,
    IHandle<ArticleEscalated>,
    IHandle<ImageCreated>,
    IHandle<SocialPostDrafted>,
    IHandleRequest<GetCampaign, CampaignView?>
{
    private readonly IDurableValue<CampaignView?> _view = context.State.GetOrAddValue<CampaignView?>("view");

    /// <summary>Starts the view of a newly requested campaign.</summary>
    /// <param name="request">The campaign's request.</param>
    /// <param name="context">The event's context.</param>
    /// <returns>A completed task.</returns>
    [Subscribe]
    public ValueTask HandleAsync(CampaignRequested request, EventContext context)
    {
        // A campaign starts once: a request for one that the board shows already changes nothing.
        _view.Value ??= CampaignView.Start(request);
        return ValueTask.CompletedTask;
    }

    /// <summary>Shows a revision of the article.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleDrafted draft, EventContext context) => Apply(draft);

    /// <summary>Shows a revision's audit.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleAudited audit, EventContext context) => Apply(audit);

    /// <summary>Shows the final article.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleFinalized article, EventContext context) => Apply(article);

    /// <summary>Shows that the campaign waits for a person.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleEscalated escalation, EventContext context) => Apply(escalation);

    /// <summary>Shows the campaign's image.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ImageCreated image, EventContext context) => Apply(image);

    /// <summary>Shows the social media post.</summary>
    [Subscribe]
    public ValueTask HandleAsync(SocialPostDrafted post, EventContext context) => Apply(post);

    /// <summary>Answers with the campaign's view, or <see langword="null"/> while the board has no request for the campaign.</summary>
    /// <param name="request">The request.</param>
    /// <param name="context">The request's context.</param>
    /// <returns>The view.</returns>
    public ValueTask<CampaignView?> HandleAsync(GetCampaign request, AgentRequestContext context) => ValueTask.FromResult(_view.Value);

    /// <summary>
    /// Applies an agent's event to the view. The user's request comes another way than the agents' events, which can arrive
    /// first: until the request does, the event fails, and the runtime retries it.
    /// </summary>
    /// <param name="marketingEvent">The event.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="InvalidOperationException">The board has no request for the campaign yet.</exception>
    private ValueTask Apply(IMarketingEvent marketingEvent)
    {
        var view = _view.Value ?? throw new InvalidOperationException(
            $"Campaign '{marketingEvent.CampaignId}' isn't requested yet: its event is retried until the request arrives.");
        _view.Value = view.Apply(marketingEvent);
        return ValueTask.CompletedTask;
    }
}
