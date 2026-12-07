using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Journals;

// A small application whose agents the journal compatibility tests run, and whose journals Journals/Recorded keeps: each
// release of Oagents must recover those, and finish the work they left pending. So change these agents only as an
// application changes its agents across a deployment: compatibly, keeping their state's names and types, or migrating a
// piece of state to a new name, with the next state version. The agents keep in their state everything that the tests
// check, so that a cluster that recovers their journals can show it.
public static class WarehouseTypes
{
    public const string OrderReceived = "com.contoso.warehouse.order-received.v1";
    public const string OrderPicked = "com.contoso.warehouse.order-picked.v1";
    public const string DispatchDue = "com.contoso.warehouse.dispatch-due.v1";
    public const string CountRequested = "com.contoso.warehouse.count-requested.v1";

    /// <summary>An ordered topic: a stocktaker's counts reach the inventory in the order it sent them.</summary>
    public const string ShelfCounted = "com.contoso.warehouse.shelf-counted.v1";

    public const string TaskAssigned = "com.contoso.warehouse.task-assigned.v1";

    public const string ClockStarted = "com.contoso.warehouse.clock-started.v1";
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

/// <summary>Starts the warehouse's clock, which keeps its schedules.</summary>
[EventType(WarehouseTypes.ClockStarted)]
public sealed record ClockStarted(string Clock);

/// <summary>An order, as the warehouse kept it before version 1 of its state: its items, each as often as it was ordered.</summary>
[GenerateSerializer, Immutable, Alias("warehouse.order")]
public sealed record StoredOrder([property: Id(0)] string OrderId, [property: Id(1)] string[] Items, [property: Id(2)] DateTimeOffset ReceivedAt);

/// <summary>An order, as the warehouse keeps it from version 1 of its state: a line for each item, with its quantity.</summary>
[GenerateSerializer, Immutable, Alias("warehouse.stock-order")]
public sealed record StockOrder([property: Id(0)] string OrderId, [property: Id(1)] OrderLine[] Lines, [property: Id(2)] DateTimeOffset ReceivedAt)
{
    public static StockOrder Of(string orderId, IEnumerable<string> items, DateTimeOffset receivedAt) => new(
        orderId,
        [.. items.GroupBy(item => item, StringComparer.Ordinal).Select(item => new OrderLine(item.Key, item.Count())).OrderBy(line => line.Item, StringComparer.Ordinal)],
        receivedAt);
}

/// <summary>An item of an order, and how many of it.</summary>
[GenerateSerializer, Immutable, Alias("warehouse.order-line")]
public sealed record OrderLine([property: Id(0)] string Item, [property: Id(1)] int Quantity);

[JsonSerializable(typeof(OrderReceived))]
[JsonSerializable(typeof(OrderPicked))]
[JsonSerializable(typeof(DispatchDue))]
[JsonSerializable(typeof(CountRequested))]
[JsonSerializable(typeof(ShelfCounted))]
[JsonSerializable(typeof(TaskAssigned))]
[JsonSerializable(typeof(ClockStarted))]
[JsonSerializable(typeof(StoredOrder))]
[JsonSerializable(typeof(StockOrder))]
[JsonSerializable(typeof(string))]
public sealed partial class WarehouseJsonContext : JsonSerializerContext;

/// <summary>Reads what an agent keeps, for the tests.</summary>
public interface IWarehouseProbe : IGrainWithStringKey
{
    Task<string[]> GetStateAsync();
}

/// <summary>
/// Receives orders: keeps each in every kind of state that agents journal, publishes that it's picked, to the packers and the
/// order's auditor, and, for an hour later, publishes a reminder to the dispatchers and sends the picker a task. Version 1 of
/// its state keeps each order's items as lines, with their quantities, under a new name, to which it migrates the orders
/// that earlier releases kept.
/// </summary>
[Agent("warehouse")]
public sealed class WarehouseAgent(AgentContext context) : Agent(context), IHandle<OrderReceived>, IWarehouseProbe
{
    private readonly IDurableValue<string> _last = context.State.GetOrAddValue<string>("last");
    private readonly IDurableDictionary<string, StockOrder> _stock = context.State.GetOrAddDictionary<string, StockOrder>("stock-orders");

    // The orders as earlier releases kept them, for as long as journals that they wrote can remain: such as the recorded ones.
    private readonly IDurableDictionary<string, StoredOrder> _orders = context.State.GetOrAddDictionary<string, StoredOrder>("orders");
    private readonly IDurableList<string> _received = context.State.GetOrAddList<string>("received");
    private readonly IDurableQueue<string> _backlog = context.State.GetOrAddQueue<string>("backlog");
    private readonly IDurableSet<string> _items = context.State.GetOrAddSet<string>("items");
    private readonly IDurableLog<string> _history = context.State.GetOrAddLog<string>("history");

    protected override int StateVersion => 1;

    protected override void MigrateState(int version)
    {
        if (version < 1 && _orders.Count > 0)
        {
            foreach (var (orderId, order) in _orders)
            {
                _stock[orderId] = StockOrder.Of(orderId, order.Items, order.ReceivedAt);
            }

            _orders.Clear();
        }
    }

    public ValueTask HandleAsync(OrderReceived order, EventContext context)
    {
        _last.Value = order.OrderId;
        _stock[order.OrderId] = StockOrder.Of(order.OrderId, order.Items, Context.Time.GetUtcNow());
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
        .. _stock.OrderBy(order => order.Key, StringComparer.Ordinal).Select(order => $"order {order.Key}: {string.Join(", ", order.Value.Lines.Select(line => $"{line.Item} {line.Quantity}"))}"),
        .. _orders.Select(order => $"unmigrated order {order.Key}"),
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

/// <summary>
/// Keeps the warehouse's schedules, which earlier releases' journals don't have: a stocktake every half minute, a restock half
/// an hour after it started, and an audit three hours after it, which its handler sets; and a census every hour, which its
/// class declares, so that it has it from its first activation. It records each occurrence as it triggers.
/// </summary>
[Agent("clock")]
[Schedule("census", "0 * * * *")]
public sealed class ClockAgent(AgentContext context) : Agent(context), IHandle<ClockStarted>, IHandle<ScheduleTriggered>, IWarehouseProbe
{
    private readonly IDurableValue<string> _started = context.State.GetOrAddValue<string>("started");
    private readonly IDurableList<string> _ticks = context.State.GetOrAddList<string>("ticks");

    public ValueTask HandleAsync(ClockStarted started, EventContext context)
    {
        var now = Context.Time.GetUtcNow();
        _started.Value = Format(now);
        Context.Schedules.Set("stocktake", "*/30 * * * * *");
        Context.Schedules.Set("restock", now.AddMinutes(30));
        Context.Schedules.Set("audit", now.AddHours(3));
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context)
    {
        _ticks.Add($"{triggered.Name} {Format(triggered.Occurrence)} after {Format(triggered.Previous)}");
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetStateAsync() => Task.FromResult<string[]>(
    [
        $"started {_started.Value}",
        .. _ticks,
        .. Context.Schedules.Select(schedule => $"schedule {schedule.Name} next {Format(schedule.Next)} previous {Format(schedule.Previous)}"),
    ]);

    internal static string Format(DateTimeOffset? time) => time?.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "-";
}
