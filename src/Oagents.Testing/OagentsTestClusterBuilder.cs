using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Oagents.Hosting;
using Orleans.Configuration;
using Orleans.Durable.Jobs;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging.Configuration;
using Orleans.Hosting;
using Orleans.TestingHost;

namespace Oagents.Testing;

/// <summary>Builds an <see cref="OagentsTestCluster"/>: silos that host agents, and a client, in the test's process.</summary>
/// <remarks>
/// <para>
/// Each silo hosts agents with <c>AddOagents</c>, runs Durable Jobs in memory, and keeps its journals in an in-memory store
/// that every silo shares, as silos share durable storage, so an agent whose silo goes away recovers on another. The store
/// records every journal write (<see cref="OagentsTestCluster.Journals"/>), and each silo records the events that its agents'
/// inboxes accept (<see cref="OagentsTestCluster.Deliveries"/>).
/// </para>
/// <para>
/// Each silo's and the client's own configuration runs after the test cluster's, so it can change any of it: such as the
/// JSON contracts of the agents' state, with <c>UseJsonJournalFormat</c>, or durable messaging's options.
/// </para>
/// </remarks>
public sealed class OagentsTestClusterBuilder
{
    private readonly List<Action<OagentsOptions>> _oagents = [];
    private readonly List<Action<ISiloBuilder>> _silos = [];
    private readonly List<Action<IClientBuilder>> _clients = [];
    private short _initialSilos = 1;
    private bool _fakeTime;
    private JournalSet? _recovered;

