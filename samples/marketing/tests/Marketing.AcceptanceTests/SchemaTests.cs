using Marketing.Agents;
using Oagents.Hosting;
using Oagents.Testing;

namespace Marketing.AcceptanceTests;

/// <summary>
/// The sample's event types keep schemas compatible with their recorded revisions, in <c>samples/marketing/schemas</c>, whose
/// files name the schemas that the events' <c>dataschema</c> carries. Record a new revision with <c>OAGENTS_RECORD_SCHEMAS=1</c>.
/// </summary>
public sealed class SchemaTests
{
    [Fact]
    public void TheEventTypesSchemasAreCompatibleWithTheirRecordedRevisions()
    {
        // The event types that the silo and the API register: the agents' assembly's, with the sample's topics.
        var eventTypes = new OagentsOptions().AddMarketing().AddAssembly(typeof(CampaignBoardAgent).Assembly).BuildEventTypes();

        EventTypeSchemas.Verify(eventTypes, Path.Combine(SampleDirectory(), "schemas"));
    }

    // The sample's folder in the source tree, above the test's output folder, which CI's builds don't move.
    private static string SampleDirectory()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "SCENARIO.md")) && Directory.Exists(Path.Combine(folder.FullName, "src", "Marketing.Agents")))
            {
                return folder.FullName;
            }
        }

        throw new DirectoryNotFoundException("The marketing sample's folder isn't above the test's output folder.");
    }
}
