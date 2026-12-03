using System.Text.Json;

namespace Oagents.Abstractions.Tests;

public sealed class JsonFormatTests
{
    [Fact]
    public void TheSpecificationsExamplesRead()
    {
        // The examples of the CloudEvents JSON format, section 3.2, with real base64 for the first one.
        var binary = Read("""
            {
                "specversion" : "1.0",
                "type" : "com.example.someevent",
                "source" : "/mycontext",
                "id" : "A234-1234-1234",
                "time" : "2018-04-05T17:31:00Z",
                "comexampleextension1" : "value",
                "comexampleothervalue" : 5,
                "datacontenttype" : "application/vnd.apache.thrift.binary",
                "data_base64" : "AAECAw=="
            }
            """);
        Assert.Equal(("A234-1234-1234", "/mycontext", "com.example.someevent"), (binary.Id, binary.Source, binary.Type));
        Assert.Equal(new DateTimeOffset(2018, 4, 5, 17, 31, 0, TimeSpan.Zero), binary.Time);
        Assert.Equal(new Dictionary<string, object> { ["comexampleextension1"] = "value", ["comexampleothervalue"] = 5 }, binary.Extensions);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, binary.Data!.Value.ToArray());

        var xml = Read("""
            {
                "specversion" : "1.0",
                "type" : "com.example.someevent",
                "source" : "/mycontext",
                "id" : "B234-1234-1234",
                "time" : "2018-04-05T17:31:00Z",
                "comexampleextension1" : "value",
                "comexampleothervalue" : 5,
                "unsetextension": null,
                "datacontenttype" : "application/xml",
                "data" : "<much wow=\"xml\"/>"
            }
            """);
        Assert.Equal("<much wow=\"xml\"/>", Text(xml));
        Assert.False(xml.Extensions.ContainsKey("unsetextension"));

        var json = Read("""
            {
                "specversion" : "1.0",
                "type" : "com.example.someevent",
                "source" : "/mycontext",
                "subject": null,
                "id" : "C234-1234-1234",
                "time" : "2018-04-05T17:31:00Z",
                "comexampleextension1" : "value",
                "comexampleothervalue" : 5,
                "datacontenttype" : "application/json",
                "data" : {
                    "appinfoA" : "abc",
                    "appinfoB" : 123,
                    "appinfoC" : true
                }
            }
            """);
        Assert.Null(json.Subject);
        Assert.Equal(123, JsonDocument.Parse(json.Data!.Value).RootElement.GetProperty("appinfoB").GetInt32());

        var number = Read("""
            { "specversion" : "1.0", "type" : "com.example.someevent", "source" : "/mycontext", "id" : "C234-1234-1234",
              "datacontenttype" : "application/json", "data" : 1.5 }
            """);
        Assert.Equal("1.5", Text(number));

        // A literal JSON string without a content type: JSON is implied, and the envelope says so.
        var text = Read("""
            { "specversion" : "1.0", "type" : "com.example.someevent", "source" : "/mycontext", "id" : "D234-1234-1234",
              "data" : "I'm just a string" }
            """);
        Assert.Equal((AgentEvent.JsonContentType, "\"I'm just a string\""), (text.DataContentType, Text(text)));

