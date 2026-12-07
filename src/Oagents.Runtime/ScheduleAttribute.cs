namespace Oagents;

/// <summary>
/// Declares a schedule that every agent of the class keeps: a cron schedule, named, which the Oagents source generator
/// registers, and each agent sets as it activates.
/// </summary>
/// <remarks>
/// <para>
/// Put it on an agent class, with the schedule's name, its cron expression, and its time zone unless it's UTC. The class
/// handles the occurrences, <see cref="ScheduleTriggered"/>, as it does those of the schedules that its handlers set:
/// </para>
/// <code>
/// [Agent("community-manager")]
/// [Schedule("digest", "H 9 * * MON-FRI", TimeZone = "Europe/Amsterdam")]
/// public sealed class CommunityManagerAgent(AgentContext context) : Agent(context), IHandle&lt;ScheduleTriggered&gt;
/// {
///     public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) { … }
/// }
/// </code>
/// <para>
/// It declares the schedule as <see cref="Hosting.OagentsOptions.AddSchedule"/> does. An agent of the class has it from its
/// first activation, for whatever reason it activates, and its schedules follow its class's declarations each time it
/// activates: a schedule that the class declares as the agent has it goes on as it was; one that the agent doesn't have, or
/// has otherwise, starts afresh, from its first occurrence after now; and one that the class no longer declares is removed.
/// Its occurrences aren't caused by an event, so they carry no correlation, tenant, session or actor. A handler reads a
/// declared schedule with <see cref="AgentContext.Schedules"/>, but can't set or cancel it.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ScheduleAttribute : Attribute
{
    /// <summary>Declares a schedule that triggers at each occurrence of a cron expression.</summary>
    /// <param name="name">
    /// The schedule's name, unique in the agent: at most 256 characters, none of them control characters, and no surrogate
    /// without its pair.
    /// </param>
    /// <param name="cron">
    /// The cron expression: five fields, from the minute to the day of the week, such as <c>0 9 * * MON-FRI</c>; six, with the
    /// second first; or a macro, such as <c>@daily</c>. <c>H</c> in a field stands for a value of the field's own for each agent
    /// of the class, the same every time, so that they don't all wake at once.
    /// </param>
    public ScheduleAttribute(string name, string cron)
    {
        Name = name;
        Cron = cron;
    }

    /// <summary>Gets the schedule's name.</summary>
    public string Name { get; }

    /// <summary>Gets the cron expression.</summary>
    public string Cron { get; }

    /// <summary>
    /// Gets or sets the time zone of the expression's local times, by its IANA id, such as <c>Europe/Amsterdam</c>, or
    /// <see langword="null"/> for UTC. A silo that doesn't know it doesn't start.
    /// </summary>
    public string? TimeZone { get; set; }
}
