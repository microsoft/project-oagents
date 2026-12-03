using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudNative.CloudEvents;
using CloudNative.CloudEvents.Protobuf;
using CloudNative.CloudEvents.SystemTextJson;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using ProtoCloudEvent = CloudNative.CloudEvents.V1.CloudEvent;

namespace Oagents.Abstractions.Tests;

/// <summary>
/// Checks Oagents' CloudEvents formats against the CNCF CloudEvents SDK for .NET, in both directions: what Oagents writes, the
/// SDK reads as the same event, and what the SDK writes, Oagents reads as the same event. The protobuf bytes are also read with
/// the SDK's message generated from the specification's <c>cloudevents.proto</c>.
/// </summary>
public sealed class ConformanceTests
{
    private static readonly Dictionary<string, Func<AgentEvent>> Corpus = new()
    {
        ["minimal"] = Events.Minimal,
        ["full"] = Events.Full,
        ["json-string"] = () => Events.Minimal() with { DataContentType = "application/json", Data = Events.Utf8("\"just a string\"") },
        ["json-array"] = () => Events.Minimal() with { DataContentType = "application/vnd.contoso+json", Data = Events.Utf8("[1,true,null]") },
        ["text"] = () => Events.Minimal() with { DataContentType = "text/plain; charset=utf-8", Data = Events.Utf8("héllo ☕") },
        ["xml"] = () => Events.Minimal() with { DataContentType = "application/xml", Data = Events.Utf8("<much wow=\"xml\"/>") },
        ["binary"] = () => Events.Minimal() with { DataContentType = "application/octet-stream", Data = new byte[] { 0, 1, 2, 255 } },
        ["untyped-binary"] = () => Events.Minimal() with { Data = Events.Utf8("{ \"xyz\": 123 }") },
        ["relative-source"] = () => Events.Minimal() with { Source = "/sensors/tn-1234567/alerts", Subject = "tn-1234567" },
        ["urn-source"] = () => Events.Minimal() with { Source = "urn:uuid:6e8bc430-9c3a-11d9-9669-0800200c9a66" },
        ["hierarchical-key"] = () => Events.Minimal() with { Source = new AgentId("writer", "tenant-a/campaign 1").ToSource("prod") },
        ["typed-extensions"] = () => Events.Minimal() with
        {
            Extensions = new Dictionary<string, object>
            {
                ["flag"] = false,
                ["count"] = int.MinValue,
                ["home"] = new Uri("https://contoso.com/campaigns"),
                ["path"] = new Uri("/campaigns/1", UriKind.Relative),
                ["at"] = Events.Time,
                ["digest"] = new byte[] { 1, 2, 3 },
            },
        },
    };

