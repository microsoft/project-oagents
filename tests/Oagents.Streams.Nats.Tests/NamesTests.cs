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

    [Theory]
    [InlineData("nats://nats:p4ss@localhost:4222", "nats://***@localhost:4222")]
    [InlineData("nats://t0ken@localhost:4222", "nats://***@localhost:4222")]
    [InlineData("nats://a:1@one:4222,nats://b:2@two:4222", "nats://***@one:4222,nats://***@two:4222")]
    [InlineData("tls://u:p%40ss@nats.messaging:4222/", "tls://***@nats.messaging:4222/")]
    [InlineData("nats://localhost:4222", "nats://localhost:4222")]
    [InlineData("localhost:4222", "localhost:4222")]
    public void ANatsUrlInAMessageLeavesOutItsCredentials(string url, string redacted) => Assert.Equal(redacted, NatsStreams.Redact(url));
}
