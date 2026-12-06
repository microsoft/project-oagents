using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Oagents.Hosting;

namespace Oagents.Generators.Tests;

/// <summary>The generated registrations run: they add to the runtime's options what their assembly declares.</summary>
public sealed class GeneratedCodeTests
{
    private const string Declarations = """
        using System;
        using System.Text.Json;
        using System.Text.Json.Serialization;
        using System.Text.Json.Serialization.Metadata;
        using System.Threading.Tasks;
        using Oagents;

        namespace Contoso.Orders;

        [EventType("com.contoso.orders.placed.v1")]
        public sealed record OrderPlaced(string OrderId);

        [EventType("com.contoso.orders.shipped.v1")]
        public readonly record struct OrderShipped(string OrderId);

        [Agent("billing")]
        public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
        {
            [Subscribe]
            public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
        }

        [Agent("orders.audit")]
        [Subscribe("com.contoso.orders.", Prefix = true)]
        [Subscribe("com.contoso.orders.shipped.v1", Key = "eu \"west\"", Tenant = "contoso")]
        public sealed class AuditAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
        {
            public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
        }
        """;

    [Fact]
    public void TheRegistrationsAddTheEventTypesWithTheirContractsAndTheSubscriptions()
    {
        // A context that reads the payloads' contracts by reflection, as a test stands in for the System.Text.Json generator.
        var assembly = Load($$"""
            {{Declarations}}

            [JsonSerializable(typeof(OrderPlaced))]
            [JsonSerializable(typeof(OrderShipped))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                private static readonly JsonSerializerOptions Reflected = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

                public static OrdersJsonContext Default { get; } = new();

                public override JsonTypeInfo? GetTypeInfo(Type type) => Reflected.GetTypeInfo(type);

                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
            }
            """);

        var options = new OagentsOptions().AddAssembly(assembly);

        Assert.Equal(
            [("com.contoso.orders.placed.v1", "OrderPlaced"), ("com.contoso.orders.shipped.v1", "OrderShipped")],
            options.EventTypes.Select(eventType => (eventType.Name, eventType.PayloadType.Name)));
        Assert.Equal(
            [
                Subscription.ForType("com.contoso.orders.placed.v1", "billing"),
                Subscription.ForPrefix("com.contoso.orders.", "orders.audit"),
                new Subscription(SubscriptionKind.Fixed, "com.contoso.orders.shipped.v1", "orders.audit", "eu \"west\"", "contoso"),
            ],
            options.Subscriptions);
    }

    [Fact]
    public void TheRegistrationsAddTheRequestTypesWithTheirResponsesContractsAndTheirInterleaving()
    {
        var assembly = Load("""
            using System;
            using System.Text.Json;
            using System.Text.Json.Serialization;
            using System.Text.Json.Serialization.Metadata;
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Orders;

            [EventType("com.contoso.orders.status.requested.v1")]
            public sealed record GetStatus(string OrderId);

            public sealed record OrderStatus(string State);

            [EventType("com.contoso.orders.total.requested.v1")]
            public sealed record GetTotal(string OrderId);

            [Agent("orders")]
            public sealed class OrdersAgent(AgentContext context) : Agent(context), IHandleRequest<GetStatus, OrderStatus>, IHandleRequest<GetTotal, decimal?>
            {
                [Interleave]
                public ValueTask<OrderStatus> HandleAsync(GetStatus request, AgentRequestContext context) => default;

                public ValueTask<decimal?> HandleAsync(GetTotal request, AgentRequestContext context) => default;
            }

            [JsonSerializable(typeof(GetStatus))]
            [JsonSerializable(typeof(OrderStatus))]
            [JsonSerializable(typeof(GetTotal))]
            [JsonSerializable(typeof(decimal?))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                private static readonly JsonSerializerOptions Reflected = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

                public static OrdersJsonContext Default { get; } = new();

                public override JsonTypeInfo? GetTypeInfo(Type type) => Reflected.GetTypeInfo(type);

                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
            }
            """);

        var options = new OagentsOptions().AddAssembly(assembly);

        Assert.Equal(
            [("GetStatus", "OrderStatus"), ("GetTotal", "Nullable`1")],
            options.RequestTypes.Select(requestType => (requestType.PayloadType.Name, requestType.ResponseType.Name)));
        Assert.True(options.Interleaves("orders", "com.contoso.orders.status.requested.v1"));
        Assert.False(options.Interleaves("orders", "com.contoso.orders.total.requested.v1"));
    }

