using Marketing.Contracts;
using Oagents;

namespace Marketing.Agents;

/// <summary>
/// The campaign board's view of a campaign changed. The board publishes it for the UI, best effort, on an ephemeral topic: each
/// update has the whole view, so a UI that misses one catches up with the next.
/// </summary>
/// <remarks>
/// It's declared with the agents, whose source generator registers it in every process that hosts or watches them: the board
/// publishes it, but no agent handles it.
/// </remarks>
/// <param name="View">The campaign's view, as the board shows it now.</param>
[EventType(TypeName)]
public sealed record CampaignViewUpdated(CampaignView View)
{
    /// <summary>The event's type, which the sample's processes declare an ephemeral topic.</summary>
    public const string TypeName = "com.contoso.marketing.campaign-view.updated.v1";
}
