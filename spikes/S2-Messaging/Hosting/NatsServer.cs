using NATS.Client.Core;
using NATS.Client.JetStream;

namespace Spikes.Messaging.Hosting;

/// <summary>The NATS server with JetStream which the stream tests use: <c>docker run -p 4222:4222 nats -js</c>.</summary>
public static class NatsServer
{
    private static readonly Lazy<Task<bool>> Availability = new(ProbeAsync);

    /// <summary>The server URL, from <c>OAGENTS_NATS_URL</c>.</summary>
    public static string Url { get; } = Environment.GetEnvironmentVariable("OAGENTS_NATS_URL") is { Length: > 0 } url ? url : "nats://localhost:4222";

    /// <summary>Whether <c>OAGENTS_NATS_URL</c> names a server, so that tests fail rather than skip when it doesn't answer (CI sets it).</summary>
    public static bool IsRequired { get; } = Environment.GetEnvironmentVariable("OAGENTS_NATS_URL") is { Length: > 0 };

    public static NatsOpts ClientOptions => NatsOpts.Default with { Url = Url };

    public static Task<bool> IsAvailableAsync() => Availability.Value;

    public static async Task DeleteStreamAsync(string stream)
    {
        await using var connection = new NatsConnection(ClientOptions);
        try
        {
            await new NatsJSContext(connection).DeleteStreamAsync(stream);
        }
        catch (NatsJSApiException exception) when (exception.Error.Code == 404)
        {
        }
    }

    /// <summary>Lowers a stream's maximum message size, so that JetStream rejects larger messages.</summary>
    public static async Task LimitMessageSizeAsync(string stream, int maxBytes)
    {
        await using var connection = new NatsConnection(ClientOptions);
        var context = new NatsJSContext(connection);
        var existing = await context.GetStreamAsync(stream);
        await context.UpdateStreamAsync(existing.Info.Config with { MaxMsgSize = maxBytes });
    }

    private static async Task<bool> ProbeAsync()
    {
        try
        {
            await using var connection = new NatsConnection(ClientOptions with { ConnectTimeout = TimeSpan.FromSeconds(2) });
            await connection.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await new NatsJSContext(connection).GetAccountInfoAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            return true;
        }
        catch (Exception exception) when (exception is NatsException or TimeoutException)
        {
            return false;
        }
    }
}
