using System.Text.Json;

namespace Oagents.Abstractions.Tests;

public sealed class AgentEventTests
{
    public static TheoryData<string, Func<AgentEvent>> InvalidEvents => new()
    {
        { "id", () => Events.Minimal() with { Id = "" } },
        { "id", () => Events.Minimal() with { Id = "evt\u0000" } },
        { "type", () => Events.Minimal() with { Type = "" } },
        { "source", () => Events.Minimal() with { Source = "" } },
        { "source", () => Events.Minimal() with { Source = "my source" } },
        { "source", () => Events.Minimal() with { Source = "/alerts\u0007" } },
        { "subject", () => Events.Minimal() with { Subject = "" } },
        { "datacontenttype", () => Events.Minimal() with { DataContentType = "json" } },
        { "datacontenttype", () => Events.Minimal() with { DataContentType = "application/" } },
        { "datacontenttype", () => Events.Minimal() with { DataContentType = "text/plain; charset" } },
        { "datacontenttype", () => Events.Minimal() with { DataContentType = "text/plain; charset=\"utf-8" } },
        { "datacontenttype", () => Events.Minimal() with { DataContentType = "a b/c" } },
        { "dataschema", () => Events.Minimal() with { DataSchema = "/relative/schema.json" } },
        { "dataschema", () => Events.Minimal() with { DataSchema = "https://schemas.contoso.com/a b" } },
        { "traceparent", () => Events.Minimal() with { TraceParent = "00-a\n" } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["Priority"] = "high" } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["priority-1"] = "high" } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["correlationid"] = "c-1" } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["data"] = "x" } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["ratio"] = 1.5 } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["count"] = 5L } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["note"] = "bell\u0007" } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["home"] = new Uri("https://contoso.com/a b") } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["path"] = new Uri("a\u0001b", UriKind.Relative) } } },
        { "Extensions", () => Events.Minimal() with { Extensions = new Dictionary<string, object> { ["scheme"] = new Uri("a:", UriKind.RelativeOrAbsolute) } } },
    };

    [Theory]
    [MemberData(nameof(InvalidEvents))]
    public void EveryAttributeIsCheckedWhenItsSet(string attribute, Func<AgentEvent> create)
    {
        var error = Assert.Throws<ArgumentException>(create);
        Assert.Equal(attribute, error.ParamName);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("text/plain;charset=\"utf-8\"")]
    [InlineData("application/vnd.apache.thrift.binary")]
    [InlineData("application/cloudevents+json")]
    public void AContentTypeIsAMediaTypeWithOptionalParameters(string contentType) =>
        Assert.Equal(contentType, (Events.Minimal() with { DataContentType = contentType }).DataContentType);

    [Theory]
    [InlineData("application/json", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("APPLICATION/JSON", true)]
    [InlineData("text/json", true)]
    [InlineData("application/cloudevents+json", true)]
    [InlineData("application/jsonx", false)]
    [InlineData("text/plain", false)]
    [InlineData(null, false)]
    public void JsonIsAJsonSubtypeOrSuffix(string? contentType, bool json) => Assert.Equal(json, AgentEvent.IsJsonContentType(contentType));

    [Fact]
    public void ExtensionsAreCopiedInNameOrder()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var extensions = new Dictionary<string, object> { ["zeta"] = 1, ["alpha"] = bytes, ["mid"] = new Uri("/relative", UriKind.Relative) };
        var @event = Events.Minimal() with { Extensions = extensions };

        // Changing what was passed in changes nothing.
        bytes[0] = 99;
        extensions["zeta"] = 2;
        Assert.Equal(new[] { "alpha", "mid", "zeta" }, @event.Extensions.Keys);
        Assert.Equal(new byte[] { 1, 2, 3 }, ((ReadOnlyMemory<byte>)@event.Extensions["alpha"]).ToArray());
        Assert.Equal(1, @event.Extensions["zeta"]);
    }

    [Fact]
    public void EqualityComparesThePayloadAndTheExtensionsByContent()
    {
        var one = Events.Full() with { Extensions = new Dictionary<string, object> { ["digest"] = new byte[] { 1, 2 } } };
        var two = Events.Full() with { Extensions = new Dictionary<string, object> { ["digest"] = new byte[] { 1, 2 } } };
        Assert.Equal(one, two);
        Assert.Equal(one.GetHashCode(), two.GetHashCode());

        Assert.NotEqual(one, two with { Extensions = new Dictionary<string, object> { ["digest"] = new byte[] { 1, 3 } } });
        Assert.NotEqual(one, two with { Data = Events.Utf8("{}") });
        Assert.NotEqual(Events.Minimal() with { Data = ReadOnlyMemory<byte>.Empty }, Events.Minimal());

        // Timestamps compare as instants.
        Assert.Equal(Events.Minimal() with { Time = Events.Time }, Events.Minimal() with { Time = Events.Time.ToUniversalTime() });
    }

    [Fact]
    public void AJsonPayloadRoundTripsThroughTheTypedHelpers()
    {
        var payload = new ArticleDrafted("campaign-1", 1, "Draft");
        var @event = AgentEvent.Create("evt-1", Events.Drafted, "oagents://prod/writer/campaign-1", payload, TestJsonContext.Default.ArticleDrafted);

        Assert.Equal(AgentEvent.JsonContentType, @event.DataContentType);
        Assert.Equal(payload, @event.GetData(TestJsonContext.Default.ArticleDrafted));
        Assert.Null(@event.Time);

        var text = @event with { DataContentType = "text/plain" };
        Assert.Throws<InvalidOperationException>(() => text.GetData(TestJsonContext.Default.ArticleDrafted));
        Assert.Throws<InvalidOperationException>(() => Events.Minimal().GetData(TestJsonContext.Default.ArticleDrafted));
        Assert.Throws<JsonException>(() => (@event with { Data = Events.Utf8("[1]") }).GetData(TestJsonContext.Default.ArticleDrafted));
    }
}
