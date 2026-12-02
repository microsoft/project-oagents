using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace Spikes.DurableTurn;

/// <summary>Where a held tool call waits.</summary>
public enum HoldPoint
{
    /// <summary>Before the tool's side effect.</summary>
    BeforeEffect,

    /// <summary>After the side effect, before the tool returns: a crash here loses the result, not the effect.</summary>
    AfterEffect,
}

/// <summary>The agent's tools: real <see cref="AIFunction"/>s that count their calls, whose next call a test can hold.</summary>
/// <remarks>Every silo gets the same instance, so the counts survive a silo crash.</remarks>
public sealed class SpikeTools
{
    public const string LookupProduct = "lookup_product";
    public const string ReservePair = "reserve_pair";

    /// <summary>The <see cref="AIFunctionArguments.Context"/> key under which a turn passes the idempotency key of a tool call.</summary>
    public const string IdempotencyKey = "oagents.idempotency-key";

    private readonly ConcurrentDictionary<string, int> _started = new();
    private readonly ConcurrentDictionary<string, int> _completed = new();
    private readonly ConcurrentDictionary<string, HeldCall> _nextCallHolds = new();
    private readonly ConcurrentBag<HeldCall> _holds = [];

    public SpikeTools(InventoryService inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        Functions = new Dictionary<string, AIFunction>
        {
            [LookupProduct] = AIFunctionFactory.Create(
                (string sku, CancellationToken cancellationToken) =>
                    RunAsync(LookupProduct, () => $"{sku}: Contoso Stride, a running shoe made from recycled ocean plastic", cancellationToken),
                LookupProduct,
                "Looks up a product by its SKU."),
            [ReservePair] = AIFunctionFactory.Create(
                (string sku, AIFunctionArguments arguments, CancellationToken cancellationToken) =>
                    RunAsync(ReservePair, () => inventory.Reserve(IdempotencyKeyOf(arguments), sku), cancellationToken),
                ReservePair,
                "Reserves one pair of a product for the user and returns the reservation."),
        };
    }

    /// <summary>The tools, by name.</summary>
    public IReadOnlyDictionary<string, AIFunction> Functions { get; }

    /// <summary>How often a tool started.</summary>
    public int Started(string tool) => _started.GetValueOrDefault(tool);

    /// <summary>How often a tool completed.</summary>
    public int Completed(string tool) => _completed.GetValueOrDefault(tool);

    /// <summary>Holds the next call of <paramref name="tool"/> at <paramref name="point"/> until <see cref="ReleaseHeldCalls"/>.</summary>
    /// <returns>A task that completes once the call is held.</returns>
    public Task HoldNextCall(string tool, HoldPoint point)
    {
        var held = new HeldCall(point);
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

    /// <summary>Invokes the tool that the model called, passing the call's idempotency key.</summary>
    public async Task<string> InvokeAsync(FunctionCallContent call, string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var arguments = new AIFunctionArguments(call.Arguments)
        {
            Context = new Dictionary<object, object?> { [IdempotencyKey] = idempotencyKey },
        };
        var result = await Functions[call.Name].InvokeAsync(arguments, cancellationToken);
        return result?.ToString() ?? string.Empty;
    }

    private static string IdempotencyKeyOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(IdempotencyKey, out var key) == true && key is string text
            ? text
            : throw new InvalidOperationException("A tool with side effects needs the idempotency key of its call.");

    private async Task<string> RunAsync(string tool, Func<string> effect, CancellationToken cancellationToken)
    {
        _started.AddOrUpdate(tool, 1, static (_, count) => count + 1);
        _nextCallHolds.TryRemove(tool, out var held);
        if (held is { Point: HoldPoint.BeforeEffect })
        {
            await held.WaitAsync(cancellationToken);
        }

        var result = effect();
        if (held is { Point: HoldPoint.AfterEffect })
        {
            await held.WaitAsync(cancellationToken);
        }

        _completed.AddOrUpdate(tool, 1, static (_, count) => count + 1);
        return result;
    }

    private sealed class HeldCall(HoldPoint point)
    {
        public HoldPoint Point => point;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            return Release.Task.WaitAsync(cancellationToken);
        }
    }
}
