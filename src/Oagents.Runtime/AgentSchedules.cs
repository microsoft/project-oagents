using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Oagents.Runtime;

namespace Oagents;

/// <summary>
/// An agent's schedules: named times at which the runtime sends the agent a <see cref="ScheduleTriggered"/> event, once, or at
/// each occurrence of a cron expression. A schedule survives restarts, and can be changed or cancelled until it triggers.
/// </summary>
/// <remarks>
/// <para>
/// A one-shot schedule is a deadline, a reminder or a follow-up: <see cref="Set(string, DateTimeOffset)"/>. A cron schedule
/// recurs: <see cref="Set(string, string, string?)"/>, in a time zone, where daylight saving time skips and repeats local times
/// as Vixie cron does. Setting a name again replaces its schedule with a new one, whose occurrences start afresh, without the
/// earlier one's; but a cron schedule set again with its expression and time zone goes on as it was. <see cref="Cancel"/>
/// removes a schedule.
/// </para>
/// <para>
/// Set and cancel schedules in an event handler, which stages them as it stages events: they take effect when the handler
/// returns, with its state changes, and not at all if it throws. Once they have, the agent handles no occurrence of the schedule
/// they replaced or cancelled, even one that was due already, unless an operator redrives its dead letter. A request handler,
/// which only reads, and the members that read here, see the schedules as the handled events left them; an event handler sees
/// what it staged too.
/// </para>
/// <para>
/// Each occurrence is an event that the agent sends itself, with the schedule's name and when it was due, handled as any other
/// event, retried if its handler throws, and caused by the event whose handler set the schedule, whose correlation, tenant,
/// session and actor it carries. An occurrence that was due while the agent couldn't run, such as while its cluster was down,
/// triggers when it can, and a cron schedule then skips to its latest occurrence that's due: the event says which occurrence
/// triggered before it. The agent class handles <see cref="ScheduleTriggered"/> with <see cref="IHandle{TEvent}"/>, or every
/// event with <c>IHandle&lt;AgentEvent&gt;</c>: setting a schedule otherwise throws.
/// </para>
/// <para>
/// An agent's schedules share one wake-up, a message that its inbox holds until the first is due, so they take one place in the
/// inbox however many there are. They're journaled with the agent's state, under <c>oagents.schedules</c>.
/// </para>
/// <para>
/// The schedules that the agent's class declares, with <see cref="ScheduleAttribute"/>, are among them: the agent sets them as
/// it activates, as its class declares them. A handler reads them, but can't set or cancel them.
/// </para>
/// </remarks>
public sealed class AgentSchedules : IReadOnlyCollection<AgentSchedule>
{
    private readonly AgentContext _agent;

    internal AgentSchedules(AgentContext agent) => _agent = agent;

    /// <summary>Gets how many schedules the agent has.</summary>
    public int Count => _agent.ScheduleTable.Count(_agent.StagedSchedules);

    /// <summary>
    /// Sets a schedule that triggers once, at a time, replacing any schedule of the name: a deadline, a reminder or a
    /// follow-up. A time that has passed triggers at once.
    /// </summary>
    /// <param name="name">
    /// The schedule's name, unique in the agent: at most 256 characters, none of them control characters, and no surrogate
    /// without its pair.
    /// </param>
    /// <param name="at">When the schedule triggers, by the agent's clock, <see cref="AgentContext.Time"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> isn't a schedule's name.</exception>
    /// <exception cref="InvalidOperationException">
    /// The agent isn't handling an event, its class doesn't handle <see cref="ScheduleTriggered"/>, or its class declares a
    /// schedule of the name (<see cref="ScheduleAttribute"/>).
    /// </exception>
    public void Set(string name, DateTimeOffset at)
    {
        var turn = _agent.CurrentTurn;
        CheckName(name);
        CheckNotDeclared(name);
        _agent.CheckHandlesSchedules();
        turn.StageSchedule(name, ScheduleEntry.Once(_agent.ScheduleTable.NewGeneration(), at, turn.Event));
    }

