using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Oagents.Hosting;
using Orleans.Concurrency;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime;

/// <summary>A version of the registry's subscriptions.</summary>
[GenerateSerializer, Immutable, Alias("oagents.subscription-snapshot.v1")]
internal sealed record SubscriptionSnapshot([property: Id(0)] Guid Epoch, [property: Id(1)] long Version, [property: Id(2)] Subscription[] Subscriptions);

/// <summary>The cluster's subscriptions made at run time: one journaled grain, which processes read only when it changes.</summary>
[Alias("oagents.subscription-registry")]
internal interface ISubscriptionRegistry : IGrainWithStringKey
{
    [Alias("subscribe")]
    Task<SubscriptionSnapshot> SubscribeAsync(Subscription subscription);

    [Alias("unsubscribe")]
    Task<SubscriptionSnapshot> UnsubscribeAsync(Subscription subscription);

    [Alias("get"), AlwaysInterleave]
    Task<SubscriptionSnapshot> GetAsync();

    /// <summary>
    /// Returns the next version once there is one, or <see langword="null"/> after <paramref name="maxWait"/>, or when the
    /// caller stops waiting.
    /// </summary>
    [Alias("wait-for-change"), AlwaysInterleave]
    Task<SubscriptionSnapshot?> WaitForChangeAsync(Guid epoch, long version, TimeSpan maxWait, CancellationToken cancellationToken);
}

[GrainType("oagents.subscription-registry")]
internal sealed class SubscriptionRegistryGrain(IDurableStateManager state) : Grain, ISubscriptionRegistry
{
    public const string Key = "default";

    /// <summary>The name of the state of the epoch of the registry's versions, which a new registry starts: <c>epoch</c>.</summary>
    internal const string EpochName = "epoch";

    /// <summary>The name of the state of the registry's version, which each change takes: <c>version</c>.</summary>
    internal const string VersionName = "version";

    /// <summary>The name of the state of the subscriptions: <c>subscriptions</c>.</summary>
    internal const string SubscriptionsName = "subscriptions";

    // Short, because Orleans deactivates a grain only once its requests end, and every process's wait is one: when the
    // registry's silo stops, or the grain moves, the waits hold the deactivation, and the calls queued behind it, this long.
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(5);

    private readonly IDurableValue<Guid> _epoch = state.GetOrAddValue<Guid>(EpochName);
    private readonly IDurableValue<long> _version = state.GetOrAddValue<long>(VersionName);
    private readonly IDurableSet<Subscription> _subscriptions = state.GetOrAddSet<Subscription>(SubscriptionsName);

    // What callers read: replaced once a change is journaled, so the interleaving reads never see an uncommitted change.
    private SubscriptionSnapshot _published = new(Guid.Empty, 0, []);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        if (_epoch.Value == Guid.Empty)
        {
            _epoch.Value = Guid.NewGuid();
            await state.WriteStateAsync(cancellationToken);
        }

        _published = new SubscriptionSnapshot(_epoch.Value, _version.Value, [.. _subscriptions]);
    }

    public Task<SubscriptionSnapshot> SubscribeAsync(Subscription subscription) => ChangeAsync(subscription, add: true);

    public Task<SubscriptionSnapshot> UnsubscribeAsync(Subscription subscription) => ChangeAsync(subscription, add: false);

    public Task<SubscriptionSnapshot> GetAsync() => Task.FromResult(_published);

    public async Task<SubscriptionSnapshot?> WaitForChangeAsync(Guid epoch, long version, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        if (IsNewerThan(epoch, version))
        {
            return _published;
        }

        // Nothing awaits between the check and this, so no change can come between them unseen.
        var changed = _changed.Task;
        try
        {
            await changed.WaitAsync(maxWait > LongestWait ? LongestWait : maxWait < TimeSpan.Zero ? TimeSpan.Zero : maxWait, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
        }

        return IsNewerThan(epoch, version) ? _published : null;
    }

    private bool IsNewerThan(Guid epoch, long version) => _published.Epoch != epoch || _published.Version > version;

    private async Task<SubscriptionSnapshot> ChangeAsync(Subscription subscription, bool add)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        // Constructed again, so that it's checked as a caller's subscription is, however it was deserialized.
        subscription = new Subscription(subscription.Kind, subscription.EventType, subscription.AgentType, subscription.AgentKey, subscription.Tenant);
        if (add ? !_subscriptions.Add(subscription) : !_subscriptions.Remove(subscription))
        {
            return _published;
        }

        _version.Value++;
        try
        {
            await state.WriteStateAsync();
        }
        catch
        {
            // The journal is fenced: only a new activation, which recovers it without the change, writes again. Orleans.Durable
            // deactivates this one too, but promises only the fence. The waits end now, rather than holding the deactivation
            // until they time out, and wait again at the new activation.
            DeactivateOnIdle();
            WakeWaiters();
            throw;
        }

        _published = new SubscriptionSnapshot(_epoch.Value, _version.Value, [.. _subscriptions]);
        WakeWaiters();
        return _published;
    }

    private void WakeWaiters()
    {
        var changed = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }
}

