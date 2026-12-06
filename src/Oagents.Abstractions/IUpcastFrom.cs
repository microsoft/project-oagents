namespace Oagents;

/// <summary>
/// Makes a payload type the next version of another's: an agent that handles this version takes the events of the earlier
/// version's type too, upcast to this one.
/// </summary>
/// <typeparam name="TPrevious">The earlier version's payload type, with an event type name of its own, such as <c>….v1</c>.</typeparam>
/// <typeparam name="TSelf">The payload type that implements this: the next version.</typeparam>
/// <remarks>
/// <para>
/// A breaking change to a payload is a new event type, the next major version (ADR-0020). While a rollout goes on, both
/// versions' events exist, and the earlier version's remain in inboxes, streams and dead letters for a while after it. An
/// agent that handles only the new version takes the earlier version's events through this: the runtime reads each with the
/// earlier version's contract, and hands the handler what <see cref="Upcast"/> makes of it. The envelope stays as it was
/// published, so <see cref="EventContext.Event"/> has the earlier version's type and data.
/// </para>
/// <para>
/// Versions form a chain: each upcasts from the one before it, and a payload type upcasts to one other at most. An event of an
/// earlier version goes up the chain to the first version that its agent handles; an agent that handles the event's own
/// version handles it as it is.
/// </para>
/// <para>
/// <see cref="Upcast"/> is a pure function: deterministic, and without side effects. An exception from it dead-letters the
/// event at once, as an unreadable payload is, since trying again can't help: redrive it once a fix is deployed.
/// </para>
/// <para>
/// The Oagents source generator registers the upcaster, and the earlier version's event type, in the assemblies of the agents
/// that handle this version; <c>OagentsOptions.AddUpcaster</c> registers one in code. Subscriptions don't follow upcasters: an
/// agent receives the earlier version's events where it subscribes to them, or where they're sent to it.
/// </para>
/// </remarks>
public interface IUpcastFrom<TPrevious, TSelf>
    where TPrevious : notnull
    where TSelf : notnull, IUpcastFrom<TPrevious, TSelf>
{
    /// <summary>Makes an event of the earlier version into one of this version.</summary>
    /// <param name="previous">The earlier version's payload.</param>
    /// <returns>This version's payload.</returns>
    static abstract TSelf Upcast(TPrevious previous);
}
