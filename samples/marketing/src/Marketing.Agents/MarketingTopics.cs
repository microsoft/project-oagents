using Oagents.Hosting;

namespace Marketing.Agents;

/// <summary>The sample's topics, which its silos and its clients declare alike.</summary>
public static class MarketingTopics
{
    /// <summary>
    /// Declares the sample's topics: the campaign board's updates for the UI go on an ephemeral topic, so the processes need an
    /// ephemeral transport, such as core NATS.
    /// </summary>
    /// <param name="options">The runtime's options.</param>
    /// <returns>The runtime's options.</returns>
    public static OagentsOptions AddMarketing(this OagentsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AddEphemeralTopic(CampaignViewUpdated.TypeName);
    }
}
