using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Oagents;

/// <summary>How a subscription matches events, and which agents it routes them to.</summary>
/// <remarks>The values are journaled: never renumber them.</remarks>
public enum SubscriptionKind
{
    /// <summary>Events of one type go to the agent of a type whose key is the event's subject.</summary>
    Type = 0,

    /// <summary>Events whose type starts with a prefix go to the agent of a type whose key is the event's subject.</summary>
    Prefix = 1,

    /// <summary>Events of one type go to one agent, whatever their subject: many topics into one agent.</summary>
    Fixed = 2,
}

/// <summary>Routes published events to agents.</summary>
/// <remarks>
/// <para>
/// A <see cref="SubscriptionKind.Type"/> or <see cref="SubscriptionKind.Prefix"/> subscription routes an event to the agent
/// of <see cref="AgentType"/> whose key is the event's subject, so it doesn't match an event without a subject, or whose
/// subject and tenant make no valid key, as when they're too long. A
/// <see cref="SubscriptionKind.Fixed"/> subscription routes it to one agent, <see cref="AgentType"/>/<see cref="AgentKey"/>.
/// </para>
/// <para>
/// Routing never crosses tenants. An event of a tenant reaches the agent whose key is the tenant and the subject,
/// <c>{tenant}/{subject}</c>, so two tenants' agents for the same subject are different agents. A <c>/</c> or <c>%</c> in
/// a tenant or a subject is escaped in the key, as <c>%2F</c> or <c>%25</c>, so that no subject reaches another tenant's
/// agent, or a tenant's agent from an event without a tenant. A subscription with a
/// <see cref="Tenant"/> matches only that tenant's events; one without matches every tenant's events by type or prefix,
/// and, when it's fixed, only events without a tenant, since its one agent would otherwise receive many tenants' events.
/// </para>
/// </remarks>
[GenerateSerializer, Immutable, Alias("oagents.subscription.v1")]
public sealed partial record Subscription
{
    /// <summary>The longest an event type prefix can be: as long as an event type name.</summary>
    public const int MaxPrefixLength = EventTypeName.MaxLength;

    /// <summary>Creates a subscription.</summary>
    /// <param name="kind">How the subscription matches events.</param>
    /// <param name="eventType">
    /// The event type name, or for a <see cref="SubscriptionKind.Prefix"/> subscription a prefix that ends with a dot, such
    /// as <c>com.contoso.marketing.</c>.
    /// </param>
    /// <param name="agentType">The type of the agents that receive the events.</param>
    /// <param name="agentKey">The key of the one agent that receives the events: for <see cref="SubscriptionKind.Fixed"/> only.</param>
    /// <param name="tenant">The tenant whose events the subscription matches, or <see langword="null"/> for every tenant's.</param>
    /// <exception cref="ArgumentException">An argument isn't valid for the kind of subscription.</exception>
    [JsonConstructor]
    public Subscription(SubscriptionKind kind, string eventType, string agentType, string? agentKey = null, string? tenant = null)
    {
        switch (kind)
        {
            case SubscriptionKind.Type or SubscriptionKind.Fixed when !EventTypeName.IsValid(eventType):
                throw new ArgumentException(
                    $"'{eventType}' isn't an event type name: use reverse DNS, a name ending in a past-tense verb, and the major version, such as 'com.contoso.orders.placed.v1'.",
                    nameof(eventType));
            case SubscriptionKind.Prefix when eventType is null || eventType.Length > MaxPrefixLength || !PrefixPattern().IsMatch(eventType):
                throw new ArgumentException(
                    $"'{eventType}' isn't an event type prefix: use whole, dot-separated segments of event type names ending with a dot, such as 'com.contoso.marketing.'.",
                    nameof(eventType));
            case not (SubscriptionKind.Type or SubscriptionKind.Prefix or SubscriptionKind.Fixed):
                throw new ArgumentException($"'{kind}' isn't a kind of subscription.", nameof(kind));
        }

        if (!AgentId.IsValidType(agentType))
        {
            throw new ArgumentException($"'{agentType}' isn't an agent type: use a DNS subdomain, such as 'billing'.", nameof(agentType));
        }

        if (kind == SubscriptionKind.Fixed ? !AgentId.IsValidKey(agentKey) : agentKey is not null)
        {
            throw new ArgumentException(
                kind == SubscriptionKind.Fixed
                    ? $"'{agentKey}' isn't an agent's key: a fixed subscription names the one agent that receives its events."
                    : $"A {kind} subscription routes each event to the agent whose key is its subject, so it names no agent key.",
                nameof(agentKey));
        }

        if (tenant is not null && !AgentId.IsValidKey(tenant))
        {
            throw new ArgumentException($"'{tenant}' isn't a tenant: use a non-empty string with no control characters.", nameof(tenant));
        }

        Kind = kind;
        EventType = eventType;
        AgentType = agentType;
        AgentKey = agentKey;
        Tenant = tenant;
    }

