namespace Spikes.Kubernetes.Tests.Infrastructure;

public static class Poll
{
    /// <summary>Polls until <paramref name="condition"/> holds; a check that throws counts as false, because clusters in flux fail calls.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan timeout, CancellationToken cancellationToken, TimeSpan? interval = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        Exception? last = null;
        while (true)
        {
            try
            {
                if (await condition())
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                last = exception;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The condition wasn't met within {timeout}.", last);
            }

            await Task.Delay(interval ?? TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }
}
