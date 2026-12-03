namespace Oagents.Runtime;

/// <summary>
/// An immutable, versioned routing table: the subscriptions declared in code, and a version of the registry's. Every silo
/// and client routes with its own copy, so publishing calls no grain.
/// </summary>
internal sealed class RoutingTable
{
    private readonly Dictionary<string, Subscription[]> _byType;
    private readonly Subscription[] _byPrefix;

    private RoutingTable(Guid epoch, long version, IEnumerable<Subscription> subscriptions)
    {
        Epoch = epoch;
        Version = version;
        var distinct = subscriptions.Distinct().ToArray();
        _byType = distinct
            .Where(subscription => subscription.Kind != SubscriptionKind.Prefix)
            .GroupBy(subscription => subscription.EventType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        _byPrefix = [.. distinct.Where(subscription => subscription.Kind == SubscriptionKind.Prefix)];
        Count = distinct.Length;
    }

    /// <summary>The registry's identity: a registry that lost its journal starts a new one, whose versions start again.</summary>
    public Guid Epoch { get; }

    /// <summary>The registry's version, or -1 before this process has read the registry.</summary>
    public long Version { get; }

    /// <summary>How many subscriptions the table holds.</summary>
    public int Count { get; }

    /// <summary>A table with only the subscriptions declared in code: what a process routes with until it reads the registry.</summary>
    public static RoutingTable Initial(IEnumerable<Subscription> declared) => new(Guid.Empty, -1, declared);

    public static RoutingTable Create(IEnumerable<Subscription> declared, Guid epoch, long version, IEnumerable<Subscription> registered) =>
        new(epoch, version, declared.Concat(registered));

    /// <summary>Whether a snapshot of the registry is newer than this table's.</summary>
    public bool IsOlderThan(Guid epoch, long version) => epoch != Epoch || version > Version;

    /// <summary>The agents that receive an event published with a type, subject and tenant: each once.</summary>
    /// <remarks>
    /// A subscription that keys its agents by the event's subject doesn't match an event without one, or whose subject and
    /// tenant can't make a key: so a subscription added at run time never stops a publisher, or another subscriber.
    /// </remarks>
    public IReadOnlyList<AgentId> Resolve(string eventType, string? subject, string? tenant)
    {
        var receivers = new List<AgentId>();
        if (_byType.TryGetValue(eventType, out var subscriptions))
        {
            foreach (var subscription in subscriptions)
            {
                Add(subscription);
            }
        }

        foreach (var subscription in _byPrefix)
        {
            if (eventType.StartsWith(subscription.EventType, StringComparison.Ordinal))
            {
                Add(subscription);
            }
        }

        return receivers;

        void Add(Subscription subscription)
        {
            AgentId receiver;
            if (subscription.Kind == SubscriptionKind.Fixed)
            {
                // One agent receives the subscription's events, so it receives one tenant's, or those without a tenant.
                if (!string.Equals(subscription.Tenant, tenant, StringComparison.Ordinal))
                {
                    return;
                }

                receiver = new AgentId(subscription.AgentType, subscription.AgentKey!);
            }
            else
            {
                if (subscription.Tenant is not null && !string.Equals(subscription.Tenant, tenant, StringComparison.Ordinal))
                {
                    return;
                }

                if (subject is null || KeyOf(subject, tenant) is not { } key)
                {
                    return;
                }

                receiver = new AgentId(subscription.AgentType, key);
            }

            if (!receivers.Contains(receiver))
            {
                receivers.Add(receiver);
            }
        }
    }

    /// <summary>
    /// The key of the agent that an event's subject and tenant route to: the subject, or within a tenant
    /// <c>{tenant}/{subject}</c>, so that tenants that use the same subjects never share an agent. Each part escapes
    /// <c>/</c> and <c>%</c> as <c>%2F</c> and <c>%25</c>, so a key has one unescaped <c>/</c> when it has a tenant and none
    /// otherwise, and no two subjects and tenants make the same key.
    /// </summary>
    /// <returns>The key, or <see langword="null"/> if it isn't a valid key, as when it's too long.</returns>
    public static string? KeyOf(string subject, string? tenant)
    {
        var key = tenant is null ? Escape(subject) : $"{Escape(tenant)}/{Escape(subject)}";
        return AgentId.IsValidKey(key) ? key : null;

        static string Escape(string part) =>
            part.AsSpan().IndexOfAny('/', '%') < 0 ? part : part.Replace("%", "%25", StringComparison.Ordinal).Replace("/", "%2F", StringComparison.Ordinal);
    }
}
