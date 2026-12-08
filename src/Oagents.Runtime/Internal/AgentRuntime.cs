using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Oagents.Hosting;
using Orleans.Durable.Jobs;

namespace Oagents.Runtime;

/// <summary>
/// What every agent and client in a process shares: the registered event types, subscriptions, ids, clock, retry policies,
/// interceptors and policies, and metrics.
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
        IEnumerable<IEphemeralTransport> ephemeral,
        IServiceProvider services,
        ILoggerFactory loggers)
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
        Requests = new RequestTypeMap(value.RequestTypes, EventTypes, value.TopicOf);
        Upcasters = new UpcasterMap(value.Upcasters, EventTypes, Requests);
        States = new StateDeclarationMap(value.States);
        Schedules = new ScheduleDeclarationMap(value.Schedules);
        Registry = new EventTypeRegistry(EventTypes, Requests);
        Routing = routing;
        Resolver = resolver;
        Time = time;
        Instruments = instruments;
        Stream = streams.LastOrDefault();
        Taps = taps.Any();
        Ephemeral = ephemeral.LastOrDefault();
        Interception = new Interceptions(new AgentPolicies(value.Policies, EventTypes), services, instruments, loggers.CreateLogger("Oagents.Interceptions"));
    }

    public string ClusterName { get; }

    /// <summary>The source of the events that a client creates from payloads: <c>oagents://{cluster}/client</c>.</summary>
    public string ClientSource { get; }

    public EventTypeMap EventTypes { get; }

    /// <summary>The registered event types with their JSON Schemas: the event-type registry.</summary>
    public EventTypeRegistry Registry { get; }

    /// <summary>The registered request types, which agents ask, and answer.</summary>
    public RequestTypeMap Requests { get; }

    /// <summary>The registered upcasters, which take events of earlier versions to agents that handle later ones.</summary>
    public UpcasterMap Upcasters { get; }

    /// <summary>The registered pieces of agent types' state, whose schemas a silo's <see cref="IAgentStates"/> has.</summary>
    public StateDeclarationMap States { get; }

    /// <summary>The schedules that agent types declare, which every agent of the type keeps.</summary>
    public ScheduleDeclarationMap Schedules { get; }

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

    /// <summary>The process's interceptors and policies, which see what its agents and clients do.</summary>
    public Interceptions Interception { get; }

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

    /// <summary>Whether an agent type answers requests of a type while it handles an event.</summary>
    public bool Interleaves(string agentType, string requestType) => _options.Interleaves(agentType, requestType);

    /// <summary>Why an event can't be published nor sent, if its type is a request type, which agents ask; or <see langword="null"/>.</summary>
    public string? RequestError(AgentEvent @event) =>
        Requests.IsRequest(@event.Type)
            ? $"Event '{@event.Id}' from '{@event.Source}' is of request type '{@event.Type}', which agents ask with AskAsync, never publish nor send: publish an event of a type of its own."
            : null;

    /// <summary>
    /// Puts a payload in an envelope: a new id, the payload type's event type, the time now, JSON data, and the id of the
    /// event type's schema.
    /// </summary>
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
            DataSchema = eventType.Schema.Id,
        };
    }
}
