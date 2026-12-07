using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Cronos;

namespace Oagents.Runtime;

/// <summary>
/// A recurring schedule's occurrences: those of a cron expression, in a time zone, where daylight saving time skips and repeats
/// local times as Vixie cron does (Cronos).
/// </summary>
/// <remarks>
/// <para>
/// An expression has five fields, from the minute to the day of the week, or six, with the second first, or is a macro, such as
/// <c>@daily</c>. <c>H</c> in a field stands for a value of the field's own for each agent and schedule, the same every time
/// (jitter), so that the agents with one schedule don't all wake at once; a macro keeps its fixed time.
/// </para>
/// <para>
/// A local time that daylight saving time skips occurs once its gap ends, and one that it repeats occurs once, the first time,
/// unless the expression is an interval, with <c>*</c>, a range or a step in its second, minute or hour, which occurs in both.
/// </para>
/// </remarks>
internal sealed class CronSchedule
{
    // How many seeds Check tries for an expression with H: each of a field's values, a month's say, comes up in many of them.
    private const int CheckedSeeds = 256;

    private readonly CronExpression _expression;

    private CronSchedule(CronExpression expression, TimeZoneInfo zone)
    {
        _expression = expression;
        Zone = zone;
    }

    /// <summary>Gets the time zone of the expression's local times.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>Parses an agent's schedule.</summary>
    /// <param name="expression">The cron expression.</param>
    /// <param name="timeZone">The IANA id of the time zone, such as <c>Europe/Amsterdam</c>, or <see langword="null"/> for UTC.</param>
    /// <param name="agent">The agent, whose identity with the schedule's name picks the values of <c>H</c>.</param>
    /// <param name="name">The schedule's name.</param>
    /// <returns>The schedule.</returns>
    /// <exception cref="ArgumentException">The expression isn't one, or this process doesn't know the time zone.</exception>
    public static CronSchedule Parse(string expression, string? timeZone, AgentId agent, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        return Parse(expression, ZoneOf(timeZone), SeedOf(agent, name));
    }

    /// <summary>
    /// Checks a cron expression, as an agent type declares it: that it's one, and that it occurs for every agent, whatever
    /// values <c>H</c> stands for.
    /// </summary>
    /// <param name="expression">The cron expression.</param>
    /// <exception cref="ArgumentException">The expression isn't one, or never occurs, for any agent or for some.</exception>
    public static void Check(string expression)
    {
        // Whether it's one, and occurs, is the same in every time zone; but H stands for values of each agent's own, so an
        // expression such as 0 0 31 H * occurs only for the agents whose month has a 31st day. Enough seeds come across each.
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        var seeds = expression.Contains('H', StringComparison.Ordinal) ? CheckedSeeds : 1;
        var never = Enumerable.Range(0, seeds).Count(seed => Parse(expression, TimeZoneInfo.Utc, seed).NextAfter(DateTimeOffset.UnixEpoch) is null);
        if (never == seeds)
        {
            throw new ArgumentException($"Cron expression '{expression}' never occurs.", nameof(expression));
        }

        if (never > 0)
        {
            throw new ArgumentException(
                $"Cron expression '{expression}' never occurs for some agents: H stands for values of each agent's own, with some of which it never occurs, such as a month without its day.",
                nameof(expression));
        }
    }

    private static CronSchedule Parse(string expression, TimeZoneInfo zone, int seed)
    {
        var trimmed = expression.Trim();
        try
        {
            if (trimmed.StartsWith('@'))
            {
                return new CronSchedule(CronExpression.Parse(trimmed), zone);
            }

            var format = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length switch
            {
                5 => CronFormat.Standard,
                6 => CronFormat.IncludeSeconds,
                var fields => throw new ArgumentException(
                    $"Cron expression '{expression}' has {fields} field(s): a cron expression has five, from the minute to the day of the week, or six, with the second first, or is a macro, such as @daily.",
                    nameof(expression)),
            };

            return new CronSchedule(CronExpression.Parse(trimmed, format, seed), zone);
        }
        catch (CronFormatException exception)
        {
            throw new ArgumentException($"Cron expression '{expression}' isn't valid: {exception.Message}", nameof(expression), exception);
        }
    }

    /// <summary>Gets a time zone by its IANA id, or UTC for none.</summary>
    /// <exception cref="ArgumentException">This process doesn't know the time zone.</exception>
    public static TimeZoneInfo ZoneOf(string? timeZone)
    {
        if (timeZone is null)
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ArgumentException(
                $"Time zone '{timeZone}' isn't one that this process knows: name a time zone by its IANA id, such as Europe/Amsterdam, and give the process's image the time zone database, such as the tzdata package. {exception.Message}",
                nameof(timeZone),
                exception);
        }
    }

    /// <summary>Gets the first occurrence after a time, or <see langword="null"/> if none follows.</summary>
    public DateTimeOffset? NextAfter(DateTimeOffset time) => _expression.GetNextOccurrence(time, Zone, inclusive: false);

    /// <summary>
    /// Gets the last occurrence at or before a time, of those that <see cref="NextAfter"/> goes through, or <see langword="null"/>
    /// if none precedes it.
    /// </summary>
    public DateTimeOffset? LatestAtOrBefore(DateTimeOffset time)
    {
        // Where daylight saving time skips a local time, Cronos' previous occurrence is the last instant before the gap, and its
        // next occurrence the gap's end: so the latest is the first occurrence at or after a previous one, if that's due.
        for (var previous = _expression.GetPreviousOccurrence(time, Zone, inclusive: true);
            previous is { } candidate;
            previous = _expression.GetPreviousOccurrence(candidate, Zone, inclusive: false))
        {
            if (_expression.GetNextOccurrence(candidate, Zone, inclusive: true) is { } occurrence && occurrence <= time)
            {
                return occurrence;
            }
        }

        return null;
    }

    // The seed of H's values: from the agent's identity and the schedule's name, the same in every process and release.
    private static int SeedOf(AgentId agent, string name) =>
        BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes($"{agent}\n{name}")));
}
