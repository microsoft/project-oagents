using System.Text.Json;
using Marketing.Contracts;

namespace Marketing.AcceptanceTests.Targets;

/// <summary>A running marketing sample that the acceptance tests drive the way the UI does.</summary>
public interface IMarketingTarget : IAsyncDisposable
{
    /// <summary>Fault injection for targets that support it; otherwise <see langword="null"/>.</summary>
    ITargetChaos? Chaos { get; }

    /// <summary>The events that the agents accept, for targets that record them; otherwise <see langword="null"/>.</summary>
    ITargetRecorder? Recorder { get; }

    /// <summary>Submits a campaign brief and returns the new campaign's id.</summary>
    Task<string> SubmitBriefAsync(string brief, CancellationToken cancellationToken);

    /// <summary>Reads the campaign as the UI sees it, or <see langword="null"/> while it does not exist yet.</summary>
    Task<CampaignView?> GetCampaignAsync(string campaignId, CancellationToken cancellationToken);
}

/// <summary>Fault injection used by the durability variant of the scenario.</summary>
public interface ITargetChaos
{
    /// <summary>Stops one silo hosting the sample's agents: abruptly, where the target can.</summary>
    Task KillSiloAsync(CancellationToken cancellationToken);
}

/// <summary>Records the events that the sample's agents accept, so that the tests check that a run loses and duplicates none.</summary>
public interface ITargetRecorder
{
    /// <summary>
    /// The events of a campaign that its agents accepted so far: once each for an event that its sender delivered again, and
    /// again for the same content under another id, which is a duplicate.
    /// </summary>
    IReadOnlyList<AcceptedEvent> Accepted(string campaignId);
}

/// <summary>An event that an agent of a campaign accepted.</summary>
/// <param name="Agent">The agent's type, such as <c>writer</c>.</param>
/// <param name="Type">The event's type.</param>
/// <param name="Data">The event's payload, in its JSON contract.</param>
public sealed record AcceptedEvent(string Agent, string Type, string Data)
{
    /// <summary>An event of the catalog that an agent accepted.</summary>
    public static AcceptedEvent Of(string agent, IMarketingEvent marketingEvent)
    {
        ArgumentNullException.ThrowIfNull(marketingEvent);
        var payloadType = marketingEvent.GetType();
        var type = EventCatalog.V1.Single(descriptor => descriptor.PayloadType == payloadType).Type;
        return new(agent, type, JsonSerializer.Serialize(marketingEvent, payloadType, MarketingJsonContext.Default));
    }
}

/// <summary>Helpers shared by all targets.</summary>
public static class MarketingTargetExtensions
{
    /// <summary>How long one read of a campaign may take before it's given up, and read again.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Polls the campaign until <paramref name="condition"/> holds, or fails after <paramref name="timeout"/>. A read that fails,
    /// or takes longer than <see cref="ReadTimeout"/>, as while the target recovers from a fault, is read again.
    /// </summary>
    public static async Task<CampaignView> WaitForCampaignAsync(
        this IMarketingTarget target,
        string campaignId,
        Func<CampaignView, bool> condition,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(condition);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        CampaignView? last = null;
        Exception? failure = null;
        try
        {
            while (true)
            {
                using (var read = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                {
                    read.CancelAfter(ReadTimeout);
                    try
                    {
                        last = await target.GetCampaignAsync(campaignId, read.Token);
                        failure = null;
                        if (last is not null && condition(last))
                        {
                            return last;
                        }
                    }
                    catch (Exception exception) when (!deadline.IsCancellationRequested)
                    {
                        failure = exception;
                    }
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Campaign '{campaignId}' did not reach the expected state within {timeout}. Last view: {last}", failure);
        }
    }
}
