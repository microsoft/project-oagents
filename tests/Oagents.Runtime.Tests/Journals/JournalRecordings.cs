using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Oagents.Testing;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Journals;

/// <summary>
/// The warehouse's journals that earlier builds recorded, in <c>Journals/Recorded/{recording}/{variant}</c>: each recording
/// has the scenario's journals in four variants, both of Orleans' journal formats, with a snapshot after every write or not.
/// </summary>
internal static class JournalRecordings
{
    /// <summary>The environment variable that records this build's journals when it's <c>1</c>: <c>OAGENTS_RECORD_JOURNALS</c>.</summary>
    public const string RecordVariable = "OAGENTS_RECORD_JOURNALS";

    /// <summary>The variants of each recording: the journal format, and <c>-snapshots</c> if the store took one after every write.</summary>
    public static readonly string[] Variants = ["json", "json-snapshots", "orleans-binary", "orleans-binary-snapshots"];

    /// <summary>Gets the folder of the recordings, in the source tree.</summary>
    public static string Directory => Path.Combine(ProjectDirectory(), "Journals", "Recorded");

    /// <summary>Gets the folder of the recorded schemas of the state that the journals hold, in the source tree.</summary>
    public static string Schemas => Path.Combine(ProjectDirectory(), "Journals", "Schemas");

    /// <summary>Gets the recordings' names, oldest first: <c>{date}-{shape}</c>.</summary>
    public static IReadOnlyList<string> Recordings =>
        System.IO.Directory.Exists(Directory)
            ? [.. System.IO.Directory.GetDirectories(Directory).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)]
            : [];

    /// <summary>Gets a variant's journal format.</summary>
    public static string FormatOf(string variant) => variant.Replace("-snapshots", string.Empty, StringComparison.Ordinal);

    /// <summary>Gets whether a variant's store took a snapshot after every write.</summary>
    public static bool SnapshotsOf(string variant) => variant.EndsWith("-snapshots", StringComparison.Ordinal);

    // The test project's folder, above its output folder, which CI's builds don't move.
    private static string ProjectDirectory()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Oagents.Runtime.Tests.csproj")))
            {
                return folder.FullName;
            }
        }

        throw new DirectoryNotFoundException("The runtime's test project isn't above the test's output folder.");
    }
}

/// <summary>
/// The shape of JSON journals: what each journal kind's states hold, and how, without their values. Two builds write the
/// scenario's journals alike when their shapes are, so a build whose shape no recording has writes something new, which
/// later builds must recover too: it's recorded. The shape comes from the journals without snapshots, which keep every
/// write: what a snapshot holds depends on when the store took it.
/// </summary>
internal static class JournalShapes
{
    /// <summary>Gets the shape's lines: for each kind of journal, state and command, the structure of what it writes.</summary>
    /// <remarks>
    /// A journal's kind is its id without its last segment, such as <c>oagents.agent.warehouse</c>. A value's structure keeps
    /// its objects' property names, the kinds of its values, the values of discriminators (<c>kind</c> and <c>Kind</c>), and
    /// the attributes of the events in its payloads, which are CloudEvents in protobuf; it keeps no other value, and an
    /// array's elements as the set of their structures.
    /// </remarks>
    public static IEnumerable<string> Of(JournalSet journals) =>
        journals.Journals
            .Where(journal => !journal.Content.IsEmpty)
            .SelectMany(journal => Entries(journal).Select(entry => $"{KindOf(journal.Id)} {entry.State} {Command(entry.Change)}"))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

    /// <summary>Gets a shape's digest: 8 hexadecimal digits of the SHA-256 of its lines.</summary>
    public static string DigestOf(IEnumerable<string> lines) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines.Order(StringComparer.Ordinal)))))[..8];

    /// <summary>
    /// Gets a JSON journal's entries: each with the number of its state, and its name, which the journal's directory, state 0,
    /// gives.
    /// </summary>
    public static IEnumerable<(int Number, string State, JsonArray Change)> Entries(JournalCopy journal)
    {
        var names = new Dictionary<int, string> { [0] = "directory" };
        foreach (var line in Lines(journal))
        {
            var entry = JsonNode.Parse(line)!.AsArray();
            var state = entry[0]!.GetValue<int>();
            var change = entry[1]!.AsArray();
            if (state == 0)
            {
                Name(names, change);
            }

            yield return (state, names.GetValueOrDefault(state, $"#{state}"), change);
        }
    }

    /// <summary>Gets a JSON journal's lines.</summary>
    public static string[] Lines(JournalCopy journal) =>
        Encoding.UTF8.GetString(journal.Content.Span).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string KindOf(JournalId id) => id.Value[..id.Value.LastIndexOf('/')];

    // The directory names a state with ["set", name, id], or all of them with ["snapshot", [[name, id], ...]].
    private static void Name(Dictionary<int, string> names, JsonArray change)
    {
        switch (change[0]!.GetValue<string>())
        {
            case "set":
                names[change[2]!.GetValue<int>()] = change[1]!.GetValue<string>();
                break;
            case "snapshot":
                foreach (var pair in change[1]!.AsArray())
                {
                    names[pair![1]!.GetValue<int>()] = pair[0]!.GetValue<string>();
                }

                break;
        }
    }

    private static string Command(JsonArray change) =>
        $"{change[0]!.GetValue<string>()}({string.Join(", ", change.Skip(1).Select(argument => Structure(argument, property: null)))})";

    private static string Structure(JsonNode? node, string? property) => node switch
    {
        null => "null",
        JsonObject value => $"{{{string.Join(",", value.OrderBy(member => member.Key, StringComparer.Ordinal).Select(member => $"{member.Key}:{Structure(member.Value, member.Key)}"))}}}",
        JsonArray value => $"[{string.Join("|", value.Select(element => Structure(element, property)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}]",
        _ => node.GetValueKind() switch
        {
            _ when property is "kind" or "Kind" => node.ToJsonString(),
            JsonValueKind.String when property == "Payload" && EventOf(node.GetValue<string>()) is { } attributes => $"event{{{attributes}}}",
            JsonValueKind.String => "s",
            JsonValueKind.Number => "n",
            _ => "b",
        },
    };

    // The attributes of an event in a payload, which is a CloudEvent in protobuf, as the JSON format writes their names.
    private static string? EventOf(string payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        try
        {
            var @event = AgentEventProtobufFormat.Deserialize(Convert.FromBase64String(payload));
            using var json = JsonDocument.Parse(AgentEventJsonFormat.Serialize(@event));
            return string.Join(",", json.RootElement.EnumerateObject().Select(attribute => attribute.Name).Order(StringComparer.Ordinal));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
