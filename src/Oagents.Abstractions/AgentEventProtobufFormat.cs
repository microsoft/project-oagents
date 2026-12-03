using System.Text;
using System.Text.Unicode;
using Oagents.Internal;

namespace Oagents;

/// <summary>
/// The CloudEvents protobuf format (<c>application/cloudevents+protobuf</c>, the <c>io.cloudevents.v1.CloudEvent</c> message)
/// for <see cref="AgentEvent"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Attributes.</b> <c>time</c> and <c>deliverat</c> are timestamps, <c>dataschema</c> a URI, and the other attributes
/// that have properties strings. An extension keeps its type: <see cref="Uri"/> becomes <c>ce_uri</c> when absolute and
/// <c>ce_uri_ref</c> otherwise. Attributes are written in name order, so an event always encodes to the same bytes.
/// </para>
/// <para>
/// <b>Payload.</b> A payload whose content type is <c>application/protobuf</c> and that has a <c>dataschema</c> is written as
/// <c>proto_data</c>, an <c>Any</c> whose type URL is the schema. One whose content type declares JSON or other text, and
/// that is UTF-8, is written as <c>text_data</c>; any other as <c>binary_data</c>. Reading <c>proto_data</c> sets the content
/// type to <c>application/protobuf</c> and the schema to the type URL, with <c>https://</c> in front when it has no scheme,
/// as <c>Any</c> assumes.
/// </para>
/// <para>
/// The reader skips fields it doesn't know, takes the last value of a repeated field or map key as protobuf does, and throws
/// <see cref="FormatException"/> for anything it rejects.
/// </para>
/// </remarks>
public static class AgentEventProtobufFormat
{
    /// <summary>The media type of a CloudEvent in the protobuf format: <c>application/cloudevents+protobuf</c>.</summary>
    public const string MediaType = "application/cloudevents+protobuf";

    /// <summary>The content type of protobuf payloads: <c>application/protobuf</c>.</summary>
    public const string ProtobufContentType = "application/protobuf";

    // io.cloudevents.v1.CloudEvent
    private const int IdField = 1, SourceField = 2, SpecVersionField = 3, TypeField = 4, AttributesField = 5;
    private const int BinaryDataField = 6, TextDataField = 7, ProtoDataField = 8;

    // CloudEvent.CloudEventAttributeValue
    private const int BooleanField = 1, IntegerField = 2, StringField = 3, BytesField = 4, UriField = 5, UriReferenceField = 6, TimestampField = 7;

    /// <summary>Writes an event as a protobuf <c>CloudEvent</c> message.</summary>
    /// <param name="event">The event.</param>
    /// <returns>The message's bytes.</returns>
    public static byte[] Serialize(AgentEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var message = new ProtoWriter();
        message.WriteString(IdField, @event.Id);
        message.WriteString(SourceField, @event.Source);
        message.WriteString(SpecVersionField, AgentEvent.SpecVersion);
        message.WriteString(TypeField, @event.Type);

        var attributes = new SortedDictionary<string, object>(StringComparer.Ordinal);
        Add(attributes, "subject", @event.Subject);
        Add(attributes, "time", @event.Time);
        Add(attributes, "datacontenttype", @event.DataContentType);
        Add(attributes, "dataschema", @event.DataSchema is { } schema ? new Uri(schema, UriKind.Absolute) : null);
        Add(attributes, "traceparent", @event.TraceParent);
        Add(attributes, "tracestate", @event.TraceState);
        Add(attributes, "correlationid", @event.CorrelationId);
        Add(attributes, "causationid", @event.CausationId);
        Add(attributes, "tenantid", @event.TenantId);
        Add(attributes, "sessionid", @event.SessionId);
        Add(attributes, "actor", @event.Actor);
        Add(attributes, "deliverat", @event.DeliverAt);
        foreach (var (name, value) in @event.Extensions)
        {
            attributes[name] = value;
        }

        foreach (var (name, value) in attributes)
        {
            var entry = new ProtoWriter();
            entry.WriteString(1, name);
            entry.WriteMessage(2, EncodeAttribute(value));
            message.WriteMessage(AttributesField, entry);
        }

        if (@event.Data is { } data)
        {
            if (MediaTypes.IsProtobuf(@event.DataContentType) && @event.DataSchema is { } typeUrl)
            {
                var any = new ProtoWriter();
                any.WriteString(1, typeUrl);
                any.WriteBytes(2, data.Span);
                message.WriteMessage(ProtoDataField, any);
            }
            else if ((MediaTypes.IsJson(@event.DataContentType) || MediaTypes.IsText(@event.DataContentType)) && Utf8.IsValid(data.Span))
            {
                message.WriteBytes(TextDataField, data.Span);
            }
            else
            {
                message.WriteBytes(BinaryDataField, data.Span);
            }
        }

        return message.WrittenSpan.ToArray();
    }

