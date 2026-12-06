using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Journals;

// A small application whose agents the journal compatibility tests run, and whose journals Journals/Recorded keeps: each
// release of Oagents must recover those, and finish the work they left pending. So change these agents only as an
// application changes its agents across a deployment: compatibly, keeping their state's names and types. The agents keep in
// their state everything that the tests check, so that a cluster that recovers their journals can show it.
public static class WarehouseTypes
{
    public const string OrderReceived = "com.contoso.warehouse.order-received.v1";
    public const string OrderPicked = "com.contoso.warehouse.order-picked.v1";
    public const string DispatchDue = "com.contoso.warehouse.dispatch-due.v1";
    public const string CountRequested = "com.contoso.warehouse.count-requested.v1";

    /// <summary>An ordered topic: a stocktaker's counts reach the inventory in the order it sent them.</summary>
    public const string ShelfCounted = "com.contoso.warehouse.shelf-counted.v1";

    public const string TaskAssigned = "com.contoso.warehouse.task-assigned.v1";
}

[EventType(WarehouseTypes.OrderReceived)]
public sealed record OrderReceived(string OrderId, string[] Items);

[EventType(WarehouseTypes.OrderPicked)]
public sealed record OrderPicked(string OrderId);

[EventType(WarehouseTypes.DispatchDue)]
public sealed record DispatchDue(string OrderId);

/// <summary>Asks a stocktaker to count shelves: it sends the inventory a count for each number, in order.</summary>
[EventType(WarehouseTypes.CountRequested)]
public sealed record CountRequested(string Inventory, int First, int Last);

[EventType(WarehouseTypes.ShelfCounted)]
public sealed record ShelfCounted(int Number);

/// <summary>A picker's task: <c>fail-once</c> fails its first attempt, and <c>poison</c> fails for good.</summary>
[EventType(WarehouseTypes.TaskAssigned)]
public sealed record TaskAssigned(string Task);

/// <summary>An order, as the warehouse keeps it.</summary>
[GenerateSerializer, Immutable, Alias("warehouse.order")]
public sealed record StoredOrder([property: Id(0)] string OrderId, [property: Id(1)] string[] Items, [property: Id(2)] DateTimeOffset ReceivedAt);

[JsonSerializable(typeof(OrderReceived))]
[JsonSerializable(typeof(OrderPicked))]
[JsonSerializable(typeof(DispatchDue))]
[JsonSerializable(typeof(CountRequested))]
[JsonSerializable(typeof(ShelfCounted))]
[JsonSerializable(typeof(TaskAssigned))]
[JsonSerializable(typeof(StoredOrder))]
[JsonSerializable(typeof(string))]
public sealed partial class WarehouseJsonContext : JsonSerializerContext;

/// <summary>Reads what an agent keeps, for the tests.</summary>
public interface IWarehouseProbe : IGrainWithStringKey
{
    Task<string[]> GetStateAsync();
}

/// <summary>
/// Receives orders: keeps each in every kind of state that agents journal, publishes that it's picked, to the packers and the
/// order's auditor, and, for an hour later, publishes a reminder to the dispatchers and sends the picker a task.
/// </summary>
[Agent("warehouse")]
public sealed class WarehouseAgent(AgentContext context) : Agent(context), IHandle<OrderReceived>, IWarehouseProbe
{
    private readonly IDurableValue<string> _last = context.State.GetOrAddValue<string>("last");
    private readonly IDurableDictionary<string, StoredOrder> _orders = context.State.GetOrAddDictionary<string, StoredOrder>("orders");
    private readonly IDurableList<string> _received = context.State.GetOrAddList<string>("received");
    private readonly IDurableQueue<string> _backlog = context.State.GetOrAddQueue<string>("backlog");
    private readonly IDurableSet<string> _items = context.State.GetOrAddSet<string>("items");
    private readonly IDurableLog<string> _history = context.State.GetOrAddLog<string>("history");

