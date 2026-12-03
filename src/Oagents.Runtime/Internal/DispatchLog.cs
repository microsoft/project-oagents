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
}
