namespace Oagents;

/// <summary>
/// Lets a request handler answer while its agent handles an event, rather than waiting for the agent's turn: for a read-only
/// query that must answer while a handler awaits, such as an AI agent's status during a model call.
/// </summary>
/// <remarks>
/// <para>
/// Put it on an agent class's implementation of <see cref="IHandleRequest{TRequest, TResponse}.HandleAsync"/>: the Oagents
/// source generator registers it with <see cref="Hosting.OagentsOptions.InterleaveRequests"/>.
/// </para>
/// <para>
/// An interleaved request reads the state as it finds it: its last turn's, since handlers change state after their
/// asynchronous work, unless a handler changes it before an await. So a request handler that reads, awaits, and reads again
/// can see two turns' state: read everything before the first await.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class InterleaveAttribute : Attribute;
