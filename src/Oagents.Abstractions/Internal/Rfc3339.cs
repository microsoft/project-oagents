using System.Globalization;
using System.Text.RegularExpressions;

namespace Oagents.Internal;

/// <summary>The CloudEvents <c>Timestamp</c>'s string form: an RFC 3339 date-time.</summary>
internal static partial class Rfc3339
{
    /// <summary>Formats <paramref name="value"/> in UTC, with as many fractional digits as it needs, and uppercase <c>T</c> and <c>Z</c>.</summary>
    public static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses an RFC 3339 date-time. Fractional digits beyond the seventh are truncated, since a <see cref="DateTimeOffset"/>
    /// counts 100 ns ticks; lowercase <c>t</c> and <c>z</c> are accepted, as RFC 3339 allows.
    /// </summary>
    public static bool TryParse(string? value, out DateTimeOffset result)
    {
        result = default;
        if (value is null || Pattern().Match(value) is not { Success: true } match)
        {
            return false;
        }

        if (!DateTime.TryParseExact(
            $"{match.Groups["date"].ValueSpan}T{match.Groups["time"].ValueSpan}",
            "yyyy-MM-dd'T'HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var dateTime))
        {
            return false;
        }

        var fraction = match.Groups["fraction"].ValueSpan;
        var ticks = fraction.IsEmpty ? 0 : long.Parse(fraction.Length > 7 ? fraction[..7] : fraction.ToString().PadRight(7, '0'), CultureInfo.InvariantCulture);
        var offset = TimeSpan.Zero;
        var zone = match.Groups["offset"].ValueSpan;
        if (zone is not "Z" and not "z")
        {
            var hours = int.Parse(zone.Slice(1, 2), CultureInfo.InvariantCulture);
            var minutes = int.Parse(zone.Slice(4, 2), CultureInfo.InvariantCulture);
            if (hours > 23 || minutes > 59)
            {
                return false;
            }

            offset = (zone[0] == '-' ? -1 : 1) * new TimeSpan(hours, minutes, 0);
        }

        try
        {
            result = new DateTimeOffset(dateTime.AddTicks(ticks), offset);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})[Tt](?<time>[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.(?<fraction>[0-9]+))?(?<offset>[Zz]|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
