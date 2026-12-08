using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Agents;

public static class PolicyTypes
{
    public const string Charged = "com.contoso.policies.card-charged.v1";
    public const string Receipted = "com.contoso.policies.receipt-issued.v1";

    // A request type, which agents ask.
    public const string GetLog = "com.contoso.policies.log-requested.v1";
}

/// <summary>
/// A card charged, for a clerk to record, and then what to do: <c>publish</c> a receipt on its topic, which the vault of the
/// clerk's key subscribes to; <c>send</c> the vault one; <c>ask</c> the vault for its log; <c>schedule</c> itself the charge
/// again, without its instruction; send the vault a receipt of another tenant, <c>globex</c> (<c>cross</c>), or one without
/// its amount (<c>blank</c>). A denial is recorded, unless <see cref="Escape"/> lets it escape the handler.
/// </summary>
[EventType(PolicyTypes.Charged)]
public sealed record Charged(string Card, decimal Amount, string? Then = null, bool Escape = false);

[EventType(PolicyTypes.Receipted)]
public sealed record Receipted(string Card, decimal Amount);

[EventType(PolicyTypes.GetLog)]
public sealed record GetLog;

[JsonSerializable(typeof(Charged))]
[JsonSerializable(typeof(Receipted))]
[JsonSerializable(typeof(GetLog))]
public sealed partial class TestJsonContext;

public interface IClerkProbe : IGrainWithStringKey
{
    Task<string[]> GetLogAsync();
}

public interface IVaultProbe : IGrainWithStringKey
{
    Task<string[]> GetLogAsync();
}

/// <summary>Records the charges it handles, and does what each says: what it was denied, it records too.</summary>
[Agent("clerk")]
public sealed class ClerkAgent(AgentContext context) : Agent(context), IHandle<Charged>, IHandleRequest<GetLog, string[]>, IClerkProbe
{
    private readonly IDurableList<string> _log = context.State.GetOrAddList<string>("log");

    public async ValueTask HandleAsync(Charged charged, EventContext context)
    {
        var vault = new AgentId("vault", Context.Id.Key);
        string? outcome = null;
        try
        {
            switch (charged.Then)
            {
                case "publish":
                    context.Publish(new Receipted(charged.Card, charged.Amount), Context.Id.Key);
                    break;
                case "send":
                    context.Send(vault, new Receipted(charged.Card, charged.Amount));
                    break;
                case "ask":
                    var answer = await context.AskAsync<GetLog, string[]>(vault, new GetLog());
                    outcome = string.Create(CultureInfo.InvariantCulture, $"vault has {answer.Length}");
                    break;
                case "schedule":
                    Context.Schedule(new Charged(charged.Card, charged.Amount), Context.Time.GetUtcNow() + TimeSpan.FromMilliseconds(200));
                    break;
                case "cross":
                    context.Send(vault, Receipt(charged) with { TenantId = "globex" });
                    break;
                case "blank":
                    context.Send(vault, Receipt(charged) with { Data = System.Text.Encoding.UTF8.GetBytes($"{{\"Card\":{JsonSerializer.Serialize(charged.Card, TestJsonContext.Default.String)}}}") });
                    break;
            }
        }
        catch (OperationDeniedException denied) when (!charged.Escape)
        {
            outcome = $"denied by {denied.DeniedBy}: {denied.Message}";
        }

        _log.Add(PolicyLog.Entry(context.Event, string.Create(CultureInfo.InvariantCulture, $"{charged.Card} {charged.Amount}")));
        if (outcome is not null)
        {
            _log.Add(outcome);
        }
    }

    public ValueTask<string[]> HandleAsync(GetLog request, AgentRequestContext context) => ValueTask.FromResult(_log.ToArray());

    public Task<string[]> GetLogAsync() => Task.FromResult(_log.ToArray());

