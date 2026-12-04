namespace Oagents.Streams.Nats;

/// <summary>
/// A cluster's streams, subjects and consumer. A cluster's name is a DNS subdomain, whose dots would split a subject's token, and
/// which a stream's name can't have: they become underscores, which a DNS subdomain can't have, so no two clusters share them.
/// Nor two underscores in a row, since a DNS subdomain's labels aren't empty: they set the quarantine's and the tap's streams
/// apart from any cluster's stream.
/// </summary>
internal sealed record NatsStreamNames(string Stream, string SubjectPrefix, string QuarantineStream, string QuarantinePrefix, string TapStream, string TapPrefix)
{
    /// <summary>The consumer through which the cluster's silos dispatch the stream's events, sharing them.</summary>
    public const string Consumer = "dispatch";

    /// <summary>All of the stream's subjects.</summary>
    public string Subjects => SubjectPrefix + ">";

    /// <summary>All of the quarantine's subjects.</summary>
    public string QuarantineSubjects => QuarantinePrefix + ">";

    /// <summary>All of the journal tap's subjects.</summary>
    public string TapSubjects => TapPrefix + ">";

    public static NatsStreamNames For(string cluster)
    {
        var token = cluster.Replace('.', '_');
        return new(
            $"oagents_{token}",
            $"oagents.{token}.events.",
            $"oagents_{token}__quarantine",
            $"oagents.{token}.quarantine.",
            $"oagents_{token}__tap",
            $"oagents.{token}.tap.");
    }

    /// <summary>The subject of an event type's events: event types are dotted names, so a prefix of them is a subject wildcard.</summary>
    public string SubjectOf(string eventType) => SubjectPrefix + eventType;

    /// <summary>The subject of an event type's events in the journal tap.</summary>
    public string TapSubjectOf(string eventType) => TapPrefix + eventType;
}
