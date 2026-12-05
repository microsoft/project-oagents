namespace Oagents.Streams.Nats.Tests;

/// <summary>A cluster's streams have names that no other cluster's streams have, whatever the clusters are named.</summary>
public sealed class NamesTests
{
    [Theory]
    [InlineData("prod", "prod.quarantine")]
    [InlineData("prod", "prod.tap")]
    [InlineData("contoso.eu-west", "contoso.eu-west.tap")]
    [InlineData("contoso.eu-west", "contoso.eu-west.quarantine")]
    public void NoClustersStreamsShareANameWithAnothers(string cluster, string other)
    {
        var names = NatsStreamNames.For(cluster);
        var others = NatsStreamNames.For(other);

        Assert.Empty(((string[])[names.Stream, names.QuarantineStream, names.TapStream]).Intersect([others.Stream, others.QuarantineStream, others.TapStream]));
    }

    [Fact]
    public void EphemeralTopicsAreCoreSubjectsThatNoStreamHasAndAPrefixIsAWildcard()
    {
        var names = NatsStreamNames.For("contoso.eu-west");

        Assert.Equal("oagents.contoso_eu-west.ephemeral.com.contoso.runs.progressed.v1", names.EphemeralSubjectOf("com.contoso.runs.progressed.v1"));
        Assert.Equal(names.EphemeralSubjectOf("com.contoso.runs.progressed.v1"), names.EphemeralSubjectsOf("com.contoso.runs.progressed.v1"));
        Assert.Equal("oagents.contoso_eu-west.ephemeral.com.contoso.>", names.EphemeralSubjectsOf("com.contoso."));
        Assert.All(
            (string[])[names.SubjectPrefix, names.QuarantinePrefix, names.TapPrefix],
            prefix => Assert.False(names.EphemeralPrefix.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(names.EphemeralPrefix, StringComparison.Ordinal)));
    }
}