    /// <summary>Reads an event from a protobuf <c>CloudEvent</c> message.</summary>
    /// <param name="message">The message's bytes.</param>
    /// <returns>The event.</returns>
    /// <exception cref="FormatException">The bytes aren't a CloudEvent that Oagents reads.</exception>
    public static AgentEvent Deserialize(ReadOnlySpan<byte> message)
    {
        string? id = null, source = null, specVersion = null, type = null, typeUrl = null;
        var attributes = new Dictionary<string, Attribute>(StringComparer.Ordinal);
        ReadOnlyMemory<byte>? data = null;
        var reader = new ProtoReader(message);
        while (!reader.End)
        {
            var (field, wireType) = reader.ReadTag();
            switch (field)
            {
                case IdField:
                    id = ReadString(ref reader, wireType, "id");
                    break;
                case SourceField:
                    source = ReadString(ref reader, wireType, "source");
                    break;
                case SpecVersionField:
                    specVersion = ReadString(ref reader, wireType, "spec_version");
                    break;
                case TypeField:
                    type = ReadString(ref reader, wireType, "type");
                    break;
                case AttributesField:
                    var (name, attribute) = ReadAttributeEntry(ReadBytes(ref reader, wireType, "attributes"));
                    attributes[name] = attribute;
                    break;
                case BinaryDataField:
                    data = ReadBytes(ref reader, wireType, "binary_data").ToArray();
                    typeUrl = null;
                    break;
                case TextDataField:
                    var text = ReadBytes(ref reader, wireType, "text_data");
                    if (!Utf8.IsValid(text))
                    {
                        throw new FormatException("The CloudEvent's 'text_data' isn't UTF-8.");
                    }

                    data = text.ToArray();
                    typeUrl = null;
                    break;
                case ProtoDataField:
                    (typeUrl, var value) = ReadAny(ReadBytes(ref reader, wireType, "proto_data"));
                    data = value;
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        if (string.IsNullOrEmpty(specVersion))
        {
            throw new FormatException("The CloudEvent has no 'spec_version'.");
        }

        if (specVersion != AgentEvent.SpecVersion)
        {
            throw new FormatException($"The CloudEvent's 'spec_version' is '{specVersion}': Oagents reads CloudEvents {AgentEvent.SpecVersion}.");
        }

        foreach (var field in (string[])["id", "source", "specversion", "type", "data"])
        {
            if (attributes.ContainsKey(field))
            {
                throw new FormatException($"The CloudEvent has '{field}' in its attribute map, where it can't be.");
            }
        }

        var subject = Take(attributes, "subject", AsString);
        var time = Take(attributes, "time", AsTimestamp);
        var contentType = Take(attributes, "datacontenttype", AsString);
        var schema = Take(attributes, "dataschema", AsUriText);
        var traceParent = Take(attributes, "traceparent", AsString);
        var traceState = Take(attributes, "tracestate", AsString);
        var correlationId = Take(attributes, "correlationid", AsString);
        var causationId = Take(attributes, "causationid", AsString);
        var tenantId = Take(attributes, "tenantid", AsString);
        var sessionId = Take(attributes, "sessionid", AsString);
        var actor = Take(attributes, "actor", AsString);
        var deliverAt = Take(attributes, "deliverat", AsTimestamp);

        if (typeUrl is not null)
        {
            contentType ??= ProtobufContentType;
            if (schema is null && typeUrl.Length > 0)
            {
                // An Any's type URL without a scheme means https.
                schema = CloudEventsText.HasScheme(typeUrl) ? typeUrl : "https://" + typeUrl;
            }
        }

        var extensions = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, attribute) in attributes)
        {
            if (!CloudEventsText.IsValidAttributeName(name))
            {
                throw new FormatException($"'{name}' isn't a CloudEvents attribute: attribute names have lowercase ASCII letters and digits only.");
            }

            extensions[name] = attribute.Field switch
            {
                UriField => CloudEventsText.IsAbsoluteUri((string)attribute.Value)
                    ? new Uri((string)attribute.Value, UriKind.Absolute)
                    : throw new FormatException($"The CloudEvent's '{name}' is a 'ce_uri', but '{attribute.Value}' isn't an absolute URI."),
                UriReferenceField => CloudEventsText.IsUriReference((string)attribute.Value)
                    ? new Uri((string)attribute.Value, UriKind.RelativeOrAbsolute)
                    : throw new FormatException($"The CloudEvent's '{name}' is a 'ce_uri_ref', but '{attribute.Value}' isn't a URI-reference."),
                _ => attribute.Value,
            };
        }

        try
        {
            return new AgentEvent
            {
                Id = string.IsNullOrEmpty(id) ? throw new FormatException("The CloudEvent has no 'id'.") : id,
                Source = string.IsNullOrEmpty(source) ? throw new FormatException("The CloudEvent has no 'source'.") : source,
                Type = string.IsNullOrEmpty(type) ? throw new FormatException("The CloudEvent has no 'type'.") : type,
                Subject = subject,
                Time = time,
                DataContentType = contentType,
                DataSchema = schema,
                Data = data,
                TraceParent = traceParent,
                TraceState = traceState,
                CorrelationId = correlationId,
                CausationId = causationId,
                TenantId = tenantId,
                SessionId = sessionId,
                Actor = actor,
                DeliverAt = deliverAt,
                Extensions = extensions,
            };
        }
        catch (ArgumentException exception)
        {
            throw new FormatException(exception.Message, exception);
        }
    }

