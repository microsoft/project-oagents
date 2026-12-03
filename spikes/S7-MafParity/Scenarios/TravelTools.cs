using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.AI;
using Spikes.MafParity.Agents;

namespace Spikes.MafParity.Scenarios;

/// <summary>
/// The travel planner's tools from MAF's sample 07, with canned data: a weather forecast and local events. They count their
/// calls; every silo shares one instance, so the counts survive a silo crash.
/// </summary>
public sealed class TravelTools
{
    public const string Weather = "get_weather_forecast";
    public const string Events = "get_local_events";

    private readonly ConcurrentDictionary<string, int> _calls = new();

    public TravelTools()
    {
        Tools =
        [
            new StepTool(AIFunctionFactory.Create(
                ([Description("The destination")] string destination, [Description("The date")] string date) =>
                    Count(Weather, $"Weather forecast for {destination} on {date}: partly cloudy with a chance of light rain, high 14°C, low 7°C."),
                Weather,
                "Gets the weather forecast for a destination on a specific date.")),
            new StepTool(AIFunctionFactory.Create(
                ([Description("The destination")] string destination, [Description("The date")] string date) =>
                    Count(Events, $"Local events in {destination} around {date}: a kabuki performance, winter illuminations, a ramen festival."),
                Events,
                "Gets local events and activities happening at a destination around a specific date.")),
        ];
    }

    public IReadOnlyList<AgentTool> Tools { get; }

    /// <summary>How often a tool ran.</summary>
    public int Calls(string tool) => _calls.GetValueOrDefault(tool);

    private string Count(string tool, string result)
    {
        _calls.AddOrUpdate(tool, 1, static (_, calls) => calls + 1);
        return result;
    }
}

/// <summary>The agents of the three scenarios.</summary>
public static class ScenarioAgents
{
    /// <summary>Writes the articles of the content workflow (samples 05 and 06), as JSON with a title and content.</summary>
    public const string Writer = "writer";

    /// <summary>Starts and steers content workflows through tools (sample 06).</summary>
    public const string Publisher = "publisher";

    /// <summary>Streams long itineraries after calling its tools (sample 07).</summary>
    public const string TravelPlanner = "travel-planner";

    public static AgentCatalog Catalog(TravelTools travel)
    {
        ArgumentNullException.ThrowIfNull(travel);
        return new AgentCatalog()
            .Add(new(Writer, "You are a professional content writer. Answer with JSON: {\"title\": …, \"content\": …}.", []))
            .Add(new(Publisher, "You are a publishing agent. You start, monitor and pass feedback to content generation workflows with your tools.", PublisherTools.All))
            .Add(new(TravelPlanner, "You are an expert travel planner. Use your tools for the weather and local events, then write a day-by-day itinerary.", travel.Tools));
    }
}
