using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Oagents.Runtime;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Durable.Messaging.Configuration;
using Orleans.Hosting;
using Orleans.Serialization.Configuration;

namespace Oagents.Hosting;

/// <summary>Adds the Oagents runtime to Orleans silos and clients.</summary>
public static class OagentsHostingExtensions
{
    // The configuration's key for the cluster's name, such as from the environment variable Oagents__ClusterName.
    private const string ClusterNameKey = "Oagents:ClusterName";

    /// <summary>Hosts agents in the silo: journaled state, durable messaging, and the event types and subscriptions.</summary>
    /// <param name="builder">The silo builder.</param>
    /// <param name="configure">Configures the runtime: the same event types and subscriptions as the cluster's clients.</param>
    /// <returns>The silo builder.</returns>
    /// <remarks>
    /// <para>
    /// The silo also needs journal storage, and a Durable Jobs store for scheduled events and redeliveries: Orleans adds them,
    /// such as with <c>AddVolatileJournalStorage</c> and <c>UseInMemoryDurableJobs</c> for tests. The JSON journal needs
    /// metadata for every type that agents keep in their state, such as from a source-generated
    /// <see cref="JsonSerializerContext"/> registered with <c>UseJsonJournalFormat</c>.
    /// </para>
    /// <para>
    /// It sets two of durable messaging's options for agents. An inbox holds 10,000 events, rather than 1,000, so a burst
    /// fills it less often: a sender whose delivery it turns away waits a second or more to retry. And an inbox remembers the
    /// events it handled, to recognize a repeated delivery, for an hour longer than a sender's outbox retries
    /// (<see cref="DurableMessagingOptions.OutboxRetryTimeout"/>): 7 hours, rather than 7 days, since it keeps a record of
    /// every event in its state for one to two of those windows. Configure <see cref="DurableMessagingOptions"/> after this
    /// to change them; a longer <see cref="DurableMessagingOptions.OutboxRetryTimeout"/> needs a longer
    /// <see cref="DurableMessagingOptions.DeduplicationWindow"/> too.
    /// </para>
    /// </remarks>
    public static ISiloBuilder AddOagents(this ISiloBuilder builder, Action<OagentsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddJournaling();
        builder.AddMessaging();
        builder.Services.Configure<DurableMessagingOptions>(static options =>
        {
            options.MaxCapacity = 10_000;
            options.DeduplicationWindow = options.OutboxRetryTimeout + TimeSpan.FromHours(1);
        });
        builder.Services.TryAddSingleton<ContainedFailures>();
        builder.Services.TryAddSingleton<JournalValues>();

        // The state manager journals its own directory and retirement tracker, whose metadata otherwise only Durable Jobs'
        // JSON context brings (spike S5, upstream issue 1).
        builder.Services.Configure<JsonJournalOptions>(options => options.AddTypeInfoResolver(OagentsJournalJsonContext.Default));
        builder.Services.TryAddScoped(static services => new AgentContext(services));

        // The agents' state, whose schemas come from the JSON contracts that the JSON journal writes it with.
        builder.Services.TryAddSingleton<IAgentStates>(static services => new AgentStateRegistry(
            services.GetRequiredService<AgentRuntime>().States.All,
            AgentStateRegistry.ContractsOf(services.GetRequiredService<IOptions<JsonJournalOptions>>().Value.SerializerOptions)));

        // Agents' events of ephemeral topics, which their journal writes release to the silo's publisher.
        builder.Services.AddStateMachine<IEphemeralOutbox, EphemeralOutbox>();
        builder.Services.TryAddSingleton<EphemeralPublisher>();
        builder.Services.AddHostedService(static services => services.GetRequiredService<EphemeralPublisher>());

        // The time zones of the schedules that agent types declare, which the silo's agents work out their occurrences in: as
        // it starts, so that a silo whose image lacks one doesn't.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OagentsOptions>, DeclaredScheduleZones>());
        builder.Services.AddOptions<OagentsOptions>().ValidateOnStart();
        AddShared(builder.Services, configure);
        return builder;
    }

    /// <summary>
    /// Lets the client publish and send events to agents, and watch ephemeral topics, through <see cref="IAgentClient"/>, and
    /// handle the agents' dead letters through <see cref="IDeadLetters"/>.
    /// </summary>
    /// <param name="builder">The client builder.</param>
    /// <param name="configure">Configures the runtime: the same event types and subscriptions as the cluster's silos.</param>
    /// <returns>The client builder.</returns>
    public static IClientBuilder AddOagents(this IClientBuilder builder, Action<OagentsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AddShared(builder.Services, configure);
        return builder;
    }

    private static void AddShared(IServiceCollection services, Action<OagentsOptions>? configure)
    {
        var options = services.AddOptions<OagentsOptions>();

        // The cluster's name can come from configuration, as an Aspire AppHost or a deployment's environment gives it, before
        // the code's configuration, which can set it too.
        options.Configure<IServiceProvider>(static (options, services) =>
        {
            if (services.GetService<IConfiguration>()?[ClusterNameKey] is { Length: > 0 } name)
            {
                options.ClusterName = name;
            }
        });
        if (configure is not null)
        {
            options.Configure(configure);
        }

        // The event types and subscriptions declared with attributes in the assemblies of the agents that Orleans hosts, or
        // that the client references, after those in code.
        options.PostConfigure<IOptions<TypeManifestOptions>>(static (options, manifest) => options.AddAgentAssemblies(manifest.Value.InterfaceImplementations));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IDeclarativeAgentTypes, NoDeclarativeAgentTypes>();
        services.TryAddSingleton<IAgentIdResolver, AgentIdResolver>();
        services.TryAddSingleton<RoutingTables>();
        services.TryAddSingleton<ISubscriptions>(static services => new PolicedSubscriptions(services.GetRequiredService<RoutingTables>(), services.GetRequiredService<AgentRuntime>()));
        services.AddHostedService<RoutingTableFollower>();
        services.TryAddSingleton<OagentsInstruments>();
        services.TryAddSingleton<AgentRuntime>();
        services.TryAddSingleton<IEventTypes>(static services => services.GetRequiredService<AgentRuntime>().Registry);
        services.TryAddSingleton<IAgentClient, AgentClient>();
        services.TryAddSingleton<IDeadLetters, DeadLetters>();

        // The policies that read events' data compile for the event types they apply to, typed by their schemas, as the
        // process starts.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OagentsOptions>, PolicyDataTypes>());
        options.ValidateOnStart();
    }
}

// The state manager's own journaled types (spike S5, upstream issue 1), the subscription registry's, and agents' sent events,
// ordered streams, state versions and schedules.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Subscription))]
[JsonSerializable(typeof(SentEvent))]
[JsonSerializable(typeof(SentDelivery))]
[JsonSerializable(typeof(OrderedStream))]
[JsonSerializable(typeof(HeldEvent))]
[JsonSerializable(typeof(MissedEvents))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(ScheduleEntry))]
internal sealed partial class OagentsJournalJsonContext : JsonSerializerContext;
