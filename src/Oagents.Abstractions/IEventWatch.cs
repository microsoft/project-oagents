namespace Oagents;

/// <summary>
/// A watch on ephemeral topics, from <see cref="IAgentClient.WatchAsync"/>: the events that their transport carries from when
/// the watch began, as they come, best effort. Dispose it to end it.
/// </summary>
/// <remarks>
/// <para>
/// A watch has one reader: read its events with <c>await foreach</c>, once. Reading ends when the watch is disposed, or when the
/// token given to the enumeration is cancelled.
/// </para>
/// <para>
/// Nothing keeps an event for a watch: one published while the transport is away, or that comes faster than the reader reads,
/// is lost to it. So where it matters, a reader goes back to the authoritative state, such as by asking the agent.
/// </para>
/// </remarks>
public interface IEventWatch : IAsyncEnumerable<AgentEvent>, IAsyncDisposable;
