using System.Globalization;
using System.Text.Json.Serialization;
using Oagents.Runtime.Tests.Hosting;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Agents;

public static class ScheduleTypes
{
    public const string Planned = "com.contoso.planning.plan-made.v1";

    public const string PeekPlans = "com.contoso.planning.plans-peek-requested.v1";
}

/// <summary>
/// What a planner does with its schedules: <c>once</c> at a time, <c>cron</c>, <c>cancel</c>, <c>many</c> one-shot schedules
/// at a time, <c>throw</c> after it sets one, <c>change-and-throw</c> after it changes its state and sets one, <c>read</c>
/// what it staged, <c>jam</c> its turn until the test releases it, <c>set-and-jam</c>, which sets one first, or
/// <c>half-emoji</c>, which sets one whose name ends in half of an emoji, as a name cut short can.
/// </summary>
[EventType(ScheduleTypes.Planned)]
public sealed record Plan(string Action, string Name, DateTimeOffset? At = null, string? Cron = null, string? TimeZone = null, int Count = 0);

/// <summary>Asks a planner, while it handles an event, for the names of its schedules.</summary>
[EventType(ScheduleTypes.PeekPlans)]
public sealed record PeekPlans;

[JsonSerializable(typeof(Plan))]
[JsonSerializable(typeof(PeekPlans))]
[JsonSerializable(typeof(string[]))]
public sealed partial class TestJsonContext;

public interface IPlannerProbe : IGrainWithStringKey
{
    /// <summary>Each occurrence the planner handled: <c>{name} {occurrence} after {previous} attempt {attempt}</c>.</summary>
    Task<string[]> GetTriggeredAsync();

    /// <summary>Each occurrence's envelope: what it carries of the event that set its schedule.</summary>
    Task<string[]> GetEnvelopesAsync();

    /// <summary>What the planner noted as it planned: what it read, and why it couldn't plan.</summary>
    Task<string[]> GetNotesAsync();

    /// <summary>The planner's schedules: <c>{name} next {next} previous {previous} cron {cron} zone {zone}</c>.</summary>
    Task<string[]> GetSchedulesAsync();

    /// <summary>How many wake-ups the planner sent itself that haven't woken it yet.</summary>
    Task<int> GetPendingWakeUpsAsync();

    /// <summary>Sets a schedule outside a handler.</summary>
    Task SetOutsideAHandlerAsync();
}

