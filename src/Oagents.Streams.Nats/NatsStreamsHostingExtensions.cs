using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Oagents.Runtime;
using Orleans.Configuration;
using Oagents.Streams.Nats;

namespace Oagents.Hosting;

/// <summary>
/// Adds Oagents' stream transport and journal tap on NATS JetStream, and its ephemeral transport on core NATS, to silos and
/// clients.
/// </summary>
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
        AddTransport(builder.Services, configure);
        AddSiloLimits(builder.Services);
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
        AddTransport(builder.Services, configure);
        return builder;
    }

    /// <summary>
    /// Hands every event that the silo's agents' turns commit to a journal tap on NATS JetStream: a stream of its own, in
    /// structured JSON, which readers in any language replay. Add it to every silo.
    /// </summary>
    /// <param name="builder">The silo builder.</param>
    /// <param name="configure">
    /// Configures the transport's options, which the stream transport shares, if the silo has it: the same in every silo.
    /// </param>
    /// <returns>The silo builder.</returns>
    /// <remarks>
    /// The tap has the events that agents publish, on any topic, and send, themselves included, once their turns commit:
    /// at least once, in no particular order. A client's events reach it through the agents that they cause to send events.
    /// </remarks>
    public static ISiloBuilder AddNatsJournalTap(this ISiloBuilder builder, Action<NatsStreamOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddShared(builder.Services, configure);
        AddSiloLimits(builder.Services);
        builder.Services.TryAddSingleton<NatsJournalTap>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IJournalTap, NatsJournalTap>(static services => services.GetRequiredService<NatsJournalTap>()));
        return builder;
    }

    /// <summary>
    /// Carries the ephemeral topics' events on core NATS: those that the silo's agents publish, once their turns commit, and
    /// those that NATS has for the silo's subscribers, which the cluster's silos share.
    /// </summary>
    /// <param name="builder">The silo builder.</param>
    /// <param name="configure">
    /// Configures the transport's options, which the stream transport and the journal tap share, if the silo has them: the same in
    /// every silo and client.
    /// </param>
    /// <returns>The silo builder.</returns>
    /// <remarks>
    /// Each event goes on its type's subject, <c>oagents.{cluster}.ephemeral.{type}</c>, in CloudEvents' structured JSON format,
    /// where any process with access to NATS, in any language, reads it and publishes others. A silo makes one attempt to
    /// deliver each to each subscriber's inbox, and nothing keeps it, nor tries it again: it's lost while NATS, a silo or a
    /// receiver is away or full.
    /// </remarks>
    public static ISiloBuilder AddNatsEphemeralTopics(this ISiloBuilder builder, Action<NatsStreamOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddEphemeral(builder.Services, configure);
        builder.Services.AddHostedService<NatsEphemeralDispatch>();
        return builder;
    }

    /// <summary>Publishes the client's events of ephemeral topics on core NATS, and watches them there.</summary>
    /// <param name="builder">The client builder.</param>
    /// <param name="configure">
    /// Configures the transport's options, which the stream transport shares, if the client has it: the same in every silo and
    /// client.
    /// </param>
    /// <returns>The client builder.</returns>
    public static IClientBuilder AddNatsEphemeralTopics(this IClientBuilder builder, Action<NatsStreamOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddEphemeral(builder.Services, configure);
        return builder;
    }

    private static void AddEphemeral(IServiceCollection services, Action<NatsStreamOptions>? configure)
    {
        AddShared(services, configure);
        services.TryAddSingleton<NatsEphemeralTransport>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEphemeralTransport, NatsEphemeralTransport>(static services => services.GetRequiredService<NatsEphemeralTransport>()));
    }

    // An outbox waits for a publisher's answer within Orleans' response timeout, then tries again: a publish that went on
    // longer would overlap the next, as while NATS doesn't read.
    private static void AddSiloLimits(IServiceCollection services) =>
        services.AddOptions<NatsStreamOptions>().Validate<IOptions<SiloMessagingOptions>>(
            static (options, messaging) => options.PublishTimeout < messaging.Value.ResponseTimeout,
            "NatsStreamOptions.PublishTimeout must be shorter on silos than Orleans' response timeout, SiloMessagingOptions.ResponseTimeout, within which an outbox expects a publisher's answer.");

    private static void AddTransport(IServiceCollection services, Action<NatsStreamOptions>? configure)
    {
        AddShared(services, configure);
        services.TryAddSingleton<NatsStreamTransport>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStreamTransport, NatsStreamTransport>(static services => services.GetRequiredService<NatsStreamTransport>()));
    }

    private static void AddShared(IServiceCollection services, Action<NatsStreamOptions>? configure)
    {
        var options = services.AddOptions<NatsStreamOptions>()
            .Validate(static options => options.Concurrency > 0, "NatsStreamOptions.Concurrency must be at least 1.")
            .Validate(static options => options.MaxAckPending > 0, "NatsStreamOptions.MaxAckPending must be at least 1.")
            .Validate(static options => options.AckWait > TimeSpan.Zero, "NatsStreamOptions.AckWait must be positive.")
            .Validate(static options => options.Replicas > 0, "NatsStreamOptions.Replicas must be at least 1.")
            .Validate(static options => options.JournalTapMaxAge > TimeSpan.Zero, "NatsStreamOptions.JournalTapMaxAge must be positive.")
            .Validate(static options => options.PublishTimeout > TimeSpan.Zero && options.PublishTimeout <= TimeSpan.FromDays(1), "NatsStreamOptions.PublishTimeout must be positive, and at most a day.")
            .ValidateOnStart();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton<NatsStreams>();
    }
}
