using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Oagents.Internal;

namespace Oagents;

/// <summary>An event in a CloudEvents 1.0 envelope: what agents publish, send and receive.</summary>
/// <remarks>
/// <para>
/// The envelope holds the CloudEvents attributes, Oagents' extension attributes, and the payload as bytes, described by
/// <see cref="DataContentType"/>. Payloads are JSON by default (ADR-0005). The envelope reads and writes the CloudEvents JSON
/// format (<see cref="AgentEventJsonFormat"/>) and protobuf format (<see cref="AgentEventProtobufFormat"/>).
/// </para>
/// <para>
/// Every attribute is checked when it's set, so an envelope can't hold an invalid one. Equality compares every attribute,
/// the extensions, and the payload's bytes. Nothing here reads the clock: durable code replays, so whoever creates an event
/// sets its <see cref="Time"/>.
/// </para>
/// </remarks>
[JsonConverter(typeof(AgentEventJsonConverter))]
public sealed record AgentEvent
{
    /// <summary>The CloudEvents version of the envelope: 1.0.</summary>
    public const string SpecVersion = "1.0";

    /// <summary>The content type of JSON payloads: <c>application/json</c>.</summary>
    public const string JsonContentType = "application/json";

    private static readonly IReadOnlyDictionary<string, object> EmptyExtensions = new ReadOnlyDictionary<string, object>(new Dictionary<string, object>());

    private static readonly HashSet<string> ReservedNames =
    [
        "specversion", "id", "source", "type", "datacontenttype", "dataschema", "subject", "time", "data",
        "traceparent", "tracestate", "correlationid", "causationid", "tenantid", "sessionid", "actor", "deliverat",
    ];

    /// <summary>Gets the event's id, unique for its <see cref="Source"/>: an inbox's deduplication key. CloudEvents' <c>id</c>.</summary>
    public required string Id { get; init => field = Require(value, "id"); }

    /// <summary>
    /// Gets the event type. Oagents' topics carry event type names (<see cref="EventTypeName"/>), such as
    /// <c>com.contoso.marketing.article.drafted.v1</c>; events from other systems can carry other types. CloudEvents' <c>type</c>.
    /// </summary>
    public required string Type { get; init => field = Require(value, "type"); }

    /// <summary>
    /// Gets the producer: <c>oagents://{cluster}/{type}/{key}</c> for an agent (<see cref="AgentId.ToSource(string)"/>), or a
    /// URI-reference of an external system. Kept as the producer wrote it. CloudEvents' <c>source</c>.
    /// </summary>
    public required string Source { get; init => field = RequireUriReference(value); }

    /// <summary>Gets the topic source, which scopes the event and maps to the subscriber's key, such as a campaign. CloudEvents' <c>subject</c>.</summary>
    public string? Subject { get; init => field = Optional(value, "subject"); }

    /// <summary>Gets when the occurrence happened. CloudEvents' <c>time</c>.</summary>
    public DateTimeOffset? Time { get; init; }

    /// <summary>Gets the media type of <see cref="Data"/>, such as <c>application/json</c>. CloudEvents' <c>datacontenttype</c>.</summary>
    /// <remarks>A payload without a content type is binary: no format is assumed.</remarks>
    public string? DataContentType { get; init => field = OptionalMediaType(value); }

    /// <summary>Gets the payload's schema: the schema id from the event-type registry, an absolute URI. CloudEvents' <c>dataschema</c>.</summary>
    public string? DataSchema { get; init => field = OptionalUri(value); }

    /// <summary>Gets the payload, or <see langword="null"/> if the event has none. The envelope doesn't copy it.</summary>
    public ReadOnlyMemory<byte>? Data { get; init; }

    /// <summary>Gets the W3C trace context of the operation that produced the event. The <c>traceparent</c> extension.</summary>
    public string? TraceParent { get; init => field = Optional(value, "traceparent"); }

    /// <summary>Gets the W3C trace state that goes with <see cref="TraceParent"/>. The <c>tracestate</c> extension.</summary>
    public string? TraceState { get; init => field = Optional(value, "tracestate"); }

    /// <summary>Gets the id that groups the events of one conversation or process. The <c>correlationid</c> extension.</summary>
    public string? CorrelationId { get; init => field = Optional(value, "correlationid"); }

