using System.Text.Json;
using Oagents.Runtime;

namespace Oagents.Testing;

/// <summary>
/// Checks the JSON Schemas of agents' state against the revisions recorded in a directory, which the source tree keeps: a
/// test that calls <see cref="Verify"/> fails when a change to a type that a piece of state holds would break the journals
/// that hold it, which the next release recovers, or this release's, which a rollback leaves to the one before.
/// </summary>
/// <remarks>
/// <para>
/// The directory holds a folder for each agent type, with a folder for each piece of its state, named after it, and a file
/// for each revision of its schema, named after the revision's digest:
/// <c>{directory}/billing/invoices/3f2a9c1b4d5e6f70.json</c>. Each name is escaped as a URI's component is, such as
/// <c>open%20orders</c> for <c>open orders</c>.
/// </para>
/// <para>
/// Each piece of state's schema must be compatible both ways with every revision recorded for it: this release reads the
/// journals that each wrote, and each reads the journals that this release writes, after a rollback. A change that isn't
/// needs a migration: the state, as it was, keeps its name, and the agent class migrates it to a new name, with the next
/// <see cref="Agent.StateVersion"/>, whose schema is recorded anew. Its kind, such as a list or a set, never changes. A
/// recorded revision of a piece of state that no agent declares any more is reported: a release that doesn't declare it
/// removes it from the journals that hold it, unmigrated, so delete its folder only once no journal holds it.
/// </para>
/// <para>
/// New revisions, of new pieces of state and of compatible changes, are recorded when the test runs with the environment
/// variable <c>OAGENTS_RECORD_SCHEMAS=1</c>, for the change's commit to include: never in CI, which only checks.
/// </para>
/// </remarks>
public static class AgentStateSchemas
{
    /// <summary>The environment variable that records new revisions when it's <c>1</c>: <c>OAGENTS_RECORD_SCHEMAS</c>.</summary>
    public const string RecordVariable = RecordedSchemas.RecordVariable;