    /// <summary>Sets how many silos the cluster starts with: one, unless set.</summary>
    /// <param name="count">The number of silos.</param>
    /// <returns>The builder.</returns>
    public OagentsTestClusterBuilder WithSilos(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, short.MaxValue);
        _initialSilos = (short)count;
        return this;
    }

    /// <summary>Configures Oagents in every silo and in the client alike, as an application configures each of its processes.</summary>
    /// <param name="configure">Configures the runtime.</param>
    /// <returns>The builder.</returns>
    public OagentsTestClusterBuilder ConfigureOagents(Action<OagentsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _oagents.Add(configure);
        return this;
    }

    /// <summary>Configures each silo, after the test cluster does.</summary>
    /// <param name="configure">Configures a silo.</param>
    /// <returns>The builder.</returns>
    public OagentsTestClusterBuilder ConfigureSilo(Action<ISiloBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _silos.Add(configure);
        return this;
    }

    /// <summary>Configures the client, after the test cluster does.</summary>
    /// <param name="configure">Configures the client.</param>
    /// <returns>The builder.</returns>
    public OagentsTestClusterBuilder ConfigureClient(Action<IClientBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _clients.Add(configure);
        return this;
    }

    /// <summary>Runs durable time, which is the agents' time, on a fake clock that moves only when the test advances it.</summary>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// <para>
    /// The clock starts at the current time. It's the clock of Orleans' Durable Jobs, which the agents' clock
    /// (<see cref="AgentContext.Time"/>) is, and so stamps their events; and what Durable Jobs, durable messaging and durable
    /// tasks wait for, such as a retry's delay, an event scheduled for later, an ordered topic's gap timeout, or the recovery of
    /// an agent whose activation failed. So each of those happens once the test advances the clock to its time
    /// (<see cref="OagentsTestCluster.AdvanceTimeAsync"/>), and never before.
    /// </para>
    /// <para>
    /// Everything else stays on real time, so that advancing the clock doesn't run its loops, and none of it waits for the
    /// test: Orleans' membership, messaging, grain directory, placement and maintenance; grain timers; and what takes the
    /// default <see cref="TimeProvider"/>, such as durable messaging's stamp on a dead letter. The client stamps its events
    /// with the fake clock, and waits between its attempts to deliver one in real time.
    /// </para>
    /// </remarks>
    public OagentsTestClusterBuilder UseFakeTime()
    {
        _fakeTime = true;
        return this;
    }

    /// <summary>
    /// Starts the cluster with a set of journals in its store, which its agents recover as they activate: such as those that an
    /// earlier build wrote, to check that this one recovers them, with the work they left pending.
    /// </summary>
    /// <param name="journals">The journals, from <see cref="RecordedJournals.CopyAsync"/> or <see cref="JournalSet.Load"/>.</param>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// <para>
    /// The silos must write the set's journal format, <see cref="JournalSet.Format"/>: JSON, unless configured otherwise.
    /// </para>
    /// <para>
    /// With <see cref="UseFakeTime"/>, the clock starts at the set's time, so that the agents recover the journals as if no
    /// time had passed: durable messaging measures a pending delivery's retries, and an inbox the events it remembers, from
    /// when they were sent, by that clock. Dead letters, which durable messaging stamps and expires on real time, stay however
    /// long ago the set was copied: the silos keep them for a century, unless configured otherwise.
    /// </para>
    /// <para>
    /// A Durable Jobs shard keeps its due times, without the owner and membership version that the stopped cluster recorded, so
    /// that the new silos take it over, and wake the agents whose work it holds.
    /// </para>
    /// </remarks>
    public OagentsTestClusterBuilder RecoverJournals(JournalSet journals)
    {
        ArgumentNullException.ThrowIfNull(journals);
        _recovered = journals;
        return this;
    }

    /// <summary>Starts a cluster, as configured so far.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The cluster, with its silos and client started.</returns>
    public async Task<OagentsTestCluster> StartAsync(CancellationToken cancellationToken = default)
    {
        // Later changes to the builder don't change this cluster, whose silos started later are configured as these.
        Action<OagentsOptions>[] oagents = [.. _oagents];
        Action<ISiloBuilder>[] silos = [.. _silos];
        Action<IClientBuilder>[] clients = [.. _clients];
        var recovered = _recovered;
        var time = _fakeTime ? new FakeTimeProvider(recovered?.Time ?? DateTimeOffset.UtcNow) : null;
        var journals = new RecordingJournalStorage(recovered);
        var deliveries = new DeliveryLog();
        var clusterId = $"oagents-{Guid.NewGuid():N}";

        void ConfigureOagents(OagentsOptions options)
        {
            foreach (var configure in oagents)
            {
                configure(options);
            }
        }

        var builder = new InProcessTestClusterBuilder(_initialSilos);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            silo.AddOagents(ConfigureOagents);
            silo.UseInMemoryDurableJobs();
            silo.Services.RemoveAll<IJournalStorageProvider>();
            silo.Services.RemoveAll<IJournalStorageCatalog>();
            silo.Services.AddSingleton<IJournalStorageProvider>(services => journals.For(services));
            silo.Services.AddSingleton<IJournalStorageCatalog>(services => journals.For(services));
            silo.Services.AddSingleton(deliveries);
            silo.AddIncomingGrainCallFilter<DeliveryFilter>();
            if (recovered is not null)
            {
                silo.Services.Configure<DurableMessagingOptions>(static options => options.DeadLetterRetentionPeriod = TimeSpan.FromDays(36_525));
            }

            if (time is not null)
            {
                // Only durable time: what takes the default clock includes Orleans' grain directory and placement, whose waits
                // for a silo that went away would otherwise last until the test advanced the clock.
                silo.Services.AddKeyedSingleton<TimeProvider>(DurableJobTimeProviderNames.DurableJobs, time);
            }

            foreach (var configure in silos)
            {
                configure(silo);
            }
        });
        builder.ConfigureClient(client =>
        {
            client.Configure<ClusterOptions>(options => (options.ClusterId, options.ServiceId) = (clusterId, clusterId));
            client.AddOagents(ConfigureOagents);
            if (time is not null)
            {
                client.Services.AddKeyedSingleton<TimeProvider>(DurableJobTimeProviderNames.DurableJobs, new ClientClock(time));
            }

            foreach (var configure in clients)
            {
                configure(client);
            }
        });

        var cluster = builder.Build();
        try
        {
            await cluster.DeployAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await cluster.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new OagentsTestCluster(cluster, journals, deliveries, time);
    }

    // The client's clock: the fake clock's time, for the events that the client stamps and sends, which the receivers' inboxes
    // compare with their own; and real time for the client's waits between its attempts to deliver one, which nothing advances.
    private sealed class ClientClock(FakeTimeProvider time) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => time.GetUtcNow();

        public override TimeZoneInfo LocalTimeZone => time.LocalTimeZone;
    }
}