    /// <summary>Gets the id of the event that caused this one. The <c>causationid</c> extension.</summary>
    public string? CausationId { get; init => field = Optional(value, "causationid"); }

    /// <summary>Gets the tenant the event belongs to; routing never crosses tenants. The <c>tenantid</c> extension.</summary>
    public string? TenantId { get; init => field = Optional(value, "tenantid"); }

    /// <summary>Gets the session the event belongs to. The <c>sessionid</c> extension.</summary>
    public string? SessionId { get; init => field = Optional(value, "sessionid"); }

    /// <summary>Gets the principal on whose behalf the event was produced. The <c>actor</c> extension.</summary>
    public string? Actor { get; init => field = Optional(value, "actor"); }

    /// <summary>Gets when the event is to be delivered, for scheduled events. The <c>deliverat</c> extension.</summary>
    public DateTimeOffset? DeliverAt { get; init; }

    /// <summary>
    /// Gets the other extension attributes, by name, in name order. A value is a <see cref="string"/>, <see cref="bool"/>,
    /// <see cref="int"/>, <see cref="Uri"/>, <see cref="DateTimeOffset"/> or <see cref="ReadOnlyMemory{T}"/> of bytes, as the
    /// CloudEvents type system allows; a <see cref="byte"/> array is copied into one.
    /// </summary>
    /// <remarks>
    /// Names are lowercase ASCII letters and digits. The CloudEvents attributes and the extensions that have properties here
    /// can't be set this way. Strings have no control characters, and a <see cref="Uri"/>'s original string is a URI-reference
    /// with no white space, absolute if it has a scheme. The JSON format can't tell a string from a URI, a timestamp or binary
    /// data, so an extension that travels through it comes back as a string.
    /// </remarks>
    public IReadOnlyDictionary<string, object> Extensions { get; init => field = CopyExtensions(value); } = EmptyExtensions;

    /// <summary>Creates an event whose payload is <paramref name="data"/>, serialized as JSON.</summary>
    /// <typeparam name="TData">The payload's type.</typeparam>
    /// <param name="id">The event's id.</param>
    /// <param name="type">The event type.</param>
    /// <param name="source">The producer.</param>
    /// <param name="data">The payload.</param>
    /// <param name="jsonTypeInfo">The payload type's JSON metadata, such as a source-generated context's.</param>
    /// <returns>The event, with <see cref="JsonContentType"/> as its content type.</returns>
    public static AgentEvent Create<TData>(string id, string type, string source, TData data, JsonTypeInfo<TData> jsonTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        return new AgentEvent
        {
            Id = id,
            Type = type,
            Source = source,
            DataContentType = JsonContentType,
            Data = JsonSerializer.SerializeToUtf8Bytes(data, jsonTypeInfo),
        };
    }

    /// <summary>Deserializes the JSON payload.</summary>
    /// <typeparam name="TData">The payload's type.</typeparam>
    /// <param name="jsonTypeInfo">The payload type's JSON metadata.</param>
    /// <returns>The payload.</returns>
    /// <exception cref="InvalidOperationException">The event has no payload, or its content type isn't JSON.</exception>
    /// <exception cref="JsonException">The payload doesn't match <typeparamref name="TData"/>.</exception>
    public TData? GetData<TData>(JsonTypeInfo<TData> jsonTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        if (Data is not { } data)
        {
            throw new InvalidOperationException($"Event '{Id}' has no data.");
        }

        if (!IsJsonContentType(DataContentType))
        {
            throw new InvalidOperationException($"Event '{Id}' has no JSON data: its content type is '{DataContentType ?? "(none)"}'.");
        }

        return JsonSerializer.Deserialize(data.Span, jsonTypeInfo);
    }

    /// <summary>Whether <paramref name="contentType"/> declares JSON: its subtype is <c>json</c> or ends in <c>+json</c>.</summary>
    /// <param name="contentType">The media type, with or without parameters.</param>
    /// <returns><see langword="true"/> if it declares JSON.</returns>
    public static bool IsJsonContentType(string? contentType) => MediaTypes.IsJson(contentType);

