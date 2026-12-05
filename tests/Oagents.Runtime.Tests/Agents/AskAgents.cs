using System.Text.Json.Serialization;
using Oagents.Runtime.Tests.Hosting;
using Orleans.Durable.Journaling;

namespace Oagents.Runtime.Tests.Agents;

public static class AskTypes
{
    public const string Tallied = "com.contoso.asks.amount-tallied.v1";
    public const string Relayed = "com.contoso.asks.question-relayed.v1";
    public const string Strayed = "com.contoso.asks.request-strayed.v1";

    // Request types, which agents ask.
    public const string GetTally = "com.contoso.asks.tally-requested.v1";
    public const string PeekTally = "com.contoso.asks.tally-peek-requested.v1";
    public const string WhoAsked = "com.contoso.asks.asker-requested.v1";
    public const string GetAnswers = "com.contoso.asks.answers-requested.v1";
    public const string Misbehave = "com.contoso.asks.misbehavior-requested.v1";
    public const string GetReceipt = "com.contoso.asks.receipt-requested.v1";
}

/// <summary>
/// An amount for a tally: its handler first waits for the test to release <see cref="Hold"/>, if it has one; and with
/// <see cref="Fail"/> it throws at its first attempt, after it changed the tally.
/// </summary>
[EventType(AskTypes.Tallied)]
public sealed record Tallied(int Amount, string? Hold = null, bool Fail = false);

/// <summary>Has the asker agent ask an agent who asked it, from its handler, and keep the answer.</summary>
[EventType(AskTypes.Relayed)]
public sealed record Relayed(string Target);

/// <summary>Has the rogue agent's handler publish a request, which agents only ask.</summary>
[EventType(AskTypes.Strayed)]
public sealed record Strayed(string Note);

[EventType(AskTypes.GetTally)]
public sealed record GetTally;

/// <summary>
/// Peeks at a tally while its handler waits: with <see cref="Stage"/>, it stages an event in the handler's turn, which it
/// can't; with <see cref="Wait"/>, it waits for that hold before it reads the tally; and with <see cref="Check"/>, it
/// throws if the tally has a total but no count, which a failed turn leaves.
/// </summary>
[EventType(AskTypes.PeekTally)]
public sealed record PeekTally(bool Stage = false, string? Wait = null, bool Check = false);

public sealed record TallyView(int Total, int Count);

[EventType(AskTypes.WhoAsked)]
public sealed record WhoAsked;

/// <summary>Who asked, as the request's context and envelope say.</summary>
public sealed record AskerView(string? Caller, string Source, string? CausationId, string? CorrelationId, string? TenantId, string? Subject);

[EventType(AskTypes.GetAnswers)]
public sealed record GetAnswers;

/// <summary>Asks the rogue agent's request handler to misbehave: how, and the tally it asks, if it asks one.</summary>
[EventType(AskTypes.Misbehave)]
public sealed record Misbehave(string How, string? Tally = null);

[EventType(AskTypes.GetReceipt)]
public sealed record GetReceipt(string Number);

/// <summary>A response that checks itself when it's read: the rogue agent writes the number it's asked for, even an empty one.</summary>
public sealed record Receipt
{
    public Receipt(string number)
    {
        ArgumentException.ThrowIfNullOrEmpty(number);
        Number = number;
    }

    public string Number { get; init; }
}

/// <summary>An agent whose activation a test reads: how many requests wait for its turn.</summary>
public interface IAskedAgent
{
    int Waiting { get; }

    int Interleaving { get; }

    bool Fenced { get; }
}

[JsonSerializable(typeof(Tallied))]
[JsonSerializable(typeof(Relayed))]
[JsonSerializable(typeof(Strayed))]
[JsonSerializable(typeof(GetTally))]
[JsonSerializable(typeof(PeekTally))]
[JsonSerializable(typeof(TallyView))]
[JsonSerializable(typeof(WhoAsked))]
[JsonSerializable(typeof(AskerView))]
[JsonSerializable(typeof(GetAnswers))]
[JsonSerializable(typeof(AskerView[]))]
[JsonSerializable(typeof(Misbehave))]
[JsonSerializable(typeof(GetReceipt))]
[JsonSerializable(typeof(Receipt))]
public sealed partial class TestJsonContext;

