using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        await WarehouseScenario.FinishAndCheckAsync(cluster, journals.Of(variant), CancellationToken);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("json-snapshots")]
    public async Task ThisBuildRecoversTheJournalsThatALaterReleaseWrites(string variant)
    {
        var later = LaterRelease.Of(journals.Of(variant));
        await using var cluster = await WarehouseScenario.StartAsync("json", JournalRecordings.SnapshotsOf(variant), later, CancellationToken);
        await WarehouseScenario.FinishAndCheckAsync(cluster, later, CancellationToken);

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
    public async Task ASchedulesOccurrencesThatThisBuildCantWorkOutWaitWhileItsOthersGoOn()
    {
        // The clock's stocktake, in a time zone that no process knows, as a later release's time zone might be.
        var unknown = new JournalSet(journals.Of("json").Format, journals.Of("json").Time, journals.Of("json").Journals.Select(journal => journal.Id.Value == "oagents.agent.clock/c-1"
            ? journal with { Content = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(journal.Content.Span).Replace("\"Cron\":\"*/30 * * * * *\"", "\"Cron\":\"*/30 * * * * *\",\"TimeZone\":\"Mars/Olympus_Mons\"", StringComparison.Ordinal)) }
            : journal));
        await using var cluster = await WarehouseScenario.StartAsync("json", snapshots: false, unknown, CancellationToken);
        var clock = cluster.Client.GetGrain<IWarehouseProbe>(cluster.Resolver.GetGrainId(new AgentId("clock", "c-1")));
        var waiting = Assert.Single(await clock.GetStateAsync(), line => line.StartsWith("schedule stocktake ", StringComparison.Ordinal));

        // An hour on, the restock has triggered, and the stocktake still waits, trying again a minute at a time, and no more
        // often.
        await cluster.Test.AdvanceTimeAsync(TimeSpan.FromHours(1), CancellationToken);
        await Eventually.ReadAsync(() => clock.GetStateAsync(), state => state.Any(line => line.StartsWith("restock ", StringComparison.Ordinal)), cancellationToken: CancellationToken);
        for (var retry = 0; retry < 2; retry++)
        {
            await cluster.Test.AdvanceTimeAsync(TimeSpan.FromSeconds(61), CancellationToken);
            await cluster.SettleAsync(CancellationToken);
        }

        var state = await clock.GetStateAsync();
        Assert.Single(state, line => line.StartsWith("stocktake ", StringComparison.Ordinal));
        Assert.Equal(waiting, Assert.Single(state, line => line.StartsWith("schedule stocktake ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AWakeUpThatTheInboxDeadLetteredIsSentAgainAsItsAgentActivates()
    {
        // The clock's wake-ups, dead-lettered as an inbox does messages whose attempts activations interrupted for six hours.
        var json = journals.Of("json");
        var deadLettered = new JournalSet(json.Format, json.Time, json.Journals.Select(journal => journal.Id.Value == "oagents.agent.clock/c-1" ? WithItsWakeUpsDeadLettered(journal) : journal));
        await using var cluster = await WarehouseScenario.StartAsync("json", snapshots: false, deadLettered, CancellationToken);

        // Its schedules go on as if they hadn't been.
        await WarehouseScenario.FinishAndCheckAsync(cluster, deadLettered, CancellationToken);
        Assert.Contains(
            await cluster.Test.DeadLetters.GetAsync(new AgentId("clock", "c-1"), CancellationToken),
            letter => letter.Reason == "The activation stopped without recording the outcome of an attempt.");
    }

    // The journal, with lines that dead-letter the wake-ups that its inbox holds, which it accepted and hasn't completed: the
    // census's, which the clock sent as it activated, before its handler set the stocktake, and the stocktake's next. With
    // neither, only the one that the clock sends again as it activates wakes it.
    private static JournalCopy WithItsWakeUpsDeadLettered(JournalCopy journal)
    {
        var lines = JournalShapes.Lines(journal);
        var entries = lines.Select(line => JsonNode.Parse(line)!.AsArray()).ToList();
        var inbox = entries
            .Select(entry => entry[1]!.AsArray())
            .First(change => change[0]!.GetValue<string>() == "set" && change[1]!.GetValueKind() == JsonValueKind.String && change[1]!.GetValue<string>() == "orleans.messaging.inbox")[2]!
            .GetValue<int>();
        var records = entries.Where(entry => entry[0]!.GetValue<int>() == inbox).Select(entry => entry[1]![1]!.AsObject()).ToList();
        var completed = records.Where(record => (string?)record["kind"] == "complete").Select(record => (string?)record["MessageId"]).ToHashSet();
        var wakeUps = records
            .Where(record => (string?)record["kind"] == "accept" && (string?)record["Message"]!["Envelope"]!["Subject"] == "oagents-schedule" && !completed.Contains((string?)record["Message"]!["Envelope"]!["MessageId"]))
            .ToList();
        Assert.Equal(2, wakeUps.Count);
        var deadLetters = wakeUps.Select(wakeUp =>
        {
            var message = wakeUp["Message"]!;
            return new JsonArray(
                inbox,
                new JsonArray(
                    "set",
                    new JsonObject
                    {
                        ["kind"] = "complete",
                        ["MessageId"] = message["Envelope"]!["MessageId"]!.DeepClone(),
                        ["SentAt"] = message["SentAt"]!.DeepClone(),
                        ["DeadLetter"] = new JsonObject
                        {
                            ["Message"] = message.DeepClone(),
                            ["DeadLetteredAt"] = message["SentAt"]!.DeepClone(),
                            ["Reason"] = "The activation stopped without recording the outcome of an attempt.",
                            ["AttemptCount"] = 12,
                        },
                        ["Rejection"] = null,
                    })).ToJsonString() + "\n";
        });
        return journal with { Content = Encoding.UTF8.GetBytes(string.Concat([.. lines.Select(line => line + "\n"), .. deadLetters])) };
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
        await WarehouseScenario.FinishAndCheckAsync(cluster, journals, CancellationToken);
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
