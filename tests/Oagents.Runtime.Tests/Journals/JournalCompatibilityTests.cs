using Oagents.Testing;

namespace Oagents.Runtime.Tests.Journals;

/// <summary>
/// Journals that this build must recover, with the work they left pending in every piece of state that Oagents journals: in
/// both of Orleans' journal formats, and snapshotted after every write or not. Those it writes itself, as a deployment stops
/// it; those that a later release writes, which a rollback leaves it; and, in <see cref="RecordedJournalTests"/>, those that
/// earlier builds wrote.
/// </summary>
public sealed class JournalCompatibilityTests(ThisBuildsJournals journals) : IClassFixture<ThisBuildsJournals>
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public static TheoryData<string> Variants => new(JournalRecordings.Variants);

    [Theory]
    [MemberData(nameof(Variants))]
    public async Task ThisBuildRecoversTheJournalsItWrites(string variant)
    {
        await using var cluster = await WarehouseScenario.StartAsync(JournalRecordings.FormatOf(variant), JournalRecordings.SnapshotsOf(variant), journals.Of(variant), CancellationToken);
        await WarehouseScenario.FinishAndCheckAsync(cluster, CancellationToken);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("json-snapshots")]
    public async Task ThisBuildRecoversTheJournalsThatALaterReleaseWrites(string variant)
    {
        var later = LaterRelease.Of(journals.Of(variant));
        await using var cluster = await WarehouseScenario.StartAsync("json", JournalRecordings.SnapshotsOf(variant), later, CancellationToken);
        await WarehouseScenario.FinishAndCheckAsync(cluster, CancellationToken);

        // The events keep what this build doesn't read, as the journal stores them.
        var poisoned = Assert.Single(await cluster.Test.DeadLetters.GetAsync(new AgentId("picker", "k-1"), CancellationToken));
        Assert.Equal("kept", poisoned.Event?.Extensions[LaterRelease.Attribute]);

        // So do the recovered journals the state that this build doesn't know, through the snapshots that it takes: those after
        // the first, which is what the journal recovered. With a snapshot after every append, the agents that finish work take
        // some.
        var recovered = later.Journals.Where(journal => journal.Id.Value.StartsWith("oagents.", StringComparison.Ordinal)).Select(journal => journal.Id).ToHashSet();
        var snapshotted = cluster.Journals.All.Where(journal => recovered.Contains(journal.Id) && journal.Snapshots.Count > 1).ToList();
        if (JournalRecordings.SnapshotsOf(variant))
        {
            Assert.NotEmpty(snapshotted);
        }

        Assert.All(snapshotted, journal => Assert.Contains(LaterRelease.StateValue, journal.Snapshots[^1], StringComparison.Ordinal));
    }

    [Fact]
    public void TheJournalsThatThisBuildWritesAreRecorded()
    {
        var shape = JournalShapes.DigestOf(JournalShapes.Of(journals.Of("json")));
        var recording = JournalRecordings.Recordings.FirstOrDefault(name => name.EndsWith($"-{shape}", StringComparison.Ordinal));
        if (recording is null && Environment.GetEnvironmentVariable(JournalRecordings.RecordVariable) == "1")
        {
            recording = $"{DateTime.UtcNow:yyyy-MM-dd}-{shape}";
            foreach (var variant in JournalRecordings.Variants)
            {
                journals.Of(variant).Save(Path.Combine(JournalRecordings.Directory, recording, variant));
            }
        }

        Assert.True(
            recording is not null,
            $"This build writes journals of a shape, {shape}, that no recording in {JournalRecordings.Directory} has: what Oagents or Orleans journals changed. "
            + $"Record them with {JournalRecordings.RecordVariable}=1, so that later builds must recover them too, and commit the recording.");
    }
}

/// <summary>Journals that earlier builds recorded, in every variant, which this build must recover.</summary>
public sealed class RecordedJournalTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Recorded =>
        new(JournalRecordings.Recordings.SelectMany(recording => JournalRecordings.Variants.Select(variant => (recording, variant))));

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Recorded))]
    public async Task ThisBuildRecoversTheJournalsThatAnEarlierBuildWrote(string recording, string variant)
    {
        var journals = JournalSet.Load(Path.Combine(JournalRecordings.Directory, recording, variant));
        Assert.Equal(JournalRecordings.FormatOf(variant), journals.Format);

        await using var cluster = await WarehouseScenario.StartAsync(journals.Format, JournalRecordings.SnapshotsOf(variant), journals, CancellationToken);
        await WarehouseScenario.FinishAndCheckAsync(cluster, CancellationToken);
    }
}

/// <summary>The journals that this build writes in the warehouse's scenario, in every variant, recorded once for the tests.</summary>
public sealed class ThisBuildsJournals : IAsyncLifetime
{
    private readonly Dictionary<string, JournalSet> _variants = new(StringComparer.Ordinal);

    public JournalSet Of(string variant) => _variants[variant];

    public async ValueTask InitializeAsync()
    {
        foreach (var variant in JournalRecordings.Variants)
        {
            _variants[variant] = await RecordAsync(JournalRecordings.FormatOf(variant), JournalRecordings.SnapshotsOf(variant), TestContext.Current.CancellationToken);
        }
    }

    public ValueTask DisposeAsync() => default;

    // Runs the warehouse until it has work pending, stops it, as a deployment does, and copies its journals.
    private static async Task<JournalSet> RecordAsync(string format, bool snapshots, CancellationToken cancellationToken)
    {
        var cluster = await WarehouseScenario.StartAsync(format, snapshots, recover: null, cancellationToken);
        IDisposable? withheld = null;
        try
        {
            withheld = await WarehouseScenario.LeaveWorkPendingAsync(cluster, cancellationToken);
        }
        finally
        {
            await cluster.DisposeAsync();
            withheld?.Dispose();
        }

        return await cluster.Journals.CopyAsync(cancellationToken);
    }
}
