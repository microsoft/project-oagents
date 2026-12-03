using System.Collections.Concurrent;
using Spikes.MafParity.Hosting;
using Spikes.MafParity.Workflows;

namespace Spikes.MafParity.Scenarios;

/// <summary>A review request sent to the human reviewer.</summary>
public sealed record Notification(string WorkflowId, int Round, string Title);

/// <summary>A notice to the reviewer that a review's deadline passed.</summary>
public sealed record ExpiryNotice(string WorkflowId, int Round);

/// <summary>An article published to the content management system.</summary>
public sealed record Publication(string WorkflowId, string Title, string Content);

/// <summary>
/// The content workflow's external services: a reviewer notifier and a content management system. Like a well-behaved HTTP
/// API, both deduplicate requests by idempotency key. Every silo shares one instance, so its records survive a silo crash.
/// </summary>
public sealed class ContentServices
{
    private readonly ConcurrentDictionary<string, Notification> _notificationsByKey = new();
    private readonly ConcurrentQueue<Notification> _notifications = new();
    private readonly ConcurrentDictionary<string, ExpiryNotice> _expiriesByKey = new();
    private readonly ConcurrentQueue<ExpiryNotice> _expiries = new();
    private readonly ConcurrentDictionary<string, Publication> _publicationsByKey = new();
    private readonly ConcurrentQueue<Publication> _publications = new();
    private readonly ConcurrentQueue<Hold> _expiryHolds = new();
    private readonly ConcurrentQueue<Hold> _answerHolds = new();
    private readonly ConcurrentBag<Hold> _holds = [];
    private int _notifyRequests;

    public int NotifyRequests => Volatile.Read(ref _notifyRequests);

    /// <summary>The distinct notifications, in the order they were first received.</summary>
    public IReadOnlyList<Notification> Notifications => [.. _notifications];

    /// <summary>The distinct expiry notices, in the order they were first received.</summary>
    public IReadOnlyList<ExpiryNotice> ExpiryNotices => [.. _expiries];

    /// <summary>The distinct publications, in the order they were first received.</summary>
    public IReadOnlyList<Publication> Publications => [.. _publications];

    /// <summary>Holds the next expiry notice, before it is sent, until the hold is released.</summary>
    public Hold HoldNextExpiryNotice()
    {
        var hold = new Hold();
        _holds.Add(hold);
        _expiryHolds.Enqueue(hold);
        return hold;
    }

    /// <summary>
    /// Holds the review API's next accepted response, once its signal has committed, until the hold is released: the API's
    /// request stays open, as it does while a slow journal write commits it.
    /// </summary>
    public Hold HoldNextAcceptedAnswer()
    {
        var hold = new Hold();
        _holds.Add(hold);
        _answerHolds.Enqueue(hold);
        return hold;
    }

    /// <summary>The review API calls this once it has accepted a response, so a test can hold it there.</summary>
    public async Task AnswerAcceptedAsync(CancellationToken cancellationToken)
    {
        if (_answerHolds.TryDequeue(out var hold))
        {
            await hold.WaitAsync(cancellationToken);
        }
    }

    public Task NotifyAsync(string idempotencyKey, string workflowId, int round, GeneratedContent content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _notifyRequests);
        Record(_notificationsByKey, _notifications, idempotencyKey, new Notification(workflowId, round, content.Title));
        return Task.CompletedTask;
    }

    public async Task NotifyExpiredAsync(string idempotencyKey, string workflowId, int round, CancellationToken cancellationToken)
    {
        if (_expiryHolds.TryDequeue(out var hold))
        {
            await hold.WaitAsync(cancellationToken);
        }

        Record(_expiriesByKey, _expiries, idempotencyKey, new ExpiryNotice(workflowId, round));
    }

    public Task PublishAsync(string idempotencyKey, string workflowId, GeneratedContent content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        Record(_publicationsByKey, _publications, idempotencyKey, new Publication(workflowId, content.Title, content.Content));
        return Task.CompletedTask;
    }

    /// <summary>Lets every held call continue.</summary>
    public void ReleaseAll()
    {
        foreach (var hold in _holds)
        {
            hold.Release();
        }
    }

    private static void Record<T>(ConcurrentDictionary<string, T> byKey, ConcurrentQueue<T> records, string idempotencyKey, T record)
    {
        if (byKey.TryAdd(idempotencyKey, record))
        {
            records.Enqueue(record);
        }
    }
}
