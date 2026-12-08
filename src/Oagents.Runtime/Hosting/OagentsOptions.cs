using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Oagents.Runtime;

namespace Oagents.Hosting;

/// <summary>
/// How the Oagents runtime is set up: the cluster's name, the event types, subscriptions, ordered, stream and ephemeral topics
/// that code declares, the agents' state and schedules, how failed handlers are retried, and the policies that govern what
/// agents and clients do.
/// </summary>
/// <remarks>
/// <para>Silos and clients share the event types and subscriptions, so configure them the same way in both.</para>
/// <para>
/// Event types and subscriptions declared with attributes, <see cref="EventTypeAttribute"/> and
/// <see cref="SubscribeAttribute"/>, come from the Oagents source generator, in each assembly that references the runtime.
/// The runtime adds them for every assembly with agents that Orleans finds, after the configuration in code, and refuses an
/// assembly with agents that the generator didn't build, whose attributes would otherwise be lost;
/// <see cref="AddAssembly(Assembly)"/> adds another's.
/// </para>
/// </remarks>
public sealed class OagentsOptions
{
    private readonly List<EventType> _eventTypes = [];
    private readonly List<Subscription> _subscriptions = [];
    private readonly Dictionary<(string AgentType, string? EventType), RetryPolicy> _retryPolicies = [];
    private readonly HashSet<string> _orderedTopics = new(StringComparer.Ordinal);
    private readonly HashSet<string> _streamTopics = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ephemeralTopics = new(StringComparer.Ordinal);
    private readonly HashSet<Type> _registrations = [];
    private readonly List<RequestType> _requestTypes = [];
    private readonly List<Upcaster> _upcasters = [];
    private readonly HashSet<(string AgentType, string RequestType)> _interleaved = [];
    private readonly List<StateDeclaration> _states = [];
    private readonly List<ScheduleDeclaration> _schedules = [];
    private readonly List<AgentPolicy> _policies = [];
    private RetryPolicy _retryPolicy = RetryPolicy.Default;
    private OrderingPolicy _ordering = OrderingPolicy.Default;

    /// <summary>
    /// Gets or sets the cluster's name, in the source of every event its agents publish: <c>oagents://{cluster}/{type}/{key}</c>.
    /// A DNS subdomain, such as <c>prod</c> or <c>oagents.eu-west</c>: by default, the configuration's
    /// <c>Oagents:ClusterName</c>, which an Aspire AppHost sets, or <c>local</c>.
    /// </summary>
    public string ClusterName { get; set; } = "local";

    internal IReadOnlyList<EventType> EventTypes => _eventTypes;

    internal IReadOnlyList<Subscription> Subscriptions => _subscriptions;

    internal IReadOnlyList<RequestType> RequestTypes => _requestTypes;

    internal IReadOnlyList<Upcaster> Upcasters => _upcasters;

    internal IReadOnlyList<StateDeclaration> States => _states;

    internal IReadOnlyList<ScheduleDeclaration> Schedules => _schedules;

    internal IReadOnlyList<AgentPolicy> Policies => _policies;