    public ValueTask HandleAsync(OrderReceived order, EventContext context)
    {
        _last.Value = order.OrderId;
        _orders[order.OrderId] = new StoredOrder(order.OrderId, order.Items, Context.Time.GetUtcNow());
        _received.Add(order.OrderId);
        _backlog.Enqueue(order.OrderId);
        foreach (var item in order.Items)
        {
            _items.Add(item);
        }

        _history.Append($"received {order.OrderId}");
        context.Publish(new OrderPicked(order.OrderId), subject: order.OrderId);
        var later = Context.Time.GetUtcNow().AddHours(1);
        var due = AgentEvent.Create($"dispatch-{order.OrderId}", WarehouseTypes.DispatchDue, Context.Source, new DispatchDue(order.OrderId), WarehouseJsonContext.Default.DispatchDue);
        context.Publish(due with { DeliverAt = later });
        var pack = AgentEvent.Create($"pack-{order.OrderId}", WarehouseTypes.TaskAssigned, Context.Source, new TaskAssigned($"pack {order.OrderId}"), WarehouseJsonContext.Default.TaskAssigned);
        context.Send(new AgentId("picker", "k-1"), pack with { DeliverAt = later });
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetStateAsync() => Task.FromResult<string[]>(
    [
        $"last {_last.Value}",
        .. _orders.OrderBy(order => order.Key, StringComparer.Ordinal).Select(order => $"order {order.Key}: {string.Join(", ", order.Value.Items)}"),
        $"received {string.Join(", ", _received)}",
        $"backlog {string.Join(", ", _backlog)}",
        $"items {string.Join(", ", _items.Order(StringComparer.Ordinal))}",
        $"history {string.Join(", ", _history)}",
    ]);
}

/// <summary>Packs the orders it hears were picked.</summary>
[Agent("packer")]
public sealed class PackerAgent(AgentContext context) : Agent(context), IHandle<OrderPicked>, IWarehouseProbe
{
    private readonly IDurableList<string> _packed = context.State.GetOrAddList<string>("packed");

    public ValueTask HandleAsync(OrderPicked order, EventContext context)
    {
        _packed.Add(order.OrderId);
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetStateAsync() => Task.FromResult(_packed.ToArray());
}

/// <summary>Dispatches orders when their reminders come due, and notes a reminder that came early.</summary>
[Agent("dispatcher")]
public sealed class DispatcherAgent(AgentContext context) : Agent(context), IHandle<DispatchDue>, IWarehouseProbe
{
    private readonly IDurableList<string> _dispatched = context.State.GetOrAddList<string>("dispatched");

    public ValueTask HandleAsync(DispatchDue due, EventContext context)
    {
        _dispatched.Add($"{due.OrderId}{Early(context, Context.Time)}");
        return ValueTask.CompletedTask;
    }

    /// <summary>Notes an event that came before the time its envelope says it's for.</summary>
    internal static string Early(EventContext context, TimeProvider time) => context.Event.DeliverAt > time.GetUtcNow() ? " early" : string.Empty;

    public Task<string[]> GetStateAsync() => Task.FromResult(_dispatched.ToArray());
}

/// <summary>Counts shelves, and sends the inventory a count for each, numbered on the ordered topic.</summary>
[Agent("stocktaker")]
public sealed class StocktakerAgent(AgentContext context) : Agent(context), IHandle<CountRequested>
{
    public ValueTask HandleAsync(CountRequested request, EventContext context)
    {
        for (var number = request.First; number <= request.Last; number++)
        {
            context.Send(new AgentId("inventory", request.Inventory), new ShelfCounted(number));
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Records each stocktaker's counts in the order it handles them.</summary>
[Agent("inventory")]
public sealed class InventoryAgent(AgentContext context) : Agent(context), IHandle<ShelfCounted>, IWarehouseProbe
{
    private readonly IDurableList<string> _counted = context.State.GetOrAddList<string>("counted");

    public ValueTask HandleAsync(ShelfCounted count, EventContext context)
    {
        _counted.Add($"{context.Event.Source} {count.Number}");
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetStateAsync() => Task.FromResult(_counted.ToArray());
}

/// <summary>
/// Does its tasks: <c>fail-once</c> fails its first attempt before it changes anything, and <c>poison</c> fails for good. It
/// notes a task that came early.
/// </summary>
[Agent("picker")]
public sealed class PickerAgent(AgentContext context) : Agent(context), IHandle<TaskAssigned>, IWarehouseProbe
{
    private readonly IDurableList<string> _done = context.State.GetOrAddList<string>("done");

    public ValueTask HandleAsync(TaskAssigned task, EventContext context)
    {
        if (task.Task == "poison")
        {
            throw new PermanentFailureException($"Task {task.Task} can never be done.");
        }

        if (task.Task == "fail-once" && context.Attempt == 1)
        {
            throw new InvalidOperationException($"Task {task.Task} fails its first attempt.");
        }

        _done.Add($"{task.Task} at attempt {context.Attempt}{DispatcherAgent.Early(context, Context.Time)}");
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetStateAsync() => Task.FromResult(_done.ToArray());
}

/// <summary>Audits the orders it hears were picked, keyed by each order: it subscribes at run time.</summary>
[Agent("auditor")]
public sealed class AuditorAgent(AgentContext context) : Agent(context), IHandle<OrderPicked>, IWarehouseProbe
{
    private readonly IDurableList<string> _audited = context.State.GetOrAddList<string>("audited");

    public ValueTask HandleAsync(OrderPicked order, EventContext context)
    {
        _audited.Add(order.OrderId);
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetStateAsync() => Task.FromResult(_audited.ToArray());
}
