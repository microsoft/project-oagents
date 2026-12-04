using Oagents.Hosting;

namespace Oagents.Runtime.Tests;

/// <summary>How long a retry waits, and which policy a handler gets.</summary>
public sealed class RetryPolicyTests
{
    [Fact]
    public void ADelayDoublesFromTheFirstUpToTheLongest()
    {
        var policy = new RetryPolicy { FirstDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(10) };
        Assert.Equal([2, 4, 8, 10, 10], Enumerable.Range(2, 5).Select(attempt => policy.DelayBefore(attempt).TotalSeconds));

        // The default's last attempt comes about 8.5 minutes after the first.
        var total = Enumerable.Range(2, RetryPolicy.Default.MaxAttempts - 1).Sum(attempt => RetryPolicy.Default.DelayBefore(attempt).TotalSeconds);
        Assert.Equal((10, 1, 300, 511), (RetryPolicy.Default.MaxAttempts, RetryPolicy.Default.FirstDelay.TotalSeconds, RetryPolicy.Default.MaxDelay.TotalSeconds, total));
        Assert.Equal(1, RetryPolicy.None.MaxAttempts);

        // A longest delay below the first is raised to it.
        Assert.Equal(TimeSpan.FromSeconds(5), new RetryPolicy { FirstDelay = TimeSpan.FromSeconds(5), MaxDelay = TimeSpan.FromSeconds(1) }.MaxDelay);
    }

    [Fact]
    public void APolicyMakesAnAttemptAndWaitsASecondAtLeast()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { MaxAttempts = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { FirstDelay = TimeSpan.FromMilliseconds(999) });
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetryPolicy { MaxDelay = TimeSpan.FromMilliseconds(999) });
        Assert.Throws<ArgumentOutOfRangeException>(() => RetryPolicy.Default.DelayBefore(1));
    }

    [Fact]
    public void AHandlersPolicyComesBeforeItsAgentTypesAndTheirsBeforeTheDefault()
    {
        var handler = new RetryPolicy { MaxAttempts = 2 };
        var agentType = new RetryPolicy { MaxAttempts = 3 };
        var fallback = new RetryPolicy { MaxAttempts = 4 };
        var options = new OagentsOptions { RetryPolicy = fallback }
            .SetRetryPolicy("billing", agentType)
            .SetRetryPolicy("billing", "com.contoso.orders.placed.v1", handler);

        Assert.Same(handler, options.RetryPolicyFor("billing", "com.contoso.orders.placed.v1"));
        Assert.Same(agentType, options.RetryPolicyFor("billing", "com.contoso.orders.cancelled.v1"));
        Assert.Same(fallback, options.RetryPolicyFor("ledger", "com.contoso.orders.placed.v1"));

#pragma warning disable OAG0008, OAG0010 // The runtime's own checks of the names that the analyzers check at compile time.
        Assert.Throws<ArgumentException>(() => options.SetRetryPolicy("Billing!", agentType));
        Assert.Throws<ArgumentException>(() => options.SetRetryPolicy("billing", "orders", handler));
#pragma warning restore OAG0008, OAG0010
        Assert.Throws<ArgumentNullException>(() => options.SetRetryPolicy("billing", null!));
        Assert.Throws<ArgumentNullException>(() => options.RetryPolicy = null!);
    }
}
