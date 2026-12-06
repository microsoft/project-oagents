using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Oagents.Runtime;

/// <summary>A payload type registered with its event type name: how to read, write and dispatch its events.</summary>
internal abstract class EventType
{
    private readonly Lazy<SchemaDocument> _schema;

    protected EventType(string name)
    {
        Name = name;
        _schema = new(() => SchemaDocuments.Create(Name, Contract));
    }

    public string Name { get; }

    public abstract Type PayloadType { get; }

    /// <summary>The payload's JSON contract.</summary>
    public abstract JsonTypeInfo Contract { get; }

    /// <summary>The event type's JSON Schema, generated from its contract when it's first asked for.</summary>
    /// <exception cref="InvalidOperationException">The contract can't be described by a JSON Schema.</exception>
    public SchemaDocument Schema => _schema.Value;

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

    public override JsonTypeInfo Contract => JsonTypeInfo;

    public override bool CanHandle(object agent) => agent is IHandle<T>;

    public override object Decode(AgentEvent @event) =>
        @event.GetData(JsonTypeInfo) ?? throw new JsonException($"The payload is null, and a {typeof(T).Name} can't be.");

    public override ValueTask HandleAsync(object agent, object payload, EventContext context) => ((IHandle<T>)agent).HandleAsync((T)payload, context);
}

/// <summary>
/// The registered event types, by name and by payload type: one name for each type, and one type for each name. A payload
/// type registered again keeps its first registration, so a JSON contract registered in code comes before an assembly's.
/// </summary>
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

            _byName.TryAdd(eventType.Name, eventType);
            _byPayloadType.TryAdd(eventType.PayloadType, eventType);
        }
    }

    public bool TryGet(string name, [NotNullWhen(true)] out EventType? eventType) => _byName.TryGetValue(name, out eventType);

    public bool TryGet(Type payloadType, [NotNullWhen(true)] out EventType? eventType) => _byPayloadType.TryGetValue(payloadType, out eventType);

    /// <summary>Gets every registered event type, once.</summary>
    public IEnumerable<EventType> All => _byName.Values;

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