    /// <summary>
    /// Checks the schema of each piece of agents' state against the revisions recorded in a directory, and records new
    /// revisions if it's told to.
    /// </summary>
    /// <param name="states">
    /// The pieces of state, such as a silo's <see cref="IAgentStates"/>, which has the state of every agent type that it
    /// registers: those whose revisions the directory records.
    /// </param>
    /// <param name="directory">The directory of recorded revisions, in the source tree.</param>
    /// <param name="record">
    /// Whether to record the revisions that aren't recorded yet, of new pieces of state and of compatible changes:
    /// <see langword="null"/> to record when the environment variable <see cref="RecordVariable"/> is <c>1</c>.
    /// </param>
    /// <exception cref="AgentStateSchemaException">
    /// A schema is incompatible with a recorded revision, or a piece of state's kind changed; a revision isn't recorded, and
    /// recording is off; a recorded revision was edited, or a later schema generator wrote it; a schema can't be generated;
    /// two names of an agent type's differ only in case; or a recorded piece of state isn't declared any more.
    /// </exception>
    public static void Verify(IEnumerable<AgentStateInfo> states, string directory, bool? record = null)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var recording = RecordedSchemas.Recording(record);
        var problems = new List<string>();
        var declared = new HashSet<(string AgentType, string Folder)>();
        foreach (var agentType in states.GroupBy(state => state.AgentType, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            // Many file systems ignore case, where two such names' revisions would share a folder.
            foreach (var names in agentType.GroupBy(state => FolderOf(state.Name), StringComparer.OrdinalIgnoreCase).Where(names => names.Count() > 1))
            {
                problems.Add(
                    $"Agent type '{agentType.Key}' has state whose names differ only in case, {string.Join(", ", names.Select(state => $"'{state.Name}'").Order(StringComparer.Ordinal))}, whose recorded revisions can't have folders of their own where file names ignore case, as on Windows and macOS. Name one otherwise, with a migration.");
            }

            foreach (var state in agentType.OrderBy(state => state.Name, StringComparer.Ordinal))
            {
                var folder = FolderOf(state.Name);
                declared.Add((state.AgentType, folder));
                VerifyOne(state, Path.Combine(directory, state.AgentType, folder), recording, problems);
            }
        }

        if (Directory.Exists(directory))
        {
            foreach (var agentType in Directory.GetDirectories(directory).Order(StringComparer.Ordinal))
            {
                foreach (var folder in Directory.GetDirectories(agentType).Order(StringComparer.Ordinal).Where(folder => !declared.Contains((Path.GetFileName(agentType), Path.GetFileName(folder)))))
                {
                    problems.Add(
                        $"{LabelOf(Path.GetFileName(agentType), Uri.UnescapeDataString(Path.GetFileName(folder)))} has recorded revisions, but no agent class declares it: a release that doesn't declare it removes it from the journals that hold it, unmigrated, once their retirement grace period has passed. Keep declaring it, with the migration from it, while journals may hold it, then delete {folder}.");
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new AgentStateSchemaException(problems);
        }
    }

    private static void VerifyOne(AgentStateInfo state, string folder, bool recording, List<string> problems)
    {
        var label = LabelOf(state.AgentType, state.Name);
        JsonElement schema;
        string schemaId;
        try
        {
            schema = state.Schema;
            schemaId = state.SchemaId;
        }
        catch (InvalidOperationException exception)
        {
            problems.Add(exception.Message);
            return;
        }

        var kind = StateKinds.Name(state.Kind);
        var checkedSchema = new CheckedSchema(label, folder, schema, schemaId, "state", "later changes are checked against it too");
        RecordedSchemas.Verify(
            checkedSchema,
            recording,
            problems,
            revision => KindOf(revision.Schema) is var recorded && recorded == kind
                ? null
                : $"{label}: its kind changed since its recorded revision {revision.Digest} ({revision.File}), from {Describe(recorded)} to {Describe(kind)}: a journal can't read one kind of state as another. Keep the {recorded ?? "state"} under its name, and migrate it to a new name with the next StateVersion, or undo the change.",
            (revision, incompatibilities) => RecordedSchemas.Describe(
                checkedSchema,
                revision,
                incompatibilities,
                "So the journals that hold it, as the recorded revision describes it, can't be read as this one, nor this one's by a release of the recorded revision, after a rollback. Keep the state as it was under its name, and migrate it to a new name with the next StateVersion, or undo the change. Delete the recorded revision only once no journal can hold the state as it describes it."));

        static string Describe(string? kind) => kind is null ? "an unknown kind" : kind[0] is 'a' or 'e' or 'i' or 'o' or 'u' ? $"an {kind}" : $"a {kind}";
    }

    private static string? KindOf(JsonElement schema) =>
        schema.TryGetProperty(StateKinds.Keyword, out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;

    private static string LabelOf(string agentType, string name) => $"State '{name}' of agent type '{agentType}'";

    private static string FolderOf(string name) => Uri.EscapeDataString(name);
}

/// <summary>
/// Thrown by <see cref="AgentStateSchemas.Verify"/> when the schemas of agents' state don't match their recorded revisions:
/// what's wrong with each piece of state, and how to fix it.
/// </summary>
public sealed class AgentStateSchemaException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="AgentStateSchemaException"/> class.</summary>
    public AgentStateSchemaException()
    {
        Problems = [];
    }

    /// <summary>Initializes a new instance of the <see cref="AgentStateSchemaException"/> class with a message.</summary>
    /// <param name="message">What's wrong.</param>
    public AgentStateSchemaException(string? message)
        : base(message)
    {
        Problems = message is null ? [] : [message];
    }

    /// <summary>Initializes a new instance of the <see cref="AgentStateSchemaException"/> class with a message and a cause.</summary>
    /// <param name="message">What's wrong.</param>
    /// <param name="innerException">The exception that shows it.</param>
    public AgentStateSchemaException(string? message, Exception? innerException)
        : base(message, innerException)
    {
        Problems = message is null ? [] : [message];
    }

    internal AgentStateSchemaException(IReadOnlyList<string> problems)
        : base($"The schemas of the agents' state don't match their recorded revisions:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Select(problem => $"- {problem}"))}")
    {
        Problems = problems;
    }

    /// <summary>Gets what's wrong, with each piece of state, and how to fix it.</summary>
    public IReadOnlyList<string> Problems { get; }
}
