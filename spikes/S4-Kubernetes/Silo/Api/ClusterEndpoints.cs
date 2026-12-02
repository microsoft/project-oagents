using Spikes.Kubernetes.Hosting;
using Spikes.Kubernetes.Workload;
using Spikes.Streaming.Conversation;

namespace Spikes.Kubernetes.Api;

/// <summary>What the tests ask the cluster: who served a request, the membership table, and where a grain is active.</summary>
public static class ClusterEndpoints
{
    public static void MapClusterEndpoints(this WebApplication app)
    {
        app.MapGet("/spike/whoami", (SiloSettings settings) => new { Pod = settings.PodName });
        app.MapGet("/spike/cluster", async (IGrainFactory grains) => (await HostsAsync(grains)).Select(entry => new SiloView(
            entry.SiloName, entry.SiloAddress.ToString(), entry.Status.ToString(), entry.StartTime, entry.IAmAliveTime, entry.SuspectTimes?.Count ?? 0)));
        app.MapGet("/spike/locate/{kind}/{key}", LocateAsync);
    }

    /// <summary>The pod which hosts the grain's activation, if it has one, without activating it.</summary>
    private static async Task<IResult> LocateAsync(string kind, string key, IGrainFactory grains)
    {
        IAddressable? grain = kind switch
        {
            "publisher" => grains.GetGrain<IPublisherGrain>(key),
            "subscriber" => grains.GetGrain<ISubscriberGrain>(key),
            "conversation" => grains.GetGrain<IConversationGrain>(key),
            _ => null,
        };
        if (grain is null)
        {
            return TypedResults.NotFound();
        }

        var address = await grains.GetGrain<IManagementGrain>(0).GetActivationAddress(grain);
        var pod = address is null ? null : (await HostsAsync(grains)).FirstOrDefault(entry => entry.SiloAddress.Equals(address))?.SiloName;
        return TypedResults.Ok(new { Pod = pod, Silo = address?.ToString() });
    }

    private static Task<MembershipEntry[]> HostsAsync(IGrainFactory grains) => grains.GetGrain<IManagementGrain>(0).GetDetailedHosts(onlyActive: false);

    private sealed record SiloView(string Pod, string Address, string Status, DateTime Started, DateTime IAmAlive, int Suspicions);
}
