using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Oagents.Runtime;
using Oagents.Streams.Nats;

namespace Oagents.Hosting;

/// <summary>Adds Oagents' stream transport on NATS JetStream to silos and clients.</summary>
public static class NatsStreamsHostingExtensions
{
    /// <summary>
    /// Publishes the silo's agents' events of stream topics to NATS JetStream, and dispatches the stream's events to their
    /// subscribers: the cluster's silos share the stream's events.
    /// </summary>
    /// <param name="builder">The silo builder.</param>
    /// <param name="configure">Configures the transport: the same in every silo and client.</param>
    /// <returns>The silo builder.</returns>
    public static ISiloBuilder AddNatsStreams(this ISiloBuilder builder, Action<NatsStreamOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddShared(builder.Services, configure);
        builder.Services.AddHostedService<NatsStreamDispatch>();
        return builder;
    }

    /// <summary>Publishes the client's events of stream topics to NATS JetStream.</summary>
    /// <param name="builder">The client builder.</param>
    /// <param name="configure">Configures the transport: the same in every silo and client.</param>
    /// <returns>The client builder.</returns>
    public static IClientBuilder AddNatsStreams(this IClientBuilder builder, Action<NatsStreamOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddShared(builder.Services, configure);
        return builder;
    }

    private static void AddShared(IServiceCollection services, Action<NatsStreamOptions>? configure)
    {
        var options = services.AddOptions<NatsStreamOptions>()
            .Validate(static options => options.Concurrency > 0, "NatsStreamOptions.Concurrency must be at least 1.")
            .Validate(static options => options.MaxAckPending > 0, "NatsStreamOptions.MaxAckPending must be at least 1.")
            .Validate(static options => options.AckWait > TimeSpan.Zero, "NatsStreamOptions.AckWait must be positive.")
            .Validate(static options => options.Replicas > 0, "NatsStreamOptions.Replicas must be at least 1.");
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton<NatsStreams>();
        services.TryAddSingleton<NatsStreamTransport>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStreamTransport, NatsStreamTransport>(static services => services.GetRequiredService<NatsStreamTransport>()));
    }
}
