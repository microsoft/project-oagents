using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Tests;

/// <summary>The reference answers of the corpus, run on every engine of their language.</summary>
public sealed class CorpusTests(ITestOutputHelper output)
{
    public static TheoryData<string> Engines => [.. AllEngines.List.Select(e => e.Id)];

    /// <summary>
    /// The cases each engine gets wrong, with why. The list ratchets: a case that starts passing fails the test until it's
    /// removed here, so a new version of a library that changes behavior shows up.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, string>> KnownFailures = new()
    {
        ["celly"] = new()
        {
            ["value.latest-revision"] = "math.greatest() of a list that isn't a literal: no such overload (UPSTREAM.md, Celly 1)",
        },
        ["powerfx"] = [],
        ["cel-net"] = [],
        ["cel-telus"] = new()
        {
            ["value.audit-summary"] = "size() returns a 32-bit integer, which string() doesn't accept",
            ["value.hashtags"] = "no strings extension: no join()",
            ["value.latest-revision"] = "no math extension: no math.greatest()",
        },
    };

    [Fact]
    public void EveryCaseHasAnAnswerOrSaysWhyNotAndExamplesForIt()
    {
        Assert.InRange(CorpusFile.All.Count, 25, 100);
        foreach (var @case in CorpusFile.All)
        {
            Assert.True(@case.Cel is not null || @case.PowerFx is not null, @case.Id);
            Assert.True((@case.Cel is not null && @case.PowerFx is not null) || @case.Note is not null, $"{@case.Id} needs a note on why a language can't express it");
            Assert.NotEmpty(@case.Examples);
        }
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void ReferenceAnswersPassTheirExamples(string engineId)
    {
        var engine = AllEngines.ById(engineId);
        var failures = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var ran = 0;
        foreach (var @case in CorpusFile.All)
        {
            if (@case.In(engine.Language) is not { } expression)
            {
                continue;
            }

            ran++;
            var result = CaseRunner.Run(engine, @case, expression);
            if (!result.Passed)
            {
                failures[@case.Id] = result.Detail!;
            }
        }

        output.WriteLine($"{engine.Package}: {ran - failures.Count} of {ran} cases pass.");
        foreach (var (id, detail) in failures)
        {
            output.WriteLine($"  {id}: {detail}");
        }

        Assert.Equal(KnownFailures[engineId].Keys.Order(StringComparer.Ordinal), failures.Keys);
    }
}
