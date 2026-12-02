using Spikes.Kubernetes.Workload;

namespace Spikes.Kubernetes.Api;

/// <summary>The fan-out workload's driver API: publish up to a sequence number, and read the subscribers' tallies.</summary>
public static class FanOutEndpoints
{
    public static void MapFanOutEndpoints(this WebApplication app)
    {
        app.MapPost("/spike/fanout/publishers/{publisher}", async (string publisher, PublishPlan plan, IGrainFactory grains) =>
            TypedResults.Ok(await grains.GetGrain<IPublisherGrain>(publisher).PublishUpToAsync(plan)));
        app.MapPost("/spike/fanout/stats", StatsAsync);
        app.MapPost("/spike/fanout/reset-measurements", async (StatsRequest request, IGrainFactory grains) =>
        {
            await Task.WhenAll(request.Subscribers.Select(key => grains.GetGrain<ISubscriberGrain>(key).ResetMeasurementsAsync()));
            return TypedResults.NoContent();
        });
    }

    /// <summary>Each subscriber's stats, or why it didn't answer within the timeout.</summary>
    private static async Task<IResult> StatsAsync(StatsRequest request, IGrainFactory grains)
    {
        var timeout = TimeSpan.FromMilliseconds(request.TimeoutMilliseconds);
        var reports = await Task.WhenAll(request.Subscribers.Select(async key =>
        {
            try
            {
                return new SubscriberReport(key, await grains.GetGrain<ISubscriberGrain>(key).GetStatsAsync().WaitAsync(timeout), null);
            }
            catch (Exception exception)
            {
                return new SubscriberReport(key, null, $"{exception.GetType().Name}: {exception.Message}");
            }
        }));
        return TypedResults.Ok(reports);
    }

    public sealed record StatsRequest(string[] Subscribers, int TimeoutMilliseconds = 5_000);

    public sealed record SubscriberReport(string Subscriber, SubscriberStats? Stats, string? Error);
}
