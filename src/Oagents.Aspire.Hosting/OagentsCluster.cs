using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Orleans;

namespace Oagents.Aspire.Hosting;

/// <summary>
/// An Oagents cluster in an AppHost: the Orleans service that its silos and clients join, and the stores and transports
/// that they share. Projects that host agents reference it, and projects that only publish and send events, and watch
/// ephemeral topics, reference <see cref="global::Aspire.Hosting.OagentsClusterExtensions.AsClient"/>.
/// </summary>
public sealed class OagentsCluster
{
    internal OagentsCluster(OrleansService orleans) => Orleans = orleans;

    /// <summary>Gets the cluster's name, which its silos and clients take as theirs: <c>OagentsOptions.ClusterName</c>.</summary>
    public string Name => Orleans.Name;

    /// <summary>Gets the Orleans service that the cluster's silos and clients join, for Orleans' own settings.</summary>
    public OrleansService Orleans { get; }

    /// <summary>Gets the membership store, through which silos and clients find each other.</summary>
    public IResourceBuilder<IResourceWithConnectionString>? Clustering { get; internal set; }

    /// <summary>Gets the store of the agents' journals, which Durable Jobs keep their schedules in too.</summary>
    public IResourceBuilder<IResourceWithConnectionString>? Journals { get; internal set; }

    // The journals' settings for the silos, as Aspire's Orleans integration makes a store's: its provider and service key.
    internal IProviderConfiguration? JournalsProvider { get; set; }

    /// <summary>Gets NATS, which carries stream topics, ephemeral topics and the journal tap.</summary>
    public IResourceBuilder<IResourceWithConnectionString>? Nats { get; internal set; }
}

/// <summary>The clients of an Oagents cluster: processes that publish and send events, and watch ephemeral topics, hosting no agents.</summary>
public sealed class OagentsClusterClient
{
    internal OagentsClusterClient(OagentsCluster cluster) => Cluster = cluster;

    /// <summary>Gets the cluster.</summary>
    public OagentsCluster Cluster { get; }
}