/// <summary>Sets, cancels and reads its schedules as its plans say, and records their occurrences.</summary>
[Agent("planner")]
public sealed class PlannerAgent(AgentContext context, TestHooks hooks)
    : Agent(context), IHandle<Plan>, IHandle<ScheduleTriggered>, IHandleRequest<PeekPlans, string[]>, IPlannerProbe
{
    private readonly IDurableList<string> _triggered = context.State.GetOrAddList<string>("triggered");
    private readonly IDurableList<string> _envelopes = context.State.GetOrAddList<string>("envelopes");
    private readonly IDurableList<string> _notes = context.State.GetOrAddList<string>("notes");

    public async ValueTask HandleAsync(Plan plan, EventContext context)
    {
        switch (plan.Action)
        {
            case "once":
                try
                {
                    Context.Schedules.Set(plan.Name, plan.At!.Value);
                }
                catch (ArgumentException exception)
                {
                    _notes.Add(exception.Message);
                }

                break;
            case "cron":
                try
                {
                    Context.Schedules.Set(plan.Name, plan.Cron!, plan.TimeZone);
                }
                catch (ArgumentException exception)
                {
                    _notes.Add(exception.Message);
                }

                break;
            case "cancel":
                _notes.Add($"cancelled {plan.Name}: {Context.Schedules.Cancel(plan.Name)}");
                break;
            case "many":
                for (var i = 0; i < plan.Count; i++)
                {
                    Context.Schedules.Set($"{plan.Name}-{i:D3}", plan.At!.Value);
                }

                break;
            case "throw":
                Context.Schedules.Set(plan.Name, plan.At!.Value);
                throw new InvalidOperationException($"Plan {plan.Name} fails after it sets its schedule.");
            case "change-and-throw":
                _notes.Add($"changed for {plan.Name}");
                Context.Schedules.Set(plan.Name, plan.At!.Value);
                throw new InvalidOperationException($"Plan {plan.Name} fails after it changes its state and sets its schedule.");
            case "read":
                Context.Schedules.Set(plan.Name, plan.At!.Value);
                Context.Schedules.Cancel("doomed");
                _notes.Add($"read {string.Join(",", Context.Schedules.Select(schedule => schedule.Name))} ({Context.Schedules.Count}), {plan.Name} {Context.Schedules.TryGet(plan.Name, out var staged) && staged.Next == plan.At}");
                break;
            case "jam":
                hooks.HoldingOf(plan.Name).TrySetResult();
                await hooks.HoldOf(plan.Name).Task.WaitAsync(context.CancellationToken);
                break;
            case "half-emoji":
                try
                {
                    Context.Schedules.Set(plan.Name + "\ud83d\ude00"[..1], plan.At!.Value);
                }
                catch (ArgumentException exception)
                {
                    _notes.Add(exception.Message);
                }

                break;
            case "set-and-jam":
                Context.Schedules.Set(plan.Name, plan.At!.Value);
                hooks.HoldingOf(plan.Name).TrySetResult();
                await hooks.HoldOf(plan.Name).Task.WaitAsync(context.CancellationToken);
                break;
        }
    }

    public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context)
    {
        if (hooks.HangingSchedules.TryGetValue(triggered.Name, out var hangs))
        {
            hooks.HangingSchedules[triggered.Name] = hangs + 1;
            return new ValueTask(new TaskCompletionSource().Task);
        }

        if (hooks.FailingSchedulesAfterChanges.TryRemove(triggered.Name, out _))
        {
            _triggered.Add($"{triggered.Name} half-handled");
            throw new InvalidOperationException($"Schedule {triggered.Name} fails after it changed the planner's state.");
        }

        if (hooks.FailingSchedules.TryGetValue(triggered.Name, out var failures))
        {
            if (failures < 0)
            {
                throw new PermanentFailureException($"Schedule {triggered.Name} can never be handled.");
            }

            if (failures > 0)
            {
                hooks.FailingSchedules[triggered.Name] = failures - 1;
                throw new InvalidOperationException($"Schedule {triggered.Name} fails this time.");
            }
        }

        _triggered.Add($"{triggered.Name} {Format(triggered.Occurrence)} after {Format(triggered.Previous)} attempt {context.Attempt}");
        var @event = context.Event;
        _envelopes.Add($"{triggered.Name} from {@event.Source} cause {@event.CausationId} correlation {@event.CorrelationId} tenant {@event.TenantId} session {@event.SessionId} actor {@event.Actor} schema {@event.DataSchema is not null}");

        // A reminder that sets itself again, in the turn of its occurrence, which is done with the one that triggered.
        if (triggered.Name == "again" && Context.Schedules.TryGet("again", out _) is false && _triggered.Count < 3)
        {
            Context.Schedules.Set("again", Context.Time.GetUtcNow().AddMinutes(10));
        }

        return ValueTask.CompletedTask;
    }

    [Interleave]
    public ValueTask<string[]> HandleAsync(PeekPlans request, AgentRequestContext context) =>
        ValueTask.FromResult(Context.Schedules.Select(schedule => schedule.Name).ToArray());

    public Task<string[]> GetTriggeredAsync() => Task.FromResult(_triggered.ToArray());

    public Task<string[]> GetEnvelopesAsync() => Task.FromResult(_envelopes.ToArray());

    public Task<string[]> GetNotesAsync() => Task.FromResult(_notes.ToArray());

    public Task<string[]> GetSchedulesAsync() => Task.FromResult(Context.Schedules
        .Select(schedule => $"{schedule.Name} next {Format(schedule.Next)} previous {Format(schedule.Previous)} cron {schedule.Cron ?? "-"} zone {schedule.TimeZone ?? "-"}")
        .ToArray());

    public Task<int> GetPendingWakeUpsAsync() => Task.FromResult(Context.ScheduleTable.PendingWakeUps);

    public Task SetOutsideAHandlerAsync()
    {
        Context.Schedules.Set("outside", Context.Time.GetUtcNow());
        return Task.CompletedTask;
    }

    internal static string Format(DateTimeOffset? time) =>
        time?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFZ", CultureInfo.InvariantCulture) ?? "-";
}

public interface IUnplannedProbe : IGrainWithStringKey
{
    Task<string[]> GetNotesAsync();
}

/// <summary>Plans, but doesn't handle its schedules' occurrences, so it can't set one.</summary>
[Agent("unplanned")]
public sealed class UnplannedAgent(AgentContext context) : Agent(context), IHandle<Plan>, IUnplannedProbe
{
    private readonly IDurableList<string> _notes = context.State.GetOrAddList<string>("notes");

