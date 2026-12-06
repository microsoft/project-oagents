using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Oagents.Runtime;

namespace Oagents.Testing;

/// <summary>
/// Checks the JSON Schemas of event types against the revisions recorded in a directory, which the source tree keeps: a test
/// that calls <see cref="Verify"/> fails when a change to a payload would break readers of another revision, which run
/// alongside it during a rollout, or events of another, which wait in inboxes, streams and dead letters.
/// </summary>
/// <remarks>
/// <para>
/// The directory holds a folder for each event type, named after it, with a file for each revision of its schema, named after
/// the revision's digest: <c>{directory}/com.contoso.orders.placed.v1/3f2a9c1b4d5e6f70.json</c>, whose id,
/// <c>urn:oagents:schema:3f2a9c1b4d5e6f70</c>, is the <c>dataschema</c> of the events written with it. So a reader in any
/// language finds the schema of every event it reads.
/// </para>
/// <para>
/// Each event type's current schema must be compatible both ways with every revision recorded for it: the current readers
/// read the events of each, and the readers of each read the current events. A change that isn't makes a new event type,
/// the next major version, published alongside the old one while the old one's events remain (ADR-0020). A recorded revision
/// whose events can no longer remain anywhere can be deleted, which lets the schema leave it behind.
/// </para>
/// <para>
/// New revisions, of new event types or of compatible changes, are recorded when the test runs with the environment variable
/// <c>OAGENTS_RECORD_SCHEMAS=1</c>, for the change's commit to include: never in CI, which only checks.
/// </para>
/// </remarks>
public static class EventTypeSchemas
{
    /// <summary>The environment variable that records new revisions when it's <c>1</c>: <c>OAGENTS_RECORD_SCHEMAS</c>.</summary>
    public const string RecordVariable = "OAGENTS_RECORD_SCHEMAS";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Checks every event type's schema against the revisions recorded in a directory, and records new revisions if it's
    /// told to.
    /// </summary>
    /// <param name="eventTypes">
    /// The event types, such as a silo's or client's <see cref="IEventTypes"/>, or those that <c>OagentsOptions.BuildEventTypes</c>
    /// builds for the application's assemblies.
    /// </param>
    /// <param name="directory">The directory of recorded revisions, in the source tree.</param>
    /// <param name="record">
    /// Whether to record the revisions that aren't recorded yet, of new event types and of compatible changes:
    /// <see langword="null"/> to record when the environment variable <see cref="RecordVariable"/> is <c>1</c>.
    /// </param>
    /// <exception cref="EventTypeSchemaException">
    /// A schema is incompatible with a recorded revision; a revision isn't recorded, and recording is off; a recorded revision
    /// was edited; or a recorded event type isn't registered.
    /// </exception>
    public static void Verify(IEventTypes eventTypes, string directory, bool? record = null)
    {
        ArgumentNullException.ThrowIfNull(eventTypes);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var recording = record ?? Environment.GetEnvironmentVariable(RecordVariable) is "1" or "true";
        var problems = new List<string>();
        var registered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var eventType in eventTypes)
        {
            registered.Add(eventType.Name);
            VerifyOne(eventType, Path.Combine(directory, eventType.Name), recording, problems);
        }

        if (Directory.Exists(directory))
        {
            foreach (var folder in Directory.GetDirectories(directory).Order(StringComparer.Ordinal).Where(folder => !registered.Contains(Path.GetFileName(folder))))
            {
                problems.Add(
                    $"{Path.GetFileName(folder)} has recorded revisions, but isn't registered, so its events that remain, in inboxes, streams, the journal tap or dead letters, can't be read. Keep it registered until none can remain, then delete {folder}.");
            }
        }

