using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Orleans;
using Oagents;
using Oagents.Aspire.Hosting;

namespace Aspire.Hosting;

/// <summary>Adds Oagents clusters to an AppHost, and their silos and clients.</summary>
public static class OagentsClusterExtensions
{
    // The journal storage that agents use, which Orleans 10 configures from Orleans:Journaling:Default, as it does the
    // membership from Orleans:Clustering.
    private const string Journals = "Journaling__Default";

    // The cluster's name, which the runtime reads from the configuration's Oagents:ClusterName.
    private const string ClusterName = "Oagents__ClusterName";

    /// <summary>Adds an Oagents cluster, which projects join as silos, hosting agents, or as clients.</summary>
    /// <param name="builder">The AppHost's builder.</param>
    /// <param name="name">
    /// The cluster's name, which its silos and clients take as theirs, in their events' sources and NATS' names, so that
    /// clusters that share NATS keep apart: a DNS subdomain, such as <c>starter</c>. Orleans' service is given it too.
    /// </param>
    /// <returns>The cluster, which needs a membership store: see <see cref="WithClustering"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> isn't a DNS subdomain.</exception>
    public static OagentsCluster AddOagents(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        try
        {
            _ = new AgentId("cluster", "check").ToSource(name);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"'{name}' can't name an Oagents cluster, whose silos and clients take it as their ClusterName: use a DNS subdomain, such as 'starter'.", nameof(name), exception);
        }

        return new OagentsCluster(builder.AddOrleans(name));
    }

    /// <summary>Keeps the cluster's membership in a store, such as Redis, through which silos and clients find each other.</summary>
    /// <param name="cluster">The cluster.</param>
    /// <param name="store">The store, whose Orleans clustering provider is inferred from its resource type, as Aspire's Orleans integration does.</param>
    /// <returns>The cluster.</returns>
    public static OagentsCluster WithClustering(this OagentsCluster cluster, IResourceBuilder<IResourceWithConnectionString> store)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(store);
        cluster.Orleans.WithClustering(store);
        cluster.Clustering = store;
        return cluster;
    }

    /// <summary>
    /// Keeps the agents' journals in a store, such as Redis: their state, inboxes and outboxes, and Durable Jobs' schedules.
    /// Without one, the silos configure their journal storage themselves.
    /// </summary>
    /// <param name="cluster">The cluster.</param>
    /// <param name="store">
    /// The store, whose Orleans.Durable journaling provider is the one that Aspire's Orleans integration sees in it, as for the
    /// membership: inferred from its resource type, <c>Redis</c> from a <c>RedisResource</c>, or set with
    /// <see cref="OrleansServiceExtensions.WithOrleansProviderType"/>, for a store that stands in for another.
    /// </param>
    /// <returns>The cluster.</returns>
    public static OagentsCluster WithJournals(this OagentsCluster cluster, IResourceBuilder<IResourceWithConnectionString> store)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(store);

        // Aspire's Orleans integration has no journaling, and makes the settings of a store's provider only for the sections it
        // knows: an Orleans service of the journals' own, which nothing joins, makes them as grain storage's.
        var journals = new OrleansService(cluster.Orleans.Builder, $"{cluster.Name}-journals").WithGrainStorage(Journals, store);
        cluster.Journals = store;
        cluster.JournalsProvider = journals.GrainStorage[Journals];
        return cluster;
    }

    /// <summary>
    /// Connects the cluster's silos and clients to NATS, which carries stream topics, ephemeral topics and the journal tap.
    /// Stream topics and the journal tap need JetStream.
    /// </summary>
    /// <param name="cluster">The cluster.</param>
    /// <param name="nats">NATS, such as from <c>AddNats</c>, whose connection string the silos and clients get.</param>
    /// <returns>The cluster.</returns>
    public static OagentsCluster WithNats(this OagentsCluster cluster, IResourceBuilder<IResourceWithConnectionString> nats)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentNullException.ThrowIfNull(nats);
        cluster.Nats = nats;
        return cluster;
    }

    /// <summary>Gets the cluster's clients, for projects that reference it without hosting agents.</summary>
    /// <param name="cluster">The cluster.</param>
    /// <returns>The cluster's clients.</returns>
    public static OagentsClusterClient AsClient(this OagentsCluster cluster)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        return new OagentsClusterClient(cluster);
    }

    /// <summary>
    /// Makes a project a silo of the cluster, hosting agents. It gets Orleans' settings from Aspire's Orleans integration,
    /// with its own silo and gateway endpoints; the journals' provider, under <c>Orleans:Journaling:Default</c>, with the
    /// store's name as its service key; the cluster's name, <c>Oagents:ClusterName</c>; and the connection strings of the
    /// stores and NATS. It starts once they're ready.
    /// </summary>
    /// <typeparam name="T">The project's resource type.</typeparam>
    /// <param name="builder">The project.</param>
    /// <param name="cluster">The cluster.</param>
    /// <returns>The project.</returns>
    /// <exception cref="InvalidOperationException">The cluster has no membership store.</exception>
    /// <remarks>
    /// The project resolves each store's client by its name, as Orleans' providers do with a service key: for Redis, with
    /// <c>AddKeyedRedisClient</c>. And it reads NATS' connection string, such as for <c>AddNatsStreams</c>.
    /// </remarks>
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, OagentsCluster cluster)
        where T : IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(cluster);
        RequireClustering(cluster);
        builder.WithReference(cluster.Orleans);
        cluster.JournalsProvider?.ConfigureResource(builder, Journals);
        return Connect(builder, cluster, [cluster.Clustering, cluster.Journals, cluster.Nats]);
    }

    /// <summary>
    /// Makes a project a client of the cluster: it gets Orleans' client settings from Aspire's Orleans integration, the
    /// cluster's name, and the connection strings of the membership store and NATS, and it starts once they're ready.
    /// </summary>
    /// <typeparam name="T">The project's resource type.</typeparam>
    /// <param name="builder">The project.</param>
    /// <param name="client">The cluster's clients.</param>
    /// <returns>The project.</returns>
    /// <exception cref="InvalidOperationException">The cluster has no membership store.</exception>
    public static IResourceBuilder<T> WithReference<T>(this IResourceBuilder<T> builder, OagentsClusterClient client)
        where T : IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(client);
        RequireClustering(client.Cluster);
        builder.WithReference(client.Cluster.Orleans.AsClient());
        return Connect(builder, client.Cluster, [client.Cluster.Clustering, client.Cluster.Nats]);
    }

    private static void RequireClustering(OagentsCluster cluster)
    {
        if (cluster.Orleans.Clustering is null)
        {
            throw new InvalidOperationException($"Oagents cluster '{cluster.Name}' has no membership store: call WithClustering, such as with Redis, before its silos and clients reference it.");
        }
    }

    // The cluster's name, NATS' connection string, and a wait for each store once, such as Redis for both the membership and
    // the journals.
    private static IResourceBuilder<T> Connect<T>(IResourceBuilder<T> builder, OagentsCluster cluster, IEnumerable<IResourceBuilder<IResourceWithConnectionString>?> dependencies)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        builder.WithEnvironment(ClusterName, cluster.Name);
        if (cluster.Nats is { } nats)
        {
            builder.WithReference(nats);
        }

        foreach (var dependency in dependencies.OfType<IResourceBuilder<IResourceWithConnectionString>>().DistinctBy(dependency => dependency.Resource))
        {
            builder.WaitFor(dependency);
        }

        return builder;
    }
}
