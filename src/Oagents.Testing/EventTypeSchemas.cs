using System.Text.Json;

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
/// A request type's response has its revisions in its folder's <c>response</c> folder, which are checked alike: askers and
/// answerers that run different revisions meet during a rollout.
/// </para>
/// <para>
/// New revisions, of new event types or of compatible changes, are recorded when the test runs with the environment variable
/// <c>OAGENTS_RECORD_SCHEMAS=1</c>, for the change's commit to include: never in CI, which only checks.
/// </para>
/// </remarks>
public static class EventTypeSchemas
{
    /// <summary>The environment variable that records new revisions when it's <c>1</c>: <c>OAGENTS_RECORD_SCHEMAS</c>.</summary>
    public const string RecordVariable = RecordedSchemas.RecordVariable;

    // The folder, in an event type's, of the revisions of a request type's response.
    private const string ResponseFolder = "response";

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
    /// was edited, or a later schema generator wrote it; or a recorded event type isn't registered, or a recorded request type's
    /// response isn't a request type's any more.
    /// </exception>
    public static void Verify(IEventTypes eventTypes, string directory, bool? record = null)
    {
        ArgumentNullException.ThrowIfNull(eventTypes);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var recording = RecordedSchemas.Recording(record);
        var problems = new List<string>();
        var registered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var eventType in eventTypes)
        {
            registered.Add(eventType.Name);
            var folder = Path.Combine(directory, eventType.Name);
            VerifyOne(eventType.Name, eventType.Name, folder, eventType.Schema, eventType.SchemaId, "while its events remain", recording, problems);

            var responses = Path.Combine(folder, ResponseFolder);
            if (eventType.Response is { } response)
            {
                VerifyOne($"{eventType.Name}'s response", eventType.Name, responses, response.Schema, response.SchemaId, "while processes that ask it or answer it run", recording, problems);
            }
            else if (Directory.Exists(responses))
            {
                problems.Add(
                    $"{eventType.Name} has recorded revisions of a response, but isn't a request type: askers that run an earlier version wait for answers that no agent gives. Keep it a request type until none runs, then delete {responses}.");
            }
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

    // An event type's schema, or a request type's response's, which the event type's and readers' messages name by its label.
    private static void VerifyOne(string label, string eventType, string folder, JsonElement schema, string schemaId, string remain, bool recording, List<string> problems)
    {
        var checkedSchema = new CheckedSchema(label, folder, schema, schemaId, "events", "readers find it by its id");
        RecordedSchemas.Verify(
            checkedSchema,
            recording,
            problems,
            refuse: null,
            (revision, incompatibilities) => RecordedSchemas.Describe(
                checkedSchema,
                revision,
                incompatibilities,
                $"Publish the change as a new event type, {NextVersion(eventType)}, alongside this one {remain} (ADR-0020), or undo it. Delete the recorded revision only once nothing that it describes can remain anywhere."));
    }

    private static string NextVersion(string eventType)
    {
        var dot = eventType.LastIndexOf(".v", StringComparison.Ordinal);
        return dot >= 0 && int.TryParse(eventType.AsSpan(dot + 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? $"{eventType[..dot]}.v{version + 1}"
            : $"{eventType}'s next major version";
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
