using System.Text.Json;
using System.Text.Json.Serialization;
using Oagents;
using Oagents.Hosting;
using Orleans.Durable.Journaling;

namespace Starter.Agents;

/// <summary>The starter's event types.</summary>
public static class GreetingEvents
{
    /// <summary>Asks a greeter to greet someone.</summary>
    public const string Requested = "com.contoso.starter.greeting-requested.v1";

    /// <summary>A greeting, which watchers see as it's made, and which nothing keeps: an ephemeral topic.</summary>
    public const string Greeted = "com.contoso.starter.greeted.v1";

    /// <summary>Declares the starter's topics, in its silos and its clients alike.</summary>
    /// <param name="options">The runtime's options.</param>
    /// <returns>The runtime's options.</returns>
    public static OagentsOptions AddGreetings(this OagentsOptions options) => options.AddEphemeralTopic(Greeted);
}

/// <summary>Asks the greeter of a name to greet it.</summary>
[EventType(GreetingEvents.Requested)]
public sealed record GreetingRequested(string Name);

/// <summary>A greeting: whom, and how many times the greeter has greeted them.</summary>
[EventType(GreetingEvents.Greeted)]
public sealed record Greeted(string Name, int Count, string Message);

/// <summary>The events' JSON contracts, and those of the agents' state.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(GreetingRequested))]
[JsonSerializable(typeof(Greeted))]
[JsonSerializable(typeof(int))]
public sealed partial class GreetingsJsonContext : JsonSerializerContext;

/// <summary>
/// Greets a name, one greeter for each, counting its greetings in its journaled state: when its silo stops, another silo
/// takes the greeter over from its journal, and loses no count.
/// </summary>
[Agent("greeter")]
public sealed class GreeterAgent(AgentContext context) : Agent(context), IHandle<GreetingRequested>
{
    private readonly IDurableValue<int> _count = context.State.GetOrAddValue<int>("count");

    public ValueTask HandleAsync(GreetingRequested request, EventContext context)
    {
        _count.Value++;
        var times = _count.Value == 1 ? "for the first time" : $"for the {Ordinal(_count.Value)} time";
        context.Publish(new Greeted(request.Name, _count.Value, $"Hello, {request.Name}, {times}!"));
        return ValueTask.CompletedTask;
    }

    private static string Ordinal(int number) => (number % 100, number % 10) switch
    {
        (11 or 12 or 13, _) => $"{number}th",
        (_, 1) => $"{number}st",
        (_, 2) => $"{number}nd",
        (_, 3) => $"{number}rd",
        _ => $"{number}th",
    };
}
