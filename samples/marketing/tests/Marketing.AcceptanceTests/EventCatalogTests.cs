using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Marketing.Contracts;
using Oagents;

namespace Marketing.AcceptanceTests;

/// <summary>The event catalog follows its conventions and agrees with the contracts, the golden scenario and SCENARIO.md.</summary>
public sealed partial class EventCatalogTests
{
    private static readonly string[] Cast =
    [
        MarketingAgents.User,
        MarketingAgents.Writer,
        MarketingAgents.Auditor,
        MarketingAgents.GraphicDesigner,
        MarketingAgents.CommunityManager,
        MarketingAgents.CampaignBoard,
    ];

    [Fact]
    public void TypesFollowTheNamingConventionAndAreUnique()
    {
        Assert.All(EventCatalog.V1, descriptor => Assert.Matches(TypeConvention(), descriptor.Type));
        Assert.Equal(EventCatalog.V1.Count, EventCatalog.V1.DistinctBy(descriptor => descriptor.Type).Count());
        Assert.Equal(EventCatalog.V1.Count, EventCatalog.V1.DistinctBy(descriptor => descriptor.PayloadType).Count());
    }

    [Fact]
    public void PayloadsAreRegisteredWithTheirCatalogTypes()
    {
        Assert.All(EventCatalog.V1, descriptor => Assert.Equal(descriptor.Type, descriptor.PayloadType.GetCustomAttribute<EventTypeAttribute>()?.Name));
    }

    [Fact]
    public void CatalogListsEveryEventContract()
    {
        var contracts = typeof(IMarketingEvent).Assembly.GetExportedTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IMarketingEvent)))
            .Select(type => type.Name)
            .Order();
        Assert.Equal(contracts, EventCatalog.V1.Select(descriptor => descriptor.PayloadType.Name).Order());
    }

    [Fact]
    public void EventsFlowBetweenCastMembersAndAllReachTheCampaignBoard()
    {
        Assert.All(EventCatalog.V1, descriptor =>
        {
            Assert.Contains(descriptor.Producer, Cast);
            Assert.All(descriptor.Consumers, consumer => Assert.Contains(consumer, Cast));
            Assert.Contains(MarketingAgents.CampaignBoard, descriptor.Consumers);
        });
    }

    [Fact]
    public void EveryTypeIsDocumentedInTheScenario()
    {
        var specification = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "scenario", "SCENARIO.md"));
        Assert.All(EventCatalog.V1, descriptor => Assert.Contains($"`{descriptor.Type}`", specification, StringComparison.Ordinal));
    }

    [Fact]
    public void ScenariosUseEveryTypeAndTheirEventsRoundTripThroughJson()
    {
        var events = MarketingScenario.AllNames.SelectMany(name => MarketingScenario.Load(name).ExpectedEvents("campaign-1")).ToList();
        Assert.Equal(
            EventCatalog.V1.Select(descriptor => descriptor.PayloadType.Name).Order(),
            events.Select(marketingEvent => marketingEvent.GetType().Name).Distinct().Order());
        Assert.All(events, marketingEvent =>
        {
            var type = marketingEvent.GetType();
            var json = JsonSerializer.Serialize(marketingEvent, type, MarketingJsonContext.Default);
            var roundTripped = JsonSerializer.Deserialize(json, type, MarketingJsonContext.Default);
            Assert.Equal(json, JsonSerializer.Serialize(roundTripped, type, MarketingJsonContext.Default));
        });
    }

    // Decision D20: reverse-DNS name of the defining organization, dot-separated name, major version.
    [GeneratedRegex(@"^com\.contoso\.marketing(\.[a-z]+(-[a-z]+)*){2}\.v[1-9][0-9]*$")]
    private static partial Regex TypeConvention();
}