    /// <summary>
    /// Sets a schedule that triggers at each occurrence of a cron expression, in a time zone, replacing any schedule of the name.
    /// Its first occurrence is the first after now. A cron schedule of the name with the same expression and time zone goes on
    /// as it was, with its occurrences: so a handler can set the schedule that it needs whenever it runs.
    /// </summary>
    /// <param name="name">
    /// The schedule's name, unique in the agent: at most 256 characters, none of them control characters, and no surrogate
    /// without its pair.
    /// </param>
    /// <param name="cron">
    /// The cron expression: five fields, from the minute to the day of the week, such as <c>0 9 * * MON-FRI</c>; six, with the
    /// second first; or a macro, such as <c>@daily</c>. <c>H</c> in a field stands for a value of the field's own for the
    /// agent and the schedule, the same every time, such as <c>H 9 * * *</c>, once a day in the hour after 9:00: so that the
    /// agents with one schedule don't all wake at once.
    /// </param>
    /// <param name="timeZone">
    /// The time zone of the expression's local times, by its IANA id, such as <c>Europe/Amsterdam</c>, or <see langword="null"/>
    /// for UTC. A local time that daylight saving time skips occurs once its gap ends, and one that it repeats occurs once, the
    /// first time, unless the expression is an interval, with <c>*</c>, a range or a step in its second, minute or hour, which
    /// occurs in both.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> isn't a schedule's name, <paramref name="cron"/> isn't a cron expression or never occurs, or this
    /// process doesn't know the time zone.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The agent isn't handling an event, its class doesn't handle <see cref="ScheduleTriggered"/>, or its class declares a
    /// schedule of the name (<see cref="ScheduleAttribute"/>).
    /// </exception>
    public void Set(string name, string cron, string? timeZone = null)
    {
        var turn = _agent.CurrentTurn;
        CheckName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(cron);
        CheckNotDeclared(name);
        _agent.CheckHandlesSchedules();

        // The same expression in the same time zone is the schedule that the agent has: it goes on as it was.
        if (_agent.ScheduleTable.TryGet(name, turn.Schedules, out var existing)
            && existing is { Due: not null }
            && string.Equals(existing.Cron, cron, StringComparison.Ordinal)
            && string.Equals(existing.TimeZone, timeZone, StringComparison.Ordinal))
        {
            return;
        }

        var schedule = CronSchedule.Parse(cron, timeZone, _agent.Id, name);
        var next = schedule.NextAfter(_agent.Time.GetUtcNow())
            ?? throw new ArgumentException($"Cron expression '{cron}' never occurs.", nameof(cron));
        turn.StageSchedule(name, ScheduleEntry.Recurring(_agent.ScheduleTable.NewGeneration(), next, cron, timeZone, turn.Event));
    }

    /// <summary>Cancels a schedule: the agent handles none of its occurrences, even one that's due already.</summary>
    /// <param name="name">The schedule's name.</param>
    /// <returns>Whether the agent had the schedule.</returns>
    /// <exception cref="InvalidOperationException">
    /// The agent isn't handling an event, or its class declares a schedule of the name (<see cref="ScheduleAttribute"/>).
    /// </exception>
    public bool Cancel(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var turn = _agent.CurrentTurn;
        CheckNotDeclared(name);
        if (!_agent.ScheduleTable.TryGet(name, turn.Schedules, out _))
        {
            return false;
        }

        turn.StageSchedule(name, entry: null);
        return true;
    }

