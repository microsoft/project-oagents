using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using Oagents.Internal;

namespace Oagents;

/// <summary>
/// The CloudEvents JSON format (structured mode, <c>application/cloudevents+json</c>) for <see cref="AgentEvent"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Writing.</b> A payload whose content type declares JSON is written as the <c>data</c> member's JSON value, so it must be
/// one JSON value in UTF-8, shallow enough that the whole document nests no deeper than the 64 levels that JSON readers read
/// by default. A payload that declares other text (<c>text/*</c>, XML or YAML) is written as a string in <c>data</c>; any
/// other payload, including one without a content type, as base64 in <c>data_base64</c>. Timestamps are written in UTC.
/// </para>
/// <para>
/// <b>Reading.</b> The reader follows the format's rules: a <c>null</c> attribute is absent, <c>data</c> and
/// <c>data_base64</c> exclude each other, and a <c>data</c> member without a content type is JSON, so the envelope gets
/// <c>application/json</c> as its content type. It is strict where the format leaves room: it rejects a repeated member, an
/// attribute name that isn't lowercase ASCII letters and digits, a number that isn't a 32-bit integer, and a
/// <c>specversion</c> other than 1.0. It throws <see cref="JsonException"/> for anything it rejects.
/// </para>
/// </remarks>
public static class AgentEventJsonFormat
{
    /// <summary>The media type of a CloudEvent in the JSON format: <c>application/cloudevents+json</c>.</summary>
    public const string MediaType = "application/cloudevents+json";

    // The most levels of nesting that System.Text.Json's readers, Oagents' among them, read by default.
    private const int MaxReadableDepth = 64;

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Writes an event as UTF-8 JSON.</summary>
    /// <param name="event">The event.</param>
    /// <returns>The JSON.</returns>
    /// <exception cref="JsonException">
    /// The event's content type declares JSON, but its payload isn't JSON in UTF-8, or nests too deep to be read back.
    /// </exception>
    public static byte[] Serialize(AgentEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            Write(writer, @event);
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads an event from UTF-8 JSON.</summary>
    /// <param name="utf8Json">The JSON: one CloudEvent.</param>
    /// <returns>The event.</returns>
    /// <exception cref="JsonException">The JSON isn't a CloudEvent that Oagents reads.</exception>
    public static AgentEvent Deserialize(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json);
        if (!reader.Read())
        {
            throw new JsonException("The JSON is empty: expected a CloudEvent.");
        }

        var @event = Read(ref reader);
        if (reader.Read())
        {
            throw new JsonException("The CloudEvent is followed by more JSON.");
        }

        return @event;
    }

    /// <summary>Writes an event as a JSON object.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="event">The event.</param>
    /// <exception cref="JsonException">
    /// The event's content type declares JSON, but its payload isn't JSON in UTF-8, or nests too deep to be read back where
    /// the writer is. Nothing has been written.
    /// </exception>
    public static void Write(Utf8JsonWriter writer, AgentEvent @event)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(@event);

        // Checked before anything is written, so that the writer is left as it was. The payload goes inside the event's object.
        if (@event.Data is { } payload && MediaTypes.IsJson(@event.DataContentType))
        {
            CheckJsonPayload(@event, payload.Span, MaxReadableDepth - (writer.CurrentDepth + 1));
        }

        writer.WriteStartObject();
        writer.WriteString("specversion", AgentEvent.SpecVersion);
        writer.WriteString("id", @event.Id);
        writer.WriteString("source", @event.Source);
        writer.WriteString("type", @event.Type);
        WriteOptional(writer, "subject", @event.Subject);
        WriteOptional(writer, "time", @event.Time);
        WriteOptional(writer, "datacontenttype", @event.DataContentType);
        WriteOptional(writer, "dataschema", @event.DataSchema);
        WriteOptional(writer, "traceparent", @event.TraceParent);
        WriteOptional(writer, "tracestate", @event.TraceState);
        WriteOptional(writer, "correlationid", @event.CorrelationId);
        WriteOptional(writer, "causationid", @event.CausationId);
        WriteOptional(writer, "tenantid", @event.TenantId);
        WriteOptional(writer, "sessionid", @event.SessionId);
        WriteOptional(writer, "actor", @event.Actor);
        WriteOptional(writer, "deliverat", @event.DeliverAt);
        foreach (var (name, value) in @event.Extensions)
        {
            switch (value)
            {
                case string text:
                    writer.WriteString(name, text);
                    break;
                case bool flag:
                    writer.WriteBoolean(name, flag);
                    break;
                case int number:
                    writer.WriteNumber(name, number);
                    break;
                case Uri uri:
                    writer.WriteString(name, uri.OriginalString);
                    break;
                case DateTimeOffset timestamp:
                    writer.WriteString(name, Rfc3339.Format(timestamp));
                    break;
                case ReadOnlyMemory<byte> bytes:
                    writer.WriteBase64String(name, bytes.Span);
                    break;
            }
        }

