using Google.Protobuf;
using ProtoCloudEvent = CloudNative.CloudEvents.V1.CloudEvent;

namespace Oagents.Abstractions.Tests;

public sealed class ProtobufFormatTests
{
    [Theory]
    [MemberData(nameof(JsonFormatTests.Payloads), MemberType = typeof(JsonFormatTests))]
    public void EveryKindOfPayloadRoundTrips(string? contentType, byte[] data, string member)
    {
        _ = member;
        var @event = Events.Minimal() with { DataContentType = contentType, Data = data };
        Assert.Equal(@event, AgentEventProtobufFormat.Deserialize(AgentEventProtobufFormat.Serialize(@event)));
    }

    [Fact]
    public void EveryAttributeRoundTrips()
    {
        Assert.Equal(Events.Full(), AgentEventProtobufFormat.Deserialize(AgentEventProtobufFormat.Serialize(Events.Full())));
        Assert.Equal(Events.Minimal(), AgentEventProtobufFormat.Deserialize(AgentEventProtobufFormat.Serialize(Events.Minimal())));
    }

    [Fact]
    public void ExtensionsKeepTheirTypes()
    {
        var @event = Events.Minimal() with
        {
            Time = new DateTimeOffset(1969, 7, 20, 20, 17, 40, TimeSpan.Zero).AddTicks(1),
            Extensions = new Dictionary<string, object>
            {
                ["flag"] = false,
                ["count"] = int.MinValue,
                ["zero"] = 0,
                ["text"] = string.Empty,
                ["home"] = new Uri("https://contoso.com/a%20b"),
                ["path"] = new Uri("/sensors/tn-1234567", UriKind.Relative),
                ["at"] = DateTimeOffset.UnixEpoch,
                ["digest"] = new byte[] { 0, 255 },
                ["nothing"] = Array.Empty<byte>(),
            },
        };

        var read = AgentEventProtobufFormat.Deserialize(AgentEventProtobufFormat.Serialize(@event));
        Assert.Equal(@event, read);
        Assert.IsType<Uri>(read.Extensions["path"]);
        Assert.False(((Uri)read.Extensions["path"]).IsAbsoluteUri);
    }

    [Fact]
    public void AnEventAlwaysEncodesToTheSameBytes()
    {
        var one = Events.Full() with { Extensions = new Dictionary<string, object> { ["b"] = 1, ["a"] = "x" } };
        var two = Events.Full() with { Extensions = new Dictionary<string, object> { ["a"] = "x", ["b"] = 1 } };
        Assert.Equal(AgentEventProtobufFormat.Serialize(one), AgentEventProtobufFormat.Serialize(two));
    }

    [Fact]
    public void UnknownFieldsAreSkipped()
    {
        var known = AgentEventProtobufFormat.Serialize(Events.Full());

        // A varint (field 15), a fixed64 (16), a length-delimited value (17) and a fixed32 (18), as a newer schema might add.
        byte[] unknown = [0x78, 0x96, 0x01, 0x81, 0x01, 1, 2, 3, 4, 5, 6, 7, 8, 0x8A, 0x01, 0x02, 0xAB, 0xCD, 0x95, 0x01, 1, 2, 3, 4];
        Assert.Equal(Events.Full(), AgentEventProtobufFormat.Deserialize([.. unknown, .. known, .. unknown]));
    }

    [Fact]
    public void AProtobufPayloadIsAnAnyWhoseTypeUrlIsTheSchema()
    {
        var @event = Events.Minimal() with
        {
            DataContentType = AgentEventProtobufFormat.ProtobufContentType,
            DataSchema = "https://type.googleapis.com/google.protobuf.StringValue",
            Data = new byte[] { 0x0A, 0x02, 0x68, 0x69 },
        };

        Assert.Equal(@event, AgentEventProtobufFormat.Deserialize(AgentEventProtobufFormat.Serialize(@event)));

        // Without a schema there is no type URL, so the payload is binary.
        var untyped = @event with { DataSchema = null };
        Assert.Equal(untyped, AgentEventProtobufFormat.Deserialize(AgentEventProtobufFormat.Serialize(untyped)));
    }

