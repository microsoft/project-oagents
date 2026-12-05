using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Oagents.Hosting;
using Orleans.Durable.Jobs;

namespace Oagents.Runtime;

/// <summary>
/// What every agent and client in a process shares: the registered event types, subscriptions, ids, clock, retry policies
/// and metrics.
/// </summary>
internal sealed class AgentRuntime
{
    private readonly OagentsOptions _options;

    // The runtime's one clock, which stamps, schedules and measures, is durable time, Durable Jobs' clock: the inboxes that
    // receive its events judge them by that clock.
    public AgentRuntime(
        IOptions<OagentsOptions> options,
        IAgentIdResolver resolver,
        [FromKeyedServices(DurableJobTimeProviderNames.DurableJobs)] TimeProvider time,
        RoutingTables routing,
        OagentsInstruments instruments,
        IEnumerable<IStreamTransport> streams,
        IEnumerable<IJournalTap> taps,
        IEnumerable<IEphemeralTransport> ephemeral)
    {
        var value = options.Value;
        _options = value;
        try
        {
            ClientSource = $"{AgentId.SourceScheme}://{value.ClusterName}/client";
            _ = new AgentId("cluster", "check").ToSource(value.ClusterName);
        }
        catch (ArgumentException)
        {
            throw new OptionsValidationException(
                nameof(OagentsOptions),
                typeof(OagentsOptions),
                [$"OagentsOptions.ClusterName '{value.ClusterName}' isn't a DNS subdomain, such as 'prod' or 'oagents.eu-west'."]);
        }

        ClusterName = value.ClusterName;
        EventTypes = new EventTypeMap(value.EventTypes);
        Routing = routing;
        Resolver = resolver;
        Time = time;
        Instruments = instruments;
        Stream = streams.LastOrDefault();
        Taps = taps.Any();
        Ephemeral = ephemeral.LastOrDefault();
    }

    public string ClusterName { get; }

    /// <summary>The source of the events that a client creates from payloads: <c>oagents://{cluster}/client</c>.</summary>
    public string ClientSource { get; }

    public EventTypeMap EventTypes { get; }

    /// <summary>The process's routing table, which publishing reads, and calls no grain.</summary>
    public RoutingTables Routing { get; }

    public IAgentIdResolver Resolver { get; }

    public TimeProvider Time { get; }

    public OagentsInstruments Instruments { get; }

    /// <summary>The process's stream transport, which publishes stream topics' events, if it has one.</summary>
    public IStreamTransport? Stream { get; }

    /// <summary>Whether the agents' turns hand the events they commit to a journal tap.</summary>
    public bool Taps { get; }

    /// <summary>The process's ephemeral transport, which carries ephemeral topics' events, if it has one.</summary>
    public IEphemeralTransport? Ephemeral { get; }

    /// <summary>The policy for an agent type's handler of an event type.</summary>
    public RetryPolicy RetryPolicyFor(string agentType, string eventType) => _options.RetryPolicyFor(agentType, eventType);

    /// <summary>How agents keep ordered topics in order.</summary>
    public OrderingPolicy Ordering => _options.Ordering;

    /// <summary>Whether an event type's events are ordered.</summary>
    public bool IsOrdered(string eventType) => _options.IsOrdered(eventType);

    /// <summary>Whether an event type's events are published through a stream.</summary>
    public bool IsStream(string eventType) => _options.IsStream(eventType);

    /// <summary>Whether an event type's events are published best effort, through the ephemeral transport.</summary>
    public bool IsEphemeral(string eventType) => _options.IsEphemeral(eventType);

    /// <summary>Puts a payload in an envelope: a new id, the payload type's event type, the time now, and JSON data.</summary>
    public AgentEvent CreateEvent<T>(T payload, string source, string? subject)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(payload);
        var eventType = EventTypes.Get<T>();
        var now = Time.GetUtcNow();
        return AgentEvent.Create(Guid.CreateVersion7(now).ToString(), eventType.Name, source, payload, eventType.JsonTypeInfo) with
        {
            Time = now,
            Subject = subject,
        };
    }
}