        if (@event.Data is { } data)
        {
            if (MediaTypes.IsJson(@event.DataContentType))
            {
                writer.WritePropertyName("data");
                writer.WriteRawValue(data.Span, skipInputValidation: true);
            }
            else if (MediaTypes.IsText(@event.DataContentType) && Utf8.IsValid(data.Span))
            {
                writer.WriteString("data", data.Span);
            }
            else
            {
                writer.WriteBase64String("data_base64", data.Span);
            }
        }

        writer.WriteEndObject();
    }

    /// <summary>Reads an event from a JSON object.</summary>
    /// <param name="reader">The reader, on the object's start.</param>
    /// <returns>The event.</returns>
    /// <exception cref="JsonException">The object isn't a CloudEvent that Oagents reads.</exception>
    public static AgentEvent Read(ref Utf8JsonReader reader)
    {
        try
        {
            return ReadEvent(ref reader);
        }
        catch (InvalidOperationException exception)
        {
            // Utf8JsonReader checks a string's UTF-8 and escapes only when it decodes the string.
            throw new JsonException($"The CloudEvent has a string that can't be decoded: {exception.Message}", exception);
        }
    }

    private static AgentEvent ReadEvent(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("A CloudEvent in JSON is an object.");
        }

        string? specVersion = null, id = null, source = null, type = null, subject = null, contentType = null, schema = null;
        string? traceParent = null, traceState = null, correlationId = null, causationId = null, tenantId = null, sessionId = null, actor = null;
        DateTimeOffset? time = null, deliverAt = null;
        var extensions = new Dictionary<string, object>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        JsonElement? dataValue = null;
        byte[]? dataBase64 = null;

        while (true)
        {
            Advance(ref reader);
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }

            var name = reader.GetString()!;
            if (!names.Add(name))
            {
                throw new JsonException($"The CloudEvent has member '{name}' twice.");
            }

            Advance(ref reader);
            switch (name)
            {
                case "data":
                    // Decoded when the content type is known: a JSON payload keeps its text as written, escapes and all.
                    dataValue = JsonElement.ParseValue(ref reader);
                    break;
                case "data_base64":
                    if (reader.TokenType != JsonTokenType.Null)
                    {
                        if (reader.TokenType != JsonTokenType.String || !reader.TryGetBytesFromBase64(out dataBase64))
                        {
                            throw new JsonException("The CloudEvent's 'data_base64' isn't a base64 string.");
                        }
                    }

                    break;
                case "specversion":
                    specVersion = ReadString(ref reader, name);
                    break;
                case "id":
                    id = ReadString(ref reader, name);
                    break;
                case "source":
                    source = ReadString(ref reader, name);
                    break;
                case "type":
                    type = ReadString(ref reader, name);
                    break;
                case "subject":
                    subject = ReadString(ref reader, name);
                    break;
                case "time":
                    time = ReadTimestamp(ref reader, name);
                    break;
                case "datacontenttype":
                    contentType = ReadString(ref reader, name);
                    break;
                case "dataschema":
                    schema = ReadString(ref reader, name);
                    break;
                case "traceparent":
                    traceParent = ReadString(ref reader, name);
                    break;
                case "tracestate":
                    traceState = ReadString(ref reader, name);
                    break;
                case "correlationid":
                    correlationId = ReadString(ref reader, name);
                    break;
                case "causationid":
                    causationId = ReadString(ref reader, name);
                    break;
                case "tenantid":
                    tenantId = ReadString(ref reader, name);
                    break;
                case "sessionid":
                    sessionId = ReadString(ref reader, name);
                    break;
                case "actor":
                    actor = ReadString(ref reader, name);
                    break;
                case "deliverat":
                    deliverAt = ReadTimestamp(ref reader, name);
                    break;
                default:
                    if (!CloudEventsText.IsValidAttributeName(name))
                    {
                        throw new JsonException($"'{name}' isn't a CloudEvents attribute: attribute names have lowercase ASCII letters and digits only.");
                    }

                    if (ReadExtension(ref reader, name) is { } value)
                    {
                        extensions[name] = value;
                    }

                    break;
            }
        }

        if (specVersion is null)
        {
            throw new JsonException("The CloudEvent has no 'specversion'.");
        }

        if (specVersion != AgentEvent.SpecVersion)
        {
            throw new JsonException($"The CloudEvent's 'specversion' is '{specVersion}': Oagents reads CloudEvents {AgentEvent.SpecVersion}.");
        }

        if (dataValue is not null && dataBase64 is not null)
        {
            throw new JsonException("The CloudEvent has both 'data' and 'data_base64'.");
        }

        // Assigned in branches: a null array would convert to an empty payload, not to none.
        ReadOnlyMemory<byte>? data = null;
        if (dataBase64 is not null)
        {
            data = dataBase64;
        }
        else if (dataValue is { } value)
        {
            // Without a content type, 'data' holds JSON; the envelope says so, as the format asks of a reader that re-encodes.
            contentType ??= AgentEvent.JsonContentType;
            if (MediaTypes.IsJson(contentType))
            {
                var json = JsonMarshal.GetRawUtf8Value(value);
                if (!Utf8.IsValid(json))
                {
                    throw new JsonException("The CloudEvent's 'data' isn't UTF-8.");
                }

                data = json.ToArray();
            }
            else if (value.ValueKind == JsonValueKind.String)
            {
                data = Encoding.UTF8.GetBytes(value.GetString()!);
            }
            else if (value.ValueKind != JsonValueKind.Null)
            {
                throw new JsonException($"The CloudEvent's 'data' is a JSON {value.ValueKind}, but its content type, '{contentType}', isn't JSON: other data is a string, or base64 in 'data_base64'.");
            }
        }

        try
        {
            return new AgentEvent
            {
                Id = id ?? throw new JsonException("The CloudEvent has no 'id'."),
                Source = source ?? throw new JsonException("The CloudEvent has no 'source'."),
                Type = type ?? throw new JsonException("The CloudEvent has no 'type'."),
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
            throw new JsonException(exception.Message, exception);
        }
    }

    private static void Advance(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new JsonException("The CloudEvent's JSON ends early.");
        }
    }

    private static string? ReadString(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.String => reader.GetString(),
        _ => throw new JsonException($"The CloudEvent's '{name}' is a JSON {reader.TokenType}, not a string."),
    };

    private static DateTimeOffset? ReadTimestamp(ref Utf8JsonReader reader, string name)
    {
        var text = ReadString(ref reader, name);
        if (text is null)
        {
            return null;
        }

        return Rfc3339.TryParse(text, out var timestamp)
            ? timestamp
            : throw new JsonException($"The CloudEvent's '{name}' is '{text}', not an RFC 3339 timestamp.");
    }

    private static object? ReadExtension(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        JsonTokenType.Number when reader.TryGetInt32(out var number) => number,
        JsonTokenType.Number => throw new JsonException($"The CloudEvent's '{name}' isn't a 32-bit integer, the only number a CloudEvents attribute can be."),
        _ => throw new JsonException($"The CloudEvent's '{name}' is a JSON {reader.TokenType}: an attribute is a string, a boolean or an integer."),
    };

    // A JSON payload is written as it is: one JSON value in UTF-8 (Utf8JsonReader checks the structure, but not the UTF-8
    // inside strings), nesting at most maxDepth levels.
    private static void CheckJsonPayload(AgentEvent @event, ReadOnlySpan<byte> utf8, int maxDepth)
    {
        if (!Utf8.IsValid(utf8))
        {
            throw new JsonException($"Event '{@event.Id}' has a content type that declares JSON, '{@event.DataContentType}', but its data isn't UTF-8.");
        }

        var depth = 0;
        var empty = true;
        try
        {
            // Depth is measured here, rather than limited, so that a payload that is too deep gets its own message.
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = int.MaxValue });
            while (reader.Read())
            {
                empty = false;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    depth = Math.Max(depth, reader.CurrentDepth + 1);
                }
            }
        }
        catch (JsonException exception)
        {
            throw new JsonException($"Event '{@event.Id}' has a content type that declares JSON, '{@event.DataContentType}', but its data isn't JSON.", exception);
        }

        if (empty)
        {
            throw new JsonException($"Event '{@event.Id}' has a content type that declares JSON, '{@event.DataContentType}', but its data isn't JSON: it's empty.");
        }

        if (depth > maxDepth)
        {
            throw new JsonException(
                $"Event '{@event.Id}' has a JSON payload that nests {depth} levels deep: written here, the JSON would nest deeper than the {MaxReadableDepth} levels that JSON readers read by default.");
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is { } timestamp)
        {
            writer.WriteString(name, Rfc3339.Format(timestamp));
        }
    }
}

/// <summary>
/// Converts <see cref="AgentEvent"/> to and from the CloudEvents JSON format (<see cref="AgentEventJsonFormat"/>), so that
/// <see cref="JsonSerializer"/> reads and writes events wherever they appear.
/// </summary>
public sealed class AgentEventJsonConverter : JsonConverter<AgentEvent>
{
    /// <inheritdoc />
    public override AgentEvent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => AgentEventJsonFormat.Read(ref reader);

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, AgentEvent value, JsonSerializerOptions options) => AgentEventJsonFormat.Write(writer, value);
}
