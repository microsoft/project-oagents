using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Oagents.Runtime;
using Orleans.TestingHost;

namespace Oagents.Testing;

/// <summary>
/// An in-process cluster of silos that host agents, and a client: it records the agents' journals and the events their
/// inboxes accept, withholds deliveries and fails journal writes when a test says so, takes silos down, and can run the
/// agents' time on a fake clock.
/// </summary>
/// <remarks>Build one with <see cref="OagentsTestClusterBuilder"/>.</remarks>
public sealed class OagentsTestCluster : IAsyncDisposable
{
    private readonly FakeTimeProvider? _time;

    internal OagentsTestCluster(InProcessTestCluster cluster, RecordingJournalStorage journals, DeliveryLog deliveries, FakeTimeProvider? time)
    {
        Cluster = cluster;
        Deliveries = deliveries;
        _time = time;
        Journals = new RecordedJournals(journals, Resolver, time);
    }

    /// <summary>Gets the Orleans cluster: its silos, and what the test cluster doesn't wrap.</summary>
    public InProcessTestCluster Cluster { get; }

    /// <summary>Gets the cluster's client.</summary>
    public IClusterClient Client => Cluster.Client;

    /// <summary>Gets the client's agent client, which publishes and sends events to agents.</summary>
    public IAgentClient Agents => Client.ServiceProvider.GetRequiredService<IAgentClient>();

    /// <summary>Gets the client's view of the agents' dead letters.</summary>
    public IDeadLetters DeadLetters => Client.ServiceProvider.GetRequiredService<IDeadLetters>();

    /// <summary>Gets the journal writes of every agent and grain, which the silos' shared store records.</summary>
    public RecordedJournals Journals { get; }

    /// <summary>Gets the events that the agents' inboxes accept, and withholds deliveries.</summary>
    public DeliveryLog Deliveries { get; }

    /// <summary>Gets the fake clock that the agents' time runs on.</summary>
    /// <exception cref="InvalidOperationException">The cluster runs on real time: <see cref="OagentsTestClusterBuilder.UseFakeTime"/> wasn't called.</exception>
    public FakeTimeProvider Time =>
        _time ?? throw new InvalidOperationException("The cluster runs on real time: build it with UseFakeTime to run the agents' time on a fake clock.");

    private IAgentIdResolver Resolver => Client.ServiceProvider.GetRequiredService<IAgentIdResolver>();

    /// <summary>Advances the fake clock, which sets off what comes due meanwhile: retries, scheduled events and gap timeouts.</summary>
    /// <param name="duration">How far to advance it.</param>
    /// <param name="cancellationToken">Stops waiting for the clock to advance.</param>
    /// <returns>A task that completes once the clock has advanced, and the work it set off has started.</returns>
    /// <exception cref="InvalidOperationException">The cluster runs on real time.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is negative: the clock doesn't go back.</exception>
    /// <exception cref="TimeoutException">Advancing didn't return within a minute.</exception>
    public async Task AdvanceTimeAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        var time = Time;

        // Advancing runs the callbacks of the timers that come due on the advancing thread, so it runs off the test's.
        var advancing = Task.Run(() => time.Advance(duration), CancellationToken.None);
        try
        {
            await advancing.WaitAsync(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"Advancing the fake clock by {duration} didn't return within a minute: a timer's callback blocks or runs again and again.", exception);
        }
    }

    /// <summary>Kills the silo where an agent is active, abruptly, as a crash or a lost node would.</summary>
    /// <param name="agent">The agent.</param>
    /// <param name="cancellationToken">Cancels the kill.</param>
    /// <returns>A task that completes once the silo is gone.</returns>
    /// <exception cref="InvalidOperationException">The agent isn't active on any silo.</exception>
    public Task KillSiloHostingAsync(AgentId agent, CancellationToken cancellationToken = default) =>
        Cluster.KillSiloAsync(SiloHosting(agent), cancellationToken);

    /// <summary>Stops the silo where an agent is active, gracefully, as a rolling update or a scale-in would.</summary>
    /// <param name="agent">The agent.</param>
    /// <param name="cancellationToken">Cancels the stop.</param>
    /// <returns>A task that completes once the silo has stopped.</returns>
    /// <exception cref="InvalidOperationException">The agent isn't active on any silo.</exception>
    public Task StopSiloHostingAsync(AgentId agent, CancellationToken cancellationToken = default) =>
        Cluster.StopSiloAsync(SiloHosting(agent), cancellationToken);

    /// <summary>Starts another silo, configured as the cluster's others.</summary>
    /// <returns>The silo.</returns>
    public Task<InProcessSiloHandle> StartSiloAsync() => Cluster.StartAdditionalSiloAsync();

    /// <summary>Stops the cluster's client and silos.</summary>
    /// <returns>A task that completes once they've stopped.</returns>
    public ValueTask DisposeAsync() => Cluster.DisposeAsync();

    private InProcessSiloHandle SiloHosting(AgentId agent)
    {
        if (!Cluster.TryGetGrainContext(Resolver.GetGrainId(agent), out var activation))
        {
            throw new InvalidOperationException($"Agent '{agent}' isn't active on any silo: send it an event, and wait for it to arrive.");
        }

        return Cluster.Silos.Single(silo => silo.SiloAddress.Equals(activation.Address.SiloAddress));
    }
}
