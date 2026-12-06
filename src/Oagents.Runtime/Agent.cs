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

    /// <summary>
    /// Gets the version of the agent's state that this class reads and writes: 0 unless the class says otherwise, and higher
    /// with each release whose <see cref="MigrateState"/> changes the state that the agent's journal holds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The runtime journals each agent's version with its state. As an agent activates, after it recovers its state and before
    /// it does anything else, the runtime migrates an earlier version's state with <see cref="MigrateState"/>; and it doesn't run
    /// an agent whose state a later version wrote: its activation fails, so that a release never changes the state of a later
    /// version than its own. During a rollout, such an agent's events wait for a silo of the later release.
    /// </para>
    /// <para>
    /// A piece of state whose type changes so that its journal can't read it any more, such as a property's type, takes a new
    /// name: the class keeps the old name's state, with its old type, for <see cref="MigrateState"/> to move to the new one.
    /// </para>
    /// </remarks>
    protected virtual int StateVersion => 0;

    /// <summary>Gets the version of the agent's state that its class reads and writes.</summary>
    internal int VersionOfState => StateVersion;

    /// <summary>
    /// Migrates the agent's state, as it recovered it, from an earlier version to <see cref="StateVersion"/>: such as from a
    /// piece of state that an earlier release kept, under its old name, to the one that takes its place.
    /// </summary>
    /// <param name="version">
    /// The version of the state as it recovered it: lower than <see cref="StateVersion"/>, and 0 for a new agent, or one whose
    /// journal no version wrote.
    /// </param>
    /// <remarks>
    /// <para>
    /// The runtime calls it as the agent activates, after it recovers its state and before the agent handles any event or
    /// request, or <c>OnActivateAsync</c> runs; and commits what it changes with the agent's next journal write, as a
    /// handler's changes are, with the new version. So until the agent writes, each activation migrates the state again, from
    /// what the journal holds: a migration reads the agent's state and changes it, and nothing else, such as staging events.
    /// </para>
    /// <para>
    /// If it throws, the agent doesn't activate, and its journal stays as it was. A new agent's state is empty, which a
    /// migration finds as it finds an agent whose state an earlier version emptied.
    /// </para>
    /// </remarks>
    protected virtual void MigrateState(int version)
    {
    }

    /// <summary>Migrates the agent's state from an earlier version.</summary>
    internal void Migrate(int version) => MigrateState(version);
}