        // Base64 data without a content type: nothing is inferred.
        var opaque = Read("""
            { "specversion" : "1.0", "type" : "com.example.someevent", "source" : "/mycontext", "id" : "D234-1234-1234",
              "data_base64" : "eyAieHl6IjogMTIzIH0=" }
            """);
        Assert.Equal(((string?)null, "{ \"xyz\": 123 }"), (opaque.DataContentType, Text(opaque)));
    }

    public static TheoryData<string?, byte[], string> Payloads => new()
    {
        { "application/json", Events.Utf8("""{"campaign":"c-1","tags":["a","b"]}"""), "data" },
        { "application/json", Events.Utf8("\"just a string\""), "data" },
        { "application/json", Events.Utf8("null"), "data" },
        { "application/vnd.contoso.article+json; charset=utf-8", Events.Utf8("[1,2]"), "data" },
        { "text/plain", Events.Utf8("héllo ☕"), "data" },
        { "application/xml", Events.Utf8("<a b=\"c\"/>"), "data" },
        { "application/octet-stream", [0, 1, 2, 255], "data_base64" },
        { null, Events.Utf8("{}"), "data_base64" },
        { "text/plain", [0xC3, 0x28], "data_base64" },
        { "text/plain", [], "data" },
    };

    [Theory]
    [MemberData(nameof(Payloads))]
    public void EveryKindOfPayloadRoundTrips(string? contentType, byte[] data, string member)
    {
        var @event = Events.Minimal() with { DataContentType = contentType, Data = data };
        var json = AgentEventJsonFormat.Serialize(@event);

        using (var document = JsonDocument.Parse(json))
        {
            Assert.True(document.RootElement.TryGetProperty(member, out _));
            Assert.False(document.RootElement.TryGetProperty(member == "data" ? "data_base64" : "data", out _));
        }

        Assert.Equal(@event, AgentEventJsonFormat.Deserialize(json));
    }

    [Fact]
    public void EveryAttributeRoundTrips()
    {
        var @event = Events.Full();
        Assert.Equal(@event, AgentEventJsonFormat.Deserialize(AgentEventJsonFormat.Serialize(@event)));
        Assert.Equal(Events.Minimal(), AgentEventJsonFormat.Deserialize(AgentEventJsonFormat.Serialize(Events.Minimal())));
    }

    [Fact]
    public void TheFormatTurnsTypedExtensionsIntoStrings()
    {
        var @event = Events.Minimal() with
        {
            Extensions = new Dictionary<string, object>
            {
                ["home"] = new Uri("https://contoso.com/a%20b"),
                ["at"] = Events.Time,
                ["digest"] = new byte[] { 1, 2, 3 },
            },
        };

        var read = AgentEventJsonFormat.Deserialize(AgentEventJsonFormat.Serialize(@event));
        Assert.Equal(
            new Dictionary<string, object> { ["at"] = "2026-12-03T10:59:00Z", ["digest"] = "AQID", ["home"] = "https://contoso.com/a%20b" },
            read.Extensions);
    }

    [Theory]
    [InlineData(0L, "2026-12-03T10:59:00Z")]
    [InlineData(5_000_000L, "2026-12-03T10:59:00.5Z")]
    [InlineData(1_234_567L, "2026-12-03T10:59:00.1234567Z")]
    public void TimestampsAreWrittenInUtcWithTheFractionTheyNeed(long ticks, string expected)
    {
        var json = AgentEventJsonFormat.Serialize(Events.Minimal() with { Time = Events.Time.AddTicks(ticks), DeliverAt = Events.Time.AddTicks(ticks) });
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, document.RootElement.GetProperty("time").GetString());
        Assert.Equal(expected, document.RootElement.GetProperty("deliverat").GetString());
    }

    [Theory]
    [InlineData("2018-04-05T17:31:00Z", "2018-04-05T17:31:00.0000000+00:00")]
    [InlineData("2018-04-05t17:31:00z", "2018-04-05T17:31:00.0000000+00:00")]
    [InlineData("2018-04-05T17:31:00.123456789+02:00", "2018-04-05T15:31:00.1234567+00:00")]
    [InlineData("2018-04-05T17:31:00-00:00", "2018-04-05T17:31:00.0000000+00:00")]
    [InlineData("2018-04-05T17:31:00.5-05:30", "2018-04-05T23:01:00.5000000+00:00")]
    public void TimestampsAreReadAsRfc3339(string timestamp, string utc)
    {
        var @event = Read($$"""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "time": "{{timestamp}}", "deliverat": "{{timestamp}}" }""");
        Assert.Equal(DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture), @event.Time);
        Assert.Equal(@event.Time, @event.DeliverAt);
    }

    [Theory]
    [InlineData("2018-04-05 17:31:00Z")]
    [InlineData("2018-04-05T17:31:00")]
    [InlineData("2018-04-05T25:00:00Z")]
    [InlineData("2018-02-30T00:00:00Z")]
    [InlineData("2018-04-05T17:31:60Z")]
    [InlineData("2018-04-05T17:31:00+24:00")]
    [InlineData("18-04-05T17:31:00Z")]
    [InlineData("2018-04-05T17:31:00.Z")]
    [InlineData("2018-04-05T17:31:00Z\\n")]
    public void ATimestampThatIsntRfc3339IsRejected(string timestamp)
    {
        var error = Assert.Throws<JsonException>(() => Read($$"""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "time": "{{timestamp}}" }"""));
        Assert.Contains("RFC 3339", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "id": "e", "source": "/s", "type": "t" }""", "no 'specversion'")]
    [InlineData("""{ "specversion": "0.3", "id": "e", "source": "/s", "type": "t" }""", "'0.3'")]
    [InlineData("""{ "specversion": "1.0", "source": "/s", "type": "t" }""", "no 'id'")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "type": "t" }""", "no 'source'")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s" }""", "no 'type'")]
    [InlineData("""{ "specversion": "1.0", "id": null, "source": "/s", "type": "t" }""", "no 'id'")]
    [InlineData("""{ "specversion": "1.0", "id": 5, "source": "/s", "type": "t" }""", "not a string")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "id": "f", "source": "/s", "type": "t" }""", "'id' twice")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "data": 1, "data_base64": "AA==" }""", "both 'data' and 'data_base64'")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "Comexample": "x" }""", "isn't a CloudEvents attribute")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "ratio": 1.5 }""", "32-bit integer")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "big": 3000000000 }""", "32-bit integer")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "meta": {} }""", "an attribute is a string")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "datacontenttype": "text/plain", "data": { "a": 1 } }""", "isn't JSON")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "data_base64": "***" }""", "isn't a base64 string")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "my source", "type": "t" }""", "isn't a valid 'source'")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "subject": "" }""", "isn't a valid 'subject'")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "dataschema": "schema.json" }""", "isn't a valid 'dataschema'")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "correlationid": true }""", "not a string")]
    [InlineData("""[]""", "is an object")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t" """, "")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t" } {}""", "")]
    [InlineData("", "")]
    public void TheReaderRejectsWhatTheFormatForbids(string json, string message)
    {
        var error = Assert.ThrowsAny<JsonException>(() => Read(json));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AJsonNullPayloadIsKeptAndANullAttributeIsAbsent()
    {
        var @event = Read("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "subject": null, "time": null, "custom": null, "data": null }""");
        Assert.Equal(Events.Utf8("null"), @event.Data!.Value.ToArray());
        Assert.Equal(AgentEvent.JsonContentType, @event.DataContentType);
        Assert.Null(@event.Subject);
        Assert.Null(@event.Time);
        Assert.Empty(@event.Extensions);

        // A non-JSON payload can't be null; it's taken as absent.
        Assert.Null(Read("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "datacontenttype": "text/plain", "data": null }""").Data);
    }

    [Fact]
    public void JsonSerializerReadsAndWritesEventsInsideOtherTypes()
    {
        var delivery = new Delivery("inbox-1", Events.Full());
        var json = JsonSerializer.Serialize(delivery, TestJsonContext.Default.Delivery);

        using (var document = JsonDocument.Parse(json))
        {
            Assert.Equal("1.0", document.RootElement.GetProperty("Event").GetProperty("specversion").GetString());
        }

        Assert.Equal(delivery, JsonSerializer.Deserialize(json, TestJsonContext.Default.Delivery));
    }

    [Fact]
    public void AJsonContentTypeNeedsAJsonPayload()
    {
        var error = Assert.Throws<JsonException>(() => AgentEventJsonFormat.Serialize(Events.Minimal() with { DataContentType = "application/json", Data = Events.Utf8("{not json") }));
        Assert.Contains("isn't JSON", error.Message, StringComparison.Ordinal);

        // JSON is UTF-8, which a JSON parser doesn't check inside strings.
        var notUtf8 = Events.Minimal() with { DataContentType = "application/json", Data = new byte[] { (byte)'"', 0xC3, 0x28, (byte)'"' } };
        Assert.Throws<JsonException>(() => AgentEventJsonFormat.Serialize(notUtf8));

        // A rejected event leaves the writer as it was.
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        Assert.Throws<JsonException>(() => AgentEventJsonFormat.Write(writer, notUtf8));
        Assert.Equal(0, writer.BytesPending + writer.BytesCommitted);
    }

    // Inside the event, a payload nests one level deeper than it does alone, and deeper still inside another type. What the
    // writer writes stays within the 64 levels that JSON readers read by default.
    [Fact]
    public void AJsonPayloadIsShallowEnoughToReadBack()
    {
        static AgentEvent Nested(int depth) =>
            Events.Minimal() with { DataContentType = "application/json", Data = Events.Utf8(new string('[', depth) + new string(']', depth)) };

        var deepest = Nested(63);
        Assert.Equal(deepest, AgentEventJsonFormat.Deserialize(AgentEventJsonFormat.Serialize(deepest)));
        var error = Assert.Throws<JsonException>(() => AgentEventJsonFormat.Serialize(Nested(64)));
        Assert.Contains("nests 64 levels deep", error.Message, StringComparison.Ordinal);

        var delivery = new Delivery("inbox-1", Nested(62));
        Assert.Equal(delivery, JsonSerializer.Deserialize(JsonSerializer.Serialize(delivery, TestJsonContext.Default.Delivery), TestJsonContext.Default.Delivery));
        error = Assert.ThrowsAny<JsonException>(() => JsonSerializer.Serialize(new Delivery("inbox-1", Nested(63)), TestJsonContext.Default.Delivery));
        Assert.Contains("nests 63 levels deep", error.Message, StringComparison.Ordinal);

        Assert.Throws<JsonException>(() => AgentEventJsonFormat.Serialize(Events.Minimal() with { DataContentType = "application/json", Data = Array.Empty<byte>() }));
    }

    // Utf8JsonReader checks a string's UTF-8 and escapes only when it decodes the string.
    [Theory]
    [InlineData("""{ "specversion": "1.0", "id": "\ud800", "source": "/s", "type": "t" }""")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "\ud800x": "1" }""")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "custom": "\udc00" }""")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "time": "\ud800" }""")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "data_base64": "\ud800" }""")]
    [InlineData("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "datacontenttype": "text/plain", "data": "\ud800" }""")]
    public void AStringThatIsntUnicodeIsRejected(string json) => Assert.Throws<JsonException>(() => Read(json));

    [Fact]
    public void JsonThatIsntUtf8IsRejected()
    {
        byte[] id = [.. "{ \"specversion\": \"1.0\", \"id\": \""u8, 0xC3, 0x28, .. "\", \"source\": \"/s\", \"type\": \"t\" }"u8];
        Assert.Throws<JsonException>(() => AgentEventJsonFormat.Deserialize(id));

        byte[] data = [.. "{ \"specversion\": \"1.0\", \"id\": \"e\", \"source\": \"/s\", \"type\": \"t\", \"data\": \""u8, 0xC3, 0x28, .. "\" }"u8];
        var error = Assert.Throws<JsonException>(() => AgentEventJsonFormat.Deserialize(data));
        Assert.Contains("isn't UTF-8", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AJsonPayloadKeepsItsTextAsWritten()
    {
        // Valid JSON, though a lone surrogate's escape decodes to no Unicode text: the payload's reader decides what it means.
        var @event = Read("""{ "specversion": "1.0", "id": "e", "source": "/s", "type": "t", "data": "\ud800" }""");
        Assert.Equal(AgentEvent.JsonContentType, @event.DataContentType);
        Assert.Equal("""
            "\ud800"
            """, Text(@event));
        Assert.Equal(@event, AgentEventJsonFormat.Deserialize(AgentEventJsonFormat.Serialize(@event)));
    }

    private static AgentEvent Read(string json) => AgentEventJsonFormat.Deserialize(Events.Utf8(json));

    private static string Text(AgentEvent @event) => System.Text.Encoding.UTF8.GetString(@event.Data!.Value.Span);
}
