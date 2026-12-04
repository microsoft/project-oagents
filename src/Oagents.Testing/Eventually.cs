namespace Oagents.Testing;

/// <summary>Waits for what happens eventually in a cluster: reads something again until it's done, or the time is up.</summary>
public static class Eventually
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Reads a value until it's done or the time is up, and returns the last value read, for the test to assert. A read that
    /// throws, as while an agent restarts, is read again until the time is up, when it throws.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="read">Reads the value.</param>
    /// <param name="done">Whether the value is done.</param>
    /// <param name="timeout">How long to read: 15 seconds, unless set.</param>
    /// <param name="cancellationToken">Stops reading.</param>
    /// <returns>The value that's done, or the last value read.</returns>
    public static async Task<T> ReadAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(done);
        var deadline = TimeProvider.System.GetTimestamp() + (long)((timeout ?? DefaultTimeout).TotalSeconds * TimeProvider.System.TimestampFrequency);
        while (true)
        {
            T value;
            try
            {
                value = await read().ConfigureAwait(false);
            }
            catch (Exception) when (TimeProvider.System.GetTimestamp() <= deadline && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(Interval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (done(value) || TimeProvider.System.GetTimestamp() > deadline)
            {
                return value;
            }

            await Task.Delay(Interval, cancellationToken).ConfigureAwait(false);
        }
    }
}
