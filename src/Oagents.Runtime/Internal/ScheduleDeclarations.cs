using Microsoft.Extensions.Options;
using Oagents.Hosting;

namespace Oagents.Runtime;

/// <summary>
/// A schedule that an agent type declares, which every agent of the type keeps: with <see cref="ScheduleAttribute"/> on its
/// class, or <see cref="OagentsOptions.AddSchedule"/>.
/// </summary>
internal sealed record ScheduleDeclaration(string AgentType, string Name, string Cron, string? TimeZone)
{
    /// <summary>Describes the schedule, for messages: such as <c>'0 9 * * *' in Europe/Amsterdam</c>.</summary>
    public string Describe() => $"'{Cron}' in {TimeZone ?? "UTC"}";
}

/// <summary>
/// The schedules that agent types declare, checked as the runtime starts, with the configuration's other checks: a name of
/// an agent type's has one schedule.
/// </summary>
internal sealed class ScheduleDeclarationMap
{
    private readonly Dictionary<string, IReadOnlyList<ScheduleDeclaration>> _byAgentType;

    /// <exception cref="InvalidOperationException">A name of an agent type's is declared with two expressions or time zones.</exception>
    public ScheduleDeclarationMap(IEnumerable<ScheduleDeclaration> declarations)
    {
        var declared = new Dictionary<(string AgentType, string Name), ScheduleDeclaration>();
        foreach (var declaration in declarations)
        {
            var key = (declaration.AgentType, declaration.Name);
            if (!declared.TryGetValue(key, out var registered))
            {
                declared.Add(key, declaration);
            }
            else if (registered != declaration)
            {
                throw new InvalidOperationException(
                    $"Agent type '{declaration.AgentType}' declares schedule '{declaration.Name}' as {registered.Describe()}, and as {declaration.Describe()}: a name of an agent type's has one schedule.");
            }
        }

        All = [.. declared.Values.OrderBy(declaration => declaration.AgentType, StringComparer.Ordinal).ThenBy(declaration => declaration.Name, StringComparer.Ordinal)];
        _byAgentType = All
            .GroupBy(declaration => declaration.AgentType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ScheduleDeclaration>)[.. group], StringComparer.Ordinal);
    }

    /// <summary>The declared schedules, by agent type and name.</summary>
    public IReadOnlyList<ScheduleDeclaration> All { get; }

    /// <summary>Gets the schedules that an agent type declares, by name.</summary>
    public IReadOnlyList<ScheduleDeclaration> Of(string agentType) => _byAgentType.TryGetValue(agentType, out var declared) ? declared : [];

    /// <summary>Whether an agent type declares a schedule of a name.</summary>
    public bool Declares(string agentType, string name) =>
        _byAgentType.TryGetValue(agentType, out var declared) && declared.Any(declaration => string.Equals(declaration.Name, name, StringComparison.Ordinal));
}

/// <summary>
/// Refuses to start a silo that doesn't know the time zone of a schedule that an agent type declares, since its agents
/// couldn't work out the schedule's occurrences as they activate: such as one whose image lacks the time zone database. A
/// client, which runs no agents, doesn't check.
/// </summary>
internal sealed class DeclaredScheduleZones : IValidateOptions<OagentsOptions>
{
    public ValidateOptionsResult Validate(string? name, OagentsOptions options)
    {
        var failures = new List<string>();
        foreach (var declaration in options.Schedules.Where(declaration => declaration.TimeZone is not null))
        {
            try
            {
                CronSchedule.ZoneOf(declaration.TimeZone);
            }
            catch (ArgumentException exception)
            {
                failures.Add($"Agent type '{declaration.AgentType}' declares schedule '{declaration.Name}' in a time zone that this silo doesn't know, so its agents couldn't work out its occurrences: {exception.Message}");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
