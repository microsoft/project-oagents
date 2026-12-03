namespace Oagents;

/// <summary>How the runtime retries an event whose handler throws: how many attempts it makes, and how long it waits between them.</summary>
/// <remarks>
/// <para>
/// The runtime waits <see cref="FirstDelay"/> before the second attempt and twice as long before each attempt after that, up
/// to <see cref="MaxDelay"/>, plus up to a quarter more at random, so that agents that fail together don't retry together.
/// After the last attempt it dead-letters the event; a handler that throws <see cref="PermanentFailureException"/>
/// dead-letters it at once. The agent goes on with its other events meanwhile.
/// </para>
/// <para>
/// A retry is a copy of the event that the agent sends itself, with its delay, in the same journal write that ends the failed
/// attempt: so it survives a restart, and it waits at least a second, as every scheduled delivery does.
/// </para>
/// </remarks>
public sealed record RetryPolicy
{
    /// <summary>The shortest delay between attempts.</summary>
    public static readonly TimeSpan ShortestDelay = TimeSpan.FromSeconds(1);

    private readonly int _maxAttempts = 10;
    private readonly TimeSpan _firstDelay = ShortestDelay;
    private readonly TimeSpan _maxDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets the default policy: 10 attempts, waiting 1 second before the second and doubling to 5 minutes at most, so the
    /// last attempt comes about 8.5 minutes after the first.
    /// </summary>
    public static RetryPolicy Default { get; } = new();

    /// <summary>Gets a policy that makes one attempt: the event is dead-lettered as soon as its handler throws.</summary>
    public static RetryPolicy None { get; } = new() { MaxAttempts = 1 };

    /// <summary>Gets how many attempts the runtime makes at most, the first one included: at least 1, and 10 by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxAttempts
    {
        get => _maxAttempts;
        init => _maxAttempts = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(MaxAttempts), value, "A policy makes at least one attempt.");
    }

    /// <summary>Gets how long the runtime waits before the second attempt: at least 1 second, and 1 second by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than <see cref="ShortestDelay"/>.</exception>
    public TimeSpan FirstDelay
    {
        get => _firstDelay;
        init => _firstDelay = value >= ShortestDelay
            ? value
            : throw new ArgumentOutOfRangeException(nameof(FirstDelay), value, "A retry waits at least a second, as every scheduled delivery does.");
    }

    /// <summary>
    /// Gets the longest the runtime waits between attempts, before the random part: 5 minutes by default, and never less than
    /// <see cref="FirstDelay"/>, which it is raised to.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than <see cref="ShortestDelay"/>.</exception>
    public TimeSpan MaxDelay
    {
        get => _maxDelay > _firstDelay ? _maxDelay : _firstDelay;
        init => _maxDelay = value >= ShortestDelay
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxDelay), value, "A retry waits at least a second, as every scheduled delivery does.");
    }

    /// <summary>The delay before an attempt after the first, before the random part.</summary>
    internal TimeSpan DelayBefore(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 2);
        var delay = FirstDelay;
        for (var next = 2; next < attempt && delay < MaxDelay; next++)
        {
            delay *= 2;
        }

        return delay < MaxDelay ? delay : MaxDelay;
    }
}
