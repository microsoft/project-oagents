using System.Globalization;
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

    /// <summary>An ordered topic's events.</summary>
    public const string StepTaken = "com.contoso.ordering.step-taken.v1";

    /// <summary>An unordered topic's events, otherwise like <see cref="StepTaken"/>.</summary>
    public const string TickCounted = "com.contoso.ordering.tick-counted.v1";

    /// <summary>Events that many agents subscribe to, for a fan-out.</summary>
    public const string TextShared = "com.contoso.fanout.text-shared.v1";

    /// <summary>Events that one agent subscribes to.</summary>
    public const string TextNoted = "com.contoso.fanout.text-noted.v1";
}

// The payloads' event types, which the Oagents source generator registers with their contracts in TestJsonContext.
[EventType(EventTypes.StepTaken)]
public sealed record Step(int Number);

[EventType(EventTypes.TickCounted)]
public sealed record Tick(int Number);

[EventType(EventTypes.OrderPlaced)]
public sealed record OrderPlaced(string OrderId, string CustomerId, decimal Amount);

[EventType(EventTypes.InvoiceIssued)]
public sealed record InvoiceIssued(string OrderId, decimal Amount);

[EventType(EventTypes.Reminded)]
public sealed record Reminded(string Note);

/// <summary>A payload whose type checks itself when it's read, as a record that validates its arguments would.</summary>
[EventType(EventTypes.Audited)]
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
[JsonSerializable(typeof(Step))]
[JsonSerializable(typeof(Tick))]
[JsonSerializable(typeof(LedgerEntry))]
[JsonSerializable(typeof(ScheduledRun))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(double))]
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

public interface IFlakyProbe : IGrainWithStringKey
{
    Task<string[]> GetHandledAsync();

    Task<int> GetChangesAsync();

    Task<string[]> GetPartwayAsync();
}

public interface IJammedProbe : IGrainWithStringKey
{
    Task<string[]> GetSeenAsync();
}

public interface IRecorderProbe : IGrainWithStringKey
{
    Task<string[]> GetHandledAsync();
}

public interface IListenerProbe : IGrainWithStringKey
{
    Task<int> GetHeardAsync();
}

public interface IConflictingProbe : IGrainWithStringKey
{
    Task<string[]> GetSentAsync();
}

public interface IPatientProbe : IGrainWithStringKey
{
    Task<string[]> GetHandledAsync();
}

public interface ICounterProbe : IGrainWithStringKey
{
    Task<int> GetCountAsync();

    Task<int> WatchCountAsync();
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

    [Subscribe]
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

/// <summary>
/// Fails as the note it handles says: <c>fail-until-{n}</c> throws until attempt n, <c>always</c> (and <c>always-{name}</c>)
/// at every attempt, and <c>permanent</c> with a permanent failure; <c>stage-twice</c> stages two different events with one
/// identity, and lets the refusal escape; <c>partway</c> adds items to a list from a sequence that fails after the first,
/// for good. With <c>dirty-</c> before them, it changes state before it throws, which the commit rule advises against. It
/// handles any other note at once, and records each note it handles, with the attempt.
/// </summary>
[Agent("flaky")]
public sealed class FlakyAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, IHandle<Audited>, IFlakyProbe
{
    private const string Dirty = "dirty-";
    private const string FailUntil = "fail-until-";

    private readonly IDurableList<string> _handled = context.State.GetOrAddList<string>("handled");
    private readonly IDurableValue<int> _changes = context.State.GetOrAddValue<int>("changes");
    private readonly IDurableList<string> _partway = context.State.GetOrAddList<string>("partway");
    private readonly IDurableValue<double> _score = context.State.GetOrAddValue<double>("score");

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        hooks.Attempt("flaky-activation", Context.Id.Key);
        return base.OnActivateAsync(cancellationToken);
    }

    public async ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        var note = reminder.Note;
        hooks.FlakyAttempts.Enqueue((note, context.Attempt, Context.Time.GetUtcNow()));

        // The asynchronous work comes first.
        await Task.Yield();
        if (note == "partway")
        {
            _partway.AddRange(FailAfterTheFirst());
        }

        if (note == "unwritable")
        {
            _score.Value = double.NaN;
        }

        if (note == "stage-twice")
        {
            var auditor = new AgentId("audit", Context.Id.Key);
            context.Send(auditor, Twin("first"));
            context.Send(auditor, Twin("second"));
        }

        if (!hooks.Healed.ContainsKey(note))
        {
            if (note == "permanent")
            {
                throw new PermanentFailureException($"{note} can never be handled.");
            }

            var plan = note.StartsWith(Dirty, StringComparison.Ordinal) ? note[Dirty.Length..] : note;
            if (plan.StartsWith("always", StringComparison.Ordinal) || (plan.StartsWith(FailUntil, StringComparison.Ordinal) && context.Attempt < int.Parse(plan[FailUntil.Length..], CultureInfo.InvariantCulture)))
            {
                if (plan != note)
                {
                    _changes.Value++;
                }

                throw new InvalidOperationException($"Attempt {context.Attempt} at {note} fails.");
            }
        }

