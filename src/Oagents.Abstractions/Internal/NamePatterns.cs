namespace Oagents.Internal;

/// <summary>
/// The patterns of Oagents' names: event type names (D20, ADR-0020), their prefixes, and the DNS subdomains that agent
/// types and cluster names are. The runtime checks names with them, and Oagents' analyzers, which compile this file too,
/// check them at compile time: keep it to constants.
/// </summary>
internal static class NamePatterns
{
    /// <summary>
    /// An event type name: at least three dot-separated segments of lowercase letters and digits, with hyphens inside a
    /// segment, then <c>.v</c> and a major version from 1.
    /// </summary>
    public const string EventType = "^[a-z0-9]+(-[a-z0-9]+)*(\\.[a-z0-9]+(-[a-z0-9]+)*){2,}\\.v[1-9][0-9]{0,8}\\z";

    /// <summary>A prefix of event type names: whole segments of them, ending with a dot.</summary>
    public const string EventTypePrefix = "^[a-z0-9]+(-[a-z0-9]+)*(\\.[a-z0-9]+(-[a-z0-9]+)*)*\\.\\z";

    /// <summary>The longest an event type name, or a prefix of one, can be.</summary>
    public const int EventTypeMaxLength = 255;

    /// <summary>
    /// A DNS subdomain: dot-separated labels of lowercase letters, digits and hyphens, each starting and ending with a
    /// letter or a digit.
    /// </summary>
    public const string DnsSubdomain = "^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*\\z";

    /// <summary>The longest an agent type can be: 63 characters, the limit of a Kubernetes label value.</summary>
    public const int AgentTypeMaxLength = 63;
}
