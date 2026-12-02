using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.TestingHost;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Smoke test for the vNext toolchain: <c>net11.0</c>, the pinned Orleans nightly and <c>Microsoft.Orleans.Durable</c> journaling
/// working together in an in-process test cluster.
/// </summary>
public sealed class DurableToolchainTests : IAsyncLifetime
{
    private InProcessTestCluster? _cluster;

    public async ValueTask InitializeAsync()
    {
        // One silo: volatile journal storage lives in silo memory, so recovery must happen on the same silo.
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo
            .AddVolatileJournalStorage()
            .UseJsonJournalFormat(SmokeTestJournalJsonContext.Default));
        _cluster = builder.Build();
        await _cluster.DeployAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cluster is not null)
        {
            await _cluster.DisposeAsync();
        }
    }

    [Fact]
    public async Task JournaledStateIsRecoveredAfterDeactivation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cart = _cluster!.Client.GetGrain<ICartGrain>("smoke");
        await cart.AddItemAsync("apple", 2, cancellationToken);
        await cart.AddItemAsync("pear", 1, cancellationToken);

        await _cluster.DeactivateAsync(cart);

        var items = await cart.GetItemsAsync(cancellationToken);
        Assert.Equal(new Dictionary<string, int> { ["apple"] = 2, ["pear"] = 1 }, items);
    }
}

public interface ICartGrain : IGrainWithStringKey
{
    ValueTask AddItemAsync(string itemId, int quantity, CancellationToken cancellationToken);

    ValueTask<Dictionary<string, int>> GetItemsAsync(CancellationToken cancellationToken);
}

public sealed class CartGrain(IDurableStateManager stateManager) : Grain, ICartGrain
{
    private readonly IDurableDictionary<string, int> _items = stateManager.GetOrAddDictionary<string, int>("items");

    public async ValueTask AddItemAsync(string itemId, int quantity, CancellationToken cancellationToken)
    {
        _items[itemId] = quantity;
        await stateManager.WriteStateAsync(cancellationToken);
    }

    public ValueTask<Dictionary<string, int>> GetItemsAsync(CancellationToken cancellationToken) => new(_items.ToDictionary());
}

// The journal codecs also need metadata for their own bookkeeping types (DateTime, uint, ulong).
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(DateTime))]
internal sealed partial class SmokeTestJournalJsonContext : JsonSerializerContext;