    /// <summary>
    /// Gets or sets how the runtime retries an event whose handler throws, unless a policy is set for the agent type or the
    /// handler: <see cref="RetryPolicy.Default"/> by default.
    /// </summary>
    public RetryPolicy RetryPolicy
    {
        get => _retryPolicy;
        set => _retryPolicy = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Gets or sets how agents keep the events of ordered topics in order: how long they wait for a missing event, and how
    /// many later ones they hold meanwhile. <see cref="OrderingPolicy.Default"/> by default.
    /// </summary>
    public OrderingPolicy Ordering
    {
        get => _ordering;
        set => _ordering = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Registers a payload type with its event type name, so that agents and clients can send it and handle it.</summary>
    /// <typeparam name="TEvent">The payload type.</typeparam>
    /// <param name="eventType">
    /// The event type name: reverse DNS, a dot-separated name ending in a past-tense verb, and the major version, such as
    /// <c>com.contoso.orders.placed.v1</c> (ADR-0020).
    /// </param>
    /// <param name="jsonTypeInfo">The payload's JSON contract, such as from a source-generated JSON context.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="eventType"/> isn't an event type name.</exception>
    /// <remarks>
    /// <para>
    /// A name has one payload type, and a payload type one name. A payload type registered again keeps the JSON contract it
    /// was first registered with, so one registered in code keeps its own when an assembly's registrations name it too.
    /// </para>
    /// <para>
    /// The event type's JSON Schema is generated from the contract, so the contract must be one that a schema describes: one
    /// that preserves references isn't. Events created from the payload carry the schema's id (<see cref="IEventTypes"/>).
    /// </para>
    /// </remarks>
    public OagentsOptions AddEventType<TEvent>(string eventType, JsonTypeInfo<TEvent> jsonTypeInfo)
        where TEvent : notnull
    {
        CheckEventType(eventType);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        if (typeof(TEvent) == typeof(AgentEvent))
        {
            throw new ArgumentException("An AgentEvent is an envelope, not a payload.", nameof(TEvent));
        }

        _eventTypes.Add(new EventType<TEvent>(eventType, jsonTypeInfo));
        return this;
    }

    /// <summary>
    /// Registers a request type: a payload type, registered with an event type name, whose requests agents answer with a
    /// <typeparamref name="TResponse"/>, through <see cref="IHandleRequest{TRequest, TResponse}"/>.
    /// </summary>
    /// <typeparam name="TRequest">The request's payload type, which <see cref="AddEventType{TEvent}"/> or its <see cref="EventTypeAttribute"/> names.</typeparam>
    /// <typeparam name="TResponse">The response's type.</typeparam>
    /// <param name="responseJsonTypeInfo">The response's JSON contract, such as from a source-generated JSON context.</param>
    /// <returns>These options.</returns>
    /// <remarks>
    /// <para>
    /// The Oagents source generator registers the request types that an assembly's agents answer, with the JSON contract of
    /// the context that lists the response in its own assembly, or else in the request's. A request type has one response
    /// type; registered again, it keeps its first registration, so one registered in code keeps its own contract.
    /// </para>
    /// <para>
    /// A request type is for asks only: publishing or sending its payload throws, and it can't be a topic, ordered, a stream
    /// topic or ephemeral. The runtime checks it, and that the payload type has an event type name, when it starts.
    /// </para>
    /// </remarks>
    public OagentsOptions AddRequestType<TRequest, TResponse>(JsonTypeInfo<TResponse> responseJsonTypeInfo)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(responseJsonTypeInfo);
        if (typeof(TRequest) == typeof(AgentEvent))
        {
            throw new ArgumentException("An AgentEvent is an envelope, not a request.", nameof(TRequest));
        }

        _requestTypes.Add(new RequestType<TRequest, TResponse>(responseJsonTypeInfo));
        return this;
    }

    /// <summary>
    /// Registers an upcaster, which makes an event type's payload into the next version's: an agent that handles the next
    /// version, and not this one, takes this one's events too, upcast.
    /// </summary>
    /// <typeparam name="TPrevious">The earlier version's payload type, which an event type name names.</typeparam>
    /// <typeparam name="TNext">The next version's payload type, which an event type name names.</typeparam>
    /// <param name="upcast">Makes a payload of the earlier version into one of the next: a pure function.</param>
    /// <returns>These options.</returns>
    /// <remarks>
    /// <para>
    /// The Oagents source generator registers an upcaster for a payload type that implements
    /// <see cref="IUpcastFrom{TPrevious, TSelf}"/>, in the assemblies of the agents that handle it, with the earlier version's
    /// event type; this registers one in code, in the silos whose agents handle the next version. Both payload types need
    /// event type names, and neither can be a request type.
    /// </para>
    /// <para>
    /// Versions form a chain: an event type upcasts to one other at most, and a chain ends. An event goes up the chain to the
    /// first version that its agent handles, unless the agent handles its own. Registered again, an event type keeps its first
    /// upcaster. An exception from the upcaster dead-letters the event at once, as an unreadable payload is. The runtime checks
    /// the upcasters when it starts.
    /// </para>
    /// </remarks>
    public OagentsOptions AddUpcaster<TPrevious, TNext>(Func<TPrevious, TNext> upcast)
        where TPrevious : notnull
        where TNext : notnull
    {
        ArgumentNullException.ThrowIfNull(upcast);
        if (typeof(TPrevious) == typeof(AgentEvent) || typeof(TNext) == typeof(AgentEvent))
        {
            throw new ArgumentException("An AgentEvent is an envelope, not a payload: an upcaster takes and makes payloads.");
        }

        _upcasters.Add(new Upcaster<TPrevious, TNext>(upcast));
        return this;
    }

    /// <summary>
    /// Lets an agent type answer requests of a type while it handles an event, rather than waiting for its turn: for a
    /// read-only query that must answer while a handler awaits, such as an AI agent's status during a model call.
    /// </summary>
    /// <param name="agentType">The agent type.</param>
    /// <param name="requestType">The request type's event type name.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="agentType"/> or <paramref name="requestType"/> isn't valid.</exception>
    /// <remarks>
    /// <see cref="InterleaveAttribute"/> on a request handler registers this through the source generator. An interleaved
    /// request reads the state as it finds it: its last turn's, since handlers change state after their asynchronous work,
    /// unless a handler changes it before an await. So a request handler that reads, awaits, and reads again can see two
    /// turns' state: read everything before the first await.
    /// </remarks>
    public OagentsOptions InterleaveRequests(string agentType, string requestType)
    {
        CheckAgentType(agentType);
        CheckEventType(requestType);
        _interleaved.Add((agentType, requestType));
        return this;
    }

    /// <summary>
    /// Registers a piece of an agent type's state, as the agent class declares it with <see cref="AgentState"/>, so that the
    /// silos' <see cref="IAgentStates"/> have its JSON Schema, which a test checks against its recorded revisions.
    /// </summary>
    /// <param name="agentType">The agent type.</param>
    /// <param name="name">The state's name in the journal.</param>
    /// <param name="kind">The kind of state: a value, or a durable collection.</param>
    /// <param name="valueType">The type that the state holds: a value's, a collection's items', or a dictionary's values'.</param>
    /// <param name="keyType">A dictionary's keys' type; <see langword="null"/> for any other kind of state.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="agentType"/> isn't an agent type; <paramref name="name"/> is empty or reserved; or the types don't fit the
    /// kind of state: a dictionary takes a key type, and the others none.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The Oagents source generator registers the state that an agent class declares, with a constant name, in its own
    /// members, or its base classes' in its assembly: so register here only what it can't see, such as state that a helper
    /// declares for the agent. The runtime warns, once, of an agent's state that isn't registered as the agent declares it.
    /// </para>
    /// <para>
    /// A name of an agent type's has one kind of state, with one type: registered again alike, it's registered once, and
    /// otherwise the runtime refuses it as it starts.
    /// </para>
    /// </remarks>
    public OagentsOptions AddState(string agentType, string name, StateKind kind, Type valueType, Type? keyType = null)
    {
        CheckAgentType(agentType);
        AgentState.CheckName(name);
        ArgumentNullException.ThrowIfNull(valueType);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "A state is a value, a dictionary, a list, a queue, a set or a log.");
        }

