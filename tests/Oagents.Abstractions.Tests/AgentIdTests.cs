namespace Oagents.Abstractions.Tests;

public sealed class AgentIdTests
{
    [Theory]
    [InlineData("translator")]
    [InlineData("marketing.writer")]
    [InlineData("graphic-designer")]
    [InlineData("a1.b2-c3")]
    [InlineData("0")]
    public void ATypeIsADnsSubdomain(string type)
    {
        Assert.True(AgentId.IsValidType(type));
        Assert.Equal(type, new AgentId(type, "default").Type);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Translator")]
    [InlineData("translator-")]
    [InlineData("-translator")]
    [InlineData("a..b")]
    [InlineData(".a")]
    [InlineData("a.")]
    [InlineData("a_b")]
    [InlineData("a/b")]
    [InlineData("traducción")]
    [InlineData("writer\n")]
    public void ATypeThatIsntADnsSubdomainIsRejected(string type)
    {
        Assert.False(AgentId.IsValidType(type));
        var error = Assert.Throws<ArgumentException>(() => new AgentId(type, "default"));
        Assert.Contains("DNS subdomain", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATypeFitsAKubernetesLabelValue()
    {
        Assert.True(AgentId.IsValidType(new string('a', AgentId.MaxTypeLength)));
        Assert.False(AgentId.IsValidType(new string('a', AgentId.MaxTypeLength + 1)));
    }

    [Theory]
    [InlineData("campaign-1")]
    [InlineData("tenant-a/session-42")]
    [InlineData("Customer 42")]
    [InlineData("café ☕ 😀")]
    [InlineData("a?b#c%d")]
    [InlineData("...")]
    public void AKeyIsAnyCloudEventsString(string key)
    {
        Assert.True(AgentId.IsValidKey(key));
        Assert.Equal(key, new AgentId("writer", key).Key);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("line\nbreak")]
    [InlineData("nul\0")]
    [InlineData("next\u0085line")]
    [InlineData("nonchar\uFFFE")]
    [InlineData("nonchar\uFDD0")]
    public void AKeyWithControlCharactersOrThatPathsWouldDropIsRejected(string key)
    {
        Assert.False(AgentId.IsValidKey(key));
        Assert.Throws<ArgumentException>(() => new AgentId("writer", key));
    }

    // Not theory data: xUnit serializes that as UTF-8, which turns a lone surrogate into U+FFFD.
    [Fact]
    public void AKeyWithALoneSurrogateIsRejected()
    {
        foreach (var key in new[] { "lone\uD800surrogate", "lone surrogate at the end\uDBFF", "\uDC00lone low surrogate" })
        {
            Assert.False(AgentId.IsValidKey(key));
            Assert.Throws<ArgumentException>(() => new AgentId("writer", key));
        }

        Assert.True(AgentId.IsValidKey("paired \uD83D\uDE00"));
    }

    [Fact]
    public void AKeyHasAtMostMaxKeyLengthCharacters()
    {
        Assert.True(AgentId.IsValidKey(new string('k', AgentId.MaxKeyLength)));
        Assert.False(AgentId.IsValidKey(new string('k', AgentId.MaxKeyLength + 1)));
    }

    [Fact]
    public void TheStringFormSplitsAtTheFirstSlash()
    {
        // A declarative agent's grain key is the id's string form; spike S5's cases.
        var id = AgentId.Parse("translator/tenant-a/campaign-1");
        Assert.Equal(new AgentId("translator", "tenant-a/campaign-1"), id);
        Assert.Equal("translator/tenant-a/campaign-1", id.ToString());

        foreach (var invalid in new[] { "translator", "/campaign-1", "translator/", "a..b/campaign-1", "translator-/campaign-1", "translator\n/campaign-1", "" })
        {
            Assert.False(AgentId.TryParse(invalid, out _));
            Assert.Throws<FormatException>(() => AgentId.Parse(invalid));
        }

        Assert.False(AgentId.TryParse(null, out _));
    }

    [Fact]
    public void EqualityIsOrdinal()
    {
        Assert.Equal(new AgentId("writer", "Campaign-1"), new AgentId("writer", "Campaign-1"));
        Assert.Equal(new AgentId("writer", "Campaign-1").GetHashCode(), new AgentId("writer", "Campaign-1").GetHashCode());
        Assert.NotEqual(new AgentId("writer", "Campaign-1"), new AgentId("writer", "campaign-1"));
        Assert.True(new AgentId("writer", "x") != new AgentId("auditor", "x"));
        Assert.NotEqual(default, new AgentId("writer", "x"));
        Assert.Equal(string.Empty, default(AgentId).Type);
    }

    [Theory]
    [InlineData("campaign-1")]
    [InlineData("tenant-a/session-42")]
    [InlineData("a?b#c%d e")]
    [InlineData("café ☕ 😀")]
    [InlineData("a/../b/./c")]
    [InlineData("...")]
    public void TheSourceRoundTripsEveryKeyEvenThroughSystemUri(string key)
    {
        var agent = new AgentId("marketing.writer", key);
        var source = agent.ToSource("prod");
        Assert.StartsWith("oagents://prod/marketing.writer/", source, StringComparison.Ordinal);

        Assert.True(AgentId.TryParseSource(source, out var cluster, out var parsed));
        Assert.Equal(("prod", agent), (cluster, parsed));

        // An intermediary that handles the source as a System.Uri changes nothing that matters: the key is one escaped
        // segment, so no dot segment is removed, and an escaped '/' stays escaped.
        var canonical = new Uri(source).AbsoluteUri;
        Assert.True(AgentId.TryParseSource(canonical, out _, out var throughUri));
        Assert.Equal(agent, throughUri);

        // One that unescapes the key's '/' as well still reads the same agent, since the type contains none.
        Assert.True(AgentId.TryParseSource(source.Replace("%2F", "/", StringComparison.Ordinal), out _, out var unescaped));
        Assert.Equal(agent, unescaped);
    }

    [Theory]
    [InlineData("https://example.com/writer/campaign-1")]
    [InlineData("oagents://prod/writer")]
    [InlineData("oagents://prod/writer/")]
    [InlineData("oagents://prod//campaign-1")]
    [InlineData("oagents:///writer/campaign-1")]
    [InlineData("oagents://Prod/writer/campaign-1")]
    [InlineData("oagents://prod/Writer/campaign-1")]
    [InlineData("oagents://prod/writer/campaign-1?x=1")]
    [InlineData("oagents://prod/writer/campaign-1#top")]
    [InlineData("oagents://prod/writer/%2E")]
    [InlineData("oagents://prod/writer/%ZZ")]
    [InlineData("oagents://prod/writer/a%00b")]
    [InlineData("oagents://prod/writer\n/campaign-1")]
    [InlineData("oagents://prod\n/writer/campaign-1")]
    public void ASourceThatIsntAnAgentsDoesntParse(string source) => Assert.False(AgentId.TryParseSource(source, out _, out _));

    [Fact]
    public void TheClusterIsADnsSubdomain()
    {
        var agent = new AgentId("writer", "campaign-1");
        Assert.Equal("oagents://oagents.eu-west/writer/campaign-1", agent.ToSource("oagents.eu-west"));
        foreach (var invalid in new[] { "", "Prod", "prod_1", "prod/1", "prod\n", new string('a', 64) })
        {
            Assert.Throws<ArgumentException>(() => agent.ToSource(invalid));
        }

        Assert.Throws<InvalidOperationException>(() => default(AgentId).ToSource("prod"));
    }
}