        if (problems.Count > 0)
        {
            throw new EventTypeSchemaException(problems);
        }
    }

    private static void VerifyOne(EventTypeInfo eventType, string folder, bool recording, List<string> problems)
    {
        var digest = eventType.SchemaId[SchemaIds.Prefix.Length..];
        var revisions = Read(eventType, folder, problems);
        var incompatible = false;
        foreach (var (revision, file, schema) in revisions.Where(revision => revision.Digest != digest))
        {
            IReadOnlyList<SchemaIncompatibility> incompatibilities;
            try
            {
                incompatibilities = SchemaCompatibility.Compare(schema, eventType.Schema);
            }
            catch (FormatException exception)
            {
                problems.Add($"{eventType.Name}: its recorded revision {revision} ({file}) can't be compared with its schema: {exception.Message}");
                incompatible = true;
                continue;
            }

            if (incompatibilities.Count > 0)
            {
                incompatible = true;
                problems.Add(Describe(eventType.Name, revision, file, incompatibilities));
            }
        }

        if (incompatible || revisions.Any(revision => revision.Digest == digest))
        {
            return;
        }

        if (recording)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"{digest}.json"), TextOf(eventType.Schema));
            return;
        }

        problems.Add(revisions.Count == 0
            ? $"{eventType.Name}: its schema isn't recorded yet. Record it by running the test with {RecordVariable}=1, and commit {Path.Combine(folder, $"{digest}.json")}."
            : $"{eventType.Name}: its schema changed, compatibly with its recorded revisions, to revision {digest}. Record it by running the test with {RecordVariable}=1, and commit {Path.Combine(folder, $"{digest}.json")}: events carry its id, which readers find it by.");
    }

    // The revisions recorded for an event type, checked against their own digests, so that a revision can't be edited unseen.
    private static List<(string Digest, string File, JsonElement Schema)> Read(EventTypeInfo eventType, string folder, List<string> problems)
    {
        var revisions = new List<(string Digest, string File, JsonElement Schema)>();
        if (!Directory.Exists(folder))
        {
            return revisions;
        }

        foreach (var file in Directory.GetFiles(folder, "*.json").Order(StringComparer.Ordinal))
        {
            var digest = Path.GetFileNameWithoutExtension(file);
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                var schema = document.RootElement.Clone();
                if (schema.ValueKind != JsonValueKind.Object
                    || SchemaIds.DigestOf(schema) != digest
                    || !schema.TryGetProperty(SchemaIds.IdProperty, out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != SchemaIds.Prefix + digest
                    || !schema.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String || title.GetString() != eventType.Name)
                {
                    problems.Add(
                        $"{eventType.Name}: {file} doesn't match its digest, its id or its event type: it was changed after it was recorded. Restore it: a recorded revision is the schema that events of it were written with.");
                    continue;
                }

                revisions.Add((digest, file, schema));
            }
            catch (Exception exception) when (exception is JsonException or FormatException)
            {
                problems.Add($"{eventType.Name}: {file} isn't a recorded schema: {exception.Message}");
            }
        }

        return revisions;
    }

    private static string Describe(string eventType, string revision, string file, IReadOnlyList<SchemaIncompatibility> incompatibilities)
    {
        var text = new StringBuilder($"{eventType}: its schema changed incompatibly with its recorded revision {revision} ({file}):");
        foreach (var incompatibility in incompatibilities)
        {
            text.Append($"{Environment.NewLine}  - {incompatibility.Path}: {incompatibility.Reason}.");
        }

        text.Append(
            $"{Environment.NewLine}Publish the change as a new event type, {NextVersion(eventType)}, alongside this one while its events remain (ADR-0020), or undo it. Delete the recorded revision only once none of its events can remain anywhere.");
        return text.ToString();
    }

    private static string NextVersion(string eventType)
    {
        var dot = eventType.LastIndexOf(".v", StringComparison.Ordinal);
        return dot >= 0 && int.TryParse(eventType.AsSpan(dot + 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? $"{eventType[..dot]}.v{version + 1}"
            : $"{eventType}'s next major version";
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

/// <summary>
/// Thrown by <see cref="EventTypeSchemas.Verify"/> when event types' schemas don't match their recorded revisions: what's
/// wrong with each, and how to fix it.
/// </summary>
public sealed class EventTypeSchemaException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="EventTypeSchemaException"/> class.</summary>
    public EventTypeSchemaException()
    {
        Problems = [];
    }

    /// <summary>Initializes a new instance of the <see cref="EventTypeSchemaException"/> class with a message.</summary>
    /// <param name="message">What's wrong.</param>
    public EventTypeSchemaException(string? message)
        : base(message)
    {
        Problems = message is null ? [] : [message];
    }

    /// <summary>Initializes a new instance of the <see cref="EventTypeSchemaException"/> class with a message and a cause.</summary>
    /// <param name="message">What's wrong.</param>
    /// <param name="innerException">The exception that shows it.</param>
    public EventTypeSchemaException(string? message, Exception? innerException)
        : base(message, innerException)
    {
        Problems = message is null ? [] : [message];
    }

    internal EventTypeSchemaException(IReadOnlyList<string> problems)
        : base($"The event types' schemas don't match their recorded revisions:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Select(problem => $"- {problem}"))}")
    {
        Problems = problems;
    }

    /// <summary>Gets what's wrong, with each event type, and how to fix it.</summary>
    public IReadOnlyList<string> Problems { get; }
}
