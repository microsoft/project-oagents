using System.Text.Json.Serialization;
using Oagents.Runtime.Tests.Hosting;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Oagents.Runtime.Tests.Agents;

public static class EventTypes
{
    public const string OrderPlaced = "com.contoso.orders.placed.v1";
    public const string InvoiceIssued = "com.contoso.billing.invoice-issued.v1";
    public const string Reminded = "com.contoso.billing.customer-reminded.v1";
    public const string Audited = "com.contoso.billing.order-audited.v1";
}

public sealed record OrderPlaced(string OrderId, string CustomerId, decimal Amount);

public sealed record InvoiceIssued(string OrderId, decimal Amount);

public sealed record Reminded(string Note);

/// <summary>A payload whose type checks itself when it's read, as a record that validates its arguments would.</summary>
public sealed record Audited
{
    public Audited(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        Id = id;
    }

    public string Id { get; }
}

/// <summary>An invoice in a ledger, with the envelope it came in.</summary>
[GenerateSerializer, Immutable]
public sealed record LedgerEntry(
    [property: Id(0)] string OrderId,
    [property: Id(1)] decimal Amount,
    [property: Id(2)] string EventId,
    [property: Id(3)] string Source,
    [property: Id(4)] string Type,
    [property: Id(5)] string? Subject,
    [property: Id(6)] string? CausationId,
    [property: Id(7)] string? CorrelationId,
    [property: Id(8)] DateTimeOffset? Time);

/// <summary>A scheduled event's handling: when it was due, and when it was handled.</summary>
[GenerateSerializer, Immutable]
public sealed record ScheduledRun([property: Id(0)] string Note, [property: Id(1)] DateTimeOffset DueAt, [property: Id(2)] DateTimeOffset HandledAt);

[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(InvoiceIssued))]
[JsonSerializable(typeof(Reminded))]
[JsonSerializable(typeof(Audited))]
[JsonSerializable(typeof(LedgerEntry))]
[JsonSerializable(typeof(ScheduledRun))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(string))]
public sealed partial class TestJsonContext : JsonSerializerContext;

public interface IBillingProbe : IGrainWithStringKey
{
    Task<Dictionary<string, decimal>> GetInvoicesAsync();
}

public interface ILedgerProbe : IGrainWithStringKey
{
    Task<LedgerEntry[]> GetEntriesAsync();

    Task<string[]> GetDeadLettersAsync();
}

public interface IAuditProbe : IGrainWithStringKey
{
    Task<string[]> GetSeenAsync();

    /// <summary>The agent's id and source, as its context gives them.</summary>
    Task<string[]> GetIdentityAsync();
}

public interface IReminderProbe : IGrainWithStringKey
{
    Task<ScheduledRun[]> GetRunsAsync();
}

public interface ISlowProbe : IGrainWithStringKey
{
    Task<int> GetHandledAsync();
}

public interface IEchoProbe : IGrainWithStringKey
{
    Task<string[]> GetErrorsAsync();
}

public interface IRelayProbe : IGrainWithStringKey
{
    Task<string[]> GetRelayedAsync();
}

public interface IGatedProbe : IGrainWithStringKey
{
    Task<string[]> GetSeenAsync();
}

/// <summary>Invoices each order: publishes the invoice to the customer's ledger, and sends a copy to the customer's auditor.</summary>
[Agent("billing")]
public sealed class BillingAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<OrderPlaced>, IBillingProbe
{
    private readonly IDurableDictionary<string, decimal> _invoices = context.State.GetOrAddDictionary<string, decimal>("invoices");