    [Fact]
    public void AUriAttributeHasAScheme()
    {
        var message = new ProtoCloudEvent { Id = "e", Source = "/s", SpecVersion = "1.0", Type = "t" };
        message.Attributes["home"] = new() { CeUri = "/schemas/a.json" };
        var error = Assert.Throws<FormatException>(() => AgentEventProtobufFormat.Deserialize(message.ToByteArray()));
        Assert.Contains("isn't an absolute URI", error.Message, StringComparison.Ordinal);

        message.Attributes.Clear();
        message.Attributes["dataschema"] = new() { CeUri = "/schemas/a.json" };
        Assert.Throws<FormatException>(() => AgentEventProtobufFormat.Deserialize(message.ToByteArray()));
    }

    [Fact]
    public void AUriReferenceAttributeIsChecked()
    {
        foreach (var reference in new[] { "/a b", "a\u0001b", "a:" })
        {
            var message = new ProtoCloudEvent { Id = "e", Source = "/s", SpecVersion = "1.0", Type = "t" };
            message.Attributes["path"] = new() { CeUriRef = reference };
            var error = Assert.Throws<FormatException>(() => AgentEventProtobufFormat.Deserialize(message.ToByteArray()));
            Assert.Contains("is a 'ce_uri_ref', but", error.Message, StringComparison.Ordinal);
        }
    }

    // What the envelope takes, both formats give back: protobuf as the URI, JSON as its string.
    [Theory]
    [InlineData("https://contoso.com/a%20b")]
    [InlineData("urn:x:%41")]
    [InlineData("/sensors/tn-1234567")]
    [InlineData("?q=1")]
    [InlineData("")]
    public void EveryUriTheEnvelopeTakesReadsBack(string uri)
    {
        var @event = Events.Minimal() with { Extensions = new Dictionary<string, object> { ["link"] = new Uri(uri, UriKind.RelativeOrAbsolute) } };
        Assert.Equal(@event, AgentEventProtobufFormat.Deserialize(AgentEventProtobufFormat.Serialize(@event)));
        Assert.Equal(uri, AgentEventJsonFormat.Deserialize(AgentEventJsonFormat.Serialize(@event)).Extensions["link"]);
    }

    [Fact]
    public void AUriWithoutASchemeIsWrittenAsAReference()
    {
        // On Unix, System.Uri reads a path that starts with '/' as an absolute file URI, which a ce_uri can't carry.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows, such a path isn't an absolute URI.");
        var @event = Events.Minimal() with { Extensions = new Dictionary<string, object> { ["path"] = new Uri("/campaigns/1", UriKind.Absolute) } };

        var bytes = AgentEventProtobufFormat.Serialize(@event);
        Assert.Equal("/campaigns/1", ProtoCloudEvent.Parser.ParseFrom(bytes).Attributes["path"].CeUriRef);
        Assert.Equal(@event, AgentEventProtobufFormat.Deserialize(bytes));
    }

    public static TheoryData<byte[], string> Invalid => new()
    {
        { [], "no 'spec_version'" },
        { [0x0A, 0x01, (byte)'e', 0x12, 0x02, (byte)'/', (byte)'s', 0x22, 0x01, (byte)'t'], "no 'spec_version'" },
        { [0x0A, 0x01, (byte)'e', 0x12, 0x02, (byte)'/', (byte)'s', 0x1A, 0x03, (byte)'0', (byte)'.', (byte)'3', 0x22, 0x01, (byte)'t'], "'0.3'" },
        { [0x12, 0x02, (byte)'/', (byte)'s', 0x1A, 0x03, (byte)'1', (byte)'.', (byte)'0', 0x22, 0x01, (byte)'t'], "no 'id'" },
        { [0x0A, 0x05, (byte)'e'], "ends inside" },
        { [0x0A, 0x01, 0xFF], "isn't UTF-8" },
        { [0x08, 0x01], "wire type 0" },
        { [0x0B], "wire type 3" },
        { [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01], "longer than ten bytes" },
        { [0x00], "invalid field number" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void TheReaderRejectsWhatTheFormatForbids(byte[] message, string error)
    {
        var exception = Assert.Throws<FormatException>(() => AgentEventProtobufFormat.Deserialize(message));
        Assert.Contains(error, exception.Message, StringComparison.Ordinal);
    }
}
