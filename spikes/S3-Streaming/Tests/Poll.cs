namespace Spikes.Streaming.Tests;

public static class Poll
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The condition wasn't met within {timeout}.");
            }

            await Task.Delay(10, cancellationToken);
        }
    }
}