    private static void Add(SortedDictionary<string, object> attributes, string name, object? value)
    {
        if (value is not null)
        {
            attributes[name] = value;
        }
    }

    private static ProtoWriter EncodeAttribute(object value)
    {
        var writer = new ProtoWriter();
        switch (value)
        {
            case bool flag:
                writer.WriteBool(BooleanField, flag);
                break;
            case int number:
                writer.WriteInt64(IntegerField, number);
                break;
            case string text:
                writer.WriteString(StringField, text);
                break;
            case ReadOnlyMemory<byte> bytes:
                writer.WriteBytes(BytesField, bytes.Span);
                break;
            case Uri uri:
                // By its string, not by IsAbsoluteUri, which on Unix is true of a path that starts with '/'.
                writer.WriteString(CloudEventsText.HasScheme(uri.OriginalString) ? UriField : UriReferenceField, uri.OriginalString);
                break;
            case DateTimeOffset timestamp:
                writer.WriteMessage(TimestampField, EncodeTimestamp(timestamp));
                break;
            default:
                throw new InvalidOperationException($"An attribute can't be a {value.GetType().Name}.");
        }

        return writer;
    }

    // google.protobuf.Timestamp: seconds since the Unix epoch, and non-negative nanoseconds.
    private static ProtoWriter EncodeTimestamp(DateTimeOffset value)
    {
        var seconds = Math.DivRem(value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks, TimeSpan.TicksPerSecond, out var ticks);
        if (ticks < 0)
        {
            seconds--;
            ticks += TimeSpan.TicksPerSecond;
        }

        var writer = new ProtoWriter();
        if (seconds != 0)
        {
            writer.WriteInt64(1, seconds);
        }

        if (ticks != 0)
        {
            writer.WriteInt64(2, ticks * 100);
        }

        return writer;
    }

    private static string ReadString(ref ProtoReader reader, ProtoWireType wireType, string field)
    {
        Expect(wireType, field);
        return reader.ReadString();
    }

    private static ReadOnlySpan<byte> ReadBytes(ref ProtoReader reader, ProtoWireType wireType, string field)
    {
        Expect(wireType, field);
        return reader.ReadLengthDelimited();
    }

    private static void Expect(ProtoWireType wireType, string field)
    {
        if (wireType != ProtoWireType.LengthDelimited)
        {
            throw new FormatException($"The CloudEvent's '{field}' has wire type {(int)wireType}, not a length-delimited value.");
        }
    }

