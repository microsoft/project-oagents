using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Oagents.Runtime;

/// <summary>A payload type registered with its event type name: how to read, write and dispatch its events.</summary>
internal abstract class EventType(string name)
{
    public string Name { get; } = name;

    public abstract Type PayloadType { get; }

    /// <summary>Whether <paramref name="agent"/> has a handler for this payload type.</summary>
    public abstract bool CanHandle(object agent);

    /// <summary>Reads an event's payload.</summary>
    /// <exception cref="JsonException">The payload isn't this type's JSON.</exception>
    /// <exception cref="InvalidOperationException">The event has no JSON payload.</exception>
    public abstract object Decode(AgentEvent @event);

    public abstract ValueTask HandleAsync(object agent, object payload, EventContext context);
}

internal sealed class EventType<T>(string name, JsonTypeInfo<T> jsonTypeInfo) : EventType(name)
    where T : notnull
{
    public JsonTypeInfo<T> JsonTypeInfo { get; } = jsonTypeInfo;

    public override Type PayloadType => typeof(T);

    public override bool CanHandle(object agent) => agent is IHandle<T>;

    public override object Decode(AgentEvent @event) =>
        @event.GetData(JsonTypeInfo) ?? throw new JsonException($"The payload is null, and a {typeof(T).Name} can't be.");

    public override ValueTask HandleAsync(object agent, object payload, EventContext context) => ((IHandle<T>)agent).HandleAsync((T)payload, context);
}

/// <summary>The registered event types, by name and by payload type: one name for each type, and one type for each name.</summary>
internal sealed class EventTypeMap
{
    private readonly Dictionary<string, EventType> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, EventType> _byPayloadType = [];

    public EventTypeMap(IEnumerable<EventType> eventTypes)
    {
        foreach (var eventType in eventTypes)
        {
            if (_byName.TryGetValue(eventType.Name, out var named) && named.PayloadType != eventType.PayloadType)
            {
                throw new InvalidOperationException(
                    $"Event type '{eventType.Name}' is registered for {named.PayloadType} and for {eventType.PayloadType}: a name has one payload type.");
            }

            if (_byPayloadType.TryGetValue(eventType.PayloadType, out var typed) && typed.Name != eventType.Name)
            {
                throw new InvalidOperationException(
                    $"{eventType.PayloadType} is registered as event type '{typed.Name}' and as '{eventType.Name}': a payload type has one name.");
            }

            _byName[eventType.Name] = eventType;
            _byPayloadType[eventType.PayloadType] = eventType;
        }
    }

    public bool TryGet(string name, [NotNullWhen(true)] out EventType? eventType) => _byName.TryGetValue(name, out eventType);

    public EventType<T> Get<T>()
        where T : notnull
    {
        if (typeof(T) == typeof(AgentEvent))
        {
            throw new ArgumentException("An AgentEvent is an envelope, not a payload: use the overload that takes an AgentEvent.");
        }

        return _byPayloadType.TryGetValue(typeof(T), out var eventType)
            ? (EventType<T>)eventType
            : throw new InvalidOperationException(
                $"{typeof(T)} has no event type name: register it with OagentsOptions.AddEventType, such as AddEventType<{typeof(T).Name}>(\"com.contoso.orders.placed.v1\", MyJsonContext.Default.{typeof(T).Name}).");
    }
}

/// <summary>
/// Type subscriptions declared in code: an event type, to an agent type whose key is the event's subject. The subscription
/// registry (P1-05) adds the other kinds and subscriptions made at run time.
/// </summary>
internal sealed class SubscriptionTable(IEnumerable<(string EventType, string AgentType)> subscriptions)
{
    private readonly Dictionary<string, string[]> _agentTypes = subscriptions
        .Distinct()
        .GroupBy(subscription => subscription.EventType, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Select(subscription => subscription.AgentType).ToArray(), StringComparer.Ordinal);

    /// <summary>The agents that receive an event of <paramref name="eventType"/> published on <paramref name="subject"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="subject"/> can't be an agent's key.</exception>
    public IEnumerable<AgentId> Resolve(string eventType, string subject) =>
        _agentTypes.TryGetValue(eventType, out var agentTypes) ? agentTypes.Select(agentType => new AgentId(agentType, subject)) : [];
}