    public async ValueTask HandleAsync(OrderPlaced order, EventContext context)
    {
        var attempt = hooks.Attempt("billing", order.OrderId);

        // The asynchronous work comes first.
        await Task.Yield();
        if (attempt == 1 && hooks.FailFirstAttempt.ContainsKey(order.OrderId))
        {
            _invoices[order.OrderId] = -1m;
            context.Publish(new InvoiceIssued($"{order.OrderId}-abandoned", -1m), order.CustomerId);
            Context.Send(new AgentId("audit", order.CustomerId), new InvoiceIssued($"{order.OrderId}-abandoned", -1m));
            throw new InvalidOperationException($"The first attempt at order {order.OrderId} fails after it changed state and staged events.");
        }

        _invoices[order.OrderId] = order.Amount;
        context.Publish(new InvoiceIssued(order.OrderId, order.Amount), order.CustomerId);
        Context.Send(new AgentId("audit", order.CustomerId), new InvoiceIssued(order.OrderId, order.Amount));
    }

    public Task<Dictionary<string, decimal>> GetInvoicesAsync() => Task.FromResult(new Dictionary<string, decimal>(_invoices));
}

/// <summary>Records the invoices published on its customer's topic.</summary>
[Agent("ledger")]
public sealed class LedgerAgent(AgentContext context, IMessagingDiagnostics diagnostics) : Agent(context), IHandle<InvoiceIssued>, IHandle<Audited>, ILedgerProbe
{
    private readonly IDurableList<LedgerEntry> _entries = context.State.GetOrAddList<LedgerEntry>("entries");

    public ValueTask HandleAsync(InvoiceIssued invoice, EventContext context)
    {
        var envelope = context.Event;
        _entries.Add(new LedgerEntry(
            invoice.OrderId,
            invoice.Amount,
            envelope.Id,
            envelope.Source,
            envelope.Type,
            envelope.Subject,
            envelope.CausationId,
            envelope.CorrelationId,
            envelope.Time));
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(Audited audit, EventContext context)
    {
        _entries.Add(new LedgerEntry(audit.Id, 0m, context.Event.Id, context.Event.Source, context.Event.Type, null, null, null, null));
        return ValueTask.CompletedTask;
    }

    public Task<LedgerEntry[]> GetEntriesAsync() => Task.FromResult(_entries.ToArray());

    public Task<string[]> GetDeadLettersAsync() => Task.FromResult(diagnostics.InboxDeadLetters.Select(letter => letter.Reason).ToArray());
}

/// <summary>Records every event it receives, whatever its type: a handler of envelopes.</summary>
[Agent("audit")]
public sealed class AuditAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>, IAuditProbe
{
    private readonly IDurableList<string> _seen = context.State.GetOrAddList<string>("seen");

    public ValueTask HandleAsync(AgentEvent @event, EventContext context)
    {
        _seen.Add($"{@event.Type} {@event.Id}");
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetSeenAsync() => Task.FromResult(_seen.ToArray());

    public Task<string[]> GetIdentityAsync() => Task.FromResult(new[] { Context.Id.ToString(), Context.Source });
}

/// <summary>Reminds a customer of an order a moment after it's placed.</summary>
[Agent("reminder")]
public sealed class ReminderAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>, IHandle<Reminded>, IReminderProbe
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(1.5);

    private readonly IDurableList<ScheduledRun> _runs = context.State.GetOrAddList<ScheduledRun>("runs");

    public ValueTask HandleAsync(OrderPlaced order, EventContext context)
    {
        Context.Schedule(new Reminded(order.OrderId), Context.Time.GetUtcNow() + Delay);
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        _runs.Add(new ScheduledRun(reminder.Note, context.Event.DeliverAt!.Value, Context.Time.GetUtcNow()));
        return ValueTask.CompletedTask;
    }

    public Task<ScheduledRun[]> GetRunsAsync() => Task.FromResult(_runs.ToArray());
}

/// <summary>Asks for state with a reserved name, so it can't be constructed.</summary>
[Agent("reserved")]
public sealed class ReservedNameAgent(AgentContext context) : Agent(context), IHandle<Reminded>
{
    private readonly IDurableValue<int> _value = context.State.GetOrAddValue<int>("oagents.value");

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        _value.Value++;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Takes a while over each event, and reports when each handler starts and ends.</summary>
[Agent("slow")]
public sealed class SlowAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, ISlowProbe
{
    private readonly IDurableValue<int> _handled = context.State.GetOrAddValue<int>("handled");

