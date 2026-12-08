using Oagents.Chaos.Hosting;
using Orleans.Durable.Journaling;

namespace Oagents.Chaos.Agents;

/// <summary>
/// Numbers events. For each number up to what it's asked, it makes one event, which it sends to every sink of its run and
/// publishes on its topic, whose subject is its key, for its ledger. The events, the number and its tally of the requests
/// commit in the journal write of the turn that handles the request, so the source numbers each event once, whatever
/// happens to the silo that hosts it, and its outbox delivers each event to every receiver, from whichever silo hosts the
/// source then.
/// </summary>
[Agent(ChaosAgents.Source)]
public sealed class SourceAgent(AgentContext context, ChaosSettings settings)
    : Agent(context), IHandle<AdvanceRequested>, IHandleRequest<ProgressRequested, SourceProgress>
{
    private readonly IDurableValue<long> _sequence = context.State.GetOrAddValue<long>("sequence");
    private readonly IDurableValue<Tally?> _requests = context.State.GetOrAddValue<Tally?>("requests");

    public ValueTask HandleAsync(AdvanceRequested advance, EventContext context)
    {
        var data = new string('.', advance.DataBytes);
        var sinks = advance.Sinks.Select(static sink => new AgentId(ChaosAgents.Sink, sink)).ToArray();
        while (_sequence.Value < advance.UpTo)
        {
            var sentAt = Context.Time.GetUtcNow();
            var tick = new Ticked(Context.Id.Key, _sequence.Value + 1, sentAt, data);

            // One event, whose receivers each handle it once: the outbox journals it once, with a reference for each.
            var ticked = AgentEvent.Create(Guid.CreateVersion7(sentAt).ToString(), ChaosEventTypes.Ticked, Context.Source, tick, ChaosJsonContext.Default.Ticked) with
            {
                Subject = Context.Id.Key,
                Time = sentAt,
            };
            foreach (var sink in sinks)
            {
                context.Send(sink, ticked);
            }

            context.Publish(ticked);
            _sequence.Value = tick.Sequence;
        }

        _requests.Value = (_requests.Value ?? Tally.Empty).Add(advance.Request, latencyMilliseconds: 0);
        return ValueTask.CompletedTask;
    }

    public ValueTask<SourceProgress> HandleAsync(ProgressRequested request, AgentRequestContext context) =>
        new(new SourceProgress(_sequence.Value, _requests.Value ?? Tally.Empty, settings.PodName));
}

/// <summary>Tallies the events that the sources of its run send it, by source.</summary>
[Agent(ChaosAgents.Sink)]
public sealed class SinkAgent(AgentContext context, ChaosSettings settings)
    : Agent(context), IHandle<Ticked>, IHandleRequest<TalliesRequested, Tallies>
{
    private readonly IDurableDictionary<string, Tally> _tallies = context.State.GetOrAddDictionary<string, Tally>("tallies");

    public ValueTask HandleAsync(Ticked tick, EventContext context)
    {
        TallyBook.Apply(_tallies, tick, Context.Time.GetUtcNow());
        return ValueTask.CompletedTask;
    }

    public ValueTask<Tallies> HandleAsync(TalliesRequested request, AgentRequestContext context) => new(TallyBook.Read(_tallies, settings.PodName));
}

/// <summary>
/// Tallies the events published on a source's topic: the ledger whose key is the subject, the source's key, gets them
/// through its type's subscription, so it should tally that source's events alone.
/// </summary>
[Agent(ChaosAgents.Ledger)]
public sealed class LedgerAgent(AgentContext context, ChaosSettings settings)
    : Agent(context), IHandle<Ticked>, IHandleRequest<TalliesRequested, Tallies>
{
    private readonly IDurableDictionary<string, Tally> _tallies = context.State.GetOrAddDictionary<string, Tally>("tallies");

    [Subscribe]
    public ValueTask HandleAsync(Ticked tick, EventContext context)
    {
        TallyBook.Apply(_tallies, tick, Context.Time.GetUtcNow());
        return ValueTask.CompletedTask;
    }

    public ValueTask<Tallies> HandleAsync(TalliesRequested request, AgentRequestContext context) => new(TallyBook.Read(_tallies, settings.PodName));
}

internal static class TallyBook
{
    public static void Apply(IDurableDictionary<string, Tally> tallies, Ticked tick, DateTimeOffset appliedAt)
    {
        var latency = (appliedAt - tick.SentAt).TotalMilliseconds;
        tallies[tick.Source] = (tallies.TryGetValue(tick.Source, out var tally) ? tally : Tally.Empty).Add(tick.Sequence, latency);
    }

    public static Tallies Read(IDurableDictionary<string, Tally> tallies, string pod) => new(pod, new Dictionary<string, Tally>(tallies));
}
