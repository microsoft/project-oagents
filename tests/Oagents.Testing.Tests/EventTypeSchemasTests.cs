using System.Text.Json;
using Oagents.Hosting;
using static Oagents.Testing.Tests.Revisions;

namespace Oagents.Testing.Tests;

/// <summary>Checking event types' schemas against the revisions that a directory records, and recording new ones.</summary>
public sealed class EventTypeSchemasTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"oagents-schemas-{Guid.NewGuid():N}");

    private static RevisionsJsonContext Json => RevisionsJsonContext.Default;

    private string Folder => Path.Combine(_directory, EventType);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ANewEventTypesSchemaIsRecordedWhenTheTestSaysSo()
    {
        var eventTypes = RegistryOf(Json.Order);

        var problem = Assert.Single(Problems(eventTypes, record: false));
        Assert.StartsWith($"{EventType}: its schema isn't recorded yet. Record it by running the test with OAGENTS_RECORD_SCHEMAS=1", problem, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_directory));

        EventTypeSchemas.Verify(eventTypes, _directory, record: true);
        var order = Assert.Single(eventTypes);
        var file = Assert.Single(Directory.GetFiles(Folder));
        Assert.Equal($"{order.SchemaId["urn:oagents:schema:".Length..]}.json", Path.GetFileName(file));
        var text = File.ReadAllText(file);
        Assert.StartsWith("{\n  \"$schema\": \"https://json-schema.org/draft/2020-12/schema\",\n  \"$id\": \"urn:oagents:schema:", text, StringComparison.Ordinal);
        Assert.EndsWith("}\n", text, StringComparison.Ordinal);
        using (var recorded = JsonDocument.Parse(text))
        {
            Assert.Equal(order.SchemaId, recorded.RootElement.GetProperty("$id").GetString());
        }

        EventTypeSchemas.Verify(eventTypes, _directory, record: false);
    }

    [Fact]
    public void ACompatibleChangeIsANewRevisionToRecord()
    {
        EventTypeSchemas.Verify(RegistryOf(Json.Order), _directory, record: true);
        var changed = RegistryOf(Json.OrderWithNote);

        Assert.Contains("its schema changed, compatibly with its recorded revisions, to revision", Assert.Single(Problems(changed, record: false)), StringComparison.Ordinal);
        EventTypeSchemas.Verify(changed, _directory, record: true);
        Assert.Equal(2, Directory.GetFiles(Folder).Length);

        // Either revision can run while the other's events remain.
        EventTypeSchemas.Verify(changed, _directory, record: false);
        EventTypeSchemas.Verify(RegistryOf(Json.Order), _directory, record: false);
    }

    [Fact]
    public void AnIncompatibleChangeIsNeverRecorded()
    {
        EventTypeSchemas.Verify(RegistryOf(Json.Order), _directory, record: true);
        var recorded = Path.GetFileNameWithoutExtension(Assert.Single(Directory.GetFiles(Folder)));

        var problem = Assert.Single(Problems(RegistryOf(Json.OrderWithCustomer), record: true));
        Assert.StartsWith($"{EventType}: its schema changed incompatibly with its recorded revision {recorded}", problem, StringComparison.Ordinal);
        Assert.Contains("  - $.Customer: this revision's readers need it, and the recorded revision's events can lack it.", problem, StringComparison.Ordinal);
        Assert.Contains("Publish the change as a new event type, com.contoso.tests.order-placed.v2, alongside this one", problem, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Folder));
    }

    [Fact]
    public void EveryRecordedRevisionStaysReadableUntilItIsDeleted()
    {
        // A note that's text, then none, then a number: each change is compatible with the one before, but numbers aren't text.
        EventTypeSchemas.Verify(RegistryOf(Json.OrderWithNote), _directory, record: true);
        var first = Assert.Single(Directory.GetFiles(Folder));
        EventTypeSchemas.Verify(RegistryOf(Json.Order), _directory, record: true);

        var problem = Assert.Single(Problems(RegistryOf(Json.OrderWithNumberNote), record: true));
        Assert.Contains($"incompatibly with its recorded revision {Path.GetFileNameWithoutExtension(first)}", problem, StringComparison.Ordinal);
        Assert.Contains("$.Note: ", problem, StringComparison.Ordinal);
        Assert.Equal(2, Directory.GetFiles(Folder).Length);

        // Once no event of the first revision can remain, deleting it lets the schema move on.
        File.Delete(first);
        EventTypeSchemas.Verify(RegistryOf(Json.OrderWithNumberNote), _directory, record: true);
        Assert.Equal(2, Directory.GetFiles(Folder).Length);
    }

    [Fact]
    public void EachRecordedRevisionThatAChangeBreaksIsReported()
    {
        EventTypeSchemas.Verify(RegistryOf(Json.Order), _directory, record: true);
        EventTypeSchemas.Verify(RegistryOf(Json.OrderWithNote), _directory, record: true);

        var problems = Problems(RegistryOf(Json.OrderWithText), record: true);
        Assert.Equal(2, problems.Count);
        Assert.All(Directory.GetFiles(Folder), file => Assert.Single(problems, problem => problem.Contains($"recorded revision {Path.GetFileNameWithoutExtension(file)}", StringComparison.Ordinal)));
    }

    [Fact]
    public void ARecordedRevisionCantBeChangedUnseenButCanBeReformatted()
    {
        var eventTypes = RegistryOf(Json.Order);
        EventTypeSchemas.Verify(eventTypes, _directory, record: true);
        var file = Assert.Single(Directory.GetFiles(Folder));
        var original = File.ReadAllText(file);

        File.WriteAllText(file, original.Replace("\"Quantity\"", "\"Amount\"", StringComparison.Ordinal));
        Assert.Contains(Problems(eventTypes, record: false), problem => problem.StartsWith($"{EventType}: {file} doesn't match its digest", StringComparison.Ordinal));

        // A recorded revision's digest is of its canonical form, however it's written.
        using (var document = JsonDocument.Parse(original))
        {
            File.WriteAllText(file, JsonSerializer.Serialize(document.RootElement, JsonContext.Default.JsonElement));
        }

        EventTypeSchemas.Verify(eventTypes, _directory, record: false);
    }

    [Fact]
    public void ARecordedEventTypeThatIsntRegisteredIsReportedAndKept()
    {
        EventTypeSchemas.Verify(RegistryOf(Json.Order), _directory, record: true);
        var other = new OagentsOptions().AddEventType("com.contoso.tests.order-shipped.v1", Json.Order).BuildEventTypes();

        var problem = Assert.Single(Problems(other, record: true));
        Assert.StartsWith($"{EventType} has recorded revisions, but isn't registered", problem, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Folder));
    }

    private IReadOnlyList<string> Problems(IEventTypes eventTypes, bool record) =>
        Assert.Throws<EventTypeSchemaException>(() => EventTypeSchemas.Verify(eventTypes, _directory, record)).Problems;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal sealed partial class JsonContext : System.Text.Json.Serialization.JsonSerializerContext;
