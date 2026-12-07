using Microsoft.CodeAnalysis;

namespace Oagents.Generators.Tests;

/// <summary>The generator reports what it can't register, where it's declared (<c>docs/vnext/diagnostics.md</c>).</summary>
public sealed class DiagnosticTests
{
    private const string Usings = """
        using System.Text.Json.Serialization;
        using System.Threading.Tasks;
        using Oagents;
        """;

    private const string Orders = """
        [EventType("com.contoso.orders.placed.v1")]
        public sealed record OrderPlaced(string OrderId);

        public sealed record Note(string Text);

        [JsonSerializable(typeof(OrderPlaced))]
        public sealed class OrdersJsonContext() : JsonSerializerContext(null)
        {
            public static OrdersJsonContext Default { get; } = new();

            public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

            protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
        }
        """;

    [Fact]
    public void OAG0001_ASubscriptionOnNeitherAnAgentClassNorOneOfItsHandlers()
    {
        var generated = Generate("""
            [Subscribe("com.contoso.orders.placed.v1")]
            public sealed class NotAnAgent
            {
                [Subscribe]
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }

            [Agent("unnamed")]
            [Subscribe("com.contoso.orders.placed.v1")]
            public abstract class AbstractAgent(AgentContext context) : Agent(context);

            [Subscribe("com.contoso.orders.placed.v1")]
            public sealed class Unnamed(AgentContext context) : Agent(context);

            [Agent("worker")]
            public sealed class WorkerAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                [Subscribe]
                public ValueTask HandleAsync(Note note, EventContext context) => default;
            }
            """);

        Assert.Equal(
            [
                ("OAG0001", "Subscribe(\"com.contoso.orders.placed.v1\")"),
                ("OAG0001", "Subscribe"),
                ("OAG0001", "Subscribe(\"com.contoso.orders.placed.v1\")"),
                ("OAG0001", "Subscribe(\"com.contoso.orders.placed.v1\")"),
                ("OAG0001", "Subscribe"),
            ],
            generated.Diagnostics);
        Assert.DoesNotContain("options.Subscribe(", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0002_ASubscriptionThatDoesntNameItsEvents()
    {
        var generated = Generate("""
            [Agent("unnamed")]
            [Subscribe]
            public sealed class UnnamedAgent(AgentContext context) : Agent(context);

            [Agent("prefixed")]
            [Subscribe("com.contoso.orders.", Prefix = true, Key = "one")]
            public sealed class PrefixedAgent(AgentContext context) : Agent(context);

            [Agent("handler")]
            public sealed class HandlerAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>, IHandle<Note>, IHandle<AgentEvent>
            {
                [Subscribe("com.contoso.orders.placed.v1")]
                [Subscribe(Prefix = true)]
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                [Subscribe]
                public ValueTask HandleAsync(Note note, EventContext context) => default;

                [Subscribe]
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }
            """);

        Assert.Equal(
            [
                ("OAG0002", "Subscribe"),
                ("OAG0002", "Subscribe(\"com.contoso.orders.\", Prefix = true, Key = \"one\")"),
                ("OAG0002", "Subscribe(\"com.contoso.orders.placed.v1\")"),
                ("OAG0002", "Subscribe(Prefix = true)"),
                ("OAG0002", "Subscribe"),
                ("OAG0002", "Subscribe"),
            ],
            generated.Diagnostics);
        Assert.Contains("has no [EventType]", generated.Result.Diagnostics[4].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("takes any event, as an AgentEvent", generated.Result.Diagnostics[5].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("options.Subscribe(", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0003_AnEventTypeOnATypeThatCantBeAPayload()
    {
        var generated = Generate("""
            [EventType("com.contoso.tests.abstract.drafted.v1")]
            public abstract record Draft;

            [EventType("com.contoso.tests.helpers.added.v1")]
            public static class Helpers;

            [EventType("com.contoso.tests.box.filled.v1")]
            public sealed record Box<T>(T Value);

            public sealed class Outer
            {
                [EventType("com.contoso.tests.secret.kept.v1")]
                private sealed record Secret;
            }

            // An agent that handles one of them doesn't register it either.
            [Agent("drafts")]
            public sealed class DraftsAgent(AgentContext context) : Agent(context), IHandle<Draft>
            {
                public ValueTask HandleAsync(Draft draft, EventContext context) => default;
            }
            """);

        Assert.Equal(
            [
                ("OAG0003", "EventType(\"com.contoso.tests.abstract.drafted.v1\")"),
                ("OAG0003", "EventType(\"com.contoso.tests.helpers.added.v1\")"),
                ("OAG0003", "EventType(\"com.contoso.tests.box.filled.v1\")"),
                ("OAG0003", "EventType(\"com.contoso.tests.secret.kept.v1\")"),
            ],
            generated.Diagnostics);
        Assert.Equal(
            ["it's abstract", "it's static", "it's generic", "it's nested where its assembly's registrations can't reach it"],
            generated.Result.Diagnostics.Select(diagnostic => diagnostic.GetMessage()[(diagnostic.GetMessage().IndexOf(", since ", StringComparison.Ordinal) + 8)..]));
        Assert.DoesNotContain("com.contoso.tests.", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0004_AnEventTypeNameOfMoreThanOnePayloadType()
    {
        var generated = Generate("""
            [EventType("com.contoso.orders.placed.v1")]
            public sealed record PlacedAgain(string OrderId);
            """);

        Assert.Equal([("OAG0004", "EventType(\"com.contoso.orders.placed.v1\")"), ("OAG0004", "EventType(\"com.contoso.orders.placed.v1\")")], generated.Diagnostics);
        Assert.DoesNotContain("options.AddEventType(", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0005_AnAgentTypeOfMoreThanOneAgentClass()
    {
        var generated = Generate("""
            [Agent("twin")]
            [Subscribe("com.contoso.orders.placed.v1")]
            public sealed class FirstTwin(AgentContext context) : Agent(context);

            [Agent("twin")]
            public sealed class SecondTwin(AgentContext context) : Agent(context);
            """);

        Assert.Equal([("OAG0005", "FirstTwin"), ("OAG0005", "SecondTwin")], generated.Diagnostics);
        Assert.Contains("'Contoso.Tests.FirstTwin', 'Contoso.Tests.SecondTwin'", generated.Result.Diagnostics[0].GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0006_AnEventTypeWithoutAJsonContract()
    {
        var generated = Generate("""
            [EventType("com.contoso.orders.shipped.v1")]
            public sealed record OrderShipped(string OrderId);

            // The context that its [EventType] names doesn't list it.
            [EventType("com.contoso.orders.returned.v1", JsonContext = typeof(OrdersJsonContext))]
            public sealed record OrderReturned(string OrderId);

            // Registered in code, where the warning is suppressed.
            #pragma warning disable OAG0006
            [EventType("com.contoso.orders.refunded.v1")]
            public sealed record OrderRefunded(string OrderId);
            #pragma warning restore OAG0006

            public sealed class Hidden
            {
                // A context that the assembly's registrations can't reach lists nothing they can use.
                [JsonSerializable(typeof(OrderShipped))]
                [JsonSerializable(typeof(OrderReturned))]
                private sealed class HiddenJsonContext() : JsonSerializerContext(null)
                {
                    public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                    protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                }
            }
            """);

        Assert.Equal(
            [
                ("OAG0006", "EventType(\"com.contoso.orders.shipped.v1\")"),
                ("OAG0006", "EventType(\"com.contoso.orders.returned.v1\", JsonContext = typeof(OrdersJsonContext))"),
                ("OAG0006", "EventType(\"com.contoso.orders.refunded.v1\")"),
            ],
            generated.Diagnostics);
        Assert.All(generated.Result.Diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.Equal([false, false, true], generated.Reported.Select(diagnostic => diagnostic.IsSuppressed));
        Assert.Contains("com.contoso.orders.placed.v1", generated.Source, StringComparison.Ordinal);
        Assert.DoesNotContain("com.contoso.orders.shipped.v1", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0007_AnEventTypeWithMoreThanOneJsonContract()
    {
        var generated = Generate("""
            // The second context of the orders' payload, and of a payload whose [EventType] names the one.
            [JsonSerializable(typeof(OrderPlaced))]
            [JsonSerializable(typeof(OrderShipped))]
            public sealed class OtherJsonContext() : JsonSerializerContext(null)
            {
                public static OtherJsonContext Default { get; } = new();

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }

            [EventType("com.contoso.orders.shipped.v1", JsonContext = typeof(OtherJsonContext))]
            public sealed record OrderShipped(string OrderId);

            [JsonSerializable(typeof(OrderShipped))]
            public sealed class ShippingJsonContext() : JsonSerializerContext(null)
            {
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }
            """);

        Assert.Equal([("OAG0007", "EventType(\"com.contoso.orders.placed.v1\")")], generated.Diagnostics);
        Assert.Contains("'Contoso.Tests.OrdersJsonContext', 'Contoso.Tests.OtherJsonContext'", generated.Result.Diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("com.contoso.orders.placed.v1", generated.Source, StringComparison.Ordinal);
        Assert.Contains("Contract<global::Contoso.Tests.OrderShipped>(global::Contoso.Tests.OtherJsonContext.Default)", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0017_ARequestTypeWithoutAJsonContractForItsResponse()
    {
        var generated = Generate($$"""
            {{Status}}

            // Listed in no context, in its own assembly or the request's.
            public sealed record OrderTotal(decimal Amount);

            [Agent("orders")]
            public sealed class OrdersAgent(AgentContext context) : Agent(context), IHandleRequest<GetStatus, OrderTotal>
            {
                public ValueTask<OrderTotal> HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }

            // Registered in code, where the warning is suppressed.
            #pragma warning disable OAG0017
            [Agent("audit")]
            public sealed class AuditAgent(AgentContext context) : Agent(context), IHandleRequest<GetHistory, OrderTotal>
            #pragma warning restore OAG0017
            {
                public ValueTask<OrderTotal> HandleAsync(GetHistory request, AgentRequestContext context) => default;
            }
            """);

        Assert.Equal([("OAG0017", "OrdersAgent"), ("OAG0017", "AuditAgent")], generated.Diagnostics);
        Assert.All(generated.Result.Diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.Equal([false, true], generated.Reported.Select(diagnostic => diagnostic.IsSuppressed));
        Assert.Contains("Request type 'Contoso.Tests.GetStatus' isn't registered, since no JSON context that this assembly can use lists its response 'Contoso.Tests.OrderTotal'", generated.Result.Diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("options.AddRequestType", generated.Source, StringComparison.Ordinal);
        Assert.Contains("com.contoso.orders.status.requested.v1", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0018_ARequestTypeWithMoreThanOneJsonContractForItsResponse()
    {
        var generated = Generate($$"""
            {{Status}}

            public sealed record OrderTotal(decimal Amount);

            [JsonSerializable(typeof(OrderTotal))]
            public sealed partial class TotalsJsonContext() : JsonSerializerContext(null)
            {
                public static TotalsJsonContext Default { get; } = new();

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }

            [JsonSerializable(typeof(OrderTotal))]
            public sealed partial class ReportsJsonContext() : JsonSerializerContext(null)
            {
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }

            [Agent("orders")]
            public sealed class OrdersAgent(AgentContext context) : Agent(context), IHandleRequest<GetStatus, OrderTotal>
            {
                public ValueTask<OrderTotal> HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }

            // Not reported: both contexts list the request, but its [EventType] names the one of its contract, which lists the
            // response too.
            [EventType("com.contoso.orders.total.requested.v1", JsonContext = typeof(TotalsJsonContext))]
            public sealed record GetTotal(string OrderId);

            [JsonSerializable(typeof(GetTotal))]
            public sealed partial class TotalsJsonContext;

            [JsonSerializable(typeof(GetTotal))]
            public sealed partial class ReportsJsonContext;

            [Agent("totals")]
            public sealed class TotalsAgent(AgentContext context) : Agent(context), IHandleRequest<GetTotal, OrderTotal>
            {
                public ValueTask<OrderTotal> HandleAsync(GetTotal request, AgentRequestContext context) => default;
            }
            """);

        Assert.Equal([("OAG0018", "OrdersAgent")], generated.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Warning, generated.Result.Diagnostics[0].Severity);
        Assert.Contains("'Contoso.Tests.ReportsJsonContext', 'Contoso.Tests.TotalsJsonContext'", generated.Result.Diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("options.AddRequestType<global::Contoso.Tests.GetStatus", generated.Source, StringComparison.Ordinal);
        Assert.Contains(
            "options.AddRequestType<global::Contoso.Tests.GetTotal, global::Contoso.Tests.OrderTotal>(Contract<global::Contoso.Tests.OrderTotal>(global::Contoso.Tests.TotalsJsonContext.Default));",
            generated.Source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0020_ARequestTypeAnsweredWithMoreThanOneResponseType()
    {
        var generated = Generate($$"""
            {{Status}}

            [Agent("orders")]
            public sealed class OrdersAgent(AgentContext context) : Agent(context), IHandleRequest<GetStatus, string>
            {
                public ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }

            [Agent("audit")]
            public sealed class AuditAgent(AgentContext context) : Agent(context), IHandleRequest<GetStatus, bool>, IHandleRequest<GetHistory, string>
            {
                public ValueTask<bool> HandleAsync(GetStatus request, AgentRequestContext context) => default;

                public ValueTask<string> HandleAsync(GetHistory request, AgentRequestContext context) => default;
            }

            // Not reported: a string that may be null is a string, and a tuple's names don't make it another type.
            [Agent("archive")]
            public sealed class ArchiveAgent(AgentContext context) : Agent(context), IHandleRequest<GetHistory, string?>
            {
                public ValueTask<string?> HandleAsync(GetHistory request, AgentRequestContext context) => default;
            }

            [EventType("com.contoso.orders.counts.requested.v1")]
            public sealed record GetCounts;

            [JsonSerializable(typeof(GetCounts))]
            [JsonSerializable(typeof((int, int)))]
            public sealed class CountsJsonContext() : JsonSerializerContext(null)
            {
                public static CountsJsonContext Default { get; } = new();

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }

            [Agent("counts")]
            public sealed class CountsAgent(AgentContext context) : Agent(context), IHandleRequest<GetCounts, (int Open, int Closed)>
            {
                public ValueTask<(int Open, int Closed)> HandleAsync(GetCounts request, AgentRequestContext context) => default;
            }

            [Agent("tallies")]
            public sealed class TalliesAgent(AgentContext context) : Agent(context), IHandleRequest<GetCounts, (int, int)>
            {
                public ValueTask<(int, int)> HandleAsync(GetCounts request, AgentRequestContext context) => default;
            }
            """);

        Assert.Equal([("OAG0020", "OrdersAgent"), ("OAG0020", "AuditAgent")], generated.Diagnostics);
        Assert.All(generated.Result.Diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Contains("Request type 'Contoso.Tests.GetStatus' is answered with more than one response type, 'bool', 'string'", generated.Result.Diagnostics[0].GetMessage(), StringComparison.Ordinal);

        // The other request types are registered, each with one response type.
        Assert.DoesNotContain("options.AddRequestType<global::Contoso.Tests.GetStatus", generated.Source, StringComparison.Ordinal);
        Assert.Contains("options.AddRequestType<global::Contoso.Tests.GetHistory, string>(Contract<string>(global::Contoso.Tests.StatusJsonContext.Default));", generated.Source, StringComparison.Ordinal);
        Assert.Contains(
            "options.AddRequestType<global::Contoso.Tests.GetCounts, (int Open, int Closed)>(Contract<(int Open, int Closed)>(global::Contoso.Tests.CountsJsonContext.Default));",
            generated.Source,
            StringComparison.Ordinal);
        Assert.Empty(generated.Errors);
    }

    // Two request types, and a context that lists them with the string that answers them.
    private const string Status = """
        [EventType("com.contoso.orders.status.requested.v1")]
        public sealed record GetStatus(string OrderId);

        [EventType("com.contoso.orders.history.requested.v1")]
        public sealed record GetHistory(string OrderId);

        [JsonSerializable(typeof(GetStatus))]
        [JsonSerializable(typeof(GetHistory))]
        [JsonSerializable(typeof(string))]
        public sealed class StatusJsonContext() : JsonSerializerContext(null)
        {
            public static StatusJsonContext Default { get; } = new();

            public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

            protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
        }
        """;

    // Compiles the declarations with the orders' payload and context, and runs the generator on them.
    [Fact]
    public void OAG0021_AnUpcastFromAPayloadTypeWithoutAnEventTypeName()
    {
        var generated = Generate("""
            public sealed record Draft(string OrderId);

            [EventType("com.contoso.orders.drafted.v2")]
            public sealed record OrderDrafted(string OrderId) : IUpcastFrom<Draft, OrderDrafted>
            {
                public static OrderDrafted Upcast(Draft previous) => new(previous.OrderId);
            }

            [JsonSerializable(typeof(OrderDrafted))]
            public sealed class DraftsJsonContext() : JsonSerializerContext(null)
            {
                public static DraftsJsonContext Default { get; } = new();

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }

            [Agent("drafts")]
            public sealed class DraftsAgent(AgentContext context) : Agent(context), IHandle<OrderDrafted>
            {
                public ValueTask HandleAsync(OrderDrafted order, EventContext context) => default;
            }
            """);

        Assert.Equal([("OAG0021", "DraftsAgent")], generated.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Error, generated.Result.Diagnostics[0].Severity);
        Assert.StartsWith("'Contoso.Tests.OrderDrafted' upcasts from 'Contoso.Tests.Draft', which has no [EventType]", generated.Result.Diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain("AddUpcaster", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0022_UpcastsThatDontMakeAChainOfVersions()
    {
        var generated = Generate("""
            // Two versions upcast from the first, and two others from each other.
            [EventType("com.contoso.orders.priced.v1")]
            public sealed record PricedV1(string OrderId);

            [EventType("com.contoso.orders.priced.v2")]
            public sealed record PricedV2(string OrderId) : IUpcastFrom<PricedV1, PricedV2>
            {
                public static PricedV2 Upcast(PricedV1 previous) => new(previous.OrderId);
            }

            [EventType("com.contoso.orders.priced.v3")]
            public sealed record PricedV3(string OrderId) : IUpcastFrom<PricedV1, PricedV3>
            {
                public static PricedV3 Upcast(PricedV1 previous) => new(previous.OrderId);
            }

            [EventType("com.contoso.orders.ping.v1")]
            public sealed record Ping(string OrderId) : IUpcastFrom<Pong, Ping>
            {
                public static Ping Upcast(Pong previous) => new(previous.OrderId);
            }

            [EventType("com.contoso.orders.pong.v1")]
            public sealed record Pong(string OrderId) : IUpcastFrom<Ping, Pong>
            {
                public static Pong Upcast(Ping previous) => new(previous.OrderId);
            }

            [JsonSerializable(typeof(PricedV1))]
            [JsonSerializable(typeof(PricedV2))]
            [JsonSerializable(typeof(PricedV3))]
            [JsonSerializable(typeof(Ping))]
            [JsonSerializable(typeof(Pong))]
            public sealed class PricesJsonContext() : JsonSerializerContext(null)
            {
                public static PricesJsonContext Default { get; } = new();

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
            }

            [Agent("prices")]
            public sealed class PricesAgent(AgentContext context) : Agent(context), IHandle<PricedV2>, IHandle<PricedV3>, IHandle<Ping>
            {
                public ValueTask HandleAsync(PricedV2 order, EventContext context) => default;

                public ValueTask HandleAsync(PricedV3 order, EventContext context) => default;

                public ValueTask HandleAsync(Ping ping, EventContext context) => default;
            }
            """);

        Assert.Equal([("OAG0022", "PricesAgent"), ("OAG0022", "PricesAgent"), ("OAG0022", "PricesAgent")], generated.Diagnostics);
        Assert.All(generated.Result.Diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        var messages = generated.Result.Diagnostics.Select(diagnostic => diagnostic.GetMessage()).ToList();
        Assert.Contains("'Contoso.Tests.PricedV1' isn't upcast, since more than one type upcasts from it, 'Contoso.Tests.PricedV2', 'Contoso.Tests.PricedV3':", messages[0], StringComparison.Ordinal);
        Assert.Contains(messages, message => message.StartsWith("'Contoso.Tests.Ping' isn't upcast, since its upcasts come back to it, through 'Contoso.Tests.Pong':", StringComparison.Ordinal));
        Assert.Contains(messages, message => message.StartsWith("'Contoso.Tests.Pong' isn't upcast, since its upcasts come back to it, through 'Contoso.Tests.Ping':", StringComparison.Ordinal));
        Assert.DoesNotContain("AddUpcaster", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void OAG0024_StateThatTheGeneratorCantRecord()
    {
        var generated = Generate("""
            [Agent("orders")]
            public sealed class OrdersAgent : Agent
            {
                public OrdersAgent(AgentContext context, string shard)
                    : base(context)
                {
                    // A name that isn't a constant, and a type that the registrations can't name.
                    _ = context.State.GetOrAddList<string>($"shard-{shard}");
                    _ = context.State.GetOrAddDictionary<string, Line>("lines");

                    // A name declared as two kinds of state: neither is registered.
                    _ = context.State.GetOrAddSet<string>("tags");
                    _ = context.State.GetOrAddList<string>("tags");
                    _ = Declare<int>(context.State);

                    // A file's own type, which the registrations' file can't name.
                    _ = context.State.GetOrAddList<Secret>("secrets");
                }

                // A type that depends on a type parameter.
                private static Orleans.Durable.Journaling.IDurableList<T> Declare<T>(AgentState state) => state.GetOrAddList<T>("generic");

                // A type that's obsolete as an error, which an obsolete member can still use.
                [System.Obsolete("Kept to migrate the journals that hold it.")]
                private void Migrate(AgentState state) => _ = state.GetOrAddList<OldLine>("old-lines");

                private sealed record Line(string Item);
            }

            file sealed record Secret(string Value);

            [System.Obsolete("Kept to migrate the journals that hold it.", true)]
            public sealed record OldLine(string Item);
            """);

        Assert.Equal(
            [
                ("OAG0024", "context.State.GetOrAddList<string>($\"shard-{shard}\")"),
                ("OAG0024", "context.State.GetOrAddDictionary<string, Line>(\"lines\")"),
                ("OAG0024", "context.State.GetOrAddList<string>(\"tags\")"),
                ("OAG0024", "context.State.GetOrAddList<Secret>(\"secrets\")"),
                ("OAG0024", "state.GetOrAddList<T>(\"generic\")"),
                ("OAG0024", "state.GetOrAddList<OldLine>(\"old-lines\")"),
            ],
            generated.Diagnostics);
        Assert.All(generated.Result.Diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.Equal(
            [
                "'Contoso.Tests.OrdersAgent' declares state that the Oagents source generator can't record, so the check of its JSON Schema doesn't cover it: its name isn't a constant",
                "'Contoso.Tests.OrdersAgent' declares state that the Oagents source generator can't record, so the check of its JSON Schema doesn't cover it: 'lines' holds 'Contoso.Tests.OrdersAgent.Line', which the registrations, a class of their own, can't name",
                "'Contoso.Tests.OrdersAgent' declares state that the Oagents source generator can't record, so the check of its JSON Schema doesn't cover it: 'tags' is declared as a set of 'string', and as a list of 'string', while a piece of state has one kind and one type",
                "'Contoso.Tests.OrdersAgent' declares state that the Oagents source generator can't record, so the check of its JSON Schema doesn't cover it: 'secrets' holds 'Contoso.Tests.Secret', which the registrations, a class of their own, can't name",
                "'Contoso.Tests.OrdersAgent' declares state that the Oagents source generator can't record, so the check of its JSON Schema doesn't cover it: 'generic' holds 'T', which depends on a type parameter",
                "'Contoso.Tests.OrdersAgent' declares state that the Oagents source generator can't record, so the check of its JSON Schema doesn't cover it: 'old-lines' holds 'Contoso.Tests.OldLine', which the registrations, a class of their own, can't name",
            ],
            generated.Result.Diagnostics.Select(diagnostic => diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.DoesNotContain("options.AddState", generated.Source, StringComparison.Ordinal);
        Assert.Empty(generated.Errors);
    }

    [Fact]
    public void OAG0025_AScheduleOnAClassThatIsntAnAgentClass()
    {
        var generated = Generate("""
            [Schedule("digest", "@daily")]
            public sealed class NotAnAgent;

            [Agent("unnamed")]
            [Schedule("digest", "@daily")]
            public abstract class AbstractAgent(AgentContext context) : Agent(context);

            [Schedule("digest", "@daily")]
            [Schedule("audit", "@weekly")]
            public sealed class Unnamed(AgentContext context) : Agent(context);

            [Schedule("digest", "@daily")]
            public sealed record Digest;

            // Declares its schedule: an agent class.
            [Agent("digest")]
            [Schedule("digest", "@daily")]
            public sealed class DigestAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) => default;
            }
            """);

        Assert.Equal(
            [
                ("OAG0025", "Schedule(\"digest\", \"@daily\")"),
                ("OAG0025", "Schedule(\"digest\", \"@daily\")"),
                ("OAG0025", "Schedule(\"digest\", \"@daily\")"),
                ("OAG0025", "Schedule(\"audit\", \"@weekly\")"),
                ("OAG0025", "Schedule(\"digest\", \"@daily\")"),
            ],
            generated.Diagnostics);
        Assert.All(generated.Result.Diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Equal(
            "[Schedule] on 'Contoso.Tests.NotAnAgent' declares nothing: put it on a class that derives from Agent, has [Agent], and isn't abstract",
            generated.Result.Diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("options.AddSchedule(\"digest\", \"digest\", \"@daily\");", generated.Source, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(generated.Source!, "options.AddSchedule"));
        Assert.Empty(generated.Errors);
    }

    [Fact]
    public void OAG0026_AScheduleNameDeclaredMoreThanOnce()
    {
        var generated = Generate("""
            [Agent("digest")]
            [Schedule("digest", "@daily")]
            [Schedule("digest", "0 9 * * *")]
            [Schedule("audit", "@weekly")]
            public sealed partial class DigestAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) => default;
            }

            // Twice alike, in another declaration of the class.
            [Schedule("audit", "@weekly")]
            public sealed partial class DigestAgent;

            // Another agent type's of the name is its own.
            [Agent("newsletter")]
            [Schedule("digest", "@daily")]
            public sealed class NewsletterAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) => default;
            }
            """);

        Assert.Equal(
            [
                ("OAG0026", "Schedule(\"digest\", \"@daily\")"),
                ("OAG0026", "Schedule(\"digest\", \"0 9 * * *\")"),
                ("OAG0026", "Schedule(\"audit\", \"@weekly\")"),
                ("OAG0026", "Schedule(\"audit\", \"@weekly\")"),
            ],
            generated.Diagnostics);
        Assert.All(generated.Result.Diagnostics, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
        Assert.Equal(
            "Agent type 'digest' declares schedule 'digest' more than once, so none of them is registered: an agent's schedules have a name each",
            generated.Result.Diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("options.AddSchedule(\"newsletter\", \"digest\", \"@daily\");", generated.Source, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(generated.Source!, "options.AddSchedule"));
        Assert.Empty(generated.Errors);
    }

    private static Generated Generate(string declarations) =>
        Generation.Run(Generation.Compile("Contoso.Tests", $"""
            {Usings}

            namespace Contoso.Tests;

            {Orders}

            {declarations}
            """));
}
