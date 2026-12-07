using Oagents.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests.Journals;

/// <summary>
/// The schemas of the state that Oagents journals for itself, and of the warehouse's, and of the events that Oagents sends
/// agents, against the revisions that <c>Journals/Schemas</c> records: a change to what a piece of state or an event holds
/// that isn't compatible both ways with them fails here, as it fails an application's test of its agents' state or event
/// types. Record a new revision with <c>OAGENTS_RECORD_SCHEMAS=1</c>.
/// </summary>
public sealed class StateSchemaTests
{
    // The warehouse's agent types, which this assembly's other agents aren't.
    private static readonly HashSet<string> Warehouse = new(StringComparer.Ordinal) { "auditor", "clock", "dispatcher", "inventory", "packer", "picker", "stocktaker", "warehouse" };

    [Fact]
    public void TheStateThatOagentsJournalsKeepsSchemasCompatibleWithTheirRecordedRevisions() =>
        AgentStateSchemas.Verify(OagentsStates.Registry(), Path.Combine(JournalRecordings.Schemas, "Oagents"));

    [Fact]
    public void TheEventsThatOagentsSendsAgentsKeepSchemasCompatibleWithTheirRecordedRevisions() =>
        EventTypeSchemas.Verify(
            new OagentsOptions().AddEventType(ScheduleTriggered.TypeName, OagentsEventsJsonContext.Default.ScheduleTriggered).BuildEventTypes(),
            Path.Combine(JournalRecordings.Schemas, "EventTypes"));

    [Fact]
    public void TheWarehousesStateKeepsSchemasCompatibleWithTheirRecordedRevisions()
    {
        // The warehouse's silos journal its state with these contracts.
        var states = new OagentsOptions().AddAssembly(typeof(WarehouseAgent).Assembly).BuildAgentStates(WarehouseJsonContext.Default);

        AgentStateSchemas.Verify(states.Where(state => Warehouse.Contains(state.AgentType)), Path.Combine(JournalRecordings.Schemas, "Warehouse"));
    }
}