/// <summary>
/// This process's routing table, and its subscriptions API: the table holds the subscriptions declared in code and the
/// registry's latest version, which a long poll reads as soon as the registry changes.
/// </summary>
internal sealed partial class RoutingTables(IOptions<OagentsOptions> options, IGrainFactory grains, ILogger<RoutingTables> logger) : ISubscriptions
{
    /// <summary>How long a poll waits at the registry for a change: a change ends it at once, so this bounds only how long a poll
    /// holds the registry's deactivation, as when its silo stops.</summary>
    public static readonly TimeSpan LongPoll = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan FirstRetry = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan SlowestRetry = TimeSpan.FromSeconds(1);

    private readonly IReadOnlyList<Subscription> _declared = options.Value.Subscriptions;
    private readonly Lock _update = new();
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RoutingTable _current = RoutingTable.Initial(options.Value.Subscriptions);

    /// <summary>The table that publishing in this process routes with now.</summary>
    public RoutingTable Current => Volatile.Read(ref _current);

    /// <summary>Completes once the table has the registry's subscriptions: until then, it has only those declared in code.</summary>
    public Task Loaded => _loaded.Task;

    private ISubscriptionRegistry Registry => grains.GetGrain<ISubscriptionRegistry>(SubscriptionRegistryGrain.Key);

    public async ValueTask SubscribeAsync(Subscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        Update(await Registry.SubscribeAsync(subscription).WaitAsync(cancellationToken));
    }

    public async ValueTask UnsubscribeAsync(Subscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        Update(await Registry.UnsubscribeAsync(subscription).WaitAsync(cancellationToken));
    }

    public async ValueTask<IReadOnlyList<Subscription>> GetAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await Registry.GetAsync().WaitAsync(cancellationToken);
        Update(snapshot);
        return snapshot.Subscriptions;
    }

    /// <summary>Follows the registry until the process stops: each poll waits at the registry until it changes.</summary>
    public async Task FollowAsync(CancellationToken cancellationToken)
    {
        var retry = FirstRetry;
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var table = Current;
                if (await Registry.WaitForChangeAsync(table.Epoch, table.Version, LongPoll, cancellationToken) is { } snapshot)
                {
                    Update(snapshot);
                }

                retry = FirstRetry;
                failures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // While a silo starts, or the registry moves to another silo, polls fail for a moment: retry soon.
                if (++failures % 20 == 5)
                {
                    LogRegistryUnavailable(logger, exception, failures);
                }

                try
                {
                    await Task.Delay(retry, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                retry = retry * 2 > SlowestRetry ? SlowestRetry : retry * 2;
            }
        }
    }

    private void Update(SubscriptionSnapshot snapshot)
    {
        lock (_update)
        {
            if (_current.IsOlderThan(snapshot.Epoch, snapshot.Version))
            {
                Volatile.Write(ref _current, RoutingTable.Create(_declared, snapshot.Epoch, snapshot.Version, snapshot.Subscriptions));
            }
        }

        _loaded.TrySetResult();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The subscription registry has been unavailable for {Failures} attempts: this process routes with the subscriptions it read last.")]
    private static partial void LogRegistryUnavailable(ILogger logger, Exception exception, int failures);
}

/// <summary>Keeps the process's routing table current while the host runs.</summary>
internal sealed class RoutingTableFollower(RoutingTables tables) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => tables.FollowAsync(stoppingToken);
}

/// <summary>
/// The subscriptions API, which the process's policies govern: a subscription that one denies isn't made. Removing one, and
/// reading them, is anyone's.
/// </summary>
internal sealed class PolicedSubscriptions(RoutingTables tables, AgentRuntime runtime) : ISubscriptions
{
    public ValueTask SubscribeAsync(Subscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        runtime.Interception.Subscribing(subscription);
        return tables.SubscribeAsync(subscription, cancellationToken);
    }

    public ValueTask UnsubscribeAsync(Subscription subscription, CancellationToken cancellationToken = default) =>
        tables.UnsubscribeAsync(subscription, cancellationToken);

    public ValueTask<IReadOnlyList<Subscription>> GetAsync(CancellationToken cancellationToken = default) => tables.GetAsync(cancellationToken);
}
