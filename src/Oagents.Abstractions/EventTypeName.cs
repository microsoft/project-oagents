using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Oagents.Internal;

namespace Oagents;

/// <summary>
/// Event type names (decision D20, ADR-0020): the reverse-DNS name of the organization that defines the event, a
/// dot-separated name of lowercase words ending in a past-tense verb, and the major version, such as
/// <c>com.contoso.marketing.article.drafted.v1</c>. Oagents' own events start with <c>io.oagents.</c>.
/// </summary>
/// <remarks>
/// The checks here are structural: at least three dot-separated segments of lowercase letters and digits, with hyphens
/// inside a segment, followed by <c>.v</c> and a major version from 1. Whether the name ends in a past-tense verb is for
/// the analyzer and the reviewers to judge.
/// </remarks>
public static partial class EventTypeName
{
    /// <summary>The longest an event type name, or a prefix of one, can be.</summary>
    public const int MaxLength = NamePatterns.EventTypeMaxLength;

    /// <summary>Whether <paramref name="name"/> is an event type name.</summary>
    /// <param name="name">The candidate name.</param>
    /// <returns><see langword="true"/> if it is one.</returns>
    public static bool IsValid([NotNullWhen(true)] string? name) => name is not null && name.Length <= MaxLength && Pattern().IsMatch(name);

    /// <summary>
    /// Whether <paramref name="prefix"/> is a prefix of event type names, which a prefix subscription matches: whole
    /// segments of them, ending with a dot, such as <c>com.contoso.marketing.</c>.
    /// </summary>
    /// <param name="prefix">The candidate prefix.</param>
    /// <returns><see langword="true"/> if it is one.</returns>
    public static bool IsValidPrefix([NotNullWhen(true)] string? prefix) =>
        prefix is not null && prefix.Length <= MaxLength && PrefixPattern().IsMatch(prefix);

    /// <summary>Splits an event type name into its name without the version, and its major version.</summary>
    /// <param name="name">The event type name, such as <c>com.contoso.marketing.article.drafted.v2</c>.</param>
    /// <param name="baseName">The name without its version, such as <c>com.contoso.marketing.article.drafted</c>.</param>
    /// <param name="majorVersion">The major version, such as 2.</param>
    /// <returns><see langword="true"/> if <paramref name="name"/> is an event type name.</returns>
    public static bool TryParse([NotNullWhen(true)] string? name, [NotNullWhen(true)] out string? baseName, out int majorVersion)
    {
        baseName = null;
        majorVersion = 0;
        if (!IsValid(name))
        {
            return false;
        }

        var version = name.LastIndexOf(".v", StringComparison.Ordinal);
        baseName = name[..version];
        majorVersion = int.Parse(name.AsSpan(version + 2), NumberStyles.None, CultureInfo.InvariantCulture);
        return true;
    }

    [GeneratedRegex(NamePatterns.EventType, RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    [GeneratedRegex(NamePatterns.EventTypePrefix, RegexOptions.CultureInvariant)]
    private static partial Regex PrefixPattern();
}