        _handled.Add($"{note} {context.Attempt}");
    }

    public ValueTask HandleAsync(Audited audit, EventContext context) => throw new InvalidOperationException($"The flaky agent can't audit {audit.Id}.");

    public Task<string[]> GetHandledAsync() => Task.FromResult(_handled.ToArray());

    public Task<int> GetChangesAsync() => Task.FromResult(_changes.Value);

    public Task<string[]> GetPartwayAsync() => Task.FromResult(_partway.ToArray());

    private static IEnumerable<string> FailAfterTheFirst()
    {
        yield return "first";
        throw new PermanentFailureException("The second item can never be had.");
    }

    private AgentEvent Twin(string note) => new()
    {
        Id = "twin",
        Source = Context.Source,
        Type = EventTypes.Reminded,
        DataContentType = AgentEvent.JsonContentType,
        Data = System.Text.Encoding.UTF8.GetBytes($"{{\"Note\":\"{note}\"}}"),
    };
}

/// <summary>Forwards each reminder to the jammed agent with its key.</summary>
[Agent("forwarder")]
public sealed class ForwarderAgent(AgentContext context) : Agent(context), IHandle<Reminded>
{
    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        context.Send(new AgentId("jammed", Context.Id.Key), new Reminded(reminder.Note));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records each reminder once the test unjams it: until then, its first handler holds its inbox.</summary>
[Agent("jammed")]
public sealed class JammedAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, IJammedProbe
{
    private readonly IDurableList<string> _seen = context.State.GetOrAddList<string>("seen");

    public async ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        await hooks.Unjammed.Task.WaitAsync(context.CancellationToken);
        _seen.Add(reminder.Note);
    }

    public Task<string[]> GetSeenAsync() => Task.FromResult(_seen.ToArray());
}

/// <summary>
/// Sends the gated agent an event with the same id from every turn, with the turn's note in it: a different event each time,
/// which conflicts with the one before while that isn't delivered. A note that starts with <c>catch-</c> catches the
/// refusal; one that starts with <c>self-</c> schedules the event for the agent itself, an hour later, instead.
/// </summary>
[Agent("conflicting")]
public sealed class ConflictingAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, IConflictingProbe
{
    private readonly IDurableList<string> _sent = context.State.GetOrAddList<string>("sent");

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        hooks.Attempt("conflicting", reminder.Note);
        var @event = new AgentEvent
        {
            Id = "fixed",
            Source = Context.Source,
            Type = EventTypes.Reminded,
            DataContentType = AgentEvent.JsonContentType,
            Data = System.Text.Encoding.UTF8.GetBytes($"{{\"Note\":\"{reminder.Note}\"}}"),
        };
        if (reminder.Note.StartsWith("self-", StringComparison.Ordinal))
        {
            Context.Schedule(@event with { Id = "fixed-self" }, Context.Time.GetUtcNow().AddHours(1));
        }
        else if (reminder.Note.StartsWith("catch-", StringComparison.Ordinal))
        {
            try
            {
                context.Send(new AgentId("gated", Context.Id.Key), @event);
            }
            catch (InvalidOperationException)
            {
                _sent.Add($"refused {reminder.Note}");
                return ValueTask.CompletedTask;
            }
        }
        else
        {
            context.Send(new AgentId("gated", Context.Id.Key), @event);
        }

        _sent.Add(reminder.Note);
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetSentAsync() => Task.FromResult(_sent.ToArray());
}

/// <summary>
/// Waits at the first run of each note until it's cancelled, as when its silo stops, and records each run's attempt. Its
/// policy allows one attempt, so a cancellation taken for a failure would dead-letter the event. The note <c>ignore</c> goes
/// on regardless, and sends an event.
/// </summary>
[Agent("patient")]
public sealed class PatientAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, IPatientProbe
{
    private readonly IDurableList<string> _handled = context.State.GetOrAddList<string>("handled");

    public async ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        if (hooks.Attempt("patient", reminder.Note) == 1)
        {
            hooks.PatientWaiting.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            }
            catch (OperationCanceledException cancelled)
            {
                if (reminder.Note != "ignore")
                {
                    // As libraries can: the cancellation comes as another exception.
                    throw new InvalidOperationException("The wait was cancelled.", cancelled);
                }

                context.Send(new AgentId("audit", Context.Id.Key), new Audited(reminder.Note));
            }
        }

        _handled.Add($"{reminder.Note} {context.Attempt}");
    }

    public Task<string[]> GetHandledAsync() => Task.FromResult(_handled.ToArray());
}

