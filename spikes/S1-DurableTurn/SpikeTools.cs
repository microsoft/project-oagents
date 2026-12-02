using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace Spikes.DurableTurn;

/// <summary>The agent's tools: real <see cref="AIFunction"/>s that count their calls, whose next call a test can hold.</summary>
/// <remarks>Every silo gets the same instance, so the counts survive a silo crash.</remarks>
public sealed class SpikeTools
{
    public const string LookupProduct = "lookup_product";
    public const string CheckInventory = "check_inventory";

    private readonly ConcurrentDictionary<string, int> _started = new();
    private readonly ConcurrentDictionary<string, int> _completed = new();
    private readonly ConcurrentDictionary<string, HeldCall> _nextCallHolds = new();
    private readonly ConcurrentBag<HeldCall> _holds = [];

    public SpikeTools()
    {
        Functions = new Dictionary<string, AIFunction>
        {
            [LookupProduct] = AIFunctionFactory.Create(
                (string sku, CancellationToken cancellationToken) =>
                    RunAsync(LookupProduct, () => $"{sku}: Contoso Stride, a running shoe made from recycled ocean plastic", cancellationToken),
                LookupProduct,
                "Looks up a product by its SKU."),
            [CheckInventory] = AIFunctionFactory.Create(
                (string sku, CancellationToken cancellationToken) =>
                    RunAsync(CheckInventory, () => $"{sku}: 12 pairs in stock", cancellationToken),
                CheckInventory,
                "Checks how many units of a product are in stock."),
        };
    }

    /// <summary>The tools, by name.</summary>
    public IReadOnlyDictionary<string, AIFunction> Functions { get; }

    /// <summary>How often a tool started.</summary>
    public int Started(string tool) => _started.GetValueOrDefault(tool);

    /// <summary>How often a tool completed.</summary>
    public int Completed(string tool) => _completed.GetValueOrDefault(tool);

    /// <summary>Holds the next call of <paramref name="tool"/> until <see cref="ReleaseHeldCalls"/>; the task completes once the call is held.</summary>
    public Task HoldNextCall(string tool)
    {
        var held = new HeldCall();
        _holds.Add(held);
        _nextCallHolds[tool] = held;
        return held.Entered.Task;
    }

    /// <summary>Lets every held call continue.</summary>
    public void ReleaseHeldCalls()
    {
        foreach (var held in _holds)
        {
            held.Release.TrySetResult();
        }
    }

    /// <summary>Invokes the tool that the model called.</summary>
    public async Task<string> InvokeAsync(FunctionCallContent call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var result = await Functions[call.Name].InvokeAsync(new AIFunctionArguments(call.Arguments), cancellationToken);
        return result?.ToString() ?? string.Empty;
    }

    private async Task<string> RunAsync(string tool, Func<string> compute, CancellationToken cancellationToken)
    {
        _started.AddOrUpdate(tool, 1, static (_, count) => count + 1);
        if (_nextCallHolds.TryRemove(tool, out var held))
        {
            held.Entered.TrySetResult();
            await held.Release.Task.WaitAsync(cancellationToken);
        }

        var result = compute();
        _completed.AddOrUpdate(tool, 1, static (_, count) => count + 1);
        return result;
    }

    private sealed class HeldCall
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