    public static TheoryData<string> Names => [.. Corpus.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void TheSdkReadsOagentsJson(string name)
    {
        var ours = Corpus[name]();
        var json = AgentEventJsonFormat.Serialize(ours);
        var theirs = new JsonEventFormatter().DecodeStructuredModeMessage(json, new ContentType(AgentEventJsonFormat.MediaType), Extensions(ours));
        AssertSame(ours, theirs);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void OagentsReadsTheSdksJson(string name)
    {
        var ours = Corpus[name]();
        var json = new JsonEventFormatter().EncodeStructuredModeMessage(ToSdk(ours, protobuf: false), out var contentType);
        Assert.Equal(AgentEventJsonFormat.MediaType, contentType.MediaType);
        AssertEquivalent(ExpectedThroughJson(ours), AgentEventJsonFormat.Deserialize(json.Span));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheSdkReadsOagentsProtobuf(string name)
    {
        var ours = Corpus[name]();
        var bytes = AgentEventProtobufFormat.Serialize(ours);
        var theirs = new ProtobufEventFormatter().DecodeStructuredModeMessage(bytes, new ContentType(AgentEventProtobufFormat.MediaType), Extensions(ours));
        AssertSame(ours, theirs);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void OagentsReadsTheSdksProtobuf(string name)
    {
        var ours = Corpus[name]();
        var bytes = new ProtobufEventFormatter().EncodeStructuredModeMessage(ToSdk(ours, protobuf: true), out var contentType);
        Assert.Equal(AgentEventProtobufFormat.MediaType, contentType.MediaType);
        AssertEquivalent(ours, AgentEventProtobufFormat.Deserialize(bytes.Span));
    }

    [Fact]
    public void TheProtobufFieldsAreTheSpecificationsTypes()
    {
        var message = ProtoCloudEvent.Parser.ParseFrom(AgentEventProtobufFormat.Serialize(Corpus["full"]()));
        Assert.Equal(("evt-2", "1.0", Events.Drafted), (message.Id, message.SpecVersion, message.Type));
        Assert.Equal(ProtoCloudEvent.DataOneofCase.TextData, message.DataCase);
        Assert.Equal(Timestamp.FromDateTimeOffset(Events.Time.AddTicks(1234567)), message.Attributes["time"].CeTimestamp);
        Assert.Equal(Timestamp.FromDateTimeOffset(Events.Time.AddMinutes(5)), message.Attributes["deliverat"].CeTimestamp);
        Assert.Equal("https://schemas.contoso.com/marketing/article.drafted.v1.json", message.Attributes["dataschema"].CeUri);
        Assert.Equal("campaign-1", message.Attributes["subject"].CeString);
        Assert.Equal(-3, message.Attributes["retries"].CeInteger);
        Assert.True(message.Attributes["urgent"].CeBoolean);

        var typed = ProtoCloudEvent.Parser.ParseFrom(AgentEventProtobufFormat.Serialize(Corpus["typed-extensions"]()));
        Assert.Equal("https://contoso.com/campaigns", typed.Attributes["home"].CeUri);
        Assert.Equal("/campaigns/1", typed.Attributes["path"].CeUriRef);
        Assert.Equal(ByteString.CopyFrom(1, 2, 3), typed.Attributes["digest"].CeBytes);
        Assert.Equal(int.MinValue, typed.Attributes["count"].CeInteger);

        Assert.Equal(ProtoCloudEvent.DataOneofCase.BinaryData, ProtoCloudEvent.Parser.ParseFrom(AgentEventProtobufFormat.Serialize(Corpus["binary"]())).DataCase);
        Assert.Equal(ProtoCloudEvent.DataOneofCase.BinaryData, ProtoCloudEvent.Parser.ParseFrom(AgentEventProtobufFormat.Serialize(Corpus["untyped-binary"]())).DataCase);
        Assert.Equal(ProtoCloudEvent.DataOneofCase.TextData, ProtoCloudEvent.Parser.ParseFrom(AgentEventProtobufFormat.Serialize(Corpus["xml"]())).DataCase);
        Assert.Equal(ProtoCloudEvent.DataOneofCase.None, ProtoCloudEvent.Parser.ParseFrom(AgentEventProtobufFormat.Serialize(Corpus["minimal"]())).DataCase);
    }

    [Fact]
    public void AProtobufMessagePayloadTravelsAsAnAny()
    {
        var value = new StringValue { Value = "hi" };

        // The SDK packs the message with a type URL that has no scheme; Oagents reads it as https, as Any assumes.
        var sdkEvent = new CloudEvent(CloudEventsSpecVersion.V1_0) { Id = "e", Source = new Uri("/s", UriKind.Relative), Type = "t", Data = Any.Pack(value) };
        var read = AgentEventProtobufFormat.Deserialize(new ProtobufEventFormatter().EncodeStructuredModeMessage(sdkEvent, out _).Span);
        Assert.Equal(AgentEventProtobufFormat.ProtobufContentType, read.DataContentType);
        Assert.Equal("https://type.googleapis.com/google.protobuf.StringValue", read.DataSchema);
        Assert.Equal(value.ToByteArray(), read.Data!.Value.ToArray());

        // Written back, the payload is an Any that the SDK unpacks.
        var theirs = new ProtobufEventFormatter().DecodeStructuredModeMessage(AgentEventProtobufFormat.Serialize(read), null, null);
        Assert.Equal(value, Assert.IsType<Any>(theirs.Data).Unpack<StringValue>());
    }

    // The CloudEvents JSON format has strings, booleans and integers only, so other extension types come back as the strings
    // that the SDK wrote.
    private static AgentEvent ExpectedThroughJson(AgentEvent ours) => ours with
    {
        Extensions = ours.Extensions.ToDictionary(
            pair => pair.Key,
            pair => pair.Value is bool or int or string ? pair.Value : SdkType(pair.Value).Format(SdkValue(pair.Value))),
    };

    private static void AssertSame(AgentEvent ours, CloudEvent theirs)
    {
        Assert.Equal(CloudEventsSpecVersion.V1_0, theirs.SpecVersion);
        Assert.Equal(ours.Id, theirs.Id);
        Assert.Equal(ours.Source, theirs.Source!.OriginalString);
        Assert.Equal(ours.Type, theirs.Type);
        Assert.Equal(ours.Subject, theirs.Subject);
        Assert.Equal(ours.Time, theirs.Time);
        Assert.Equal(ours.DataContentType, theirs.DataContentType);
        Assert.Equal(ours.DataSchema, theirs.DataSchema?.OriginalString);
        Assert.Equal(ours.TraceParent, theirs["traceparent"]);
        Assert.Equal(ours.TraceState, theirs["tracestate"]);
        Assert.Equal(ours.CorrelationId, theirs["correlationid"]);
        Assert.Equal(ours.CausationId, theirs["causationid"]);
        Assert.Equal(ours.TenantId, theirs["tenantid"]);
        Assert.Equal(ours.SessionId, theirs["sessionid"]);
        Assert.Equal(ours.Actor, theirs["actor"]);
        Assert.Equal(ours.DeliverAt, (DateTimeOffset?)theirs["deliverat"]);
        foreach (var (name, value) in ours.Extensions)
        {
            Assert.Equal(Canonical(value), Canonical(theirs[name]!));
        }

        var data = theirs.Data switch
        {
            null => null,
            byte[] bytes => bytes,
            string text => Encoding.UTF8.GetBytes(text),
            JsonElement element => Encoding.UTF8.GetBytes(element.GetRawText()),
            var other => throw new InvalidOperationException($"The SDK read the data as a {other.GetType().Name}."),
        };
        AssertSamePayload(ours.DataContentType, ours.Data, data);
    }

    private static void AssertEquivalent(AgentEvent expected, AgentEvent actual)
    {
        AssertSamePayload(expected.DataContentType, expected.Data, actual.Data?.ToArray());
        Assert.Equal(expected, actual with { Data = expected.Data });
    }

    private static void AssertSamePayload(string? contentType, ReadOnlyMemory<byte>? expected, byte[]? actual)
    {
        Assert.Equal(expected.HasValue, actual is not null);
        if (expected is { } bytes)
        {
            if (AgentEvent.IsJsonContentType(contentType))
            {
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(bytes.Span), JsonNode.Parse(actual)), "The JSON payloads differ.");
            }
            else
            {
                Assert.Equal(bytes.ToArray(), actual);
            }
        }
    }

    // CloudEvents defines a canonical string for every attribute type.
    private static string Canonical(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        int number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Uri uri => uri.OriginalString,
        DateTimeOffset timestamp => timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture),
        ReadOnlyMemory<byte> bytes => Convert.ToBase64String(bytes.Span),
        byte[] bytes => Convert.ToBase64String(bytes),
        _ => (string)value,
    };

    // The extensions as the SDK must know them to read them typed.
    private static CloudEventAttribute[] Extensions(AgentEvent @event) =>
    [
        CloudEventAttribute.CreateExtension("traceparent", CloudEventAttributeType.String),
        CloudEventAttribute.CreateExtension("tracestate", CloudEventAttributeType.String),
        CloudEventAttribute.CreateExtension("correlationid", CloudEventAttributeType.String),
        CloudEventAttribute.CreateExtension("causationid", CloudEventAttributeType.String),
        CloudEventAttribute.CreateExtension("tenantid", CloudEventAttributeType.String),
        CloudEventAttribute.CreateExtension("sessionid", CloudEventAttributeType.String),
        CloudEventAttribute.CreateExtension("actor", CloudEventAttributeType.String),
        CloudEventAttribute.CreateExtension("deliverat", CloudEventAttributeType.Timestamp),
        .. @event.Extensions.Select(pair => CloudEventAttribute.CreateExtension(pair.Key, SdkType(pair.Value))),
    ];

    private static CloudEventAttributeType SdkType(object value) => value switch
    {
        bool => CloudEventAttributeType.Boolean,
        int => CloudEventAttributeType.Integer,
        Uri uri => uri.IsAbsoluteUri ? CloudEventAttributeType.Uri : CloudEventAttributeType.UriReference,
        DateTimeOffset => CloudEventAttributeType.Timestamp,
        ReadOnlyMemory<byte> => CloudEventAttributeType.Binary,
        _ => CloudEventAttributeType.String,
    };

    private static object SdkValue(object value) => value is ReadOnlyMemory<byte> bytes ? bytes.ToArray() : value;

    private static CloudEvent ToSdk(AgentEvent ours, bool protobuf)
    {
        var attributes = Extensions(ours);
        var theirs = new CloudEvent(CloudEventsSpecVersion.V1_0, attributes)
        {
            Id = ours.Id,
            Source = new Uri(ours.Source, UriKind.RelativeOrAbsolute),
            Type = ours.Type,
            Subject = ours.Subject,
            Time = ours.Time,
            DataContentType = ours.DataContentType,
            DataSchema = ours.DataSchema is null ? null : new Uri(ours.DataSchema),
        };

        foreach (var attribute in attributes)
        {
            object? value = attribute.Name switch
            {
                "traceparent" => ours.TraceParent,
                "tracestate" => ours.TraceState,
                "correlationid" => ours.CorrelationId,
                "causationid" => ours.CausationId,
                "tenantid" => ours.TenantId,
                "sessionid" => ours.SessionId,
                "actor" => ours.Actor,
                "deliverat" => ours.DeliverAt,
                var name => SdkValue(ours.Extensions[name]),
            };
            if (value is not null)
            {
                theirs[attribute] = value;
            }
        }

        if (ours.Data is { } data)
        {
            // The SDK's JSON formatter writes a string as 'data' only for a text/* content type; it writes bytes as 'data_base64'.
            var json = AgentEvent.IsJsonContentType(ours.DataContentType);
            var text = ours.DataContentType?.StartsWith("text/", StringComparison.Ordinal) ?? false;
            theirs.Data = json && !protobuf ? JsonDocument.Parse(data).RootElement.Clone()
                : json || text || (protobuf && ours.DataContentType == "application/xml") ? Encoding.UTF8.GetString(data.Span)
                : data.ToArray();
        }

        return theirs;
    }
}