    private static (string Name, Attribute Value) ReadAttributeEntry(ReadOnlySpan<byte> entry)
    {
        string? name = null;
        Attribute? value = null;
        var reader = new ProtoReader(entry);
        while (!reader.End)
        {
            var (field, wireType) = reader.ReadTag();
            switch (field)
            {
                case 1:
                    name = ReadString(ref reader, wireType, "attributes' key");
                    break;
                case 2:
                    value = ReadAttributeValue(ReadBytes(ref reader, wireType, "attributes' value"));
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        if (string.IsNullOrEmpty(name))
        {
            throw new FormatException("The CloudEvent has an attribute without a name.");
        }

        return (name, value ?? throw new FormatException($"The CloudEvent's '{name}' has no value."));
    }

    private static Attribute ReadAttributeValue(ReadOnlySpan<byte> message)
    {
        Attribute? attribute = null;
        var reader = new ProtoReader(message);
        while (!reader.End)
        {
            var (field, wireType) = reader.ReadTag();
            attribute = field switch
            {
                BooleanField when wireType == ProtoWireType.Varint => new(field, reader.ReadVarint() != 0),
                IntegerField when wireType == ProtoWireType.Varint => new(field, (int)(long)reader.ReadVarint()),
                StringField or UriField or UriReferenceField => new(field, ReadString(ref reader, wireType, "attribute")),
                BytesField => new(field, (ReadOnlyMemory<byte>)ReadBytes(ref reader, wireType, "attribute").ToArray()),
                TimestampField => new(field, ReadTimestamp(ReadBytes(ref reader, wireType, "attribute"))),
                BooleanField or IntegerField => throw new FormatException($"A CloudEvents attribute has a boolean or an integer of wire type {(int)wireType}."),
                _ => Skip(ref reader, wireType, attribute),
            };
        }

        return attribute ?? throw new FormatException("A CloudEvents attribute has no value.");
    }

    private static Attribute? Skip(ref ProtoReader reader, ProtoWireType wireType, Attribute? current)
    {
        reader.Skip(wireType);
        return current;
    }

    private static DateTimeOffset ReadTimestamp(ReadOnlySpan<byte> message)
    {
        long seconds = 0;
        long nanos = 0;
        var reader = new ProtoReader(message);
        while (!reader.End)
        {
            var (field, wireType) = reader.ReadTag();
            switch (field)
            {
                case 1 when wireType == ProtoWireType.Varint:
                    seconds = (long)reader.ReadVarint();
                    break;
                case 2 when wireType == ProtoWireType.Varint:
                    nanos = (int)(long)reader.ReadVarint();
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        if (nanos is < 0 or > 999_999_999)
        {
            throw new FormatException($"A CloudEvents timestamp has {nanos} nanoseconds.");
        }

        try
        {
            return DateTimeOffset.UnixEpoch.AddSeconds(seconds).AddTicks(nanos / 100);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new FormatException("A CloudEvents timestamp is out of range.", exception);
        }
    }

    private static (string TypeUrl, ReadOnlyMemory<byte> Value) ReadAny(ReadOnlySpan<byte> message)
    {
        var typeUrl = string.Empty;
        ReadOnlyMemory<byte> value = Array.Empty<byte>();
        var reader = new ProtoReader(message);
        while (!reader.End)
        {
            var (field, wireType) = reader.ReadTag();
            switch (field)
            {
                case 1:
                    typeUrl = ReadString(ref reader, wireType, "proto_data's type_url");
                    break;
                case 2:
                    value = ReadBytes(ref reader, wireType, "proto_data's value").ToArray();
                    break;
                default:
                    reader.Skip(wireType);
                    break;
            }
        }

        return (typeUrl, value);
    }

    private static T? Take<T>(Dictionary<string, Attribute> attributes, string name, Func<string, Attribute, T> convert)
        where T : class
        => attributes.Remove(name, out var attribute) ? convert(name, attribute) : null;

    private static DateTimeOffset? Take(Dictionary<string, Attribute> attributes, string name, Func<string, Attribute, DateTimeOffset> convert)
        => attributes.Remove(name, out var attribute) ? convert(name, attribute) : null;

    private static string AsString(string name, Attribute attribute) =>
        attribute.Field == StringField ? (string)attribute.Value : throw new FormatException($"The CloudEvent's '{name}' isn't a 'ce_string'.");

    private static string AsUriText(string name, Attribute attribute) =>
        attribute.Field is UriField or UriReferenceField or StringField
            ? (string)attribute.Value
            : throw new FormatException($"The CloudEvent's '{name}' isn't a 'ce_uri'.");

    private static DateTimeOffset AsTimestamp(string name, Attribute attribute) => attribute.Field switch
    {
        TimestampField => (DateTimeOffset)attribute.Value,
        StringField when Rfc3339.TryParse((string)attribute.Value, out var timestamp) => timestamp,
        _ => throw new FormatException($"The CloudEvent's '{name}' isn't a 'ce_timestamp'."),
    };

    // An attribute's value, with the field of CloudEventAttributeValue that held it.
    private sealed record Attribute(int Field, object Value);
}