    [Fact]
    public void TheRegistrationsAddTheUpcastersThatLeadToWhatAgentsHandle()
    {
        var assembly = Load("""
            using System;
            using System.Text.Json;
            using System.Text.Json.Serialization;
            using System.Text.Json.Serialization.Metadata;
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Orders;

            [EventType("com.contoso.orders.placed.v1")]
            public sealed record OrderPlacedV1(string OrderId);

            [EventType("com.contoso.orders.placed.v2")]
            public sealed record OrderPlaced(string OrderId, string Channel) : IUpcastFrom<OrderPlacedV1, OrderPlaced>
            {
                static OrderPlaced IUpcastFrom<OrderPlacedV1, OrderPlaced>.Upcast(OrderPlacedV1 previous) => new(previous.OrderId, "web");
            }

            [Agent("billing")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }

            [JsonSerializable(typeof(OrderPlacedV1))]
            [JsonSerializable(typeof(OrderPlaced))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                private static readonly JsonSerializerOptions Reflected = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

                public static OrdersJsonContext Default { get; } = new();

                public override JsonTypeInfo? GetTypeInfo(Type type) => Reflected.GetTypeInfo(type);

                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
            }
            """);

        var options = new OagentsOptions().AddAssembly(assembly);

        var upcaster = Assert.Single(options.Upcasters);
        Assert.Equal(("OrderPlacedV1", "OrderPlaced"), (upcaster.From.Name, upcaster.To.Name));
        var previous = Activator.CreateInstance(upcaster.From, "o-1")!;
        Assert.Equal(Activator.CreateInstance(upcaster.To, "o-1", "web"), upcaster.Apply(previous));
        Assert.Equal(2, options.BuildEventTypes().Count);
    }

    [Fact]
    public void ARegistrationWhoseContextHasNoContractForItsPayloadFails()
    {
        var assembly = Load($$"""
            {{Declarations}}

            [JsonSerializable(typeof(OrderPlaced))]
            [JsonSerializable(typeof(OrderShipped))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                public static OrdersJsonContext Default { get; } = new();

                public override JsonTypeInfo? GetTypeInfo(Type type) => null;

                protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
            }
            """);

        var failed = Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddAssembly(assembly));
        Assert.Equal("Contoso.Orders.OrdersJsonContext has no JSON contract for Contoso.Orders.OrderPlaced.", failed.Message);
    }

    [Fact]
    public void AnAssemblyOfAgentsThatTheGeneratorDidntBuildIsRefused()
    {
        // Built without the generator, its [Subscribe] would route nothing, silently.
        var agents = Generation.Compile("Contoso.Unbuilt", """
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Unbuilt;

            [Agent("unbuilt")]
            [Subscribe("com.contoso.orders.placed.v1")]
            public sealed class UnbuiltAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
            {
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }
            """);
        var agent = Load(agents).GetType("Contoso.Unbuilt.UnbuiltAgent", throwOnError: true)!;

        var refused = Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddAgentAssemblies([agent]));
        Assert.StartsWith("Assembly 'Contoso.Unbuilt' has agents, but no Oagents registrations: the Oagents source generator", refused.Message, StringComparison.Ordinal);
    }

    // Generates the source's registrations, and loads the assembly into a context of its own, which shares the runtime's.
    private static Assembly Load(string source)
    {
        var generated = Generation.Run(Generation.Compile("Contoso.Orders", source));
        Assert.Empty(generated.Diagnostics);
        return Load(generated.Output);
    }

    private static Assembly Load(Compilation compilation)
    {
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        image.Position = 0;
        return new AssemblyLoadContext(name: null, isCollectible: true).LoadFromStream(image);
    }
}
