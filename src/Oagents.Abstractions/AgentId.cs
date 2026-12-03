using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Oagents.Internal;

namespace Oagents;

/// <summary>Identifies an agent by its type and its key. One agent exists for each id; the runtime activates it on demand.</summary>
/// <remarks>
/// <para>
/// <see cref="Type"/> names the kind of agent, with no version: a DNS subdomain of at most 63 characters, such as
/// <c>translator</c> or <c>marketing.writer</c>, so that it can name a Kubernetes resource and fit a label value.
/// <see cref="Key"/> names the instance and can be hierarchical, such as <c>tenant-a/session-42</c>: a session, a business
/// entity, <c>default</c> for a singleton, or a run.
/// </para>
/// <para>
/// The runtime maps an id to a grain. A code-defined agent type has a grain type of its own, keyed by <see cref="Key"/>.
/// Every declarative agent type shares one generic grain type, keyed by the id's string form, <c>{type}/{key}</c>
/// (<see cref="ToString"/>), which <see cref="Parse(string)"/> splits at its first <c>/</c>, since a type contains none.
/// </para>
/// <para>
/// An agent publishes events with the source <c>oagents://{cluster}/{type}/{key}</c> (<see cref="ToSource(string)"/>).
/// </para>
/// </remarks>
public readonly partial struct AgentId : IEquatable<AgentId>, IParsable<AgentId>
{
    /// <summary>The longest an agent type can be: 63 characters, the limit of a Kubernetes label value.</summary>
    public const int MaxTypeLength = 63;

    /// <summary>The longest a key can be, in UTF-16 code units.</summary>
    public const int MaxKeyLength = 1024;

    /// <summary>The URI scheme of the sources of agents' events: <c>oagents</c>.</summary>
    public const string SourceScheme = "oagents";

    private const string SourcePrefix = SourceScheme + "://";
    private const int MaxClusterLength = 253;

    private readonly string? _type;
    private readonly string? _key;

    /// <summary>Creates an agent id.</summary>
    /// <param name="type">The agent type: a DNS subdomain of at most <see cref="MaxTypeLength"/> characters.</param>
    /// <param name="key">
    /// The agent's key: at most <see cref="MaxKeyLength"/> characters with no control characters, other than <c>.</c> and
    /// <c>..</c>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="type"/> or <paramref name="key"/> isn't valid.</exception>
    public AgentId(string type, string key)
    {
        if (!IsValidType(type))
        {
            throw new ArgumentException(
                $"'{type}' isn't an agent type: use a DNS subdomain of at most {MaxTypeLength} characters, such as 'translator' or 'marketing.writer'.",
                nameof(type));
        }

        if (!IsValidKey(key))
        {
            throw new ArgumentException(
                $"'{key}' isn't an agent key: use at most {MaxKeyLength} characters with no control characters, other than '.' and '..'.",
                nameof(key));
        }

        _type = type;
        _key = key;
    }

    /// <summary>Gets the agent type, or an empty string for the default value.</summary>
    public string Type => _type ?? string.Empty;

    /// <summary>Gets the agent's key, or an empty string for the default value.</summary>
    public string Key => _key ?? string.Empty;

    /// <summary>Whether <paramref name="type"/> can be an agent type: a DNS subdomain of at most <see cref="MaxTypeLength"/> characters.</summary>
    /// <param name="type">The candidate type.</param>
    /// <returns><see langword="true"/> if it can.</returns>
    public static bool IsValidType([NotNullWhen(true)] string? type) =>
        type is not null && type.Length <= MaxTypeLength && DnsSubdomain().IsMatch(type);

    /// <summary>
    /// Whether <paramref name="key"/> can be an agent's key: a non-empty CloudEvents string of at most
    /// <see cref="MaxKeyLength"/> characters, other than <c>.</c> and <c>..</c>.
    /// </summary>
    /// <param name="key">The candidate key.</param>
    /// <returns><see langword="true"/> if it can.</returns>
    public static bool IsValidKey([NotNullWhen(true)] string? key) => CloudEventsText.IsValidKey(key, MaxKeyLength);

    /// <summary>Parses an id from its string form, <c>{type}/{key}</c>.</summary>
    /// <param name="s">The string form.</param>
    /// <returns>The id.</returns>
    /// <exception cref="FormatException"><paramref name="s"/> isn't an id's string form.</exception>
    public static AgentId Parse(string s) =>
        TryParse(s, out var id) ? id : throw new FormatException($"'{s}' isn't an agent id: expected '{{type}}/{{key}}', such as 'translator/campaign-1'.");

    /// <summary>Parses an id from its string form, <c>{type}/{key}</c>.</summary>
    /// <param name="s">The string form.</param>
    /// <param name="result">The id, if <paramref name="s"/> is one's string form.</param>
    /// <returns><see langword="true"/> if <paramref name="s"/> is an id's string form.</returns>
    public static bool TryParse([NotNullWhen(true)] string? s, out AgentId result)
    {
        result = default;
        var slash = s?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        if (slash <= 0 || !IsValidType(s![..slash]) || !IsValidKey(s[(slash + 1)..]))
        {
            return false;
        }

        result = new AgentId(s[..slash], s[(slash + 1)..]);
        return true;
    }

    /// <summary>
    /// Gets the source of the events that this agent publishes: <c>oagents://{cluster}/{type}/{key}</c>, with the key escaped
    /// as one path segment, so that a hierarchical key's <c>/</c> becomes <c>%2F</c>.
    /// </summary>
    /// <param name="cluster">The name of the agent's cluster: a DNS subdomain.</param>
    /// <returns>The source, a URI.</returns>
    /// <exception cref="ArgumentException"><paramref name="cluster"/> isn't a DNS subdomain.</exception>
    /// <exception cref="InvalidOperationException">This is the default value, which identifies no agent.</exception>
    public string ToSource(string cluster)
    {
        if (!IsValidCluster(cluster))
        {
            throw new ArgumentException($"'{cluster}' isn't a cluster name: use a DNS subdomain, such as 'prod' or 'oagents.eu-west'.", nameof(cluster));
        }

        if (_type is null)
        {
            throw new InvalidOperationException("The default agent id identifies no agent.");
        }

        return $"{SourcePrefix}{cluster}/{Type}/{Uri.EscapeDataString(Key)}";
    }

    /// <summary>Reads the cluster and the agent from a source that <see cref="ToSource(string)"/> made.</summary>
    /// <param name="source">The source of an event.</param>
    /// <param name="cluster">The agent's cluster, if <paramref name="source"/> is an agent's.</param>
    /// <param name="agent">The agent, if <paramref name="source"/> is an agent's.</param>
    /// <returns><see langword="true"/> if <paramref name="source"/> is an agent's.</returns>
    /// <remarks>A key whose <c>/</c> an intermediary unescaped reads the same.</remarks>
    public static bool TryParseSource([NotNullWhen(true)] string? source, [NotNullWhen(true)] out string? cluster, out AgentId agent)
    {
        cluster = null;
        agent = default;
        if (source is null || !source.StartsWith(SourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = source.AsSpan(SourcePrefix.Length);
        var first = path.IndexOf('/');
        if (first <= 0)
        {
            return false;
        }

        var rest = path[(first + 1)..];
        var second = rest.IndexOf('/');
        if (second <= 0 || rest.IndexOfAny('?', '#') >= 0)
        {
            return false;
        }

        var clusterName = path[..first].ToString();
        var type = rest[..second].ToString();
        var escapedKey = rest[(second + 1)..];
        for (var percent = escapedKey.IndexOf('%'); percent >= 0; percent = escapedKey.IndexOf('%'))
        {
            if (percent + 2 >= escapedKey.Length || !char.IsAsciiHexDigit(escapedKey[percent + 1]) || !char.IsAsciiHexDigit(escapedKey[percent + 2]))
            {
                return false;
            }

            escapedKey = escapedKey[(percent + 3)..];
        }

        var key = Uri.UnescapeDataString(rest[(second + 1)..].ToString());

        if (!IsValidCluster(clusterName) || !IsValidType(type) || !IsValidKey(key))
        {
            return false;
        }

        cluster = clusterName;
        agent = new AgentId(type, key);
        return true;
    }

    /// <summary>Gets the id's string form, <c>{type}/{key}</c>.</summary>
    /// <returns>The string form.</returns>
    public override string ToString() => $"{Type}/{Key}";

    /// <inheritdoc />
    public bool Equals(AgentId other) => string.Equals(_type, other._type, StringComparison.Ordinal) && string.Equals(_key, other._key, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is AgentId other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_type, _key);

    /// <summary>Whether two ids are equal.</summary>
    /// <param name="left">The first id.</param>
    /// <param name="right">The second id.</param>
    /// <returns><see langword="true"/> if their types and keys are equal, ordinally.</returns>
    public static bool operator ==(AgentId left, AgentId right) => left.Equals(right);

    /// <summary>Whether two ids differ.</summary>
    /// <param name="left">The first id.</param>
    /// <param name="right">The second id.</param>
    /// <returns><see langword="true"/> if their types or keys differ.</returns>
    public static bool operator !=(AgentId left, AgentId right) => !left.Equals(right);

    static AgentId IParsable<AgentId>.Parse(string s, IFormatProvider? provider) => Parse(s);

    static bool IParsable<AgentId>.TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out AgentId result) => TryParse(s, out result);

    private static bool IsValidCluster(string? cluster) =>
        cluster is not null && cluster.Length <= MaxClusterLength && DnsSubdomain().IsMatch(cluster)
        && cluster.Split('.').All(label => label.Length <= MaxTypeLength);

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DnsSubdomain();
}
