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

    // Compiles the declarations with the orders' payload and context, and runs the generator on them.
    private static Generated Generate(string declarations) =>
        Generation.Run(Generation.Compile("Contoso.Tests", $"""
            {Usings}

            namespace Contoso.Tests;

            {Orders}

            {declarations}
            """));
}