    private AgentEvent Receipt(Charged charged) =>
        AgentEvent.Create(Guid.NewGuid().ToString(), PolicyTypes.Receipted, Context.Source, new Receipted(charged.Card, charged.Amount), TestJsonContext.Default.Receipted);
}

/// <summary>Records the receipts it gets: those published on its key's topic, and those sent to it.</summary>
[Agent("vault")]
public sealed class VaultAgent(AgentContext context) : Agent(context), IHandle<Receipted>, IHandleRequest<GetLog, string[]>, IVaultProbe
{
    private readonly IDurableList<string> _log = context.State.GetOrAddList<string>("log");

    [Subscribe]
    public ValueTask HandleAsync(Receipted receipt, EventContext context)
    {
        _log.Add(PolicyLog.Entry(context.Event, string.Create(CultureInfo.InvariantCulture, $"{receipt.Card} {receipt.Amount}")));
        return ValueTask.CompletedTask;
    }

    public ValueTask<string[]> HandleAsync(GetLog request, AgentRequestContext context) => ValueTask.FromResult(_log.ToArray());

    public Task<string[]> GetLogAsync() => Task.FromResult(_log.ToArray());
}

internal static class PolicyLog
{
    // What an agent records of an event: the text, the event's tenant, and its extensions.
    public static string Entry(AgentEvent @event, string text) =>
        text + (@event.TenantId is { } tenant ? $" @{tenant}" : string.Empty) + string.Concat(@event.Extensions.Select(extension => $" {extension.Key}={extension.Value}"));
}

/// <summary>
/// What the tests' interceptor does, by the key of what it sees: a charge's or a receipt's card, or else the key of the agent
/// that a request is asked of; and what it saw, in silos and the client alike.
/// </summary>
public sealed class InterceptorScript
{
    public ConcurrentQueue<string> Seen { get; } = new();

    public ConcurrentDictionary<string, Func<OutgoingEvent, Interception>> Outgoing { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, Func<IncomingEvent, Interception>> Incoming { get; } = new(StringComparer.Ordinal);

    /// <summary>What the interceptor saw of a key's events, in order.</summary>
    public string[] SeenOf(string key) => [.. Seen.Where(entry => entry.StartsWith(key + " ", StringComparison.Ordinal))];
}

/// <summary>Records what it sees, and decides as the script says for its key.</summary>
public sealed class ScriptedInterceptor(InterceptorScript script) : IAgentInterceptor
{
    public Interception Outgoing(OutgoingEvent outgoing)
    {
        var key = KeyOf(outgoing.Event, outgoing.Receiver);
        var to = outgoing.Receiver is { } receiver ? $" to {receiver}" : string.Empty;
        script.Seen.Enqueue($"{key} {outgoing.Operation} {outgoing.Event.Type} by {outgoing.Sender?.ToString() ?? "client"}{to}");
        return script.Outgoing.TryGetValue(key, out var decide) ? decide(outgoing) : Interception.Proceed;
    }

    public Interception Incoming(IncomingEvent incoming)
    {
        var key = KeyOf(incoming.Event, incoming.Receiver);
        script.Seen.Enqueue(string.Create(
            CultureInfo.InvariantCulture,
            $"{key} Receive {incoming.Event.Type} at {incoming.Receiver} attempt {incoming.Attempt}{(incoming.IsRequest ? " request" : string.Empty)}"));
        return script.Incoming.TryGetValue(key, out var decide) ? decide(incoming) : Interception.Proceed;
    }

    // A charge's or a receipt's card; otherwise the key of the agent that the event is for.
    private static string KeyOf(AgentEvent @event, AgentId? agent)
    {
        try
        {
            return @event.Type switch
            {
                PolicyTypes.Charged => @event.GetData(TestJsonContext.Default.Charged)?.Card,
                PolicyTypes.Receipted => @event.GetData(TestJsonContext.Default.Receipted)?.Card,
                _ => agent?.Key,
            } ?? "-";
        }
        catch (JsonException)
        {
            return "-";
        }
    }
}