/// <summary>Tallies amounts, and answers what its tally is: in its turn, or, peeking, while a handler waits.</summary>
[Agent("tally")]
public sealed class TallyAgent(AgentContext context, TestHooks hooks)
    : Agent(context), IAskedAgent, IHandle<Tallied>, IHandleRequest<GetTally, TallyView>, IHandleRequest<PeekTally, TallyView>, IHandleRequest<WhoAsked, AskerView>
{
    private readonly IDurableValue<int> _total = context.State.GetOrAddValue<int>("total");
    private readonly IDurableValue<int> _count = context.State.GetOrAddValue<int>("count");

    // The context of the handler that waits for a hold, which a peek that interleaves can find.
    private EventContext? _holding;

    /// <summary>Gets how many requests wait for the agent's turn.</summary>
    public int Waiting => Context.Waiting;

    public int Interleaving => Context.Interleaving;

    public bool Fenced => Context.Fenced;

    public async ValueTask HandleAsync(Tallied tallied, EventContext context)
    {
        // The asynchronous work comes first.
        if (tallied.Hold is { } hold)
        {
            _holding = context;
            try
            {
                hooks.HoldingOf(hold).TrySetResult();
                await hooks.HoldOf(hold).Task.WaitAsync(context.CancellationToken);
            }
            finally
            {
                _holding = null;
            }
        }

        _total.Value += tallied.Amount;
        if (tallied.Fail && context.Attempt == 1)
        {
            throw new InvalidOperationException($"The tally of {tallied.Amount} fails at its first attempt.");
        }

        _count.Value++;
    }

    public ValueTask<TallyView> HandleAsync(GetTally request, AgentRequestContext context)
    {
        hooks.Attempt("tally-read", Context.Id.Key);
        return new(new TallyView(_total.Value, _count.Value));
    }

    [Interleave]
    public async ValueTask<TallyView> HandleAsync(PeekTally request, AgentRequestContext context)
    {
        if (request.Stage)
        {
            _holding?.Publish(new Strayed("peeked"));
        }

        if (request.Wait is { } wait)
        {
            hooks.HoldingOf(wait).TrySetResult();
            await hooks.HoldOf(wait).Task.WaitAsync(context.CancellationToken);
        }

        if (request.Check && _count.Value == 0 && _total.Value != 0)
        {
            throw new InvalidOperationException($"The tally has a total of {_total.Value}, and no count.");
        }

        return new TallyView(_total.Value, _count.Value);
    }

    public ValueTask<AskerView> HandleAsync(WhoAsked request, AgentRequestContext context) => new(new AskerView(
        context.Caller?.ToString(),
        context.Request.Source,
        context.Request.CausationId,
        context.Request.CorrelationId,
        context.Request.TenantId,
        context.Request.Subject));
}

/// <summary>Asks a tally who asked it, from its handler, and keeps the answers.</summary>
[Agent("asker")]
public sealed class AskerAgent(AgentContext context) : Agent(context), IHandle<Relayed>, IHandleRequest<GetAnswers, AskerView[]>
{
    private readonly IDurableList<AskerView> _answers = context.State.GetOrAddList<AskerView>("answers");

    public async ValueTask HandleAsync(Relayed relayed, EventContext context)
    {
        var answer = await context.AskAsync<WhoAsked, AskerView>(new AgentId("tally", relayed.Target), new WhoAsked());
        _answers.Add(answer);
    }

    public ValueTask<AskerView[]> HandleAsync(GetAnswers request, AgentRequestContext context) => new([.. _answers]);
}

/// <summary>
/// Misbehaves as its request handler is asked to: it changes state, stages events, throws, waits, lingers past its
/// deadline, or asks. Its handler of amounts changes its state, as an event handler can.
/// </summary>
[Agent("rogue")]
public sealed class RogueAgent(AgentContext context, TestHooks hooks)
    : Agent(context), IAskedAgent, IHandle<Strayed>, IHandle<Tallied>, IHandleRequest<Misbehave, string>, IHandleRequest<GetReceipt, Receipt>
{
    private readonly IDurableValue<int> _changes = context.State.GetOrAddValue<int>("changes");
    private readonly IDurableList<string> _notes = context.State.GetOrAddList<string>("notes");

    public int Waiting => Context.Waiting;

    public int Interleaving => Context.Interleaving;

    public bool Fenced => Context.Fenced;

    public ValueTask HandleAsync(Tallied tallied, EventContext context)
    {
        _changes.Value += tallied.Amount;
        return ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(Strayed strayed, EventContext context)
    {
        context.Publish(new GetTally(), strayed.Note);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<string> HandleAsync(Misbehave request, AgentRequestContext context)
    {
        switch (request.How)
        {
            case "change":
                _changes.Value++;
                break;
            case "add":
                _notes.Add("added");
                break;
            case "publish":
                Context.Publish(new Strayed("published"));
                break;
            case "send":
                Context.Send(new AgentId("tally", "rogue"), new Tallied(1));
                break;
            case "throw":
                throw new InvalidOperationException("The rogue refuses.");
            case "wait":
                await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
                break;
            case "linger":
                // Until the test lets it go, whatever its token says.
                hooks.HoldingOf($"linger {Context.Id.Key}").TrySetResult();
                await hooks.HoldOf($"linger {Context.Id.Key}").Task;
                break;
            case "ask-self":
                return await context.AskAsync<Misbehave, string>(context.Agent, new Misbehave("read"));
            case "ask":
                var view = await context.AskAsync<WhoAsked, AskerView>(new AgentId("tally", request.Tally!), new WhoAsked());
                return $"{view.Caller} {view.CausationId == context.Request.Id} {view.CorrelationId == context.Request.Id}";
        }

        return $"{_changes.Value} {_notes.Count}";
    }

    public ValueTask<Receipt> HandleAsync(GetReceipt request, AgentRequestContext context) => new(new Receipt("r-1") { Number = request.Number });
}
