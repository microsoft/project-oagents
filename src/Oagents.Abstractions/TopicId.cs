using System.Diagnostics.CodeAnalysis;
using Oagents.Internal;

namespace Oagents;

/// <summary>Identifies a topic: the type of the events it carries, and their source, which scopes them.</summary>
/// <remarks>
/// <para>
/// <see cref="Type"/> is an event type name (<see cref="EventTypeName"/>), such as <c>com.contoso.marketing.article.drafted.v1</c>.
/// <see cref="Source"/> scopes the events, such as the campaign they belong to; it travels as the envelope's
/// <see cref="AgentEvent.Subject"/>. A type subscription delivers a topic's events to the agent of the subscribed type whose
/// key is the topic's source.
/// </para>
/// <para>
/// The string form is <c>{type}/{source}</c> (<see cref="ToString"/>), which <see cref="Parse(string)"/> splits at its first
/// <c>/</c>, since a type contains none.
/// </para>
/// </remarks>
public readonly struct TopicId : IEquatable<TopicId>, IParsable<TopicId>
{
    /// <summary>The longest a topic source can be, in UTF-16 code units: as long as an agent's key, since it can be one.</summary>
    public const int MaxSourceLength = AgentId.MaxKeyLength;

    private readonly string? _type;
    private readonly string? _source;

    /// <summary>Creates a topic id.</summary>
    /// <param name="type">The event type name (<see cref="EventTypeName"/>).</param>
    /// <param name="source">
    /// The source: at most <see cref="MaxSourceLength"/> characters with no control characters, other than <c>.</c> and
    /// <c>..</c>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="type"/> or <paramref name="source"/> isn't valid.</exception>
    public TopicId(string type, string source)
    {
        if (!EventTypeName.IsValid(type))
        {
            throw new ArgumentException(
                $"'{type}' isn't an event type name: use the organization's reverse-DNS name, a dot-separated name ending in a past-tense verb, and the major version, such as 'com.contoso.marketing.article.drafted.v1'.",
                nameof(type));
        }

        if (!IsValidSource(source))
        {
            throw new ArgumentException(
                $"'{source}' isn't a topic source: use at most {MaxSourceLength} characters with no control characters, other than '.' and '..'.",
                nameof(source));
        }

        _type = type;
        _source = source;
    }

    /// <summary>Gets the event type name, or an empty string for the default value.</summary>
    public string Type => _type ?? string.Empty;

    /// <summary>Gets the source, or an empty string for the default value.</summary>
    public string Source => _source ?? string.Empty;

    /// <summary>
    /// Whether <paramref name="source"/> can be a topic source: a non-empty CloudEvents string of at most
    /// <see cref="MaxSourceLength"/> characters, other than <c>.</c> and <c>..</c>.
    /// </summary>
    /// <param name="source">The candidate source.</param>
    /// <returns><see langword="true"/> if it can.</returns>
    public static bool IsValidSource([NotNullWhen(true)] string? source) => CloudEventsText.IsValidKey(source, MaxSourceLength);

    /// <summary>Parses a topic id from its string form, <c>{type}/{source}</c>.</summary>
    /// <param name="s">The string form.</param>
    /// <returns>The topic id.</returns>
    /// <exception cref="FormatException"><paramref name="s"/> isn't a topic id's string form.</exception>
    public static TopicId Parse(string s) =>
        TryParse(s, out var id) ? id : throw new FormatException($"'{s}' isn't a topic id: expected '{{type}}/{{source}}', such as 'com.contoso.marketing.article.drafted.v1/campaign-1'.");

    /// <summary>Parses a topic id from its string form, <c>{type}/{source}</c>.</summary>
    /// <param name="s">The string form.</param>
    /// <param name="result">The topic id, if <paramref name="s"/> is one's string form.</param>
    /// <returns><see langword="true"/> if <paramref name="s"/> is a topic id's string form.</returns>
    public static bool TryParse([NotNullWhen(true)] string? s, out TopicId result)
    {
        result = default;
        var slash = s?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        if (slash <= 0 || !EventTypeName.IsValid(s![..slash]) || !IsValidSource(s[(slash + 1)..]))
        {
            return false;
        }

        result = new TopicId(s[..slash], s[(slash + 1)..]);
        return true;
    }

    /// <summary>Gets the topic id's string form, <c>{type}/{source}</c>.</summary>
    /// <returns>The string form.</returns>
    public override string ToString() => $"{Type}/{Source}";

    /// <inheritdoc />
    public bool Equals(TopicId other) =>
        string.Equals(_type, other._type, StringComparison.Ordinal) && string.Equals(_source, other._source, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is TopicId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_type, _source);

    /// <summary>Whether two topic ids are equal.</summary>
    /// <param name="left">The first topic id.</param>
    /// <param name="right">The second topic id.</param>
    /// <returns><see langword="true"/> if their types and sources are equal, ordinally.</returns>
    public static bool operator ==(TopicId left, TopicId right) => left.Equals(right);

    /// <summary>Whether two topic ids differ.</summary>
    /// <param name="left">The first topic id.</param>
    /// <param name="right">The second topic id.</param>
    /// <returns><see langword="true"/> if their types or sources differ.</returns>
    public static bool operator !=(TopicId left, TopicId right) => !left.Equals(right);

    static TopicId IParsable<TopicId>.Parse(string s, IFormatProvider? provider) => Parse(s);

    static bool IParsable<TopicId>.TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out TopicId result) => TryParse(s, out result);
}
