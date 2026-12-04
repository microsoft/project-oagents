using static Oagents.Testing.Tests.Kit;

namespace Oagents.Testing.Tests;

/// <summary>The kit's helpers: reading again until something's done, and recording a cluster's measurements.</summary>
public sealed class HelperTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EventuallyReturnsTheFirstValueThatsDoneOrTheLastWhenTheTimeIsUp()
    {
        var reads = 0;
        Assert.Equal(3, await Eventually.ReadAsync(() => Task.FromResult(++reads), value => value == 3, cancellationToken: CancellationToken));

        var last = await Eventually.ReadAsync(() => Task.FromResult(++reads), _ => false, TimeSpan.FromMilliseconds(200), CancellationToken);
        Assert.Equal(reads, last);
        Assert.True(last > 4);
    }

    [Fact]
    public async Task EventuallyReadsAgainAfterAReadThrowsUntilTheTimeIsUp()
    {
        var reads = 0;
        Assert.Equal(2, await Eventually.ReadAsync(
            () => ++reads == 1 ? throw new InvalidOperationException("The first read fails.") : Task.FromResult(reads), _ => true, cancellationToken: CancellationToken));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Eventually.ReadAsync<int>(() => throw new InvalidOperationException("Every read fails."), _ => true, TimeSpan.FromMilliseconds(200), CancellationToken));
        Assert.Equal("Every read fails.", failure.Message);
    }

    [Fact]
    public async Task AMetricRecorderRecordsItsOwnClustersMeasurements()
    {
        await using var first = await Cluster().StartAsync(CancellationToken);
        await using var second = await Cluster().StartAsync(CancellationToken);
        using var firstMetrics = new MetricRecorder(first);
        using var secondMetrics = new MetricRecorder(second);

        await first.Agents.SendAsync(new AgentId("ponger", "p-1"), new Pinged("hello"), CancellationToken);
        await first.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);

        var handled = await Eventually.ReadAsync(
            () => Task.FromResult(firstMetrics.Of("oagents.events.handled", ("oagents.agent.type", "ponger"))), measurements => measurements.Length == 1, cancellationToken: CancellationToken);
        Assert.Equal((1, "completed", "com.contoso.kit.pinged.v1"), (Assert.Single(handled).Value, handled[0].Tag("oagents.outcome"), handled[0].Tag("oagents.event.type")));
        Assert.Null(handled[0].Tag("oagents.dead_letter.reason"));
        Assert.All(firstMetrics.Measurements, measurement => Assert.StartsWith("oagents.", measurement.Instrument, StringComparison.Ordinal));
        Assert.Empty(secondMetrics.Measurements);
    }
}
