using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;

namespace Oagents.Runtime;

/// <summary>
/// A schedule as the agent's journal holds it: its setting, which a new one replaces; when it's next due, and when it last
/// triggered; a cron schedule's expression and time zone; what its occurrences carry of the event that set it; and whether
/// the agent's class declares it.
/// </summary>
/// <param name="Generation">The setting's identity, which its occurrences carry: an occurrence of another isn't handled.</param>
/// <param name="Due">When it's next due, or <see langword="null"/> once a one-shot schedule triggered, or a cron schedule ended.</param>
/// <param name="Previous">When it last triggered.</param>
/// <param name="Cron">A cron schedule's expression, or <see langword="null"/> for a one-shot schedule.</param>
/// <param name="TimeZone">A cron schedule's time zone, by its IANA id, or <see langword="null"/> for UTC.</param>
/// <param name="Cause">The id of the event whose handler set the schedule, which caused its occurrences.</param>
/// <param name="Correlation">That event's correlation, or its id if it had none.</param>
/// <param name="Tenant">That event's tenant.</param>
/// <param name="Session">That event's session.</param>
/// <param name="Actor">That event's actor.</param>
/// <param name="Declared">
/// Whether the agent's class declares it (<see cref="ScheduleAttribute"/>): set as the agent activates, with no event that
/// caused it, and removed once the class no longer declares it. A release without declared schedules ignores this, and keeps
/// the schedule as if a handler had set it, rewriting it without the mark as it triggers: a schedule without a
/// <paramref name="Cause"/>, which only a class declares, is the class's all the same.
/// </param>
[GenerateSerializer, Immutable, Alias("oagents.schedule.v1")]
internal sealed record ScheduleEntry(
    [property: Id(0)] string Generation,
    [property: Id(1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? Due,
    [property: Id(2), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DateTimeOffset? Previous,
    [property: Id(3), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Cron,
    [property: Id(4), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? TimeZone,
    [property: Id(5), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Cause,
    [property: Id(6), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Correlation,
    [property: Id(7), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Tenant,
    [property: Id(8), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Session,
    [property: Id(9), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Actor,
    [property: Id(10), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Declared = false)
{
    /// <summary>Gets whether the schedule recurs: a cron schedule.</summary>
    [JsonIgnore]
    public bool Recurs => Cron is not null;

    /// <summary>A one-shot schedule, set by the handler of an event.</summary>
    public static ScheduleEntry Once(string generation, DateTimeOffset at, AgentEvent cause) =>
        new(generation, at, Previous: null, Cron: null, TimeZone: null, cause.Id, cause.CorrelationId ?? cause.Id, cause.TenantId, cause.SessionId, cause.Actor);

    /// <summary>A cron schedule, set by the handler of an event, with its first occurrence.</summary>
    public static ScheduleEntry Recurring(string generation, DateTimeOffset first, string cron, string? timeZone, AgentEvent cause) =>
        new(generation, first, Previous: null, cron, timeZone, cause.Id, cause.CorrelationId ?? cause.Id, cause.TenantId, cause.SessionId, cause.Actor);

    /// <summary>A cron schedule that the agent's class declares, with its first occurrence, which no event caused.</summary>
    public static ScheduleEntry OfClass(string generation, DateTimeOffset? first, string cron, string? timeZone) =>
        new(generation, first, Previous: null, cron, timeZone, Cause: null, Correlation: null, Tenant: null, Session: null, Actor: null, Declared: true);

    /// <summary>The schedule, as <see cref="AgentSchedules"/> shows it.</summary>
    public AgentSchedule ToSchedule(string name) => new(name, Due, Previous, Cron, TimeZone, Declared);
}

/// <summary>
/// An agent's schedules (<see cref="AgentSchedules"/>), which its journal holds, and the one wake-up that they share: a message
/// that the agent sends itself, due when the first of them is, which the inbox keeps across restarts, as Durable Jobs wakes
/// the agent for it.
/// </summary>
/// <remarks>
/// <para>
/// The wake-up triggers the schedules that are due, at most <see cref="MaxTriggeredPerWakeUp"/> in each journal write: it sends
/// the agent an event for each, a one-shot schedule's done, and a cron schedule moves on to its first occurrence after now,
/// skipping those that were due while the agent couldn't run. Then the next wake-up follows the first schedule that's due. A
/// schedule set for a later time needs no wake-up of its own while one is due before it, which moves on to it, so an agent that
/// puts off a deadline with each event it handles sends itself one message per deadline, not one per event.
/// </para>
/// <para>
/// An occurrence's event carries its schedule's name and setting in a header, which a retry's copy keeps: the agent handles it
/// only if the schedule still has that setting, so one that the agent cancelled or replaced since is discarded. A redrive's
/// copy drops the header, so an operator who redrives an occurrence has it handled whatever became of its schedule. A one-shot
/// schedule is removed in the turn that handles its occurrence, and with its occurrence's dead letter.
/// </para>
/// <para>
/// The inbox dead-letters a message whose attempts activations that stopped without recording them interrupted for six hours,
/// as it starts: a wake-up among them would leave the schedules without one, and a one-shot schedule's occurrence among them
/// would never reach the agent's own dead-lettering. So as the agent activates, once its inbox has started, the wake-up is
/// sent again, and the one-shot schedule is done (<see cref="Reconcile"/>).
/// </para>
/// <para>
/// Then the agent's schedules follow the ones that its class declares (<see cref="Declare"/>), which no handler sets or
/// cancels: each is a cron schedule that the journal marks as the class's, and that no event caused, so that a release that
/// no longer declares it removes it.
/// </para>
/// </remarks>
internal sealed partial class ScheduleTable : IInboxHandler
{
    /// <summary>The name of the state of the agent's schedules: <c>oagents.schedules</c>.</summary>
    internal const string SchedulesName = "oagents.schedules";

    /// <summary>The name of the state of the wake-ups that the agent sent itself, and when each is due: <c>oagents.schedules.wake-ups</c>.</summary>
    internal const string WakeUpsName = "oagents.schedules.wake-ups";

    /// <summary>The subject of the message that wakes the agent for its schedules.</summary>
    internal const string WakeUpSubject = "oagents-schedule";

    /// <summary>The header of an occurrence's event that names its schedule's setting and its schedule: <c>{generation}/{name}</c>.</summary>
    internal const string OccurrenceHeader = "oagents-schedule";

    /// <summary>The most characters that a schedule's name has.</summary>
    internal const int MaxNameLength = 256;

    /// <summary>The most schedules that one wake-up triggers, in one journal write: the next wake-up, due at once, goes on.</summary>
    internal const int MaxTriggeredPerWakeUp = 100;

    /// <summary>How long a schedule whose next occurrence this process couldn't work out waits before it tries again.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    private readonly AgentId _agent;
    private readonly GrainId _grain;
    private readonly string _source;
    private readonly AgentRuntime _runtime;
    private readonly IOutbox _outbox;
    private readonly SentEvents _sent;
    private readonly ILogger _logger;
    private readonly IDurableDictionary<string, ScheduleEntry> _schedules;
    private readonly IDurableDictionary<string, DateTimeOffset> _wakeUps;

    // By when they're due, then by name, ordinally: names that a culture would equate are distinct schedules.
    private static readonly Comparer<(DateTimeOffset Due, string Name)> ByDue = Comparer<(DateTimeOffset Due, string Name)>.Create(
        static (left, right) => left.Due.CompareTo(right.Due) is var due and not 0 ? due : string.CompareOrdinal(left.Name, right.Name));

    // The schedules that are due, by when: rebuilt from the journal's state when first needed.
    private SortedSet<(DateTimeOffset Due, string Name)>? _index;

    // The schedules whose next occurrence this process couldn't work out, such as in a time zone that it doesn't know, and when
    // each tries again: lost with the activation, whose successor tries at once.
    private Dictionary<string, DateTimeOffset>? _retrying;

    public ScheduleTable(AgentId agent, GrainId grain, string source, AgentRuntime runtime, IOutbox outbox, SentEvents sent, IDurableStateManager state, ILogger logger)
    {
        _agent = agent;
        _grain = grain;
        _source = source;
        _runtime = runtime;
        _outbox = outbox;
        _sent = sent;
        _logger = logger;
        _schedules = state.GetOrAddDictionary<string, ScheduleEntry>(SchedulesName);
        _wakeUps = state.GetOrAddDictionary<string, DateTimeOffset>(WakeUpsName);
    }

    private SortedSet<(DateTimeOffset Due, string Name)> Index => _index ??= new(
        _schedules.Where(schedule => schedule.Value.Due is not null).Select(schedule => (schedule.Value.Due!.Value, schedule.Key)), ByDue);

    /// <summary>Gets how many wake-ups the agent sent itself that haven't woken it yet.</summary>
    internal int PendingWakeUps => _wakeUps.Count;

    /// <summary>A new identity: of a schedule's setting, or of a wake-up.</summary>
    public string NewGeneration() => Guid.CreateVersion7(_runtime.Time.GetUtcNow()).ToString("N");

    /// <summary>Gets a schedule, as a turn's staged changes leave it, if there are any.</summary>
    public bool TryGet(string name, IReadOnlyDictionary<string, ScheduleEntry?>? staged, [NotNullWhen(true)] out ScheduleEntry? entry)
    {
        if (staged is not null && staged.TryGetValue(name, out entry))
        {
            return entry is not null;
        }

        return _schedules.TryGetValue(name, out entry);
    }

    /// <summary>Gets every schedule, by name, as a turn's staged changes leave them, if there are any.</summary>
    public IEnumerable<KeyValuePair<string, ScheduleEntry>> All(IReadOnlyDictionary<string, ScheduleEntry?>? staged)
    {
        var all = new SortedDictionary<string, ScheduleEntry>(StringComparer.Ordinal);
        foreach (var (name, entry) in _schedules)
        {
            all[name] = entry;
        }

        foreach (var (name, entry) in staged ?? new Dictionary<string, ScheduleEntry?>())
        {
            if (entry is null)
            {
                all.Remove(name);
            }
            else
            {
                all[name] = entry;
            }
        }

        return all;
    }

    /// <summary>Gets how many schedules there are, as a turn's staged changes leave them, if there are any.</summary>
    public int Count(IReadOnlyDictionary<string, ScheduleEntry?>? staged) =>
        staged is null or { Count: 0 } ? _schedules.Count : All(staged).Count();

    /// <summary>
    /// Applies a turn's changes, as it commits, in the agent's next journal write: and makes sure that a wake-up is due by the
    /// first schedule's time.
    /// </summary>
    public void Apply(IReadOnlyDictionary<string, ScheduleEntry?> staged)
    {
        foreach (var (name, entry) in staged)
        {
            if (entry is null)
            {
                Remove(name);
            }
            else
            {
                Put(name, entry);
            }
        }

        EnsureWakeUp();
    }

    /// <summary>
    /// Checks an event that the agent is to handle: one of a schedule's occurrences whose schedule has another setting now, or
    /// none, is discarded. Otherwise, a one-shot schedule's name comes back, for the turn that handles its occurrence to remove.
    /// </summary>
    /// <returns>Whether the event is discarded.</returns>
    public bool Discards(InboxMessage delivery, out string? fired)
    {
        fired = null;
        if (!TryGetOccurrence(delivery.Envelope, out var generation, out var name))
        {
            return false;
        }

        if (_schedules.TryGetValue(name, out var entry) && entry.Generation == generation)
        {
            fired = entry.Recurs ? null : name;
            return false;
        }

        _runtime.Instruments.ScheduleOccurrence(_agent.Type, "discarded");
        LogOccurrenceDiscarded(_logger, _agent, name);
        return true;
    }

    /// <summary>
    /// As the agent activates, once its inbox has started, does without what the inbox dead-lettered of the schedules'
    /// messages: as it does a message whose attempts activations that stopped without recording them interrupted for six
    /// hours (<c>InboxRetryTimeout</c>). A wake-up that it dead-lettered is sent again, and a one-shot schedule whose
    /// occurrence's event it dead-lettered is done.
    /// </summary>
    /// <returns>Whether anything changed, which the agent writes at once: a wake-up wakes it only once it's durable.</returns>
    public bool Reconcile(IReadOnlyList<InboxDeadLetter> deadLetters)
    {
        if (_wakeUps.Count == 0 && _schedules.Count == 0)
        {
            return false;
        }

        var changed = false;
        foreach (var deadLetter in deadLetters)
        {
            var envelope = deadLetter.Message.Envelope;
            if (CanHandle(deadLetter.Message))
            {
                changed |= _wakeUps.Remove(Encoding.UTF8.GetString(envelope.Payload));
            }
            else if (TryGetOccurrence(envelope, out var generation, out var name)
                && _schedules.TryGetValue(name, out var entry)
                && entry.Generation == generation
                && !entry.Recurs)
            {
                Remove(name);
                changed = true;
            }
        }

        if (changed)
        {
            EnsureWakeUp();
        }

        return changed;
    }

    /// <summary>
    /// As the agent activates, once the inbox's dead letters are reconciled: gives the agent the schedules that its class
    /// declares, as declared. A schedule that it has with the expression and the time zone goes on as it was, the class's now,
    /// with no event that caused it, if a handler set it; one that it doesn't have, or has otherwise, starts afresh, from its
    /// first occurrence after now, and the earlier one's occurrences are discarded; and one that the class declared, and
    /// doesn't any more, is removed, as if cancelled.
    /// </summary>
    /// <param name="declarations">The schedules that the agent's class declares.</param>
    /// <returns>Whether anything changed, which the agent writes at once, as for <see cref="Reconcile"/>.</returns>
    public bool Declare(IReadOnlyList<ScheduleDeclaration> declarations)
    {
        // A schedule that a handler set has the event that set it as its cause, so one without is the class's, even if a release
        // without declared schedules rewrote it without its mark, as it does each time it triggers.
        var changed = false;
        foreach (var name in _schedules
            .Where(schedule => (schedule.Value.Declared || schedule.Value.Cause is null)
                && !declarations.Any(declaration => string.Equals(declaration.Name, schedule.Key, StringComparison.Ordinal)))
            .Select(schedule => schedule.Key)
            .ToList())
        {
            Remove(name);
            LogDeclaredScheduleRemoved(_logger, _agent, name);
            changed = true;
        }

        var now = _runtime.Time.GetUtcNow();
        foreach (var declaration in declarations)
        {
            if (_schedules.TryGetValue(declaration.Name, out var existing)
                && string.Equals(existing.Cron, declaration.Cron, StringComparison.Ordinal)
                && string.Equals(existing.TimeZone, declaration.TimeZone, StringComparison.Ordinal))
            {
                // One that a handler set, or that a release without declared schedules kept as if a handler had, is the class's.
                var declared = existing with { Cause = null, Correlation = null, Tenant = null, Session = null, Actor = null, Declared = true };
                if (declared != existing)
                {
                    Put(declaration.Name, declared);
                    changed = true;
                }

                continue;
            }

            // The silo checked the time zone as it started, and the runtime the expression, for every agent.
            var first = CronSchedule.Parse(declaration.Cron, declaration.TimeZone, _agent, declaration.Name).NextAfter(now);
            Put(declaration.Name, ScheduleEntry.OfClass(NewGeneration(), first, declaration.Cron, declaration.TimeZone));
            if (first is null)
            {
                LogDeclaredScheduleNeverOccurs(_logger, _agent, declaration.Name, declaration.Cron, declaration.TimeZone ?? "UTC", now);
            }
            else
            {
                LogDeclaredScheduleSet(_logger, _agent, declaration.Name, declaration.Cron, declaration.TimeZone ?? "UTC", first.Value);
            }

            changed = true;
        }

        if (changed)
        {
            EnsureWakeUp();
        }

        return changed;
    }

    /// <summary>Removes a one-shot schedule whose occurrence's event is dead-lettered, in the dead letter's journal write.</summary>
    public void Failed(InboxMessage delivery)
    {
        if (TryGetOccurrence(delivery.Envelope, out var generation, out var name)
            && _schedules.TryGetValue(name, out var entry)
            && entry.Generation == generation
            && !entry.Recurs)
        {
            Remove(name);
        }
    }

    public bool CanHandle(InboxMessage message) => string.Equals(message.Envelope.Subject, WakeUpSubject, StringComparison.Ordinal);

    /// <summary>Wakes the agent for its schedules: triggers those that are due, and sends the next wake-up.</summary>
    public ValueTask HandleAsync(IInboxHandlerContext context, CancellationToken cancellationToken)
    {
        _wakeUps.Remove(Encoding.UTF8.GetString(context.Message.Envelope.Payload));
        var now = _runtime.Time.GetUtcNow();
        var triggered = 0;
        foreach (var (due, name) in Index.TakeWhile(scheduled => scheduled.Due <= now).ToList())
        {
            if (triggered == MaxTriggeredPerWakeUp)
            {
                break;
            }

            if (_retrying is not null && _retrying.TryGetValue(name, out var retryAt) && retryAt > now)
            {
                continue;
            }

            if (Trigger(name, _schedules[name], due, now))
            {
                triggered++;
            }
        }

        EnsureWakeUp();
        context.Complete();
        return ValueTask.CompletedTask;
    }

    /// <summary>Gets the name and setting of the schedule whose occurrence a delivery is.</summary>
    internal static bool TryGetOccurrence(Envelope envelope, [NotNullWhen(true)] out string? generation, [NotNullWhen(true)] out string? name)
    {
        if (envelope.Headers?.GetValueOrDefault(OccurrenceHeader) is { } header)
        {
            var value = Encoding.UTF8.GetString(header);
            var slash = value.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0)
            {
                generation = value[..slash];
                name = value[(slash + 1)..];
                return true;
            }
        }

        generation = null;
        name = null;
        return false;
    }

    // Sends the agent its schedule's occurrence, and moves the schedule on: a one-shot schedule is done, and a cron schedule
    // goes on to its first occurrence after now, from the latest that's due, which is the one that triggers.
    private bool Trigger(string name, ScheduleEntry entry, DateTimeOffset due, DateTimeOffset now)
    {
        var occurrence = due;
        ScheduleEntry next;
        if (entry.Recurs)
        {
            try
            {
                var schedule = CronSchedule.Parse(entry.Cron!, entry.TimeZone, _agent, name);
                if (schedule.LatestAtOrBefore(now) is { } latest && latest > due)
                {
                    occurrence = latest;
                    LogOccurrencesSkipped(_logger, _agent, name, due, now, latest);
                }

                next = entry with { Due = schedule.NextAfter(now), Previous = occurrence };
                if (next.Due is null)
                {
                    LogScheduleEnded(_logger, _agent, name, occurrence, entry.Cron!);
                }
            }
            catch (ArgumentException exception)
            {
                (_retrying ??= new(StringComparer.Ordinal))[name] = now + RetryDelay;
                LogScheduleFailed(_logger, exception, _agent, name, RetryDelay);
                return false;
            }
        }
        else
        {
            next = entry with { Due = null, Previous = occurrence };
        }

        Send(name, entry, occurrence, now);
        Put(name, next);
        _runtime.Instruments.ScheduleOccurrence(_agent.Type, "triggered");
        return true;
    }

    // The occurrence's event, which the agent sends itself, with its schedule's name and setting, and which the journal tap
    // gets as it gets the agent's other events.
    private void Send(string name, ScheduleEntry entry, DateTimeOffset occurrence, DateTimeOffset now)
    {
        var payload = new ScheduleTriggered(name, occurrence, entry.Previous);
        var id = Guid.CreateVersion7(now).ToString();
        var @event = (_runtime.EventTypes.TryGet(ScheduleTriggered.TypeName, out var registered) && registered is EventType<ScheduleTriggered> typed
            ? AgentEvent.Create(id, ScheduleTriggered.TypeName, _source, payload, typed.JsonTypeInfo) with { DataSchema = typed.Schema.Id }
            : AgentEvent.Create(id, ScheduleTriggered.TypeName, _source, payload, OagentsEventsJsonContext.Default.ScheduleTriggered)) with
        {
            Time = now,
            CausationId = entry.Cause,
            CorrelationId = entry.Correlation,
            TenantId = entry.Tenant,
            SessionId = entry.Session,
            Actor = entry.Actor,
        };

        var message = EventEnvelopes.ToOutboxMessage(@event, _agent, _grain);
        _outbox.Send(new OutboxMessage
        {
            Envelope = message.Envelope with
            {
                Headers = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [OccurrenceHeader] = Encoding.UTF8.GetBytes($"{entry.Generation}/{name}") },
            },
            ReceiverId = message.ReceiverId,
        });

        if (_runtime.Taps)
        {
            var tap = StreamAgents.TapOf(@event);
            var tapped = EventEnvelopes.ToOutboxMessage(@event, tap, _runtime.Resolver.GetGrainId(tap));
            _sent.Send(_outbox, [new OutgoingDelivery(tapped.Envelope.MessageId, EventEnvelopes.EventKeyOf(@event), tap, tapped.Envelope.Payload, DeliverAt: null, Ordered: false)]);
        }
    }

    private void Put(string name, ScheduleEntry entry)
    {
        if (_schedules.TryGetValue(name, out var existing) && existing.Due is { } due)
        {
            Index.Remove((due, name));
        }

        _schedules[name] = entry;
        if (entry.Due is { } next)
        {
            Index.Add((next, name));
        }

        _retrying?.Remove(name);
    }

    private void Remove(string name)
    {
        if (_schedules.TryGetValue(name, out var existing))
        {
            if (existing.Due is { } due)
            {
                Index.Remove((due, name));
            }

            _schedules.Remove(name);
        }

        _retrying?.Remove(name);
    }

    // The schedules' one wake-up: sent for the first that's due, unless one is due by then. One that a schedule set later left
    // behind wakes the agent early, and then the next follows the first that's due. A schedule that tries again later waits.
    private void EnsureWakeUp()
    {
        DateTimeOffset? first = null;
        foreach (var (due, name) in Index)
        {
            if (first is { } earliest && due >= earliest)
            {
                break;
            }

            var at = _retrying is not null && _retrying.TryGetValue(name, out var retryAt) && retryAt > due ? retryAt : due;
            first = first is { } before && before <= at ? before : at;
        }

        if (first is not { } wakeAt || _wakeUps.Values.Any(pending => pending <= wakeAt))
        {
            return;
        }

        var id = NewGeneration();
        _wakeUps[id] = wakeAt;
        _outbox.Send(new OutboxMessage
        {
            Envelope = new Envelope
            {
                MessageId = MessageId.Create("oagents-schedule", id),
                Subject = WakeUpSubject,
                Payload = Encoding.UTF8.GetBytes(id),
                DeliverAt = wakeAt,
            },
            ReceiverId = _grain,
        });
    }

    [LoggerMessage(1010, LogLevel.Warning, "Agent '{Agent}''s schedule '{Name}' was due at {Due}, and triggers at {Now} for its latest occurrence that's due, at {Occurrence}: those between them don't trigger.")]
    private static partial void LogOccurrencesSkipped(ILogger logger, AgentId agent, string name, DateTimeOffset due, DateTimeOffset now, DateTimeOffset occurrence);

    [LoggerMessage(1011, LogLevel.Information, "Agent '{Agent}''s schedule '{Name}' triggered its last occurrence, at {Occurrence}: cron expression '{Cron}' has none after it.")]
    private static partial void LogScheduleEnded(ILogger logger, AgentId agent, string name, DateTimeOffset occurrence, string cron);

    [LoggerMessage(1012, LogLevel.Error, "Agent '{Agent}' couldn't work out its schedule '{Name}''s occurrences, and tries again in {RetryDelay}.")]
    private static partial void LogScheduleFailed(ILogger logger, Exception exception, AgentId agent, string name, TimeSpan retryDelay);

    [LoggerMessage(1013, LogLevel.Debug, "Agent '{Agent}' discards an occurrence of its schedule '{Name}', which it cancelled or set again since the occurrence triggered.")]
    private static partial void LogOccurrenceDiscarded(ILogger logger, AgentId agent, string name);

    [LoggerMessage(1014, LogLevel.Debug, "Agent '{Agent}' sets its schedule '{Name}' as its class declares it, '{Cron}' in {TimeZone}: next at {Next}.")]
    private static partial void LogDeclaredScheduleSet(ILogger logger, AgentId agent, string name, string cron, string timeZone, DateTimeOffset next);

    [LoggerMessage(1015, LogLevel.Debug, "Agent '{Agent}' removes its schedule '{Name}', which its class no longer declares.")]
    private static partial void LogDeclaredScheduleRemoved(ILogger logger, AgentId agent, string name);

    [LoggerMessage(1016, LogLevel.Warning, "Agent '{Agent}''s schedule '{Name}', which its class declares, never triggers: '{Cron}' in {TimeZone} has no occurrence after {Now} with the values that H stands for in this agent.")]
    private static partial void LogDeclaredScheduleNeverOccurs(ILogger logger, AgentId agent, string name, string cron, string timeZone, DateTimeOffset now);
}
