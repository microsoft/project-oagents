using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Oagents.Generators.Tests;

/// <summary>
/// The analyzers report the names that the runtime would reject, and agent classes that it couldn't host as they're written
/// (<c>docs/vnext/diagnostics.md</c>).
/// </summary>
public sealed class AnalyzerTests
{
    private const string Usings = """
        using System;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.DependencyInjection;
        using Oagents;
        using Oagents.Hosting;
        using Orleans.Durable.Journaling;
        using Orleans.Runtime;
        """;

    private const string Orders = """
        [EventType("com.contoso.orders.placed.v1")]
        public sealed record OrderPlaced(string OrderId);

        [EventType("com.contoso.orders.shipped.v1")]
        public sealed record OrderShipped(string OrderId);

        public sealed record Note(string Text);
        """;

    [Fact]
    public async Task OAG0008_AnEventTypeNameThatBreaksTheNamingConvention()
    {
        var reported = await Analyze("""
            [EventType("orders-placed")]
            public sealed record Placed;

            [Agent("billing")]
            [Subscribe("Com.Contoso.Orders.Placed.V1")]
            [Subscribe("com.contoso.orders.placed.v1")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
            {
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }

            public static class Setup
            {
                private const string Prefix = "com.contoso.orders";

                public static async Task Configure(OagentsOptions options, string configured, IAgentClient client)
                {
                    options.Subscribe("orders.placed", "billing");
                    options.Subscribe(agentType: "billing", eventType: Prefix + ".placed");
                    options.AddOrderedTopic($"{Prefix}.placed.v0");
                    options.SetRetryPolicy("billing", "com..orders.placed.v1", new RetryPolicy());
                    options.AddEventType<Note>("com.contoso.notes.Taken.v1", null!);
                    _ = new TopicId("com.contoso.orders.placed.v01", "order-1");
                    _ = Subscription.ForType("com.contoso.orders.", "billing");
                    _ = Subscription.ForAgent("com.contoso.v1", new AgentId("billing", "1"));
                    _ = new Subscription(SubscriptionKind.Fixed, "com.contoso.orders.", "billing");
                    await using var watch = await client.WatchAsync("com.contoso.orders");

                    // Not reported: names, names that aren't constants, CloudEvents types, the validators' candidates, the
                    // arguments of other APIs, and a watch's prefix.
                    options.Subscribe("com.contoso.orders.placed.v1", "billing");
                    await using var placed = await client.WatchAsync("com.contoso.orders.placed.v1");
                    await using var orders = await client.WatchAsync("com.contoso.orders.");
                    options.Subscribe(configured, "billing");
                    _ = AgentEvent.Create("1", "orders-placed", "/orders", new Note("text"), null!);
                    _ = EventTypeName.IsValid("orders") || EventTypeName.IsValidPrefix("orders") || AgentId.IsValidType("Billing");
                    Publish("orders");
                }

                private static void Publish(string eventType) => _ = eventType;
            }
            """);

        Assert.Equal(
            [
                ("OAG0008", "\"orders-placed\""),
                ("OAG0008", "\"Com.Contoso.Orders.Placed.V1\""),
                ("OAG0008", "\"orders.placed\""),
                ("OAG0008", "Prefix + \".placed\""),
                ("OAG0008", "$\"{Prefix}.placed.v0\""),
                ("OAG0008", "\"com..orders.placed.v1\""),
                ("OAG0008", "\"com.contoso.notes.Taken.v1\""),
                ("OAG0008", "\"com.contoso.orders.placed.v01\""),
                ("OAG0008", "\"com.contoso.orders.\""),
                ("OAG0008", "\"com.contoso.v1\""),
                ("OAG0008", "\"com.contoso.orders.\""),
                ("OAG0008", "\"com.contoso.orders\""),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.StartsWith("'orders-placed' isn't an event type name", reported[0].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OAG0009_AnEventTypePrefixThatIsntWholeSegments()
    {
        var reported = await Analyze("""
            [Agent("billing")]
            [Subscribe("com.contoso.orders", Prefix = true)]
            [Subscribe("com.contoso.orders.", Prefix = true)]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
            {
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }

            public static class Setup
            {
                public static async Task Configure(SubscriptionKind kind, IAgentClient client)
                {
                    _ = Subscription.ForPrefix("com.contoso.ord", "billing");
                    _ = Subscription.ForPrefix(".", "billing");
                    _ = new Subscription(SubscriptionKind.Prefix, "com.contoso.orders.placed.v1", "billing");
                    _ = new Subscription((SubscriptionKind)1, "com.contoso", "billing");
                    await using var watch = await client.WatchAsync("com..contoso.");

                    // Not reported: prefixes, and the names of subscriptions whose kind isn't a constant.
                    _ = Subscription.ForPrefix("com.", "billing");
                    _ = new Subscription(SubscriptionKind.Prefix, "com.contoso.orders.", "billing");
                    _ = new Subscription(kind, "anything", "billing");
                }
            }
            """);

        Assert.Equal(
            [
                ("OAG0009", "\"com.contoso.orders\""),
                ("OAG0009", "\"com.contoso.ord\""),
                ("OAG0009", "\".\""),
                ("OAG0009", "\"com.contoso.orders.placed.v1\""),
                ("OAG0009", "\"com.contoso\""),
                ("OAG0009", "\"com..contoso.\""),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
    }

    [Fact]
    public async Task OAG0010_AnAgentTypeThatIsntADnsSubdomain()
    {
        var reported = await Analyze($$"""
            [Agent("Billing")]
            public sealed class BillingAgent(AgentContext context) : Agent(context);

            [Agent("marketing.writer")]
            public sealed class WriterAgent(AgentContext context) : Agent(context);

            public static class Setup
            {
                public static void Configure(OagentsOptions options, Oagents.Runtime.IDeclarativeAgentTypes types)
                {
                    options.SetRetryPolicy("billing_agent", new RetryPolicy());
                    options.Subscribe("com.contoso.orders.placed.v1", "billing-");
                    _ = new AgentId("-billing", "1");
                    _ = Subscription.ForType("com.contoso.orders.placed.v1", "billing..eu");
                    _ = new AgentId("{{new string('a', 64)}}", "1");

                    // Not reported: agent types, the longest included, and a lookup's candidate, which it answers for.
                    _ = new AgentId("{{new string('a', 63)}}", "1");
                    _ = Subscription.ForPrefix("com.contoso.", "orders.audit");
                    _ = types.Contains("Billing");
                }
            }
            """);

        Assert.Equal(
            [
                ("OAG0010", "\"Billing\""),
                ("OAG0010", "\"billing_agent\""),
                ("OAG0010", "\"billing-\""),
                ("OAG0010", "\"-billing\""),
                ("OAG0010", "\"billing..eu\""),
                ("OAG0010", $"\"{new string('a', 64)}\""),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
    }

    [Fact]
    public async Task OAG0011_AnEventTypeNameThatDoesntEndInAPastTenseVerb()
    {
        var reported = await Analyze("""
            [EventType("com.contoso.orders.place.v1")]
            public sealed record PlaceOrder(string OrderId);

            [EventType("com.contoso.beds.bed.v1")]
            public sealed record Bed;

            // Past tenses, regular and irregular, and of a word's last part.
            [EventType("com.contoso.steps.step-taken.v1")]
            public sealed record StepTaken;

            [EventType("com.contoso.mail.sent.v1")]
            public sealed record MailSent;

            [EventType("com.contoso.search.index-rebuilt.v1")]
            public sealed record IndexRebuilt;

            [EventType("com.contoso.v2.orders.seen.v12")]
            public sealed record OrderSeen;

            public static class Setup
            {
                public static void Configure(OagentsOptions options)
                {
                    options.AddEventType<Note>("com.contoso.notes.take.v1", null!);

                    // Not reported: names that refer to an event type, rather than define it.
                    options.Subscribe("com.contoso.notes.take.v1", "notes");
                    options.AddOrderedTopic("com.contoso.notes.take.v1");
                }
            }

            [Agent("notes")]
            [Subscribe("com.contoso.notes.take.v1")]
            public sealed class NotesAgent(AgentContext context) : Agent(context), IHandle<Note>
            {
                public ValueTask HandleAsync(Note note, EventContext context) => default;
            }
            """);

        Assert.Equal(
            [
                ("OAG0011", "\"com.contoso.orders.place.v1\""),
                ("OAG0011", "\"com.contoso.beds.bed.v1\""),
                ("OAG0011", "\"com.contoso.notes.take.v1\""),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity));
        Assert.Equal(
            ["place", "bed", "take"],
            reported.Select(diagnostic => Regex.Match(diagnostic.GetMessage(), "ends in '([^']*)'").Groups[1].Value));
    }

    [Fact]
    public async Task OAG0012_AnAgentClassWithoutAgentType()
    {
        var reported = await Analyze("""
            // Nor are its subscriptions reported as unhandled: they subscribe nothing, which the generator reports (OAG0001).
            [Subscribe("com.contoso.orders.shipped.v1")]
            public sealed class Unnamed(AgentContext context) : Agent(context);

            public abstract class AgentBase(AgentContext context) : Agent(context);

            public sealed class Derived(AgentContext context) : AgentBase(context);

            public static class Outer
            {
                public sealed class Nested(AgentContext context) : Agent(context);
            }

            public sealed partial class Split(AgentContext context) : Agent(context);

            public sealed partial class Split;

            // Not reported: classes that can't be agents, which an agent's class can derive from, agent classes, and
            // other classes.
            public class Generic<T>(AgentContext context) : Agent(context);

            [Agent("named")]
            public sealed class Named(AgentContext context) : Generic<string>(context);

            public sealed class NotAnAgent;
            """);

        Assert.Equal(
            [("OAG0012", "Unnamed"), ("OAG0012", "Derived"), ("OAG0012", "Nested"), ("OAG0012", "Split")],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.StartsWith("'Contoso.Tests.Unnamed' derives from Agent, but has no [Agent]", reported[0].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OAG0013_AnAgentTypeOnAClassThatCantBeAnAgent()
    {
        var reported = await Analyze("""
            [Agent("not-an-agent")]
            public sealed class NotAnAgent;

            [Agent("abstract")]
            public abstract class AbstractAgent(AgentContext context) : Agent(context);

            [Agent("generic")]
            public sealed class GenericAgent<T>(AgentContext context) : Agent(context);

            public sealed class Outer<T>
            {
                [Agent("nested")]
                public sealed class NestedAgent(AgentContext context) : Agent(context);
            }

            // Not reported: an agent class that derives from one of them, since [Agent] isn't inherited.
            [Agent("concrete")]
            public sealed class ConcreteAgent(AgentContext context) : AbstractAgent(context);
            """);

        Assert.Equal(
            [
                ("OAG0013", "Agent(\"not-an-agent\")"),
                ("OAG0013", "Agent(\"abstract\")"),
                ("OAG0013", "Agent(\"generic\")"),
                ("OAG0013", "Agent(\"nested\")"),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Equal(
            ["it doesn't derive from Agent", "it's abstract", "it's generic", "it's generic"],
            reported.Select(diagnostic => Reason(diagnostic.GetMessage())));

        static string Reason(string message)
        {
            var since = message.IndexOf(", since ", StringComparison.Ordinal) + ", since ".Length;
            return message[since..message.IndexOf(':', since)];
        }
    }

    [Fact]
    public async Task OAG0014_AMethodThatLooksLikeAHandlerButHandlesNoEvents()
    {
        var reported = await Analyze("""
            [Agent("billing")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                public ValueTask HandleAsync(OrderShipped order, EventContext context) => default;

                private ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;

                // Not reported: methods without a handler's parameters.
                public ValueTask HandleAsync(Note note) => default;

                public ValueTask HandleAsync(Note note, CancellationToken cancellationToken) => default;
            }

            // Not reported: an abstract agent's methods, which can implement the handlers of the classes that derive from
            // it, and handlers that override, or implement their interface explicitly.
            public abstract class HandlerBase(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public abstract ValueTask HandleAsync(OrderPlaced order, EventContext context);

                public ValueTask HandleAsync(Note note, EventContext context) => default;
            }

            [Agent("derived")]
            public sealed class DerivedAgent(AgentContext context) : HandlerBase(context), IHandle<Note>
            {
                public override ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }

            [Agent("explicit")]
            public sealed class ExplicitAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                ValueTask IHandle<OrderPlaced>.HandleAsync(OrderPlaced order, EventContext context) => default;
            }

            public abstract class OrdersBase<TOrder>(AgentContext context) : Agent(context), IHandle<TOrder>
                where TOrder : notnull
            {
                public abstract ValueTask HandleAsync(TOrder order, EventContext context);
            }

            [Agent("orders")]
            public sealed class OrdersAgent(AgentContext context) : OrdersBase<OrderShipped>(context)
            {
                public override ValueTask HandleAsync(OrderShipped order, EventContext context) => default;
            }
            """);

        Assert.Equal([("OAG0014", "HandleAsync"), ("OAG0014", "HandleAsync")], Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.Contains("since 'Contoso.Tests.BillingAgent' doesn't implement IHandle<Contoso.Tests.OrderShipped>", reported[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("IHandle<Oagents.AgentEvent>", reported[1].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OAG0015_ASubscriptionToEventsThatTheAgentCantHandle()
    {
        var reported = await Analyze("""
            [Agent("billing")]
            [Subscribe("com.contoso.orders.placed.v1")]
            [Subscribe("com.contoso.orders.shipped.v1")]
            [Subscribe("com.contoso.orders.", Prefix = true)]
            [Subscribe("com.contoso.invoices.", Prefix = true, Key = "all")]
            [Subscribe("com.contoso.orders.placed")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }

            [Agent("idle")]
            [Subscribe("com.contoso.orders.placed.v1")]
            public sealed class IdleAgent(AgentContext context) : Agent(context);

            // Not reported: subscriptions that an inherited handler handles, those of agents that handle events whose names
            // the analyzer doesn't know, and those of classes that aren't agent classes, which subscribe nothing (OAG0001).
            public abstract class ShippingBase(AgentContext context) : Agent(context), IHandle<OrderShipped>
            {
                public ValueTask HandleAsync(OrderShipped order, EventContext context) => default;
            }

            [Agent("shipping")]
            [Subscribe("com.contoso.orders.shipped.v1")]
            public sealed class ShippingAgent(AgentContext context) : ShippingBase(context);

            [Agent("audit")]
            [Subscribe("com.contoso.invoices.issued.v1")]
            public sealed class AuditAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
            {
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }

            [Agent("notes")]
            [Subscribe("com.contoso.invoices.issued.v1")]
            public sealed class NotesAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>, IHandle<Note>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                public ValueTask HandleAsync(Note note, EventContext context) => default;
            }

            [Agent("objects")]
            [Subscribe("com.contoso.invoices.issued.v1")]
            public sealed class ObjectsAgent(AgentContext context) : Agent(context), IHandle<object>
            {
                public ValueTask HandleAsync(object payload, EventContext context) => default;
            }

            // A handler of a payload takes those that derive from it too, since IHandle<in TEvent> is contravariant.
            [EventType("com.contoso.orders.changed.v1")]
            public record OrderChanged(string OrderId);

            [EventType("com.contoso.orders.renamed.v1")]
            public sealed record OrderRenamed(string OrderId, string Name) : OrderChanged(OrderId);

            [Agent("changes")]
            [Subscribe("com.contoso.orders.renamed.v1")]
            public sealed class ChangesAgent(AgentContext context) : Agent(context), IHandle<OrderChanged>
            {
                public ValueTask HandleAsync(OrderChanged change, EventContext context) => default;
            }

            [Subscribe("com.contoso.orders.shipped.v1")]
            public abstract class PlacingBase(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }
            """);

        // A name that isn't one is reported only as such.
        Assert.Equal(
            [
                ("OAG0015", "Subscribe(\"com.contoso.orders.shipped.v1\")"),
                ("OAG0015", "Subscribe(\"com.contoso.invoices.\", Prefix = true, Key = \"all\")"),
                ("OAG0008", "\"com.contoso.orders.placed\""),
                ("OAG0015", "Subscribe(\"com.contoso.orders.placed.v1\")"),
            ],
            Generation.At(reported));
        Assert.Equal(DiagnosticSeverity.Warning, reported[0].Severity);
        Assert.StartsWith("Agent 'Contoso.Tests.BillingAgent' subscribes to 'com.contoso.orders.shipped.v1', but", reported[0].GetMessage(), StringComparison.Ordinal);
        Assert.StartsWith("Agent 'Contoso.Tests.BillingAgent' subscribes to the event types that start with 'com.contoso.invoices.', but", reported[1].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OAG0015_ASubscriptionToAnEarlierVersionThatAHandledPayloadUpcastsFrom()
    {
        var reported = await Analyze("""
            [EventType("com.contoso.orders.placed.v2")]
            public sealed record OrderPlacedV2(string OrderId, string Channel) : IUpcastFrom<OrderPlaced, OrderPlacedV2>
            {
                public static OrderPlacedV2 Upcast(OrderPlaced previous) => new(previous.OrderId, "web");
            }

            [EventType("com.contoso.orders.placed.v3")]
            public sealed record OrderPlacedV3(string OrderId, string Channel) : IUpcastFrom<OrderPlacedV2, OrderPlacedV3>
            {
                public static OrderPlacedV3 Upcast(OrderPlacedV2 previous) => new(previous.OrderId, previous.Channel);
            }

            // Not reported: each earlier version upcasts to the one it handles.
            [Agent("billing")]
            [Subscribe("com.contoso.orders.placed.v1")]
            [Subscribe("com.contoso.orders.placed.v2")]
            [Subscribe("com.contoso.orders.shipped.v1")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlacedV3>
            {
                [Subscribe]
                public ValueTask HandleAsync(OrderPlacedV3 order, EventContext context) => default;
            }
            """);

        Assert.Equal([("OAG0015", "Subscribe(\"com.contoso.orders.shipped.v1\")")], Generation.At(reported));
    }

    [Fact]
    public async Task OAG0016_AnAgentThatTakesDurableStateFromItsServices()
    {
        var reported = await Analyze("""
            public sealed record Balance(decimal Amount);

            public interface IBalances : IDurableDictionary<string, decimal>;

            [Agent("billing")]
            public sealed class BillingAgent(
                AgentContext context,
                [FromKeyedServices("balances")] IDurableDictionary<string, decimal> balances,
                [PersistentState("balance")] IPersistentState<Balance> balance,
                IDurableStateManager state,
                IBalances others,
                TimeProvider clock)
                : Agent(context);

            public abstract class LedgerBase(AgentContext context, [FromKeyedServices("entries")] IDurableLog<string> entries) : Agent(context);

            [Agent("ledger")]
            public sealed class LedgerAgent : LedgerBase
            {
                public LedgerAgent(AgentContext context, [FromKeyedServices("entries")] IDurableLog<string> entries, [FromKeyedServices("total")] IDurableValue<decimal> total)
                    : base(context, entries)
                {
                }
            }

            // Not reported: a class that isn't an agent.
            public sealed class Counter([FromKeyedServices("count")] IDurableValue<int> count);
            """);

        Assert.Equal(
            [
                ("OAG0016", "balances"),
                ("OAG0016", "balance"),
                ("OAG0016", "state"),
                ("OAG0016", "others"),
                ("OAG0016", "entries"),
                ("OAG0016", "entries"),
                ("OAG0016", "total"),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.StartsWith("Agent 'Contoso.Tests.BillingAgent' takes durable state, 'balances', from its services", reported[0].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OAG0019_AnInterleaveThatInterleavesNoRequests()
    {
        var reported = await Analyze("""
            [EventType("com.contoso.orders.status.requested.v1")]
            public sealed record GetStatus(string OrderId);

            // No [EventType] names its request type.
            public sealed record GetTotal(string OrderId);

            [Agent("orders")]
            public sealed class OrdersAgent(AgentContext context)
                : Agent(context), IHandle<OrderPlaced>, IHandleRequest<GetStatus, string>, IHandleRequest<GetTotal, decimal>
            {
                [Interleave]
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                [Interleave]
                public ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context) => default;

                [Interleave]
                public ValueTask<decimal> HandleAsync(GetTotal request, AgentRequestContext context) => default;

                [Interleave]
                public string Describe() => "orders";
            }

            public sealed class NotAnAgent : IHandleRequest<GetStatus, string>
            {
                [Interleave]
                public ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }

            // Not reported: an abstract agent's implementation, its override, and an explicit implementation.
            public abstract class StatusBase(AgentContext context) : Agent(context), IHandleRequest<GetStatus, string>
            {
                [Interleave]
                public abstract ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context);
            }

            [Agent("status")]
            public sealed class StatusAgent(AgentContext context) : StatusBase(context)
            {
                [Interleave]
                public override ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }

            [Agent("explicit")]
            public sealed class ExplicitAgent(AgentContext context) : Agent(context), IHandleRequest<GetStatus, string>
            {
                [Interleave]
                ValueTask<string> IHandleRequest<GetStatus, string>.HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }
            """);

        Assert.Equal([("OAG0019", "Interleave"), ("OAG0019", "Interleave"), ("OAG0019", "Interleave"), ("OAG0019", "Interleave")], Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.Collection(
            reported,
            diagnostic => Assert.StartsWith(
                "[Interleave] on 'Contoso.Tests.OrdersAgent.HandleAsync(Contoso.Tests.OrderPlaced, Oagents.EventContext)' interleaves no requests, since it doesn't answer requests:",
                diagnostic.GetMessage(),
                StringComparison.Ordinal),
            diagnostic => Assert.StartsWith(
                "[Interleave] on 'Contoso.Tests.OrdersAgent.HandleAsync(Contoso.Tests.GetTotal, Oagents.AgentRequestContext)' interleaves no requests, since its request, 'Contoso.Tests.GetTotal', has no [EventType]",
                diagnostic.GetMessage(),
                StringComparison.Ordinal),
            diagnostic => Assert.StartsWith(
                "[Interleave] on 'Contoso.Tests.OrdersAgent.Describe()' interleaves no requests, since it doesn't answer requests:",
                diagnostic.GetMessage(),
                StringComparison.Ordinal),
            diagnostic => Assert.StartsWith(
                "[Interleave] on 'Contoso.Tests.NotAnAgent.HandleAsync(Contoso.Tests.GetStatus, Oagents.AgentRequestContext)' interleaves no requests, since it doesn't answer requests:",
                diagnostic.GetMessage(),
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task OAG0023_AStateMigrationThatNeverRuns()
    {
        var reported = await Analyze("""
            [Agent("orders")]
            public sealed class OrdersAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                protected override void MigrateState(int version) { }
            }

            // Inherited from an abstract base: reported at the agent class.
            public abstract class LedgerBase(AgentContext context) : Agent(context)
            {
                protected override void MigrateState(int version) { }
            }

            [Agent("ledger")]
            public sealed class LedgerAgent(AgentContext context) : LedgerBase(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }

            // Not reported: a class with a version, or whose base has one, and one that doesn't migrate.
            [Agent("billing")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                protected override int StateVersion => 2;

                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                protected override void MigrateState(int version) { }
            }

            public abstract class VersionedBase(AgentContext context) : Agent(context)
            {
                protected override int StateVersion => 1;
            }

            [Agent("audit")]
            public sealed class AuditAgent(AgentContext context) : VersionedBase(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                protected override void MigrateState(int version) { }
            }

            [Agent("shipping")]
            public sealed class ShippingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }
            """);

        Assert.Equal([("OAG0023", "MigrateState"), ("OAG0023", "LedgerAgent")], Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.Equal(
            "'Contoso.Tests.OrdersAgent.MigrateState(int)' never migrates the state of agent class 'Contoso.Tests.OrdersAgent', which keeps version 0 of its state: override StateVersion with the version that the migration migrates to",
            reported[0].GetMessage());
    }

    [Fact]
    public async Task OAG0027_AScheduleNameThatTheRuntimeRefuses()
    {
        var reported = await Analyze($$"""
            [Agent("digest")]
            [Schedule("", "@daily")]
            [Schedule("bad\nname", "@daily")]
            [Schedule("{{new string('x', 257)}}", "@daily")]
            [Schedule("half \ud83d", "@daily")]
            [Schedule(cron: "@daily", name: "named\tout of order")]
            [Schedule("{{new string('x', 256)}}", "@hourly")]
            [Schedule("jos\u00e9 \ud83d\ude00", "@monthly")]
            public sealed class DigestAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context)
                {
                    Context.Schedules.Set("reply\t1", DateTimeOffset.UtcNow);
                    Context.Schedules.Set(cron: "@daily", name: "");

                    // Not reported: names, those that aren't constants, and a cancel's, which refuses none.
                    Context.Schedules.Set("reply/1", DateTimeOffset.UtcNow);
                    Context.Schedules.Set(triggered.Name, DateTimeOffset.UtcNow);
                    _ = Context.Schedules.Cancel("");
                    return default;
                }
            }

            public static class Setup
            {
                public static void Configure(OagentsOptions options)
                {
                    options.AddSchedule("digest", "bad\u0007name", "@daily");

                    // Not reported: another API's name, such as a piece of state's.
                    options.AddState("digest", "bad\tstate", StateKind.List, typeof(string));
                }
            }
            """);

        Assert.Equal(
            [
                ("OAG0027", "\"\""),
                ("OAG0027", "\"bad\\nname\""),
                ("OAG0027", $"\"{new string('x', 257)}\""),
                ("OAG0027", "\"half \\ud83d\""),
                ("OAG0027", "\"named\\tout of order\""),
                ("OAG0027", "\"reply\\t1\""),
                ("OAG0027", "\"\""),
                ("OAG0027", "\"bad\\u0007name\""),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Equal(
            "'' isn't a schedule's name: use one of 1 to 256 characters, none of them control characters, and no surrogate without its pair",
            reported[0].GetMessage());
    }

    [Fact]
    public async Task OAG0028_ACronExpressionThatIsntOne()
    {
        var reported = await Analyze("""
            [Agent("digest")]
            [Schedule("quartz", "0 0 9 * * ? 2030")]
            [Schedule("short", "9 * *")]
            [Schedule("boot", "@reboot")]
            [Schedule("listed", "0 9 * * MON;FRI")]
            [Schedule("blank", " ")]
            [Schedule(cron: "*/10 * * *", name: "named")]
            [Schedule("daily", "@DAILY")]
            [Schedule("weekdays", "H 9 * * MON-FRI")]
            [Schedule("seconds", "*/30 * * * * *")]
            [Schedule("last", "0 9 LW * 5L,FRI#3")]
            public sealed class DigestAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context)
                {
                    Context.Schedules.Set("tick", "*/5 * * * * * *");

                    // Not reported: expressions, with any white space between their fields, and those that aren't constants.
                    Context.Schedules.Set("tock", "0\t9  * * *", "Europe/Amsterdam");
                    Context.Schedules.Set("tuck", triggered.Name);
                    return default;
                }
            }

            public static class Setup
            {
                public static void Configure(OagentsOptions options) => options.AddSchedule("digest", "nightly", "0 2 * * * ;");
            }
            """);

        Assert.Equal(
            [
                ("OAG0028", "\"0 0 9 * * ? 2030\""),
                ("OAG0028", "\"9 * *\""),
                ("OAG0028", "\"@reboot\""),
                ("OAG0028", "\"0 9 * * MON;FRI\""),
                ("OAG0028", "\" \""),
                ("OAG0028", "\"*/10 * * *\""),
                ("OAG0028", "\"*/5 * * * * * *\""),
                ("OAG0028", "\"0 2 * * * ;\""),
            ],
            Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Equal(
            [
                "'0 0 9 * * ? 2030' isn't a cron expression, since it has 7 fields: a cron expression has five, from the minute to the day of the week, or six, with the second first, or is a macro, such as @daily",
                "'9 * *' isn't a cron expression, since it has 3 fields: a cron expression has five, from the minute to the day of the week, or six, with the second first, or is a macro, such as @daily",
                "'@reboot' isn't a cron expression, since '@reboot' isn't a macro: use @yearly, @annually, @monthly, @weekly, @daily, @midnight, @hourly, @every_minute or @every_second",
                "'0 9 * * MON;FRI' isn't a cron expression, since its field 'MON;FRI' has ';', which no field takes: a field has numbers, names such as MON and JAN, and *, ?, ',', '-', '/', '#', L, W or H",
                "' ' isn't a cron expression, since it has no fields: a cron expression has five, from the minute to the day of the week, or six, with the second first, or is a macro, such as @daily",
            ],
            reported.Take(5).Select(diagnostic => diagnostic.GetMessage()));
    }

    [Fact]
    public async Task OAG0029_AnAgentClassThatDeclaresSchedulesWhoseOccurrencesItDoesntHandle()
    {
        var reported = await Analyze("""
            [Agent("digest")]
            [Schedule("digest", "@daily")]
            public sealed class DigestAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }

            // Not reported: classes that handle the occurrences, every event, or a type that both convert to, as their own
            // handlers or a base's; and a class without schedules.
            [Agent("handled")]
            [Schedule("digest", "@daily")]
            public sealed class HandledAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) => default;
            }

            [Agent("everything")]
            [Schedule("digest", "@daily")]
            public sealed class EverythingAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
            {
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }

            [Agent("anything")]
            [Schedule("digest", "@daily")]
            public sealed class AnythingAgent(AgentContext context) : Agent(context), IHandle<object>
            {
                public ValueTask HandleAsync(object @event, EventContext context) => default;
            }

            public abstract class HandlingBase(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) => default;
            }

            [Agent("derived")]
            [Schedule("digest", "@daily")]
            public sealed class DerivedAgent(AgentContext context) : HandlingBase(context);

            [Agent("plain")]
            public sealed class PlainAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }
            """);

        Assert.Equal([("OAG0029", "DigestAgent")], Generation.At(reported));
        Assert.Equal(DiagnosticSeverity.Error, reported[0].Severity);
        Assert.Equal(
            "Agent 'Contoso.Tests.DigestAgent' declares schedules, but handles neither ScheduleTriggered nor AgentEvent, so its agents can't activate: implement IHandle<ScheduleTriggered>",
            reported[0].GetMessage());
    }

    [Fact]
    public async Task AttributesThatTakeArraysDontStopTheAnalyzers()
    {
        var compilation = Compile("""
            [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
            public sealed class TagsAttribute(params string[] tags) : Attribute
            {
                public string[]? More { get; set; }
            }

            [Tags("orders", "billing", More = new[] { "placed" })]
            [Tags(null)]
            [EventType("OrderPlaced")]
            public sealed record Placed;

            [Tags]
            [Agent("Billing")]
            public sealed class BillingAgent(AgentContext context) : Agent(context);
            """);

        var reported = await Generation.AnalyzeAsync(compilation);

        Assert.Equal([("OAG0008", "\"OrderPlaced\""), ("OAG0010", "\"Billing\"")], Generation.At(reported));

        // The helpers that read Oagents' attributes read any other's arrays as no value, since reading an array's value throws.
        var tags = compilation.GetTypeByMetadataName("Contoso.Tests.Placed")!.GetAttributes()[0];
        Assert.Null(Names.Argument(tags));
        Assert.Null(Names.Named(tags, "More"));
    }

    [Fact]
    public async Task TheGeneratedRegistrationsArentAnalyzedAgain()
    {
        var generated = Generation.Run(Compile("""
            [EventType("com.contoso.orders.place.v1")]
            public sealed record PlaceOrder(string OrderId);

            [JsonSerializable(typeof(PlaceOrder))]
            public sealed class PlacingJsonContext() : JsonSerializerContext(null)
            {
                public static PlacingJsonContext Default { get; } = new();

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }

            [Agent("Billing")]
            [Subscribe("com.contoso.orders.place.v1")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<PlaceOrder>
            {
                public ValueTask HandleAsync(PlaceOrder order, EventContext context) => default;
            }
            """));
        Assert.Contains("options.AddEventType(\"com.contoso.orders.place.v1\"", generated.Source, StringComparison.Ordinal);
        Assert.Contains("\"com.contoso.orders.place.v1\", \"Billing\"", generated.Source, StringComparison.Ordinal);

        var reported = await Generation.AnalyzeAsync(generated.Output);

        Assert.Equal([("OAG0011", "\"com.contoso.orders.place.v1\""), ("OAG0010", "\"Billing\"")], Generation.At(reported));
        Assert.All(reported, diagnostic => Assert.EndsWith("Source.cs", diagnostic.Location.SourceTree!.FilePath, StringComparison.Ordinal));
    }

    // Compiles the declarations with the orders' payloads, and runs the analyzers on them.
    private static Task<Diagnostic[]> Analyze(string declarations) => Generation.AnalyzeAsync(Compile(declarations));

    private static CSharpCompilation Compile(string declarations) =>
        Generation.Compile("Contoso.Tests", $"""
            {Usings}

            namespace Contoso.Tests;

            {Orders}

            {declarations}
            """);
}
