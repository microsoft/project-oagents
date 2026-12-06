using System.Globalization;
using System.Text.Json;

namespace Oagents.Runtime.Tests;

/// <summary>The canonical form of JSON (RFC 8785), which schema ids digest, checked with the RFC's own examples.</summary>
public sealed class JsonCanonicalizerTests
{
    // RFC 8785, Appendix B: IEEE 754 doubles and how ECMAScript writes them.
    [Theory]
    [InlineData(0x0000000000000000, "0")]
    [InlineData(0x8000000000000000, "0")]
    [InlineData(0x0000000000000001, "5e-324")]
    [InlineData(0x8000000000000001, "-5e-324")]
    [InlineData(0x7fefffffffffffff, "1.7976931348623157e+308")]
    [InlineData(0xffefffffffffffff, "-1.7976931348623157e+308")]
    [InlineData(0x4340000000000000, "9007199254740992")]
    [InlineData(0xc340000000000000, "-9007199254740992")]
    [InlineData(0x4430000000000000, "295147905179352830000")]
    [InlineData(0x44b52d02c7e14af5, "9.999999999999997e+22")]
    [InlineData(0x44b52d02c7e14af6, "1e+23")]
    [InlineData(0x44b52d02c7e14af7, "1.0000000000000001e+23")]
    [InlineData(0x444b1ae4d6e2ef4e, "999999999999999700000")]
    [InlineData(0x444b1ae4d6e2ef4f, "999999999999999900000")]
    [InlineData(0x444b1ae4d6e2ef50, "1e+21")]
    [InlineData(0x3eb0c6f7a0b5ed8c, "9.999999999999997e-7")]
    [InlineData(0x3eb0c6f7a0b5ed8d, "0.000001")]
    [InlineData(0x41b3de4355555553, "333333333.3333332")]
    [InlineData(0x41b3de4355555554, "333333333.33333325")]
    [InlineData(0x41b3de4355555555, "333333333.3333333")]
    [InlineData(0x41b3de4355555556, "333333333.3333334")]
    [InlineData(0x41b3de4355555557, "333333333.33333343")]
    [InlineData(0xbecbf647612f3696, "-0.0000033333333333333333")]
    [InlineData(0x43143ff3c1cb0959, "1424953923781206.2")]
    public void NumbersAreWrittenAsEcmaScriptWritesThem(ulong bits, string expected)
    {
        var number = BitConverter.UInt64BitsToDouble(bits).ToString("R", CultureInfo.InvariantCulture);

        Assert.Equal(expected, JsonCanonicalizer.Canonicalize(Parse(number)));
    }

    // RFC 8785, §3.2.2: whitespace goes, literals stay, numbers and strings are written anew.
    [Fact]
    public void ValuesAreWrittenWithoutWhitespaceAndStringsEscapedMinimally()
    {
        const string Json = """
            {
              "numbers": [333333333.33333329, 1E30, 4.50, 2e-3, 0.000000000000000000000000001],
              "string": "\u20ac$\u000F\u000aA'\u0042\u0022\u005c\\\"\/",
              "literals": [null, true, false]
            }
            """;

        Assert.Equal(
            """{"literals":[null,true,false],"numbers":[333333333.3333333,1e+30,4.5,0.002,1e-27],"string":"€$\u000f\nA'B\"\\\\\"/"}""",
            JsonCanonicalizer.Canonicalize(Parse(Json)));
    }

    // RFC 8785, §3.2.3: properties sorted by their UTF-16 code units, not by code points or culture.
    [Fact]
    public void PropertiesAreSortedByTheirUtf16CodeUnits()
    {
        const string Json = """
            {
              "\u20ac": "Euro Sign",
              "\r": "Carriage Return",
              "\ufb33": "Hebrew Letter Dalet With Dagesh",
              "1": "One",
              "\ud83d\ude00": "Emoji: Grinning Face",
              "\u0080": "Control",
              "\u00f6": "Latin Small Letter O With Diaeresis"
            }
            """;

        Assert.Equal(
            "{\"\\r\":\"Carriage Return\",\"1\":\"One\",\"\u0080\":\"Control\",\"\u00f6\":\"Latin Small Letter O With Diaeresis\",\"\u20ac\":\"Euro Sign\",\"\ud83d\ude00\":\"Emoji: Grinning Face\",\"\ufb33\":\"Hebrew Letter Dalet With Dagesh\"}",
            JsonCanonicalizer.Canonicalize(Parse(Json)));
    }

    [Fact]
    public void APropertyOfTheRootCanBeLeftOut()
    {
        Assert.Equal(
            """{"a":{"$id":"inner"},"b":1}""",
            JsonCanonicalizer.Canonicalize(Parse("""{"b": 1, "$id": "outer", "a": {"$id": "inner"}}"""), "$id"));
    }

    [Fact]
    public void JsonThatIJsonForbidsHasNoCanonicalForm()
    {
        Assert.Throws<FormatException>(() => JsonCanonicalizer.Canonicalize(Parse("""{"a": 1, "a": 2}""")));
        Assert.Throws<FormatException>(() => JsonCanonicalizer.Canonicalize(Parse("1e400")));
    }

    [Fact]
    public void ASchemasIdDigestsItsContentHoweverItIsWritten()
    {
        var compact = Parse("""{"$schema":"https://json-schema.org/draft/2020-12/schema","title":"com.contoso.orders.placed.v1","type":"object"}""");
        var indented = Parse("""
            {
              "type": "object",
              "$id": "urn:oagents:schema:0000000000000000",
              "title": "com.contoso.orders.placed.v1",
              "$schema": "https://json-schema.org/draft/2020-12/schema"
            }
            """);
        var retitled = Parse("""{"$schema":"https://json-schema.org/draft/2020-12/schema","title":"com.contoso.orders.placed.v2","type":"object"}""");

        Assert.Matches("^urn:oagents:schema:[0-9a-f]{16}$", SchemaIds.Of(compact));
        Assert.Equal(SchemaIds.Of(compact), SchemaIds.Of(indented));
        Assert.NotEqual(SchemaIds.Of(compact), SchemaIds.Of(retitled));
        Assert.Equal(SchemaIds.Prefix + SchemaIds.DigestOf(compact), SchemaIds.Of(compact));
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