    /// <summary>Gets how the subscription matches events.</summary>
    [Id(0)]
    public SubscriptionKind Kind { get; }

    /// <summary>Gets the event type name, or for a <see cref="SubscriptionKind.Prefix"/> subscription the prefix.</summary>
    [Id(1)]
    public string EventType { get; }

    /// <summary>Gets the type of the agents that receive the events.</summary>
    [Id(2)]
    public string AgentType { get; }

    /// <summary>Gets the key of the one agent that receives the events, for a <see cref="SubscriptionKind.Fixed"/> subscription.</summary>
    [Id(3)]
    public string? AgentKey { get; }

    /// <summary>Gets the tenant whose events the subscription matches, or <see langword="null"/> for every tenant's.</summary>
    [Id(4)]
    public string? Tenant { get; }

    /// <summary>Routes the events of one type to the agents of a type, each keyed by an event's subject.</summary>
    /// <param name="eventType">The event type name.</param>
    /// <param name="agentType">The agents' type.</param>
    /// <param name="tenant">The tenant whose events the subscription matches, or <see langword="null"/> for every tenant's.</param>
    /// <returns>The subscription.</returns>
    public static Subscription ForType(string eventType, string agentType, string? tenant = null) => new(SubscriptionKind.Type, eventType, agentType, null, tenant);

    /// <summary>Routes the events whose type starts with a prefix to the agents of a type, each keyed by an event's subject.</summary>
    /// <param name="prefix">The prefix: whole segments of event type names, ending with a dot, such as <c>com.contoso.marketing.</c>.</param>
    /// <param name="agentType">The agents' type.</param>
    /// <param name="tenant">The tenant whose events the subscription matches, or <see langword="null"/> for every tenant's.</param>
    /// <returns>The subscription.</returns>
    public static Subscription ForPrefix(string prefix, string agentType, string? tenant = null) => new(SubscriptionKind.Prefix, prefix, agentType, null, tenant);

    /// <summary>Routes the events of one type to one agent, whatever their subject.</summary>
    /// <param name="eventType">The event type name.</param>
    /// <param name="agent">The agent.</param>
    /// <param name="tenant">
    /// The tenant whose events the subscription matches, or <see langword="null"/> for events without a tenant.
    /// </param>
    /// <returns>The subscription.</returns>
    public static Subscription ForAgent(string eventType, AgentId agent, string? tenant = null) => new(SubscriptionKind.Fixed, eventType, agent.Type, agent.Key, tenant);

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*(\\.[a-z0-9]+(-[a-z0-9]+)*)*\\.\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixPattern();
}

/// <summary>Adds and removes the subscriptions that the subscription registry holds, at run time.</summary>
/// <remarks>
/// <para>
/// The registry is journaled, and every silo and client routes with a copy of it, so publishing calls no grain. A
/// subscription takes effect in this process when <see cref="SubscribeAsync"/> returns, and in the others within moments;
/// events published meanwhile, and events already on their way, follow the subscriptions in effect where they were
/// published. Subscribing and unsubscribing are idempotent, and aren't part of an agent's turn: an agent that subscribes
/// does it in its handler's asynchronous work, so that a retry subscribes again.
/// </para>
/// <para>Subscriptions declared in code, with <c>OagentsOptions.Subscribe</c>, aren't in the registry, and stay.</para>
/// </remarks>
public interface ISubscriptions
{
    /// <summary>Adds a subscription to the registry.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="cancellationToken">A token that stops waiting.</param>
    /// <returns>A task that completes when the registry has journaled the subscription, and this process routes with it.</returns>
    ValueTask SubscribeAsync(Subscription subscription, CancellationToken cancellationToken = default);

    /// <summary>Removes a subscription from the registry.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="cancellationToken">A token that stops waiting.</param>
    /// <returns>A task that completes when the registry has journaled the removal, and this process routes without it.</returns>
    ValueTask UnsubscribeAsync(Subscription subscription, CancellationToken cancellationToken = default);

    /// <summary>Gets the subscriptions in the registry.</summary>
    /// <param name="cancellationToken">A token that stops waiting.</param>
    /// <returns>The subscriptions.</returns>
    ValueTask<IReadOnlyList<Subscription>> GetAsync(CancellationToken cancellationToken = default);
}
