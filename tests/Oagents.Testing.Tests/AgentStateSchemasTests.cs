using System.Text.Json;
using Oagents.Hosting;

namespace Oagents.Testing.Tests;

/// <summary>Checking the schemas of agents' state against the revisions that a directory records, and recording new ones.</summary>
public sealed class AgentStateSchemasTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"oagents-state-schemas-{Guid.NewGuid():N}");

    private static RevisionsJsonContext Json => RevisionsJsonContext.Default;

    private string Folder => Path.Combine(_directory, "billing", "orders");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ANewPieceOfStatesSchemaIsRecordedWhenTheTestSaysSo()
    {
        var states = Orders(typeof(Order));

        var problem = Assert.Single(Problems(states, record: false));
        Assert.StartsWith("State 'orders' of agent type 'billing': its schema isn't recorded yet. Record it by running the test with OAGENTS_RECORD_SCHEMAS=1", problem, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_directory));

        AgentStateSchemas.Verify(states, _directory, record: true);
        var orders = Assert.Single(states);
        var file = Assert.Single(Directory.GetFiles(Folder));
        Assert.Equal($"{orders.SchemaId["urn:oagents:schema:".Length..]}.json", Path.GetFileName(file));
        var text = File.ReadAllText(file);
        Assert.StartsWith("{\n  \"$schema\": \"https://json-schema.org/draft/2020-12/schema\",\n  \"$id\": \"urn:oagents:schema:", text, StringComparison.Ordinal);
        using (var recorded = JsonDocument.Parse(text))
        {
            Assert.Equal("billing orders", recorded.RootElement.GetProperty("title").GetString());
            Assert.Equal("dictionary", recorded.RootElement.GetProperty("x-oagents-state").GetString());
        }

        AgentStateSchemas.Verify(states, _directory, record: false);
    }

    [Fact]
    public void ACompatibleChangeIsANewRevisionToRecord()
    {
        AgentStateSchemas.Verify(Orders(typeof(Order)), _directory, record: true);
        var changed = Orders(typeof(OrderWithNote));

        Assert.Contains("its schema changed, compatibly with its recorded revisions, to revision", Assert.Single(Problems(changed, record: false)), StringComparison.Ordinal);
        AgentStateSchemas.Verify(changed, _directory, record: true);
        Assert.Equal(2, Directory.GetFiles(Folder).Length);

        // Either release reads the journals that the other wrote.
        AgentStateSchemas.Verify(changed, _directory, record: false);
        AgentStateSchemas.Verify(Orders(typeof(Order)), _directory, record: false);
    }

    [Fact]
    public void AnIncompatibleChangeNeedsAMigrationAndIsNeverRecorded()
    {
        AgentStateSchemas.Verify(Orders(typeof(Order)), _directory, record: true);
        var recorded = Path.GetFileNameWithoutExtension(Assert.Single(Directory.GetFiles(Folder)));

        var problem = Assert.Single(Problems(Orders(typeof(OrderWithCustomer)), record: true));
        Assert.StartsWith($"State 'orders' of agent type 'billing': its schema changed incompatibly with its recorded revision {recorded}", problem, StringComparison.Ordinal);
        Assert.Contains("  - $[*].value.Customer: this revision's readers need it, and the recorded revision's state can lack it.", problem, StringComparison.Ordinal);
        Assert.Contains("Keep the state as it was under its name, and migrate it to a new name with the next StateVersion, or undo the change.", problem, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Folder));
    }

    [Fact]
    public void AStatesKindNeverChanges()
    {
        AgentStateSchemas.Verify(Of(new OagentsOptions().AddState("billing", "orders", StateKind.List, typeof(Order))), _directory, record: true);
        var recorded = Path.GetFileNameWithoutExtension(Assert.Single(Directory.GetFiles(Folder)));

        var problem = Assert.Single(Problems(Of(new OagentsOptions().AddState("billing", "orders", StateKind.Set, typeof(Order))), record: true));
        Assert.StartsWith(
            $"State 'orders' of agent type 'billing': its kind changed since its recorded revision {recorded} ({Path.Combine(Folder, recorded)}.json), from a list to a set: a journal can't read one kind of state as another. Keep the list under its name",
            problem,
            StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Folder));
    }

    [Fact]
    public void AValueOfATypeThatHoldsItselfReadsAsTheSameJsonWrittenOut()
    {
        // Only the value is null until it's set: not where its type holds itself, which writes the same JSON as one that doesn't.
        AgentStateSchemas.Verify(Of(new OagentsOptions().AddState("files", "root", StateKind.Value, typeof(Folder))), _directory, record: true);
        AgentStateSchemas.Verify(Of(new OagentsOptions().AddState("files", "root", StateKind.Value, typeof(FolderTree))), _directory, record: true);

        Assert.Equal(2, Directory.GetFiles(Path.Combine(_directory, "files", "root")).Length);
        AgentStateSchemas.Verify(Of(new OagentsOptions().AddState("files", "root", StateKind.Value, typeof(Folder))), _directory, record: false);
    }

    [Fact]
    public void AStructThatHoldsItselfReadsAsTheSameJsonWrittenOut()
    {
        // Its references point at the document's root, whose kind, which the check checks apart, doesn't count.
        AgentStateSchemas.Verify(Of(new OagentsOptions().AddState("files", "tree", StateKind.Value, typeof(TreeNode))), _directory, record: true);
        AgentStateSchemas.Verify(Of(new OagentsOptions().AddState("files", "tree", StateKind.Value, typeof(TreeRoot))), _directory, record: true);

        Assert.Equal(2, Directory.GetFiles(Path.Combine(_directory, "files", "tree")).Length);
        AgentStateSchemas.Verify(Of(new OagentsOptions().AddState("files", "tree", StateKind.Value, typeof(TreeNode))), _directory, record: false);
    }

    [Fact]
    public void ARecordedPieceOfStateThatNoAgentClassDeclaresIsReported()
    {
        var both = Of(new OagentsOptions()
            .AddState("billing", "orders", StateKind.Dictionary, typeof(Order), keyType: typeof(string))
            .AddState("billing", "open orders/eu", StateKind.List, typeof(string)));
        AgentStateSchemas.Verify(both, _directory, record: true);
        Assert.True(Directory.Exists(Path.Combine(_directory, "billing", "open%20orders%2Feu")));
        AgentStateSchemas.Verify(both, _directory, record: false);

        var problem = Assert.Single(Problems(Orders(typeof(Order)), record: true));
        Assert.StartsWith(
            "State 'open orders/eu' of agent type 'billing' has recorded revisions, but no agent class declares it: a release that doesn't declare it removes it from the journals that hold it, unmigrated",
            problem,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseCantHaveFoldersOfTheirOwn()
    {
        var states = Of(new OagentsOptions().AddState("billing", "orders", StateKind.List, typeof(Order)).AddState("billing", "Orders", StateKind.List, typeof(Order)));

        Assert.Contains(
            "Agent type 'billing' has state whose names differ only in case, 'Orders', 'orders', whose recorded revisions can't have folders of their own",
            Assert.Single(Problems(states, record: true), problem => problem.StartsWith("Agent type", StringComparison.Ordinal)),
            StringComparison.Ordinal);
    }

    [Fact]
    public void AnEditedRevisionIsReported()
    {
        AgentStateSchemas.Verify(Orders(typeof(Order)), _directory, record: true);
        var file = Assert.Single(Directory.GetFiles(Folder));
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"Quantity\"", "\"Count\"", StringComparison.Ordinal));

        Assert.Contains(
            Problems(Orders(typeof(Order)), record: true),
            problem => problem.StartsWith($"State 'orders' of agent type 'billing': {file} doesn't match its digest, its id or its title, 'billing orders': it was changed after it was recorded.", StringComparison.Ordinal));
    }

    [Fact]
    public void AStateWhoseTypeHasNoContractIsReported()
    {
        var problem = Assert.Single(Problems(Of(new OagentsOptions().AddState("billing", "links", StateKind.List, typeof(Uri))), record: true));
        Assert.StartsWith($"Agent type 'billing' has state 'links' of {typeof(Uri)}, which the JSON journal has no contract for", problem, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_directory));
    }

    private static IAgentStates Orders(Type order) =>
        Of(new OagentsOptions().AddState("billing", "orders", StateKind.Dictionary, order, keyType: typeof(string)));

    private static IAgentStates Of(OagentsOptions options) => options.BuildAgentStates(Json);

    private IReadOnlyList<string> Problems(IAgentStates states, bool record) =>
        Assert.Throws<AgentStateSchemaException>(() => AgentStateSchemas.Verify(states, _directory, record)).Problems;
}
