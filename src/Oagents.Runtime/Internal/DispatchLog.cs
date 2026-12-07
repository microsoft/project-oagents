using Microsoft.Extensions.Logging;

namespace Oagents.Runtime;

/// <summary>What the dispatcher logs about failed handlers, in the agent's log category.</summary>
internal static partial class DispatchLog
{
    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Warning,
        Message = "Agent {Agent} failed to handle event {EventId} from {Source} of type {EventType}, at attempt {Attempt} of {MaxAttempts}: it handles the event again at {RetryAt:O}.")]
    public static partial void Retrying(
        ILogger logger, Exception? exception, AgentId agent, string eventId, string source, string eventType, int attempt, int maxAttempts, DateTimeOffset retryAt);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Error,
        Message = "Agent {Agent} dead-lettered event {EventId} from {Source} of type {EventType}, at attempt {Attempt}: {Reason}")]
    public static partial void DeadLettered(
        ILogger logger, Exception? exception, AgentId agent, string eventId, string source, string eventType, int attempt, string reason);

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Warning,
        Message = "Agent {Agent} changed its state before its handler of event {EventId} from {Source} of type {EventType} threw, so the runtime restarts the agent to discard the change, and then retries or dead-letters the event. Change state only after the work that can fail: a handler that fails before is retried in place.")]
    public static partial void RollingBack(ILogger logger, Exception exception, AgentId agent, string eventId, string source, string eventType);

    [LoggerMessage(
        EventId = 1004,
        Level = LogLevel.Error,
        Message = "Agent {Agent} couldn't commit its turn for event {EventId} from {Source} of type {EventType}, so the runtime restarts the agent to discard the turn, and then dead-letters the event.")]
    public static partial void CommitFailed(ILogger logger, Exception exception, AgentId agent, string eventId, string source, string eventType);

    [LoggerMessage(
        EventId = 1005,
        Level = LogLevel.Warning,
        Message = "Agent {Agent} failed to answer request {RequestId} from {Source} of type {RequestType}: the asker gets an AgentRequestException with the exception's type and message.")]
    public static partial void RequestFailed(ILogger logger, Exception exception, AgentId agent, string requestId, string source, string requestType);

    [LoggerMessage(
        EventId = 1006,
        Level = LogLevel.Error,
        Message = "Agent {Agent}'s handler of request {RequestId} from {Source} of type {RequestType} didn't return within a deadline after the request gave up on it, as it didn't stop when cancelled: the runtime restarts the agent, which only a restart frees from it.")]
    public static partial void RequestHandlerStuck(ILogger logger, AgentId agent, string requestId, string source, string requestType);

    [LoggerMessage(
        EventId = 1007,
        Level = LogLevel.Debug,
        Message = "Agent {Agent} migrated its state from version {From} to {To}, as it activated: the migration commits with its next journal write.")]
    public static partial void StateMigrated(ILogger logger, AgentId agent, int from, int to);

    [LoggerMessage(
        EventId = 1008,
        Level = LogLevel.Warning,
        Message = "Agent type {AgentType} declares state {Name}, {Declared}, which {Registration}: so the check of its JSON Schema against the revisions that the source tree records doesn't cover it. Declare it in the agent class, with a constant name, where the Oagents source generator registers it, or register it with OagentsOptions.AddState.")]
    public static partial void UnregisteredState(ILogger logger, string agentType, string name, string declared, string registration);

    [LoggerMessage(
        EventId = 1009,
        Level = LogLevel.Warning,
        Message = "Agent type {AgentType} declares more state that isn't registered, such as {Name}, than this silo reports, and the check of the schemas of agents' state doesn't cover it. Declare it in the agent class, with a constant name, where the Oagents source generator registers it, or register it with OagentsOptions.AddState: a name that isn't a constant, which can differ from one agent to the next, can't be registered.")]
    public static partial void MoreUnregisteredState(ILogger logger, string agentType, string name);
}