        if ((kind == StateKind.Dictionary) != (keyType is not null))
        {
            throw new ArgumentException(
                kind == StateKind.Dictionary ? $"State '{name}' is a dictionary, which takes the type of its keys." : $"State '{name}' is a {StateKinds.Name(kind)}, which has no keys: only a dictionary takes a key type.",
                nameof(keyType));
        }

        foreach (var (type, parameter) in (ReadOnlySpan<(Type?, string)>)[(valueType, nameof(valueType)), (keyType, nameof(keyType))])
        {
            if (type is { ContainsGenericParameters: true } or { IsByRef: true } or { IsPointer: true })
            {
                throw new ArgumentException($"State '{name}' holds {type}, which no journal holds: a state holds a closed type, such as List<string>.", parameter);
            }
        }

        _states.Add(new StateDeclaration(agentType, name, kind, keyType, valueType));
        return this;
    }

    /// <summary>
    /// Declares a schedule that every agent of a type keeps, as <see cref="ScheduleAttribute"/> on its class does: a cron
    /// schedule, which each agent of the type sets as it activates.
    /// </summary>
    /// <param name="agentType">The agent type.</param>
    /// <param name="name">
    /// The schedule's name, unique in each agent: at most 256 characters, none of them control characters, and no surrogate
    /// without its pair.
    /// </param>
    /// <param name="cron">
    /// The cron expression: five fields, from the minute to the day of the week, such as <c>0 9 * * MON-FRI</c>; six, with the
    /// second first; or a macro, such as <c>@daily</c>. <c>H</c> in a field stands for a value of the field's own for each
    /// agent, the same every time.
    /// </param>
    /// <param name="timeZone">
    /// The time zone of the expression's local times, by its IANA id, such as <c>Europe/Amsterdam</c>, or
    /// <see langword="null"/> for UTC.
    /// </param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="agentType"/> isn't an agent type, <paramref name="name"/> isn't a schedule's name, or
    /// <paramref name="cron"/> isn't a cron expression, or never occurs.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The Oagents source generator registers the schedules that agent classes declare with <see cref="ScheduleAttribute"/>:
    /// so declare here only those of an agent type whose class the generator doesn't build. The agent type's class handles
    /// their occurrences, <see cref="ScheduleTriggered"/>, or its agents don't activate.
    /// </para>
    /// <para>
    /// A name of an agent type's has one schedule: declared again alike, it's declared once, and otherwise the runtime refuses
    /// it as it starts. A silo that doesn't know the time zone doesn't start, since its agents couldn't work out the schedule's
    /// occurrences; a client doesn't check.
    /// </para>
    /// </remarks>
    public OagentsOptions AddSchedule(string agentType, string name, string cron, string? timeZone = null)
    {
        CheckAgentType(agentType);
        AgentSchedules.CheckName(name);
        CronSchedule.Check(cron);
        if (timeZone is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(timeZone);
        }

        _schedules.Add(new ScheduleDeclaration(agentType, name, cron, timeZone));
        return this;
    }

    /// <summary>
    /// Subscribes an agent type to an event type: each event of that type that is published goes to the agent of that type
    /// whose key is the event's subject (<see cref="Subscription.ForType"/>).
    /// </summary>
    /// <param name="eventType">The event type name.</param>
    /// <param name="agentType">The agent type.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="eventType"/> or <paramref name="agentType"/> isn't valid.</exception>
    public OagentsOptions Subscribe(string eventType, string agentType) => Subscribe(Subscription.ForType(eventType, agentType));

    /// <summary>Declares a subscription in code: every process routes with it, alongside the registry's.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <returns>These options.</returns>
    public OagentsOptions Subscribe(Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        _subscriptions.Add(subscription);
        return this;
    }

    /// <summary>
    /// Orders an event type's events: each agent handles the events of ordered topics that one agent publishes or sends it in
    /// the order the sender staged them (ADR-0015).
    /// </summary>
    /// <param name="eventType">The event type name.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="eventType"/> isn't an event type name.</exception>
    /// <exception cref="InvalidOperationException">The event type is a stream or ephemeral topic.</exception>
    /// <remarks>
    /// <para>
    /// Topics are unordered by default: durable messaging delivers events in any order, so handlers that don't need an order
    /// shouldn't pay for one. An ordered topic costs a receiver that gets an event early a second journal write for it, and
    /// holds each sender's later events back while an earlier one waits for a retry (<see cref="Ordering"/>).
    /// </para>
    /// <para>
    /// An agent's events of all ordered topics for one receiver share a sequence, so they keep their order across topics. The
    /// order is the sender's: events from different senders, from clients, events an agent sends itself, and events with a
    /// <see cref="AgentEvent.DeliverAt"/>, which are handled at their time, aren't ordered. Each agent keeps its place in each
    /// sequence it sends or receives, for as long as its state.
    /// </para>
    /// <para>
    /// Send each event of an ordered topic once. The same event sent again, once its receiver has it, takes the next number,
    /// which the receiver's inbox drops as a repeated delivery: the receiver then waits for that number until its gap times
    /// out, and records it as missing.
    /// </para>
    /// </remarks>
    public OagentsOptions AddOrderedTopic(string eventType)
    {
        CheckEventType(eventType);
        if (_streamTopics.Contains(eventType))
        {
            throw new InvalidOperationException($"'{eventType}' is a stream topic, which a stream delivers in any order: a topic is ordered or a stream topic, not both.");
        }

        if (_ephemeralTopics.Contains(eventType))
        {
            throw new InvalidOperationException($"'{eventType}' is an ephemeral topic, whose events go best effort, in any order: a topic is ordered or ephemeral, not both.");
        }

        _orderedTopics.Add(eventType);
        return this;
    }

    /// <summary>
    /// Publishes an event type's events through a stream, such as NATS JetStream's, which delivers them to the topic's
    /// subscribers, rather than from the publisher's outbox to each subscriber's inbox.
    /// </summary>
    /// <param name="eventType">The event type name.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="eventType"/> isn't an event type name.</exception>
    /// <exception cref="InvalidOperationException">The event type is an ordered or ephemeral topic.</exception>
    /// <remarks>
    /// <para>
    /// A stream suits topics with many events, or with producers and consumers outside the cluster: external systems publish
    /// to the stream, and the stream keeps the events for others to read. Silos and clients need a stream transport, such as
    /// <c>AddNatsStreams</c> from <c>Oagents.Streams.Nats</c>.
    /// </para>
    /// <para>
    /// A client's publish returns once the stream has the event, and fails if the stream refuses it. An agent's publish
    /// commits with its turn, as any event it sends does: its outbox hands the event to the stream, and tries again until the
    /// stream has it, or dead-letters it, as undelivered, once its outbox gives up. The stream's consumer then hands each event
    /// to one of the silos' dispatchers, which sends it to each of the topic's subscribers then, through its own outbox: every
    /// subscriber gets it once, as from any publisher. Its events aren't ordered.
    /// </para>
    /// </remarks>
    public OagentsOptions AddStreamTopic(string eventType)
    {
        CheckEventType(eventType);
        if (_orderedTopics.Contains(eventType))
        {
            throw new InvalidOperationException($"'{eventType}' is an ordered topic, which a stream would deliver in any order: a topic is ordered or a stream topic, not both.");
        }

        if (_ephemeralTopics.Contains(eventType))
        {
            throw new InvalidOperationException($"'{eventType}' is an ephemeral topic, whose events go best effort, rather than through a stream: a topic is a stream topic or ephemeral, not both.");
        }

        _streamTopics.Add(eventType);
        return this;
    }

    /// <summary>
    /// Publishes an event type's events best effort, for whoever listens then, such as a UI: through an ephemeral transport,
    /// rather than durably.
    /// </summary>
    /// <param name="eventType">The event type name.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="eventType"/> isn't an event type name.</exception>
    /// <exception cref="InvalidOperationException">The event type is an ordered or stream topic.</exception>
    /// <remarks>
    /// <para>
    /// An ephemeral topic suits notifications that matter only while someone listens: progress, status, telemetry-like
    /// signals. Silos and clients need an ephemeral transport, such as core NATS with <c>AddNatsEphemeralTopics</c> from
    /// <c>Oagents.Streams.Nats</c>.
    /// </para>
    /// <para>
    /// An agent's event of the topic isn't journaled: it goes out once the journal write of the turn that published it is
    /// durable, so a turn that fails publishes none, and a handler's events show only when it returns. A client's publish
    /// returns once the transport has taken the event. The transport then carries it to the processes that watch the topic
    /// (<see cref="IAgentClient.WatchAsync"/>), and makes one attempt to deliver it to each subscriber's inbox: an inbox that
    /// accepts it handles it as any event, retries included. Nothing keeps it or tries it again otherwise, so it's lost while
    /// the transport, a silo or a receiver is away or full. Its events aren't ordered, nor scheduled
    /// (<see cref="AgentEvent.DeliverAt"/>), and the journal tap doesn't have them.
    /// </para>
    /// </remarks>
    public OagentsOptions AddEphemeralTopic(string eventType)
    {
        CheckEventType(eventType);
        if (_orderedTopics.Contains(eventType))
        {
            throw new InvalidOperationException($"'{eventType}' is an ordered topic, whose events would go best effort, in any order: a topic is ordered or ephemeral, not both.");
        }

        if (_streamTopics.Contains(eventType))
        {
            throw new InvalidOperationException($"'{eventType}' is a stream topic, whose events would go best effort, rather than through a stream: a topic is a stream topic or ephemeral, not both.");
        }

        _ephemeralTopics.Add(eventType);
        return this;
    }

    /// <summary>
    /// Adds a policy, a rule in CEL that the operations it applies to must meet: who may publish, send, ask, receive or
    /// subscribe what (ADR-0012). <see cref="AgentPolicy.TenantIsolation"/> keeps agents' events within their tenants.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <returns>These options.</returns>
    /// <exception cref="InvalidOperationException">Another policy has the name: the same policy added again is added once.</exception>
    /// <remarks>
    /// <para>
    /// A process enforces its own policies on what its agents and clients publish, send and ask, as they do, and on what its
    /// agents receive, before their handlers: so silos, which every event and request reaches before its handler, enforce
    /// them all, and clients check theirs before they send. Configure them the same way in both. Interceptors
    /// (<see cref="IAgentInterceptor"/>) run before the policies on what goes out, and after them on what comes in.
    /// </para>
    /// <para>
    /// A rule that reads <c>data</c> is compiled, as the process starts, for each registered event type in the policy's scope
    /// (<see cref="AgentPolicy.EventTypes"/>), with the data typed by the type's JSON Schema: the process doesn't start if it
    /// doesn't compile for one.
    /// </para>
    /// </remarks>
    public OagentsOptions AddPolicy(AgentPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (_policies.Find(added => added.Name == policy.Name) is { } added)
        {
            return ReferenceEquals(added, policy)
                ? this
                : throw new InvalidOperationException($"A policy named '{policy.Name}' is added already: a policy's name, which denials and metrics give, names one policy.");
        }

        _policies.Add(policy);
        return this;
    }

    /// <summary>Sets how the runtime retries the events of every handler of an agent type.</summary>
    /// <param name="agentType">The agent type.</param>
    /// <param name="policy">The policy.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="agentType"/> isn't an agent type.</exception>
    public OagentsOptions SetRetryPolicy(string agentType, RetryPolicy policy) => SetRetryPolicyFor(agentType, null, policy);

    /// <summary>Sets how the runtime retries the events of one handler: an agent type's handler of an event type.</summary>
    /// <param name="agentType">The agent type.</param>
    /// <param name="eventType">The event type name.</param>
    /// <param name="policy">The policy, which comes before the agent type's.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="agentType"/> or <paramref name="eventType"/> isn't valid.</exception>
    /// <remarks>The handler's policy applies to the events of earlier versions that it handles too, upcast.</remarks>
    public OagentsOptions SetRetryPolicy(string agentType, string eventType, RetryPolicy policy)
    {
        CheckEventType(eventType);
        return SetRetryPolicyFor(agentType, eventType, policy);
    }

    /// <summary>
    /// Adds the event types and subscriptions that an assembly declares with attributes, which the Oagents source generator
    /// registers: the payload types that <see cref="EventTypeAttribute"/> names, among those the assembly declares and those
    /// its agents handle, and its agents' <see cref="SubscribeAttribute"/>s.
    /// </summary>
    /// <param name="assembly">The assembly.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException">
    /// The assembly has no registrations: it doesn't reference the Oagents runtime, or the generator didn't build it.
    /// </exception>
    /// <remarks>
    /// The runtime adds the registrations of every assembly with agents that Orleans finds, so this is for others, such as an
    /// assembly that declares event types but no agents. Adding an assembly again adds nothing.
    /// </remarks>
    public OagentsOptions AddAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (!TryAddAssembly(assembly))
        {
            throw new ArgumentException(
                $"Assembly '{assembly.GetName().Name}' has no Oagents registrations: it doesn't reference the Oagents runtime, or the Oagents source generator, which the runtime's package carries as an analyzer, didn't build it.",
                nameof(assembly));
        }

        return this;
    }

    /// <summary>
    /// Builds the event-type registry of the event types that these options register so far, with their JSON Schemas, as a
    /// silo or client builds it: for tools and tests that read the schemas without a host, such as a test that checks them
    /// against those recorded before.
    /// </summary>
    /// <returns>The event types, with their schemas.</returns>
    /// <exception cref="InvalidOperationException">
    /// The registrations conflict, as a silo or client would find: a name with two payload types, a payload type with two
    /// names, a request type or an upcaster that isn't valid; or an event type's JSON contract can't be described by a JSON
    /// Schema.
    /// </exception>
    /// <remarks>
    /// A silo or client adds the registrations of its agents' assemblies after its configuration, so in a host, take its
    /// <see cref="IEventTypes"/> from its services instead. Here, add the assemblies whose registrations to include with
    /// <see cref="AddAssembly(Assembly)"/>.
    /// </remarks>
    public IEventTypes BuildEventTypes()
    {
        var eventTypes = new EventTypeMap(_eventTypes);
        var requestTypes = new RequestTypeMap(_requestTypes, eventTypes, TopicOf);
        _ = new UpcasterMap(_upcasters, eventTypes, requestTypes);
        return new EventTypeRegistry(eventTypes, requestTypes);
    }

    /// <summary>
    /// Builds the registry of the agents' state that these options register so far, with JSON Schemas from the JSON
    /// contracts that the silos' JSON journal writes it with: for tools and tests that read the schemas without a host, such
    /// as a test that checks them against those recorded before.
    /// </summary>
    /// <param name="journalContracts">
    /// The JSON contracts of the agents' state, which the silos register with <c>UseJsonJournalFormat</c>, such as a
    /// source-generated JSON context. Oagents' own contracts follow them, as they do in a silo's journal, for the types that
    /// they have, such as <see cref="string"/> and <see cref="int"/>.
    /// </param>
    /// <returns>The agents' state, with its schemas, which are generated when they're first read.</returns>
    /// <exception cref="InvalidOperationException">A name of an agent type's is registered with two kinds or types of state.</exception>
    /// <remarks>
    /// A silo adds the registrations of its agents' assemblies after its configuration, and its journal's contracts, so in a
    /// silo, take its <see cref="IAgentStates"/> from its services instead. Here, add the assemblies whose registrations to
    /// include with <see cref="AddAssembly(Assembly)"/>.
    /// </remarks>
    public IAgentStates BuildAgentStates(IJsonTypeInfoResolver journalContracts)
    {
        ArgumentNullException.ThrowIfNull(journalContracts);
        var contracts = new JsonSerializerOptions { TypeInfoResolver = JsonTypeInfoResolver.Combine(journalContracts, OagentsJournalJsonContext.Default) };
        return new AgentStateRegistry(new StateDeclarationMap(_states).All, AgentStateRegistry.ContractsOf(contracts));
    }

    /// <summary>
    /// Adds the registrations of the assemblies of the agent classes among Orleans' grain classes, in the order of their
    /// names, so that every process adds them alike.
    /// </summary>
    /// <exception cref="InvalidOperationException">An assembly with agents has no registrations: the generator didn't build it.</exception>
    internal void AddAgentAssemblies(IEnumerable<Type> grainClasses)
    {
        // The runtime's own agents, such as the streams' dispatcher, declare nothing with attributes.
        foreach (var assembly in grainClasses
            .Where(type => type.IsAssignableTo(typeof(Agent)) && type.Assembly != typeof(Agent).Assembly)
            .Select(type => type.Assembly)
            .Distinct()
            .OrderBy(assembly => assembly.FullName, StringComparer.Ordinal))
        {
            if (!TryAddAssembly(assembly))
            {
                throw new InvalidOperationException(
                    $"Assembly '{assembly.GetName().Name}' has agents, but no Oagents registrations: the Oagents source generator, which the Oagents.Runtime package carries as an analyzer, didn't build it, so the event types and subscriptions it declares with attributes would be lost. Reference the Oagents.Runtime package from its project, or the generator as an analyzer.");
            }
        }
    }

    /// <summary>Adds an assembly's registrations, once, if it has any.</summary>
    internal bool TryAddAssembly(Assembly assembly)
    {
        if (assembly.GetCustomAttribute<OagentsRegistrationsAttribute>() is not { } registrations)
        {
            return false;
        }

        if (_registrations.Add(registrations.Type))
        {
            ((IOagentsRegistrations)Activator.CreateInstance(registrations.Type)!).Register(this);
        }

        return true;
    }

    /// <summary>Whether an event type's events are ordered.</summary>
    internal bool IsOrdered(string eventType) => _orderedTopics.Contains(eventType);

    /// <summary>Whether an event type's events are published through a stream.</summary>
    internal bool IsStream(string eventType) => _streamTopics.Contains(eventType);

    /// <summary>Whether an event type's events are published best effort, through an ephemeral transport.</summary>
    internal bool IsEphemeral(string eventType) => _ephemeralTopics.Contains(eventType);

    /// <summary>Whether an agent type answers requests of a type while it handles an event.</summary>
    internal bool Interleaves(string agentType, string requestType) => _interleaved.Contains((agentType, requestType));

    /// <summary>What kind of topic an event type is, if it's ordered, a stream topic or ephemeral: "an ordered", "a stream", "an ephemeral".</summary>
    internal string? TopicOf(string eventType) =>
        IsOrdered(eventType) ? "an ordered" : IsStream(eventType) ? "a stream" : IsEphemeral(eventType) ? "an ephemeral" : null;

    /// <summary>The policy for an agent type's handler of an event type: the handler's, the agent type's, or the default.</summary>
    internal RetryPolicy RetryPolicyFor(string agentType, string eventType) =>
        _retryPolicies.GetValueOrDefault((agentType, eventType)) ?? _retryPolicies.GetValueOrDefault((agentType, null)) ?? _retryPolicy;

    private OagentsOptions SetRetryPolicyFor(string agentType, string? eventType, RetryPolicy policy)
    {
        CheckAgentType(agentType);
        ArgumentNullException.ThrowIfNull(policy);
        _retryPolicies[(agentType, eventType)] = policy;
        return this;
    }

    private static void CheckAgentType(string agentType)
    {
        if (!AgentId.IsValidType(agentType))
        {
            throw new ArgumentException($"'{agentType}' isn't an agent type: a DNS subdomain, such as 'billing' or 'marketing.writer'.", nameof(agentType));
        }
    }

    private static void CheckEventType(string eventType)
    {
        if (!EventTypeName.IsValid(eventType))
        {
            throw new ArgumentException(
                $"'{eventType}' isn't an event type name: use reverse DNS, a name ending in a past-tense verb, and the major version, such as 'com.contoso.orders.placed.v1'.",
                nameof(eventType));
        }
    }
}
