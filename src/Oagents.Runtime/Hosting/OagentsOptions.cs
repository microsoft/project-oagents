using System.Text.Json.Serialization.Metadata;
using Oagents.Runtime;

namespace Oagents.Hosting;

/// <summary>How the Oagents runtime is set up: the cluster's name, and the event types and subscriptions that code declares.</summary>
/// <remarks>Silos and clients share the event types and subscriptions, so configure them the same way in both.</remarks>
public sealed class OagentsOptions
{
    private readonly List<EventType> _eventTypes = [];
    private readonly List<Subscription> _subscriptions = [];

    /// <summary>
    /// Gets or sets the cluster's name, in the source of every event its agents publish: <c>oagents://{cluster}/{type}/{key}</c>.
    /// A DNS subdomain, such as <c>prod</c> or <c>oagents.eu-west</c>; <c>local</c> by default.
    /// </summary>
    public string ClusterName { get; set; } = "local";

    internal IReadOnlyList<EventType> EventTypes => _eventTypes;

    internal IReadOnlyList<Subscription> Subscriptions => _subscriptions;

    /// <summary>Registers a payload type with its event type name, so that agents and clients can send it and handle it.</summary>
    /// <typeparam name="TEvent">The payload type.</typeparam>
    /// <param name="eventType">
    /// The event type name: reverse DNS, a dot-separated name ending in a past-tense verb, and the major version, such as
    /// <c>com.contoso.orders.placed.v1</c> (ADR-0020).
    /// </param>
    /// <param name="jsonTypeInfo">The payload's JSON contract, such as from a source-generated JSON context.</param>
    /// <returns>These options.</returns>
    /// <exception cref="ArgumentException"><paramref name="eventType"/> isn't an event type name.</exception>
    /// <remarks>A name has one payload type, and a payload type one name.</remarks>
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
