using System.Text.Json;
using Marketing.Contracts;
using Oagents;
using Orleans.Durable.Journaling;

namespace Marketing.Agents;

/// <summary>
/// Folds the campaign's events into its <see cref="CampaignView"/>, which it answers <see cref="GetCampaign"/> with: the view
/// that the UI shows and the acceptance tests read. It publishes the view for the UI each time it changes
/// (<see cref="CampaignViewUpdated"/>).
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
        if (_view.Value is null)
        {
            Show(CampaignView.Start(request), context);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Shows a revision of the article.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleDrafted draft, EventContext context) => Apply(draft, context);

    /// <summary>Shows a revision's audit.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleAudited audit, EventContext context) => Apply(audit, context);

    /// <summary>Shows the final article.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleFinalized article, EventContext context) => Apply(article, context);

    /// <summary>Shows that the campaign waits for a person.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ArticleEscalated escalation, EventContext context) => Apply(escalation, context);

    /// <summary>Shows the campaign's image.</summary>
    [Subscribe]
    public ValueTask HandleAsync(ImageCreated image, EventContext context) => Apply(image, context);

    /// <summary>Shows the social media post.</summary>
    [Subscribe]
    public ValueTask HandleAsync(SocialPostDrafted post, EventContext context) => Apply(post, context);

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
    /// <param name="context">The event's context.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="InvalidOperationException">The board has no request for the campaign yet.</exception>
    private ValueTask Apply(IMarketingEvent marketingEvent, EventContext context)
    {
        var view = _view.Value ?? throw new InvalidOperationException(
            $"Campaign '{marketingEvent.CampaignId}' isn't requested yet: its event is retried until the request arrives.");
        Show(view.Apply(marketingEvent), context);
        return ValueTask.CompletedTask;
    }

    // Keeps the view, and publishes it for the UI, when it changed: an event that the view has already, such as one delivered
    // again, or a stale draft, changes nothing. The update goes to the campaign's topic, with the handled event's session.
    private void Show(CampaignView view, EventContext context)
    {
        if (_view.Value is { } shown && Json(shown).SequenceEqual(Json(view)))
        {
            return;
        }

        context.Publish(new CampaignViewUpdated(view));
        _view.Value = view;
    }

    private static byte[] Json(CampaignView view) => JsonSerializer.SerializeToUtf8Bytes(view, MarketingJsonContext.Default.CampaignView);
}