    /// <summary>Gets a schedule.</summary>
    /// <param name="name">The schedule's name.</param>
    /// <param name="schedule">The schedule, if the agent has it.</param>
    /// <returns>Whether the agent has the schedule.</returns>
    public bool TryGet(string name, [NotNullWhen(true)] out AgentSchedule? schedule)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_agent.ScheduleTable.TryGet(name, _agent.StagedSchedules, out var entry))
        {
            schedule = entry.ToSchedule(name);
            return true;
        }

        schedule = null;
        return false;
    }

    /// <summary>Gets the agent's schedules, in the order of their names.</summary>
    /// <returns>The schedules.</returns>
    public IEnumerator<AgentSchedule> GetEnumerator() =>
        _agent.ScheduleTable.All(_agent.StagedSchedules).Select(entry => entry.Value.ToSchedule(entry.Key)).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // A name is journaled as the schedules' key, and the events of its occurrences carry it in UTF-8, which has no surrogate
    // without its pair.
    internal static void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Length > ScheduleTable.MaxNameLength || name.Any(char.IsControl) || !IsWellFormed(name))
        {
            throw new ArgumentException(
                $"Schedule name '{name}' isn't one: a schedule's name has at most {ScheduleTable.MaxNameLength} characters, none of them control characters, and no surrogate without its pair.",
                nameof(name));
        }
    }

    // The class's own schedules, which the agent sets as it activates, as its class declares them.
    private void CheckNotDeclared(string name)
    {
        if (_agent.Runtime.Schedules.Declares(_agent.Id.Type, name))
        {
            throw new InvalidOperationException(
                $"Agent '{_agent.Id}' can't set or cancel its schedule '{name}', which its class declares: the agent keeps it as its class declares it, and a handler reads it.");
        }
    }

    private static bool IsWellFormed(string text)
    {
        for (var index = 0; index < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(index), out _, out var consumed) != OperationStatus.Done)
            {
                return false;
            }

            index += consumed;
        }

        return true;
    }
}

/// <summary>A schedule that an agent has.</summary>
/// <param name="Name">The schedule's name.</param>
/// <param name="Next">
/// When it triggers next, or <see langword="null"/> if it doesn't: a one-shot schedule that triggered, whose event the agent
/// hasn't handled yet, or a cron schedule with no occurrence left.
/// </param>
/// <param name="Previous">When it last triggered, or <see langword="null"/> if it hasn't since it was set.</param>
/// <param name="Cron">A cron schedule's expression, or <see langword="null"/> for a one-shot schedule.</param>
/// <param name="TimeZone">A cron schedule's time zone, by its IANA id, or <see langword="null"/> for UTC.</param>
/// <param name="Declared">
/// Whether the agent's class declares it (<see cref="ScheduleAttribute"/>), so that the agent keeps it as declared, and a
/// handler can't set or cancel it.
/// </param>
public sealed record AgentSchedule(string Name, DateTimeOffset? Next, DateTimeOffset? Previous, string? Cron, string? TimeZone, bool Declared);

/// <summary>
/// The event that a schedule's occurrence sends its agent, <c>io.oagents.schedule.triggered.v1</c>: the schedule's name, when
/// the occurrence was due, and when the schedule triggered before it.
/// </summary>
/// <param name="Name">The schedule's name.</param>
/// <param name="Occurrence">When the occurrence was due: a one-shot schedule's time, or one of a cron schedule's occurrences.</param>
/// <param name="Previous">
/// The occurrence that the schedule triggered before this one, or <see langword="null"/> for its first since it was set. A cron
/// schedule whose occurrences were due while the agent couldn't run skips to the latest that's due, so those between this one
/// and the previous one didn't trigger.
/// </param>
/// <remarks>
/// The Oagents source generator registers the event type in an assembly whose agents handle it, with the contract of
/// <see cref="OagentsEventsJsonContext"/>; register it in code otherwise.
/// </remarks>
[EventType(TypeName)]
public sealed record ScheduleTriggered(string Name, DateTimeOffset Occurrence, DateTimeOffset? Previous)
{
    /// <summary>The event type's name: <c>io.oagents.schedule.triggered.v1</c>.</summary>
    public const string TypeName = "io.oagents.schedule.triggered.v1";
}

/// <summary>The JSON contracts of the events that the runtime sends agents itself, such as <see cref="ScheduleTriggered"/>.</summary>
/// <remarks>
/// Public, so that the Oagents source generator registers those events with it in an assembly whose agents handle them.
/// </remarks>
[SuppressMessage("ApiDesign", "RS0041:Public members should not use oblivious types", Justification = "System.Text.Json's source generator writes the context's contracts without nullable annotations.")]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ScheduleTriggered))]
public sealed partial class OagentsEventsJsonContext : JsonSerializerContext;