    public async ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        hooks.Timeline.Enqueue($"start {reminder.Note}");
        await Task.Delay(TimeSpan.FromMilliseconds(100), context.CancellationToken);
        hooks.Timeline.Enqueue($"end {reminder.Note}");
        _handled.Value++;
    }

    public Task<int> GetHandledAsync() => Task.FromResult(_handled.Value);
}

/// <summary>
/// Stages what the runtime refuses, and records what it says: the very event it handles, scheduled for later, and two
/// different events with the same identity.
/// </summary>
[Agent("echo")]
public sealed class EchoAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, IEchoProbe
{
    private readonly IDurableList<string> _errors = context.State.GetOrAddList<string>("errors");

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        hooks.Attempt("echo", reminder.Note);
        try
        {
            Context.Schedule(context.Event, Context.Time.GetUtcNow() + TimeSpan.FromSeconds(1));
        }
        catch (InvalidOperationException exception)
        {
            _errors.Add(exception.Message);
        }

        var auditor = new AgentId("audit", Context.Id.Key);
        Context.Send(auditor, Twin("first"));
        try
        {
            Context.Send(auditor, Twin("second"));
        }
        catch (InvalidOperationException exception)
        {
            _errors.Add(exception.Message);
        }

        return ValueTask.CompletedTask;
    }

    private AgentEvent Twin(string note) => new()
    {
        Id = "twin",
        Source = Context.Source,
        Type = EventTypes.Reminded,
        DataContentType = AgentEvent.JsonContentType,
        Data = System.Text.Encoding.UTF8.GetBytes($"{{\"Note\":\"{note}\"}}"),
    };

    public Task<string[]> GetErrorsAsync() => Task.FromResult(_errors.ToArray());
}

/// <summary>Sends the gated agent the same event, in its envelope, from every turn: its identity is fixed.</summary>
[Agent("relay")]
public sealed class RelayAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, IRelayProbe
{
    private readonly IDurableList<string> _relayed = context.State.GetOrAddList<string>("relayed");

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        hooks.Attempt("relay", reminder.Note);
        Context.Send(new AgentId("gated", Context.Id.Key), new AgentEvent
        {
            Id = "fixed",
            Source = Context.Source,
            Type = EventTypes.Reminded,
            DataContentType = AgentEvent.JsonContentType,
            Data = "{\"Note\":\"fixed\"}"u8.ToArray(),
        });
        _relayed.Add(reminder.Note);
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetRelayedAsync() => Task.FromResult(_relayed.ToArray());
}

/// <summary>Records every event it receives, once the test opens its gate: until then, it doesn't activate.</summary>
[Agent("gated")]
public sealed class GatedAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<AgentEvent>, IGatedProbe
{
    private readonly IDurableList<string> _seen = context.State.GetOrAddList<string>("seen");

    public override Task OnActivateAsync(CancellationToken cancellationToken) => hooks.Gate.Task.WaitAsync(cancellationToken);

    public ValueTask HandleAsync(AgentEvent @event, EventContext context)
    {
        _seen.Add($"{@event.Type} {@event.Id}");
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetSeenAsync() => Task.FromResult(_seen.ToArray());
}

/// <summary>
/// Stages an event and then awaits, which the commit rule advises against, and throws on its first attempt at "x", while
/// the test delivers it another event: that delivery's journal write mustn't commit what the failed attempt staged.
/// </summary>
[Agent("starter")]
public sealed class StarterAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>
{
    public async ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        var attempt = hooks.Attempt("starter", reminder.Note);
        context.Send(new AgentId("ledger", Context.Id.Key), new InvoiceIssued($"{reminder.Note}-attempt{attempt}", 0m));
        if (reminder.Note == "x" && attempt == 1)
        {
            hooks.StarterWaiting.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(1), context.CancellationToken);
            throw new InvalidOperationException("The first attempt at x fails after it staged an event and awaited.");
        }
    }
}
