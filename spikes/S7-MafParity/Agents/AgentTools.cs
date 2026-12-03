using System.Text.Json;
using Microsoft.Extensions.AI;
using Orleans.Durable.Tasks;

namespace Spikes.MafParity.Agents;

/// <summary>What a tool learns about the call it serves.</summary>
/// <param name="Agent">The agent session whose turn made the call.</param>
/// <param name="TurnId">The turn's ID: the ID of the user message which started it.</param>
/// <param name="CallId">The model's ID for the call, which the turn's recorded model response fixes.</param>
/// <param name="Grains">The grain factory, for tools that call or start durable work on other grains.</param>
/// <param name="Services">The silo's services.</param>
public sealed record ToolContext(GrainId Agent, string TurnId, string CallId, IGrainFactory Grains, IServiceProvider Services)
{
    /// <summary>The <see cref="AIFunctionArguments.Context"/> key under which a step tool finds its context.</summary>
    public const string Key = "oagents.tool-context";

    /// <summary>
    /// The call's idempotency key (spike S1): the same on every attempt of the call, and different for a new run of the same
    /// turn ID. Read it inside the call, where <see cref="DurableTask.Current"/> is the call's execution.
    /// </summary>
    public string IdempotencyKey => $"{Agent}/{DurableTask.Current.Id}/{DurableTask.Current.Incarnation:N}";

    /// <summary>A name derived from the call, for what the call creates: the same on every attempt and every replay.</summary>
    public string CallName => NameOf(Agent.Key.ToString()!, TurnId, CallId);

    /// <summary>The <see cref="CallName"/> of a call by the agent session <paramref name="agentKey"/>.</summary>
    public static string NameOf(string agentKey, string turnId, string callId) => $"{agentKey}.{turnId}.{callId}".Replace('/', '.');

    public static ToolContext Of(AIFunctionArguments arguments) =>
        arguments?.Context?.TryGetValue(Key, out var value) == true && value is ToolContext context
            ? context
            : throw new InvalidOperationException("The tool was called outside an agent's turn.");

    /// <summary>Reads an argument of a call, whether it holds a value or, once journaled, its JSON.</summary>
    public static T Argument<T>(FunctionCallContent call, string name)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.Arguments?.TryGetValue(name, out var value) != true || value is null)
        {
            throw new ArgumentException($"The call of {call.Name} lacks the argument {name}.", nameof(name));
        }

        return value is JsonElement json ? json.Deserialize<T>(AIJsonUtilities.DefaultOptions)! : (T)value;
    }
}

/// <summary>A tool of an agent: its declaration, which the model sees, and how a turn runs its calls.</summary>
public abstract class AgentTool(AIFunctionDeclaration declaration)
{
    public AIFunctionDeclaration Declaration { get; } = declaration ?? throw new ArgumentNullException(nameof(declaration));

    public string Name => Declaration.Name;
}

/// <summary>
/// A tool whose call runs as one recorded step, as in spike S1. A completed call isn't repeated; a call that a crash
/// interrupts runs again with the same idempotency key, so a tool with side effects passes the key on.
/// </summary>
public sealed class StepTool(AIFunction function) : AgentTool(function)
{
    public async Task<string> InvokeAsync(FunctionCallContent call, ToolContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var arguments = new AIFunctionArguments(call.Arguments) { Context = new Dictionary<object, object?> { [ToolContext.Key] = context } };
        var result = await function.InvokeAsync(arguments, cancellationToken);
        return result?.ToString() ?? string.Empty;
    }
}

/// <summary>
/// A tool whose call is part of the turn's durable execution. What it starts, signals and awaits is recorded, so a replay
/// doesn't do it again, and it can wait durably, for days if need be, with the turn parked: a long-running tool.
/// </summary>
public sealed class DurableTool(AIFunctionDeclaration declaration, Func<FunctionCallContent, ToolContext, DurableTask<string>> invoke)
    : AgentTool(declaration)
{
    public DurableTask<string> InvokeAsync(FunctionCallContent call, ToolContext context) => invoke(call, context);
}

/// <summary>An agent's definition: its instructions and tools.</summary>
public sealed record AgentDefinition(string Name, string Instructions, IReadOnlyList<AgentTool> Tools)
{
    /// <summary>How many model calls a turn may make before it stops.</summary>
    public int MaxModelCalls { get; init; } = 8;

    public AgentTool? Tool(string name) => Tools.FirstOrDefault(tool => tool.Name == name);
}

/// <summary>The agents which the cluster hosts, by name.</summary>
public sealed class AgentCatalog
{
    private readonly Dictionary<string, AgentDefinition> _agents = new(StringComparer.Ordinal);

    public AgentDefinition this[string name] =>
        _agents.TryGetValue(name, out var agent) ? agent : throw new KeyNotFoundException($"No agent is named {name}.");

    public AgentCatalog Add(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        _agents[agent.Name] = agent;
        return this;
    }
}