/// <summary>Counts the reminders it handles.</summary>
[Agent("counter")]
public sealed class CounterAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Reminded>, ICounterProbe
{
    private readonly IDurableValue<int> _count = context.State.GetOrAddValue<int>("count");

    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        _count.Value++;
        hooks.Count();
        return ValueTask.CompletedTask;
    }

    public Task<int> GetCountAsync() => Task.FromResult(_count.Value);

    // The watch begins with the value as it's committed.
    public async Task<int> WatchCountAsync()
    {
        await foreach (var change in Context.State.WatchAsync(_count))
        {
            return change.Value;
        }

        return -1;
    }
}

/// <summary>
/// Sends a recorder numbered events from one turn, in order: a note <c>{kind} {first} {last} {recorder}</c>, where the kind
/// is <c>step</c>, for the ordered topic, <c>tick</c>, for an unordered one, or <c>later-step</c>, for steps due 3 seconds
/// later.
/// </summary>
[Agent("sequencer")]
public sealed class SequencerAgent(AgentContext context) : Agent(context), IHandle<Reminded>
{
    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        var parts = reminder.Note.Split(' ');
        var recorder = new AgentId("recorder", parts[3]);
        for (var number = int.Parse(parts[1], CultureInfo.InvariantCulture); number <= int.Parse(parts[2], CultureInfo.InvariantCulture); number++)
        {
            switch (parts[0])
            {
                case "step":
                    context.Send(recorder, new Step(number));
                    break;
                case "later-step":
                    var step = AgentEvent.Create(Guid.NewGuid().ToString(), EventTypes.StepTaken, Context.Source, new Step(number), TestJsonContext.Default.Step);
                    context.Send(recorder, step with { DeliverAt = Context.Time.GetUtcNow().AddSeconds(3) });
                    break;
                default:
                    context.Send(recorder, new Tick(number));
                    break;
            }
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Records the steps and ticks it handles, in the order it handles them. A step that the hooks name fails as many attempts
/// as they say, before it changes anything, or for good if they say -1.
/// </summary>
[Agent("recorder")]
public sealed class RecorderAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<Step>, IHandle<Tick>, IRecorderProbe
{
    private readonly IDurableList<string> _handled = context.State.GetOrAddList<string>("handled");

    public ValueTask HandleAsync(Step step, EventContext context)
    {
        if (hooks.FailingSteps.TryGetValue($"{Context.Id.Key} {step.Number}", out var failures) && (failures < 0 || context.Attempt <= failures))
        {
            throw failures < 0
                ? new PermanentFailureException($"Step {step.Number} can never be taken.")
                : new InvalidOperationException($"Step {step.Number} fails at attempt {context.Attempt}.");
        }

        _handled.Add($"step {step.Number}");
        return ValueTask.CompletedTask;
    }

    public async ValueTask HandleAsync(Tick tick, EventContext context)
    {
        // Tick 0 holds the recorder until the test unjams it.
        if (tick.Number == 0)
        {
            hooks.RecorderJammed.TrySetResult();
            await hooks.Unjammed.Task.WaitAsync(context.CancellationToken);
        }

        _handled.Add($"tick {tick.Number}");
    }

    public Task<string[]> GetHandledAsync() => Task.FromResult(_handled.ToArray());
}

/// <summary>
/// Publishes events from one turn: a note <c>{type} {count} {size}</c> publishes that many events of the type, each with that
/// many bytes of data.
/// </summary>
[Agent("broadcaster")]
public sealed class BroadcasterAgent(AgentContext context) : Agent(context), IHandle<Reminded>
{
    public ValueTask HandleAsync(Reminded reminder, EventContext context)
    {
        var parts = reminder.Note.Split(' ');
        var data = new byte[int.Parse(parts[2], CultureInfo.InvariantCulture)];
        Random.Shared.NextBytes(data);
        for (var count = int.Parse(parts[1], CultureInfo.InvariantCulture); count > 0; count--)
        {
            context.Publish(new AgentEvent
            {
                Id = Guid.NewGuid().ToString(),
                Source = Context.Source,
                Type = parts[0],
                DataContentType = "application/octet-stream",
                Data = data,
            });
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Counts the events it hears, outside its state, so that its journal holds only what the runtime writes.</summary>
[Agent("listener")]
public sealed class ListenerAgent(AgentContext context, TestHooks hooks) : Agent(context), IHandle<AgentEvent>, IListenerProbe
{
    public ValueTask HandleAsync(AgentEvent @event, EventContext context)
    {
        hooks.Attempt("listener", Context.Id.Key);
        return ValueTask.CompletedTask;
    }

    public Task<int> GetHeardAsync() => Task.FromResult(hooks.AttemptsOf("listener", Context.Id.Key));
}
