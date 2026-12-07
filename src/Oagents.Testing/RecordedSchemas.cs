using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Oagents.Runtime;

namespace Oagents.Testing;

/// <summary>
/// A schema to check against the revisions recorded in its folder, and how the check's messages name it: an event type's, a
/// request type's response's, or a piece of an agent's state's.
/// </summary>
/// <param name="Label">What the messages call it, such as <c>com.contoso.orders.placed.v1</c>.</param>
/// <param name="Folder">The folder of its recorded revisions.</param>
/// <param name="Schema">Its schema document.</param>
/// <param name="SchemaId">Its schema's id.</param>
/// <param name="Data">What its revisions describe, as the compatibility check's messages name it: <c>events</c> or <c>state</c>.</param>
/// <param name="Recorded">Why a new revision is recorded, which the message that asks to record it ends with.</param>
internal sealed record CheckedSchema(string Label, string Folder, JsonElement Schema, string SchemaId, string Data, string Recorded)
{
    public string Title => Schema.GetProperty("title").GetString()!;

    public string Digest => SchemaId[SchemaIds.Prefix.Length..];
}

/// <summary>A recorded revision of a schema: its digest, its file, and its document.</summary>
internal sealed record RecordedRevision(string Digest, string File, JsonElement Schema);

/// <summary>
/// Checks schemas against the revisions recorded in the source tree, and records new ones: what <see cref="EventTypeSchemas"/>
/// and <see cref="AgentStateSchemas"/> share.
/// </summary>
internal static class RecordedSchemas
{
    /// <summary>The environment variable that records new revisions when it's <c>1</c>: <c>OAGENTS_RECORD_SCHEMAS</c>.</summary>
    public const string RecordVariable = "OAGENTS_RECORD_SCHEMAS";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Whether to record: as told, or when the environment variable <see cref="RecordVariable"/> is <c>1</c>.</summary>
    public static bool Recording(bool? record) => record ?? Environment.GetEnvironmentVariable(RecordVariable) is "1" or "true";

    /// <summary>
    /// Checks a schema against each of its recorded revisions, both ways, and records it if it isn't recorded and is
    /// compatible with them all, when recording; otherwise reports that it isn't recorded.
    /// </summary>
    /// <param name="schema">The schema.</param>
    /// <param name="recording">Whether to record.</param>
    /// <param name="problems">Where to report what's wrong.</param>
    /// <param name="refuse">Why a revision can't be compared with the schema at all, if it can't: so it's incompatible.</param>
    /// <param name="describe">Describes the incompatibilities with a revision.</param>
    public static void Verify(
        CheckedSchema schema,
        bool recording,
        List<string> problems,
        Func<RecordedRevision, string?>? refuse,
        Func<RecordedRevision, IReadOnlyList<SchemaIncompatibility>, string> describe)
    {
        var revisions = Read(schema, problems, out var blocked);
        var incompatible = blocked;
        foreach (var revision in revisions.Where(revision => revision.Digest != schema.Digest))
        {
            if (refuse?.Invoke(revision) is { } refusal)
            {
                problems.Add(refusal);
                incompatible = true;
                continue;
            }

            IReadOnlyList<SchemaIncompatibility> incompatibilities;
            try
            {
                incompatibilities = SchemaCompatibility.Compare(revision.Schema, schema.Schema, schema.Data);
            }
            catch (FormatException exception)
            {
                problems.Add($"{schema.Label}: its recorded revision {revision.Digest} ({revision.File}) can't be compared with its schema: {exception.Message}");
                incompatible = true;
                continue;
            }

            if (incompatibilities.Count > 0)
            {
                incompatible = true;
                problems.Add(describe(revision, incompatibilities));
            }
        }

        if (incompatible || revisions.Any(revision => revision.Digest == schema.Digest))
        {
            return;
        }

        var path = Path.Combine(schema.Folder, $"{schema.Digest}.json");
        if (recording)
        {
            Directory.CreateDirectory(schema.Folder);
            File.WriteAllText(path, TextOf(schema.Schema));
            return;
        }

        problems.Add(revisions.Count == 0
            ? $"{schema.Label}: its schema isn't recorded yet. Record it by running the test with {RecordVariable}=1, and commit {path}."
            : $"{schema.Label}: its schema changed, compatibly with its recorded revisions, to revision {schema.Digest}. Record it by running the test with {RecordVariable}=1, and commit {path}: {schema.Recorded}.");
    }

    /// <summary>Describes the incompatibilities with a revision, followed by what to do about them.</summary>
    public static string Describe(CheckedSchema schema, RecordedRevision revision, IReadOnlyList<SchemaIncompatibility> incompatibilities, string remedy)
    {
        var text = new StringBuilder($"{schema.Label}: its schema changed incompatibly with its recorded revision {revision.Digest} ({revision.File}):");
        foreach (var incompatibility in incompatibilities)
        {
            text.Append($"{Environment.NewLine}  - {incompatibility.Path}: {incompatibility.Reason}.");
        }

        return text.Append(Environment.NewLine).Append(remedy).ToString();
    }

    // The revisions recorded for a schema, checked against their own digests, so that a revision can't be edited unseen. One
    // that a later schema generator wrote can't be compared here, which blocks recording until it can.
    private static List<RecordedRevision> Read(CheckedSchema schema, List<string> problems, out bool blocked)
    {
        blocked = false;
        var revisions = new List<RecordedRevision>();
        if (!Directory.Exists(schema.Folder))
        {
            return revisions;
        }

        foreach (var file in Directory.GetFiles(schema.Folder, "*.json").Order(StringComparer.Ordinal))
        {
            var digest = Path.GetFileNameWithoutExtension(file);
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                var recorded = document.RootElement.Clone();
                if (recorded.ValueKind != JsonValueKind.Object
                    || SchemaIds.DigestOf(recorded) != digest
                    || !recorded.TryGetProperty(SchemaIds.IdProperty, out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != SchemaIds.Prefix + digest
                    || !recorded.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String || title.GetString() != schema.Title)
                {
                    problems.Add(
                        $"{schema.Label}: {file} doesn't match its digest, its id or its title, '{schema.Title}': it was changed after it was recorded. Restore it: a recorded revision is the schema that the data of its time was written with.");
                    continue;
                }

                // Every recorded revision is the first generator's, this one's, until a later generator brings the earlier
                // generators' documents of the current contract to compare them with.
                var generator = SchemaGenerations.Of(recorded);
                if (generator == 0)
                {
                    problems.Add($"{schema.Label}: {file} isn't a recorded schema: its {SchemaGenerations.Keyword} isn't a version of the schema generator.");
                    blocked = true;
                    continue;
                }

                if (generator > SchemaGenerations.Current)
                {
                    problems.Add(
                        $"{schema.Label}: {file} was written by a later version of Oagents' schema generator, {generator}, than this Oagents.Testing has, {SchemaGenerations.Current}, which can't compare it: upgrade Oagents.Testing.");
                    blocked = true;
                    continue;
                }

                revisions.Add(new(digest, file, recorded));
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                problems.Add($"{schema.Label}: {file} isn't a recorded schema: {exception.Message}");
            }
        }

        return revisions;
    }

    private static string TextOf(JsonElement schema)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            schema.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }
}