    public ValueTask HandleAsync(Plan plan, EventContext context)
    {
        try
        {
            Context.Schedules.Set(plan.Name, plan.At!.Value);
        }
        catch (InvalidOperationException exception)
        {
            _notes.Add(exception.Message);
        }

        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetNotesAsync() => Task.FromResult(_notes.ToArray());
}

public interface IScheduleKeeperProbe : IGrainWithStringKey
{
    /// <summary>Each occurrence the agent handled: <c>{name} {occurrence} after {previous}</c>.</summary>
    Task<string[]> GetTriggeredAsync();

    /// <summary>Each occurrence's envelope: its source, and what it carries of a cause.</summary>
    Task<string[]> GetEnvelopesAsync();

    /// <summary>What the agent noted as it planned: why it couldn't set or cancel a schedule.</summary>
    Task<string[]> GetNotesAsync();

    /// <summary>The agent's schedules: <c>{name} next {next} previous {previous} cron {cron} zone {zone}</c>, and whether declared.</summary>
    Task<string[]> GetSchedulesAsync();

    /// <summary>How many wake-ups the agent sent itself that haven't woken it yet.</summary>
    Task<int> GetPendingWakeUpsAsync();
}

/// <summary>
/// Keeps the schedules that its class or its agent type declares, records their occurrences, and sets or cancels schedules as
/// its plans say, noting why it can't.
/// </summary>
public abstract class ScheduleKeeper(AgentContext context) : Agent(context), IHandle<Plan>, IHandle<ScheduleTriggered>, IScheduleKeeperProbe
{
    private readonly IDurableList<string> _triggered = context.State.GetOrAddList<string>("triggered");
    private readonly IDurableList<string> _envelopes = context.State.GetOrAddList<string>("envelopes");
    private readonly IDurableList<string> _notes = context.State.GetOrAddList<string>("notes");

    public ValueTask HandleAsync(Plan plan, EventContext context)
    {
        try
        {
            switch (plan.Action)
            {
                case "once":
                    Context.Schedules.Set(plan.Name, plan.At!.Value);
                    break;
                case "cron":
                    Context.Schedules.Set(plan.Name, plan.Cron!, plan.TimeZone);
                    break;
                case "cancel":
                    _notes.Add($"cancelled {plan.Name}: {Context.Schedules.Cancel(plan.Name)}");
                    break;
            }
        }
        catch (InvalidOperationException exception)
        {
            _notes.Add(exception.Message);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context)
    {
        _triggered.Add($"{triggered.Name} {PlannerAgent.Format(triggered.Occurrence)} after {PlannerAgent.Format(triggered.Previous)}");
        var @event = context.Event;
        _envelopes.Add($"{triggered.Name} from {@event.Source} cause {@event.CausationId ?? "-"} correlation {@event.CorrelationId ?? "-"} tenant {@event.TenantId ?? "-"} session {@event.SessionId ?? "-"} actor {@event.Actor ?? "-"}");
        return ValueTask.CompletedTask;
    }

    public Task<string[]> GetTriggeredAsync() => Task.FromResult(_triggered.ToArray());

    public Task<string[]> GetEnvelopesAsync() => Task.FromResult(_envelopes.ToArray());

    public Task<string[]> GetNotesAsync() => Task.FromResult(_notes.ToArray());

    public Task<string[]> GetSchedulesAsync() => Task.FromResult(Context.Schedules
        .Select(schedule => $"{schedule.Name} next {PlannerAgent.Format(schedule.Next)} previous {PlannerAgent.Format(schedule.Previous)} cron {schedule.Cron ?? "-"} zone {schedule.TimeZone ?? "-"}{(schedule.Declared ? " declared" : string.Empty)}")
        .ToArray());

    public Task<int> GetPendingWakeUpsAsync() => Task.FromResult(Context.ScheduleTable.PendingWakeUps);
}

/// <summary>
/// Declares its schedules with attributes, which the source generator registers: a digest every morning in Amsterdam, at a
/// minute of the hour after 9:00 of each agent's own, and a check every ten minutes.
/// </summary>
[Agent("newsletter")]
[Schedule("digest", "H 9 * * *", TimeZone = "Europe/Amsterdam")]
[Schedule("check", "*/10 * * * *")]
public sealed class NewsletterAgent(AgentContext context) : ScheduleKeeper(context);

/// <summary>Keeps the schedules that each test declares for its agent type in code, as one release or another declares them.</summary>
[Agent("almanac")]
public sealed class AlmanacAgent(AgentContext context) : ScheduleKeeper(context);
