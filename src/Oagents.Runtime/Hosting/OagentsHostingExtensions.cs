using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Oagents.Runtime;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Hosting;

namespace Oagents.Hosting;

/// <summary>Adds the Oagents runtime to Orleans silos and clients.</summary>
public static class OagentsHostingExtensions
{
    /// <summary>Hosts agents in the silo: journaled state, durable messaging, and the event types and subscriptions.</summary>
    /// <param name="builder">The silo builder.</param>
    /// <param name="configure">Configures the runtime: the same event types and subscriptions as the cluster's clients.</param>
    /// <returns>The silo builder.</returns>
    /// <remarks>
    /// The silo also needs journal storage, and a Durable Jobs store for scheduled events and redeliveries: Orleans adds them,
    /// such as with <c>AddVolatileJournalStorage</c> and <c>UseInMemoryDurableJobs</c> for tests. The JSON journal needs
    /// metadata for every type that agents keep in their state, such as from a source-generated
    /// <see cref="JsonSerializerContext"/> registered with <c>UseJsonJournalFormat</c>.
    /// </remarks>
    public static ISiloBuilder AddOagents(this ISiloBuilder builder, Action<OagentsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddJournaling();
        builder.AddMessaging();

        // The state manager journals its own directory and retirement tracker, whose metadata otherwise only Durable Jobs'
        // JSON context brings (spike S5, upstream issue 1).
        builder.Services.Configure<JsonJournalOptions>(options => options.AddTypeInfoResolver(OagentsJournalJsonContext.Default));
        builder.Services.TryAddScoped(static services => new AgentContext(services));
        AddShared(builder.Services, configure);
        return builder;
    }

    /// <summary>Lets the client publish and send events to agents through <see cref="IAgentClient"/>.</summary>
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
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IDeclarativeAgentTypes, NoDeclarativeAgentTypes>();
        services.TryAddSingleton<IAgentIdResolver, AgentIdResolver>();
        services.TryAddSingleton<RoutingTables>();
        services.TryAddSingleton<ISubscriptions>(static services => services.GetRequiredService<RoutingTables>());
        services.AddHostedService<RoutingTableFollower>();
        services.TryAddSingleton<AgentRuntime>();
        services.TryAddSingleton<IAgentClient, AgentClient>();
    }
}

// The state manager's own journaled types (spike S5, upstream issue 1), and the subscription registry's.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Subscription))]
internal sealed partial class OagentsJournalJsonContext : JsonSerializerContext;
