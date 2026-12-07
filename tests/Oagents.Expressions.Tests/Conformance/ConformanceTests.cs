using Celly;

namespace Oagents.Expressions.Tests.Conformance;

/// <summary>
/// cel-spec's conformance suite (P1-10), run in the Oagents CEL environment, with the suite's protobuf messages for its
/// types instead of the schemas' (<see cref="ConformanceSuite"/>): the evaluator's libraries, functions and declarations,
/// on the pinned Celly. The suite's files for libraries that the environment doesn't have are skipped; the tests that it
/// answers otherwise, on purpose, are its deviations.
/// </summary>
public sealed class ConformanceTests
{
    /// <summary>The suite's files for CEL libraries that the Oagents environment doesn't have.</summary>
    private static readonly Dictionary<string, string> Skipped = new(StringComparer.Ordinal)
    {
        ["block_ext"] = "cel.block, cel-go's optimizer's output, isn't in the Oagents environment",
        ["encoders_ext"] = "the encoders library (base64) isn't in the Oagents environment",
        ["network_ext"] = "the network library (ip, cidr) isn't in the Oagents environment",
        ["proto2_ext"] = "the protos library (proto.getExt, proto.hasExt) isn't in the Oagents environment, whose values are JSON",
    };

    /// <summary>
    /// The tests that the Oagents environment answers otherwise, and why. The list ratchets: a test listed here that passes
    /// fails, until it's removed, so that a change of Celly or of the environment that changes an answer shows.
    /// </summary>
    private static readonly Dictionary<string, string> Deviations = new(StringComparer.Ordinal)
    {
    };

    public static IEnumerable<TheoryDataRow<string>> Tests() =>
        ConformanceSuite.Tests.Keys.Select(id => new TheoryDataRow<string>(id) { Skip = Skipped.GetValueOrDefault(id[..id.IndexOf('/', StringComparison.Ordinal)]) });

    [Fact]
    public void TheSuiteIsTheOneThatThePinnedCellyConformsTo()
    {
        // Celly reports the cel-spec commit that it passes; when an update changes it, vendor.sh vendors that commit's suite.
        Assert.Equal(CellyInfo.SpecCommit, ConformanceSuite.Commit);
        Assert.InRange(ConformanceSuite.Tests.Count, 2000, 5000);
    }

    [Fact]
    public void EveryDeviationAndSkipNamesTheSuite()
    {
        var files = ConformanceSuite.Tests.Keys.Select(id => id[..id.IndexOf('/', StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        Assert.All(Skipped.Keys, file => Assert.Contains(file, files));
        Assert.All(Deviations.Keys, id => Assert.True(ConformanceSuite.Tests.ContainsKey(id), $"{id} isn't a test of the suite"));
    }

    [Theory]
    [MemberData(nameof(Tests))]
    public void Passes(string id)
    {
        var failure = ConformanceSuite.Run(id);
        if (UnknownTimeZone(failure) is { } zone && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
        {
            // Two tests use US/Central, a link that some Linux distributions keep in a package of its own, as Ubuntu does in
            // tzdata-legacy: the answer depends on the host, not on the environment.
            Assert.Skip($"The host's time zone database doesn't have '{zone}'.");
        }

        if (Deviations.TryGetValue(id, out var why))
        {
            Assert.True(failure is not null, $"{id} passes now: remove it from the deviations, which say: {why}");
        }
        else
        {
            Assert.True(failure is null, $"{id} {failure}: {ConformanceSuite.Tests[id].Expr}");
        }
    }

    /// <summary>The time zone that an evaluation didn't know, which Celly's error names.</summary>
    private static string? UnknownTimeZone(string? failure)
    {
        const string Unknown = "unknown timezone: '";
        var start = failure?.IndexOf(Unknown, StringComparison.Ordinal) ?? -1;
        if (start < 0)
        {
            return null;
        }

        start += Unknown.Length;
        var end = failure!.IndexOf('\'', start);
        return end > start ? failure[start..end] : null;
    }
}
