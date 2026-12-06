using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Testing;

/// <summary>
/// A copy of every journal in a test cluster's store, as the store holds it: each journal's content and its metadata, in one
/// journal format, and the agents' time when it was copied. Save one in the source tree, and recover it in a later build's
/// test cluster, to check that the build recovers the journals that an earlier one wrote, with the work they left pending.
/// </summary>
/// <remarks>
/// <para>
/// Copy a cluster's journals with <see cref="RecordedJournals.CopyAsync"/>, best once its silos have stopped, as a deployment
/// stops them, and recover them in another cluster with <see cref="OagentsTestClusterBuilder.RecoverJournals"/>.
/// </para>
/// <para>
/// <see cref="Save"/> writes a directory: <c>journals.json</c>, which lists the journals with their format, the time, and each
/// journal's metadata and file; and a file for each journal's content, named by its id and a digest of it, since a file system
/// can ignore case and limit names' lengths: <c>.jsonl</c> for the JSON journal, whose lines a reviewer can read, and <c>.bin</c>
/// for others. Keep the files as they are, without converting their line endings.
/// </para>
/// </remarks>
public sealed class JournalSet
{
    /// <summary>The name of the file that lists a saved set's journals.</summary>
    public const string ListFileName = "journals.json";

    private static readonly JsonSerializerOptions ListOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Creates a set of journals.</summary>
    /// <param name="format">The journal format that every journal with content was written in, such as <c>json</c>.</param>
    /// <param name="time">The agents' time when the journals were copied, if the cluster ran on a fake clock.</param>
    /// <param name="journals">The journals.</param>
    /// <exception cref="ArgumentException"><paramref name="format"/> is empty, or two journals have one id.</exception>
    public JournalSet(string format, DateTimeOffset? time, IEnumerable<JournalCopy> journals)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentNullException.ThrowIfNull(journals);
        Format = format;
        Time = time;
        Journals = [.. journals.OrderBy(journal => journal.Id.Value, StringComparer.Ordinal)];
        if (Journals.GroupBy(journal => journal.Id).FirstOrDefault(group => group.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"The set has journal '{twice.Key}' more than once.", nameof(journals));
        }
    }

    /// <summary>Gets the journal format that every journal with content was written in, such as <c>json</c>.</summary>
    public string Format { get; }

    /// <summary>Gets the agents' time when the journals were copied, if the cluster ran on a fake clock.</summary>
    public DateTimeOffset? Time { get; }

    /// <summary>Gets the journals, ordered by their ids.</summary>
    public IReadOnlyList<JournalCopy> Journals { get; }

    /// <summary>Reads a set that <see cref="Save"/> wrote.</summary>
    /// <param name="directory">The set's directory.</param>
    /// <returns>The set.</returns>
    /// <exception cref="FileNotFoundException">The directory has no <see cref="ListFileName"/>, or a journal's file is missing.</exception>
    /// <exception cref="InvalidDataException">The list isn't one that <see cref="Save"/> writes.</exception>
    public static JournalSet Load(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var list = Path.Combine(directory, ListFileName);
        if (!File.Exists(list))
        {
            throw new FileNotFoundException($"'{directory}' isn't a set of journals: it has no {ListFileName}.", list);
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(list));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{list} isn't JSON: {exception.Message}", exception);
        }

        if (root?["format"]?.GetValueKind() is not JsonValueKind.String || root["journals"] is not JsonArray journals)
        {
            throw new InvalidDataException($"{list} doesn't list a set of journals: it needs a format and its journals.");
        }

        var format = root["format"]!.GetValue<string>();
        var time = root["time"] is JsonValue value ? DateTimeOffset.Parse(value.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) : (DateTimeOffset?)null;
        var copies = new List<JournalCopy>();
        foreach (var journal in journals)
        {
            if (journal?["id"]?.GetValueKind() is not JsonValueKind.String || journal["file"]?.GetValueKind() is not JsonValueKind.String)
            {
                throw new InvalidDataException($"{list} lists a journal without its id or its file.");
            }

            var id = new JournalId(journal["id"]!.GetValue<string>());
            var properties = (journal["properties"] as JsonObject)?.ToDictionary(property => property.Key, property => property.Value!.GetValue<string>(), StringComparer.Ordinal)
                ?? [];
            var file = Path.Combine(directory, Path.GetFileName(journal["file"]!.GetValue<string>()));
            if (!File.Exists(file))
            {
                throw new FileNotFoundException($"{list} lists journal '{id}', whose content isn't in '{directory}'.", file);
            }

            copies.Add(new JournalCopy(id, properties, File.ReadAllBytes(file)));
        }

        return new JournalSet(format, time, copies);
    }

    /// <summary>Writes the set to a directory, which it creates if needed: its list, and a file for each journal's content.</summary>
    /// <param name="directory">The directory, which must hold no other set.</param>
    /// <exception cref="IOException">The directory already holds a set.</exception>
    public void Save(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (File.Exists(Path.Combine(directory, ListFileName)))
        {
            throw new IOException($"'{directory}' already holds a set of journals: save each set in a directory of its own.");
        }

        Directory.CreateDirectory(directory);
        var journals = new JsonArray();
        foreach (var journal in Journals)
        {
            var properties = new JsonObject();
            foreach (var (name, value) in journal.Properties.OrderBy(property => property.Key, StringComparer.Ordinal))
            {
                properties[name] = value;
            }

            var file = FileName(journal.Id, Format);
            journals.Add(new JsonObject { ["id"] = journal.Id.Value, ["file"] = file, ["properties"] = properties });
            File.WriteAllBytes(Path.Combine(directory, file), journal.Content.ToArray());
        }

        var root = new JsonObject { ["format"] = Format };
        if (Time is { } time)
        {
            root["time"] = time.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        }

        root["journals"] = journals;
        File.WriteAllText(Path.Combine(directory, ListFileName), root.ToJsonString(ListOptions) + "\n");
    }

    // A journal's file: its id, escaped as a URI's data, and at most 80 characters of it, so that a reader can tell it; and 8
    // hexadecimal digits of the SHA-256 of the id, which tell apart ids that differ in case or in what's cut off.
    private static string FileName(JournalId id, string format)
    {
        var escaped = Uri.EscapeDataString(id.Value);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id.Value)))[..8];
        return $"{escaped[..Math.Min(escaped.Length, 80)]}.{digest}{(format == JsonLinesJournalFormat.JournalFormatKey ? ".jsonl" : ".bin")}";
    }
}

/// <summary>A journal in a <see cref="JournalSet"/>: its id, its metadata's properties, and its content, as the store holds it.</summary>
/// <param name="Id">The journal's id, such as <c>oagents.agent.billing/b-1</c>.</param>
/// <param name="Properties">The properties of the journal's metadata, such as the due times of a Durable Jobs shard.</param>
/// <param name="Content">The journal's content: the bytes that the store gives the journal's next reader.</param>
/// <remarks>Two copies are equal when their ids, properties and content's bytes are.</remarks>
public sealed record JournalCopy(JournalId Id, IReadOnlyDictionary<string, string> Properties, ReadOnlyMemory<byte> Content)
{
    /// <inheritdoc/>
    public bool Equals(JournalCopy? other) =>
        other is not null
        && Id.Equals(other.Id)
        && Content.Span.SequenceEqual(other.Content.Span)
        && Properties.Count == other.Properties.Count
        && Properties.All(property => other.Properties.TryGetValue(property.Key, out var value) && value == property.Value);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Id, Content.Length, Properties.Count);
}
