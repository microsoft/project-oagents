using Oagents.Runtime;

namespace Oagents;

/// <summary>The base class of code-defined agents: durable virtual actors that handle events and journal their state.</summary>
/// <remarks>
/// <para>
/// An agent class names its agent type with <see cref="AgentAttribute"/>, takes an <see cref="AgentContext"/> in its
/// constructor, and handles events by implementing <see cref="IHandle{TEvent}"/> for each payload type it receives, or
/// <see cref="IHandle{TEvent}"/> of <see cref="AgentEvent"/> for any event that it has no typed handler for:
/// </para>
/// <code>
/// [Agent("billing")]
/// public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle&lt;OrderPlaced&gt;
/// {
///     private readonly IDurableDictionary&lt;string, decimal&gt; _invoices = context.State.GetOrAddDictionary&lt;string, decimal&gt;("invoices");
///
///     public async ValueTask HandleAsync(OrderPlaced order, EventContext context)
///     {
///         var total = await _pricing.PriceAsync(order, context.CancellationToken);  // fallible, asynchronous work first
///         _invoices[order.OrderId] = total;                                          // then state…
///         context.Publish(new InvoiceIssued(order.OrderId, total));                  // …and outgoing events
///     }
/// }
/// </code>
/// <para>
/// One agent exists for each <see cref="AgentId"/>; the runtime activates it when an event arrives. It handles one event
/// at a time. When a handler returns, the runtime commits the event's delivery, the agent's state changes and the events
/// the handler staged, in one journal write; if the handler throws, it commits none of them, and the event is delivered
/// again. So a handler does its fallible, asynchronous work first, with local values, and then changes state and stages
/// events without awaiting anything more.
/// </para>
/// </remarks>
public abstract class Agent : Grain, IAgentGrain
{
    /// <summary>Initializes the agent.</summary>
    /// <param name="context">The agent's context, which the runtime provides to the agent class's constructor.</param>
    protected Agent(AgentContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
    }

    /// <summary>Gets the agent's context: its identity, state, clock and logger, and the events it stages.</summary>
    protected AgentContext Context { get; }
}