    /// <inheritdoc />
    public bool Equals(AgentEvent? other) =>
        other is not null
        && Id == other.Id
        && Type == other.Type
        && Source == other.Source
        && Subject == other.Subject
        && Time == other.Time
        && DataContentType == other.DataContentType
        && DataSchema == other.DataSchema
        && Data.HasValue == other.Data.HasValue
        && (!Data.HasValue || Data.Value.Span.SequenceEqual(other.Data!.Value.Span))
        && TraceParent == other.TraceParent
        && TraceState == other.TraceState
        && CorrelationId == other.CorrelationId
        && CausationId == other.CausationId
        && TenantId == other.TenantId
        && SessionId == other.SessionId
        && Actor == other.Actor
        && DeliverAt == other.DeliverAt
        && ExtensionsEqual(Extensions, other.Extensions);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Id, Source, Type);

    private static string Require(string value, string attribute)
    {
        if (string.IsNullOrEmpty(value) || !CloudEventsText.IsValidString(value))
        {
            throw new ArgumentException($"'{value}' isn't a valid '{attribute}': use a non-empty string without control characters.", attribute);
        }

        return value;
    }

    private static string? Optional(string? value, string attribute) => value is null ? null : Require(value, attribute);

    private static string RequireUriReference(string value)
    {
        if (string.IsNullOrEmpty(value) || !CloudEventsText.IsUriReference(value))
        {
            throw new ArgumentException($"'{value}' isn't a valid 'source': use a non-empty URI-reference.", "source");
        }

        return value;
    }

    private static string? OptionalUri(string? value)
    {
        if (value is not null && !CloudEventsText.IsAbsoluteUri(value))
        {
            throw new ArgumentException($"'{value}' isn't a valid 'dataschema': use an absolute URI.", "dataschema");
        }

        return value;
    }

    private static string? OptionalMediaType(string? value)
    {
        if (value is not null && (!CloudEventsText.IsValidString(value) || !MediaTypes.IsValid(value)))
        {
            throw new ArgumentException($"'{value}' isn't a valid 'datacontenttype': use a media type, such as 'application/json'.", "datacontenttype");
        }

        return value;
    }

    private static IReadOnlyDictionary<string, object> CopyExtensions(IReadOnlyDictionary<string, object> value)
    {
        ArgumentNullException.ThrowIfNull(value, nameof(Extensions));
        if (value.Count == 0)
        {
            return EmptyExtensions;
        }

        var copy = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, attribute) in value)
        {
            if (!CloudEventsText.IsValidAttributeName(name))
            {
                throw new ArgumentException($"'{name}' isn't an extension attribute's name: use lowercase ASCII letters and digits.", nameof(Extensions));
            }

            if (ReservedNames.Contains(name))
            {
                throw new ArgumentException($"'{name}' can't be an extension here: the envelope has a property for it.", nameof(Extensions));
            }

            copy[name] = attribute switch
            {
                string text when CloudEventsText.IsValidString(text) => text,
                // Checked by its string, which the formats carry and System.Uri doesn't check: it keeps spaces, for one.
                Uri uri when CloudEventsText.IsUriReference(uri.OriginalString) => uri,
                bool or int or DateTimeOffset or ReadOnlyMemory<byte> => attribute,
                byte[] bytes => new ReadOnlyMemory<byte>([.. bytes]),
                string => throw new ArgumentException($"Extension '{name}' has a string with control characters.", nameof(Extensions)),
                Uri uri => throw new ArgumentException(
                    $"Extension '{name}' is '{uri.OriginalString}', which isn't a URI-reference: a URI with a scheme must be absolute, and none has white space or control characters.",
                    nameof(Extensions)),
                _ => throw new ArgumentException(
                    $"Extension '{name}' is a {attribute?.GetType().Name ?? "null"}: use a string, bool, int, Uri, DateTimeOffset or bytes.",
                    nameof(Extensions)),
            };
        }

        return new ReadOnlyDictionary<string, object>(copy);
    }

    private static bool ExtensionsEqual(IReadOnlyDictionary<string, object> left, IReadOnlyDictionary<string, object> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (name, value) in left)
        {
            if (!right.TryGetValue(name, out var other))
            {
                return false;
            }

            var equal = (value, other) switch
            {
                (ReadOnlyMemory<byte> a, ReadOnlyMemory<byte> b) => a.Span.SequenceEqual(b.Span),
                (Uri a, Uri b) => a.OriginalString == b.OriginalString,
                _ => value.Equals(other),
            };
            if (!equal)
            {
                return false;
            }
        }

        return true;
    }
}
