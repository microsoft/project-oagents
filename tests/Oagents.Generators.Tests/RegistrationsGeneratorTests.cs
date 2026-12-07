using Microsoft.CodeAnalysis;

namespace Oagents.Generators.Tests;

/// <summary>
/// The generator registers the event types and subscriptions that an assembly declares with attributes: these compare
/// what it generates with the snapshots in <c>Snapshots</c>, and compile it.
/// </summary>
public sealed class RegistrationsGeneratorTests
{
    // A JSON context written out, as the System.Text.Json generator, which these compilations don't run, would complete it.
    private const string Context = """
        public static {0} Default {{ get; }} = new();

        public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(System.Type type) => null;

        protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
        """;

    [Fact]
    public void RegistersTheEventTypesAndSubscriptionsThatAnAssemblyDeclares()
    {
        var generated = Generation.Run(Generation.Compile("Contoso.Orders-Api", $$"""
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Orders;

            [EventType("com.contoso.orders.placed.v1")]
            public sealed record OrderPlaced(string OrderId, decimal Total);

            [EventType("com.contoso.orders.cancelled.v1")]
            public readonly record struct OrderCancelled(string OrderId);

            public static class Shipping
            {
                [EventType("com.contoso.orders.shipped.v1")]
                public sealed record Shipped(string OrderId);
            }

            // Not an event type: no [EventType] names it.
            public sealed record Note(string Text);

            [JsonSerializable(typeof(OrderPlaced))]
            [JsonSerializable(typeof(OrderCancelled))]
            [JsonSerializable(typeof(Shipping.Shipped))]
            [JsonSerializable(typeof(Note))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "OrdersJsonContext")}}
            }

            [Agent("billing")]
            [Subscribe("com.contoso.orders.cancelled.v1")]
            [Subscribe("com.contoso.orders.placed.v1")] // as its handler's [Subscribe] does: one subscription
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>, IHandle<Note>, IHandle<AgentEvent>
            {
                [Subscribe]
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;

                public ValueTask HandleAsync(Note note, EventContext context) => default;

                public ValueTask HandleAsync(AgentEvent cancelled, EventContext context) => default;
            }

            [Agent("shipping")]
            public sealed class ShippingAgent(AgentContext context) : Agent(context), IHandle<Shipping.Shipped>
            {
                [Subscribe(Key = "eu \"west\"", Tenant = "contoso")]
                ValueTask IHandle<Shipping.Shipped>.HandleAsync(Shipping.Shipped shipped, EventContext context) => default;
            }

            [Agent("orders.audit")]
            [Subscribe("com.contoso.orders.", Prefix = true)]
            [Subscribe("com.contoso.orders.placed.v1", Key = "all")]
            public sealed class AuditAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
            {
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }
            """));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Snapshot.Match(generated.Source);
    }

    [Fact]
    public void RegistersThePayloadsThatAgentsHandleFromOtherAssembliesWithTheirOwnAssemblysContracts()
    {
        var contracts = Generation.Reference(Generation.Compile("Contoso.Contracts", $$"""
            using System.Runtime.CompilerServices;
            using System.Text.Json.Serialization;
            using Oagents;

            [assembly: InternalsVisibleTo("Contoso.Agents")]

            namespace Contoso.Contracts;

            [EventType("com.contoso.contracts.signed.v1")]
            public sealed record ContractSigned(string Id);

            [EventType("com.contoso.contracts.renewed.v1")]
            public sealed record ContractRenewed(string Id);

            [EventType("com.contoso.contracts.amended.v1", JsonContext = typeof(LegacyJsonContext))]
            public sealed record ContractAmended(string Id);

            [EventType("com.contoso.contracts.revoked.v1")]
            public sealed record ContractRevoked(string Id);

            [EventType("com.contoso.contracts.voided.v1")]
            public sealed record ContractVoided(string Id);

            [EventType("com.contoso.contracts.rescinded.v1")]
            public sealed record ContractRescinded(string Id);

            [JsonSerializable(typeof(ContractSigned))]
            [JsonSerializable(typeof(ContractAmended))]
            [JsonSerializable(typeof(ContractRevoked))]
            public sealed class ContractsJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "ContractsJsonContext")}}
            }

            [JsonSerializable(typeof(ContractAmended))]
            [JsonSerializable(typeof(ContractRevoked))]
            public sealed class LegacyJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "LegacyJsonContext")}}
            }

            // Internal, but the agents' assembly can use it.
            [JsonSerializable(typeof(ContractRenewed))]
            internal sealed class InternalJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "InternalJsonContext")}}
            }

            // Private, so the agents' assembly can't.
            public static class Hidden
            {
                [JsonSerializable(typeof(ContractRescinded))]
                private sealed class HiddenJsonContext() : JsonSerializerContext(null)
                {
                    {{string.Format(Context, "HiddenJsonContext")}}
                }
            }
            """));

        var generated = Generation.Run(Generation.Compile("Contoso.Agents", $$"""
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Contoso.Contracts;
            using Oagents;

            namespace Contoso.Agents;

            // The agents' own contexts don't count for the payloads of other assemblies.
            [JsonSerializable(typeof(ContractSigned))]
            [JsonSerializable(typeof(ContractVoided))]
            internal sealed class AgentsJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "AgentsJsonContext")}}
            }

            [Agent("contracts")]
            public sealed class ContractsAgent(AgentContext context)
                : Agent(context), IHandle<ContractSigned>, IHandle<ContractRenewed>, IHandle<ContractAmended>, IHandle<ContractRevoked>, IHandle<ContractVoided>, IHandle<ContractRescinded>
            {
                [Subscribe]
                public ValueTask HandleAsync(ContractSigned signed, EventContext context) => default;

                public ValueTask HandleAsync(ContractRenewed renewed, EventContext context) => default;

                public ValueTask HandleAsync(ContractAmended amended, EventContext context) => default;

                public ValueTask HandleAsync(ContractRevoked revoked, EventContext context) => default;

                public ValueTask HandleAsync(ContractVoided voided, EventContext context) => default;

                public ValueTask HandleAsync(ContractRescinded rescinded, EventContext context) => default;
            }
            """, contracts));

        // Signed comes with its assembly's public context, Renewed with its internal one, and Amended with the one its
        // [EventType] names; Rescinded has none the agents' assembly can use, Voided none of its own, and Revoked two.
        Assert.Equal([("OAG0006", "ContractsAgent"), ("OAG0006", "ContractsAgent"), ("OAG0007", "ContractsAgent")], generated.Diagnostics);
        Assert.Contains("'Contoso.Contracts.ContractRescinded'", generated.Result.Diagnostics[0].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Contoso.Contracts.ContractVoided'", generated.Result.Diagnostics[1].GetMessage(), StringComparison.Ordinal);
        Assert.Contains("'Contoso.Contracts.ContractsJsonContext', 'Contoso.Contracts.LegacyJsonContext'", generated.Result.Diagnostics[2].GetMessage(), StringComparison.Ordinal);
        Assert.Empty(generated.Errors);
        Snapshot.Match(generated.Source);
    }

    [Fact]
    public void RegistersTheUpcastersThatLeadToWhatAgentsHandleWithTheEarlierVersionsEventTypes()
    {
        var contracts = Generation.Reference(Generation.Compile("Contoso.Payments", $$"""
            using System.Text.Json.Serialization;
            using Oagents;

            namespace Contoso.Payments;

            [EventType("com.contoso.payments.taken.v1")]
            public sealed record PaymentTakenV1(string OrderId, int Cents);

            [EventType("com.contoso.payments.taken.v2")]
            public sealed record PaymentTakenV2(string OrderId, decimal Amount) : IUpcastFrom<PaymentTakenV1, PaymentTakenV2>
            {
                public static PaymentTakenV2 Upcast(PaymentTakenV1 previous) => new(previous.OrderId, previous.Cents / 100m);
            }

            // Implemented explicitly.
            [EventType("com.contoso.payments.taken.v3")]
            public sealed record PaymentTaken(string OrderId, decimal Amount, string Currency) : IUpcastFrom<PaymentTakenV2, PaymentTaken>
            {
                static PaymentTaken IUpcastFrom<PaymentTakenV2, PaymentTaken>.Upcast(PaymentTakenV2 previous) => new(previous.OrderId, previous.Amount, "EUR");
            }

            [JsonSerializable(typeof(PaymentTakenV1))]
            [JsonSerializable(typeof(PaymentTakenV2))]
            [JsonSerializable(typeof(PaymentTaken))]
            public sealed class PaymentsJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "PaymentsJsonContext")}}
            }
            """));

        var generated = Generation.Run(Generation.Compile("Contoso.Ledger", $$"""
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Contoso.Payments;
            using Oagents;

            namespace Contoso.Ledger;

            [EventType("com.contoso.ledger.entry-posted.v1")]
            public sealed record EntryPostedV1(string Account, decimal Amount);

            [EventType("com.contoso.ledger.entry-posted.v2")]
            public sealed record EntryPosted(string Account, decimal Amount, string? Memo) : IUpcastFrom<EntryPostedV1, EntryPosted>
            {
                public static EntryPosted Upcast(EntryPostedV1 previous) => new(previous.Account, previous.Amount, null);
            }

            [JsonSerializable(typeof(EntryPostedV1))]
            [JsonSerializable(typeof(EntryPosted))]
            internal sealed class LedgerJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "LedgerJsonContext")}}
            }

            // The earlier versions' events reach it where it subscribes to them: subscriptions don't follow upcasters.
            [Agent("ledger")]
            [Subscribe("com.contoso.payments.taken.v1")]
            public sealed class LedgerAgent(AgentContext context) : Agent(context), IHandle<PaymentTaken>, IHandle<EntryPosted>
            {
                [Subscribe]
                public ValueTask HandleAsync(PaymentTaken payment, EventContext context) => default;

                public ValueTask HandleAsync(EntryPosted entry, EventContext context) => default;
            }

            // Another agent that handles a version in the chain registers nothing twice.
            [Agent("audit")]
            public sealed class AuditAgent(AgentContext context) : Agent(context), IHandle<PaymentTakenV2>
            {
                public ValueTask HandleAsync(PaymentTakenV2 payment, EventContext context) => default;
            }
            """, contracts));

        // Each version up the chain, from the payments' assembly with its contract, and each upcaster once.
        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Snapshot.Match(generated.Source);
    }

    [Fact]
    public void AnUpcastImplementedForAnotherTypeIsThatTypesOnly()
    {
        var generated = Generation.Run(Generation.Compile("Contoso.Quotes", $$"""
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Quotes;

            [EventType("com.contoso.quotes.issued.v1")]
            public sealed record QuoteIssuedV1(string Id);

            [EventType("com.contoso.quotes.issued.v2")]
            public sealed record QuoteIssued(string Id) : IUpcastFrom<QuoteIssuedV1, QuoteIssued>
            {
                public static QuoteIssued Upcast(QuoteIssuedV1 previous) => new(previous.Id);
            }

            // It implements QuoteIssued's upcast, which makes QuoteIssued, not a Quote.
            [EventType("com.contoso.quotes.sent.v1")]
            public sealed record QuoteSent(string Id) : IUpcastFrom<QuoteIssuedV1, QuoteIssued>
            {
                public static QuoteIssued Upcast(QuoteIssuedV1 previous) => new(previous.Id);
            }

            [JsonSerializable(typeof(QuoteIssuedV1))]
            [JsonSerializable(typeof(QuoteIssued))]
            [JsonSerializable(typeof(QuoteSent))]
            public sealed class QuotesJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "QuotesJsonContext")}}
            }

            [Agent("quotes")]
            public sealed class QuotesAgent(AgentContext context) : Agent(context), IHandle<QuoteSent>
            {
                public ValueTask HandleAsync(QuoteSent quote, EventContext context) => default;
            }
            """));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Assert.DoesNotContain("AddUpcaster", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAgentThatHandlesTheLatestVersionAloneRegistersTheUpcastersDownToTheFirst()
    {
        var generated = Generation.Run(Generation.Compile("Contoso.Shipping", $$"""
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Shipping;

            [EventType("com.contoso.shipping.shipped.v1")]
            public sealed record ShippedV1(string Id);

            [EventType("com.contoso.shipping.shipped.v2")]
            public sealed record ShippedV2(string Id) : IUpcastFrom<ShippedV1, ShippedV2>
            {
                public static ShippedV2 Upcast(ShippedV1 previous) => new(previous.Id);
            }

            [EventType("com.contoso.shipping.shipped.v3")]
            public sealed record Shipped(string Id) : IUpcastFrom<ShippedV2, Shipped>
            {
                public static Shipped Upcast(ShippedV2 previous) => new(previous.Id);
            }

            [JsonSerializable(typeof(ShippedV1))]
            [JsonSerializable(typeof(ShippedV2))]
            [JsonSerializable(typeof(Shipped))]
            public sealed class ShippingJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "ShippingJsonContext")}}
            }

            [Agent("dispatch")]
            public sealed class DispatchAgent(AgentContext context) : Agent(context), IHandle<Shipped>
            {
                public ValueTask HandleAsync(Shipped shipped, EventContext context) => default;
            }
            """));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Assert.Contains("options.AddUpcaster<global::Contoso.Shipping.ShippedV1, global::Contoso.Shipping.ShippedV2>", generated.Source, StringComparison.Ordinal);
        Assert.Contains("options.AddUpcaster<global::Contoso.Shipping.ShippedV2, global::Contoso.Shipping.Shipped>", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistersTheRequestTypesThatAgentsAnswerWithTheirResponsesContracts()
    {
        var contracts = Generation.Reference(Generation.Compile("Contoso.Campaigns", $$"""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using Oagents;

            namespace Contoso.Campaigns;

            [EventType("com.contoso.campaigns.view.requested.v1")]
            public sealed record GetCampaign(string Id);

            public sealed record CampaignView(string Id, string Status);

            [EventType("com.contoso.campaigns.list.requested.v1")]
            public sealed record ListCampaigns;

            [EventType("com.contoso.campaigns.status.requested.v1")]
            public sealed record GetStatus(string Id);

            [EventType("com.contoso.campaigns.counts.requested.v1")]
            public sealed record CountStatuses;

            // The framework's responses, a list, a string and a tuple, are listed in their requests' assembly.
            [JsonSerializable(typeof(GetCampaign))]
            [JsonSerializable(typeof(CampaignView))]
            [JsonSerializable(typeof(ListCampaigns))]
            [JsonSerializable(typeof(IReadOnlyList<CampaignView>))]
            [JsonSerializable(typeof(GetStatus))]
            [JsonSerializable(typeof(string))]
            [JsonSerializable(typeof(CountStatuses))]
            [JsonSerializable(typeof((int, int)))]
            public sealed class CampaignsJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "CampaignsJsonContext")}}
            }
            """));

        var generated = Generation.Run(Generation.Compile("Contoso.Board", $$"""
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Contoso.Campaigns;
            using Oagents;

            namespace Contoso.Board;

            [EventType("com.contoso.campaigns.count.requested.v1")]
            public sealed record CountCampaigns;

            public sealed record CampaignCount(int Count);

            [EventType("com.contoso.campaigns.ping.requested.v1")]
            public sealed record Ping;

            [JsonSerializable(typeof(CountCampaigns))]
            [JsonSerializable(typeof(CampaignCount))]
            [JsonSerializable(typeof(Ping))]
            [JsonSerializable(typeof(bool))]
            internal sealed class BoardJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "BoardJsonContext")}}
            }

            // It lists a response too, but not its request, so the one that lists both has the response's contract.
            [JsonSerializable(typeof(bool))]
            internal sealed class JournalJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "JournalJsonContext")}}
            }

            [Agent("campaign-board")]
            public sealed class CampaignBoard(AgentContext context)
                : Agent(context),
                    IHandleRequest<GetCampaign, CampaignView?>,
                    IHandleRequest<ListCampaigns, IReadOnlyList<CampaignView>>,
                    IHandleRequest<CountCampaigns, CampaignCount>,
                    IHandleRequest<Ping, bool>,
                    IHandleRequest<GetStatus, string>,
                    IHandleRequest<CountStatuses, (int Open, int Closed)>
            {
                [Interleave]
                public ValueTask<CampaignView?> HandleAsync(GetCampaign request, AgentRequestContext context) => default;

                public ValueTask<IReadOnlyList<CampaignView>> HandleAsync(ListCampaigns request, AgentRequestContext context) => default;

                ValueTask<CampaignCount> IHandleRequest<CountCampaigns, CampaignCount>.HandleAsync(CountCampaigns request, AgentRequestContext context) => default;

                public ValueTask<bool> HandleAsync(Ping request, AgentRequestContext context) => default;

                [Interleave]
                ValueTask<string> IHandleRequest<GetStatus, string>.HandleAsync(GetStatus request, AgentRequestContext context) => default;

                // A tuple's names don't change the type that the context lists.
                public ValueTask<(int Open, int Closed)> HandleAsync(CountStatuses request, AgentRequestContext context) => default;
            }

            public abstract class StatusBase(AgentContext context) : Agent(context), IHandleRequest<GetStatus, string>
            {
                public abstract ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context);
            }

            // Its override interleaves, where the implementation it overrides doesn't say.
            [Agent("status")]
            public sealed class StatusAgent(AgentContext context) : StatusBase(context)
            {
                [Interleave]
                public override ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }
            """, contracts));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Snapshot.Match(generated.Source);
    }

    [Fact]
    public void RegistersARequestTypeWhoseRequestIsNamedInCode()
    {
        // No [EventType] names the request, so the generator registers no event type: code names it in every process.
        var generated = Generation.Run(Generation.Compile("Contoso.Status", $$"""
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Status;

            public sealed record GetStatus(string Id);

            [JsonSerializable(typeof(GetStatus))]
            [JsonSerializable(typeof(string))]
            internal sealed class StatusJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "StatusJsonContext")}}
            }

            [Agent("status")]
            public sealed class StatusAgent(AgentContext context) : Agent(context), IHandleRequest<GetStatus, string>
            {
                public ValueTask<string> HandleAsync(GetStatus request, AgentRequestContext context) => default;
            }
            """));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Assert.DoesNotContain("options.AddEventType(", generated.Source, StringComparison.Ordinal);
        Assert.Contains(
            "options.AddRequestType<global::Contoso.Status.GetStatus, string>(Contract<string>(global::Contoso.Status.StatusJsonContext.Default));",
            generated.Source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AnAssemblyWithNothingToRegisterHasEmptyRegistrations()
    {
        // So the runtime can tell an assembly of agents that the generator didn't build.
        var generated = Generation.Run(Generation.Compile("Contoso.Quiet", """
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Quiet;

            public sealed record Note(string Text);

            [Agent("quiet")]
            public sealed class QuietAgent(AgentContext context) : Agent(context), IHandle<Note>
            {
                public ValueTask HandleAsync(Note note, EventContext context) => default;
            }
            """));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Snapshot.Match(generated.Source);
    }

    [Fact]
    public void GeneratesNothingForAnAssemblyWithoutTheRuntime()
    {
        // Payloads with their own assembly, which references only the abstractions: the assemblies that handle them register them.
        var generated = Generation.Run(Generation.CompileWithoutRuntime("Contoso.Contracts", """
            using Oagents;

            namespace Contoso.Contracts;

            [EventType("com.contoso.contracts.signed.v1")]
            public sealed record ContractSigned(string Id);
            """));

        Assert.Null(generated.Source);
        Assert.Empty(generated.Diagnostics);
    }

    [Fact]
    public void AHandlersSubscriptionFollowsItsPayloadsEventTypeFromAnotherFile()
    {
        static string Payload(string eventType) => $$"""
            using System.Text.Json.Serialization;
            using Oagents;

            namespace Contoso.Orders;

            [EventType("{{eventType}}")]
            public sealed record OrderPlaced(string OrderId);

            [JsonSerializable(typeof(OrderPlaced))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "OrdersJsonContext")}}
            }
            """;

        var compilation = Generation.Compile("Contoso.Orders", """
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Orders;

            [Agent("billing")]
            public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                [Subscribe]
                public ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }
            """).AddSyntaxTrees(Generation.Parse(Payload("com.contoso.orders.placed.v1"), "Contoso.Orders/Payload.cs"));
        var first = Generation.Run(compilation);
        Assert.Contains("\"com.contoso.orders.placed.v1\", \"billing\"", first.Source, StringComparison.Ordinal);

        // Only the payload's file changes: the agent's subscription follows it.
        var payload = compilation.SyntaxTrees.Single(tree => tree.FilePath == "Contoso.Orders/Payload.cs");
        var second = first.Driver
            .RunGenerators(compilation.ReplaceSyntaxTree(payload, Generation.Parse(Payload("com.contoso.orders.submitted.v1"), payload.FilePath)), TestContext.Current.CancellationToken)
            .GetRunResult()
            .Results
            .Single()
            .GeneratedSources
            .Single()
            .SourceText
            .ToString();
        Assert.Contains("\"com.contoso.orders.submitted.v1\", \"billing\"", second, StringComparison.Ordinal);
        Assert.DoesNotContain("com.contoso.orders.placed.v1", second, StringComparison.Ordinal);
    }

    [Fact]
    public void AHandlerThatOverridesOneSubscribesToItsPayloadsEventType()
    {
        var generated = Generation.Run(Generation.Compile("Contoso.Orders", $$"""
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Orders;

            [EventType("com.contoso.orders.placed.v1")]
            public sealed record OrderPlaced(string OrderId);

            [JsonSerializable(typeof(OrderPlaced))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "OrdersJsonContext")}}
            }

            public abstract class OrdersAgent(AgentContext context) : Agent(context), IHandle<OrderPlaced>
            {
                public abstract ValueTask HandleAsync(OrderPlaced order, EventContext context);
            }

            [Agent("billing")]
            public sealed class BillingAgent(AgentContext context) : OrdersAgent(context)
            {
                [Subscribe]
                public override ValueTask HandleAsync(OrderPlaced order, EventContext context) => default;
            }
            """));

        Assert.Empty(generated.Diagnostics);
        Assert.Contains("SubscriptionKind.Type, \"com.contoso.orders.placed.v1\", \"billing\"", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistersTheStateThatAgentClassesDeclare()
    {
        var generated = Generation.Run(Generation.Compile("Contoso.Billing", """
            using System.Collections.Generic;
            using Oagents;
            using Orleans.Durable.Journaling;

            namespace Contoso.Billing;

            public sealed record Invoice(string Id, decimal Amount);

            [System.Obsolete("Kept to migrate the journals that hold it.")]
            public sealed record LegacyInvoice(string Id);

            public static class StateNames
            {
                public const string Invoices = "invoices";
            }

            [Agent("billing")]
            public sealed partial class BillingAgent(AgentContext context) : Agent(context)
            {
                // Every kind of state, named by a literal, a constant and nameof, with the types the registrations name.
                private readonly IDurableValue<string?> _last = context.State.GetOrAddValue<string?>("last");
                private readonly IDurableValue<int?> _count = context.State.GetOrAddValue<int?>(nameof(_count));
                private readonly IDurableDictionary<string, Invoice> _invoices = context.State.GetOrAddDictionary<string, Invoice>(StateNames.Invoices);
                private readonly IDurableQueue<Invoice[]> _batches = context.State.GetOrAddQueue<Invoice[]>("batches");
                private readonly IDurableSet<string> _customers = context.State.GetOrAddSet<string>("customers");
                private readonly IDurableLog<List<string>> _history = context.State.GetOrAddLog<List<string>>("history");

                // Declared again alike, it's one piece of state, tuple element names aside; and a reserved name fails as the agent
                // is constructed.
                private IDurableValue<string?> Last => context.State.GetOrAddValue<string?>("last");

                private IDurableValue<(string Customer, int Count)> Top => context.State.GetOrAddValue<(string Customer, int Count)>("top");

                private IDurableValue<(string, int)> TopAgain => context.State.GetOrAddValue<(string, int)>("top");

                // An obsolete type, kept to migrate the state that holds it, which the registrations name without a warning.
            #pragma warning disable CS0618
                private IDurableDictionary<string, LegacyInvoice> Legacy => context.State.GetOrAddDictionary<string, LegacyInvoice>("legacy-invoices");
            #pragma warning restore CS0618

                private IDurableValue<string> Reserved => context.State.GetOrAddValue<string>("oagents.reserved");

                // A nested type's members aren't the agent's.
                private sealed class Notebook(AgentState state)
                {
                    public IDurableList<string> Notes { get; } = state.GetOrAddList<string>("notes");
                }
            }

            // A base class's state, with the type arguments that each agent class gives it, its own types' too.
            public abstract class LedgerAgent<TEntry>(AgentContext context) : Agent(context)
            {
                protected IDurableList<TEntry> Entries { get; } = context.State.GetOrAddList<TEntry>("entries");

                protected IDurableList<Line> Lines { get; } = context.State.GetOrAddList<Line>("lines");

                public sealed record Line(TEntry Entry, decimal Amount);

                protected IDurableDictionary<string, List<TEntry[]>> ByAccount { get; } = context.State.GetOrAddDictionary<string, List<TEntry[]>>("by-account");
            }

            [Agent("ledger")]
            public sealed class InvoiceLedgerAgent(AgentContext context) : LedgerAgent<Invoice>(context);
            """).AddSyntaxTrees(Generation.Parse("""
            using Oagents;
            using Orleans.Durable.Journaling;

            namespace Contoso.Billing;

            // Another part of the agent class, in a file of its own.
            public sealed partial class BillingAgent
            {
                private IDurableList<Invoice> Overdue() => Context.State.GetOrAddList<Invoice>("overdue");
            }
            """, "Contoso.Billing/BillingAgent.Overdue.cs")));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Assert.DoesNotContain(generated.Output.GetDiagnostics(TestContext.Current.CancellationToken), diagnostic => diagnostic.Id is "CS0612" or "CS0618");
        Snapshot.Match(generated.Source);
    }

    [Fact]
    public void RegistersTheSchedulesThatAgentClassesDeclare()
    {
        var generated = Generation.Run(Generation.Compile("Contoso.Community", """
            using System.Threading.Tasks;
            using Oagents;

            namespace Contoso.Community;

            [Agent("community-manager")]
            [Schedule("digest", "H 9 * * MON-FRI", TimeZone = "Europe/Amsterdam")]
            [Schedule("cleanup \"old\" posts", "@daily")]
            public sealed class CommunityManagerAgent(AgentContext context) : Agent(context), IHandle<ScheduleTriggered>
            {
                public ValueTask HandleAsync(ScheduleTriggered triggered, EventContext context) => default;
            }

            // Every agent of a class that handles every event can have schedules too.
            [Agent("auditor")]
            [Schedule("tick", "*/30 * * * * *")]
            public sealed partial class AuditorAgent(AgentContext context) : Agent(context), IHandle<AgentEvent>
            {
                public ValueTask HandleAsync(AgentEvent @event, EventContext context) => default;
            }

            [Schedule("audit", "0 3 1 * *", TimeZone = "America/New_York")]
            public sealed partial class AuditorAgent;
            """));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Snapshot.Match(generated.Source);
    }

    [Fact]
    public void TheRegistrationsNameObsoleteAndExperimentalTypesWithoutTheirDiagnostics()
    {
        var drafts = Generation.Reference(Generation.Compile("Contoso.Drafts", """
            namespace Contoso.Drafts;

            [System.Diagnostics.CodeAnalysis.Experimental("CONTOSO0001")]
            public sealed record Draft(string Text);

            [System.Obsolete("Kept to migrate the journals that hold it.", DiagnosticId = "CONTOSO0002")]
            public sealed record OldOrder(string Id);

            [System.Diagnostics.CodeAnalysis.Experimental("CONTOSO0003")]
            public sealed record Stamp(string Text);

            public static class Archive<T>
            {
                public sealed record Entry(string Id);
            }

            [System.Diagnostics.CodeAnalysis.Experimental("CONTOSO0004")]
            public static class Shelf
            {
                public sealed record Item(string Id);
            }

            [System.Obsolete("Kept to migrate the journals that hold it.", DiagnosticId = "CONTOSO-0006")]
            public sealed record Sketch(string Text);
            """));
        var labs = Generation.Reference(Generation.Compile("Contoso.Labs", """
            [assembly: System.Diagnostics.CodeAnalysis.Experimental("CONTOSO0005")]

            namespace Contoso.Labs;

            public sealed record Sample(string Id);
            """));
        var billing = Generation.Compile("Contoso.Billing", """
            using Contoso.Drafts;
            using Contoso.Labs;
            using Oagents;
            using Orleans.Durable.Journaling;

            namespace Contoso.Billing;

            // The agent suppresses what naming the types raises where it names them, and the registrations do where they do.
            #pragma warning disable CONTOSO0001, CONTOSO0002, CONTOSO0003, CONTOSO0004, CONTOSO0005
            [Agent("billing")]
            public sealed class BillingAgent(AgentContext context) : Agent(context)
            {
                private readonly IDurableList<Draft> _drafts = context.State.GetOrAddList<Draft>("drafts");

                private readonly IDurableDictionary<string, OldOrder[]> _orders = context.State.GetOrAddDictionary<string, OldOrder[]>("old-orders");

                private readonly IDurableValue<Archive<Stamp>.Entry> _stamped = context.State.GetOrAddValue<Archive<Stamp>.Entry>("stamped");

                private readonly IDurableSet<Shelf.Item> _shelved = context.State.GetOrAddSet<Shelf.Item>("shelved");

                private readonly IDurableQueue<Sample> _samples = context.State.GetOrAddQueue<Sample>("samples");

                private readonly IDurableLog<Sketch> _sketches = context.State.GetOrAddLog<Sketch>("sketches");
            }
            """, drafts, labs);

        // An id that a pragma can't name, the project suppresses, as with NoWarn, for the registrations too, which don't name it.
        var generated = Generation.Run(billing.WithOptions(billing.Options.WithSpecificDiagnosticOptions([new("CONTOSO-0006", ReportDiagnostic.Suppress)])));

        Assert.Empty(generated.Diagnostics);
        Assert.Empty(generated.Errors);
        Assert.DoesNotContain(generated.Output.GetDiagnostics(TestContext.Current.CancellationToken), diagnostic => diagnostic.Id.StartsWith("CONTOSO", StringComparison.Ordinal));
        Assert.Contains("#pragma warning disable CS0612, CS0618, CONTOSO0001, CONTOSO0002, CONTOSO0003, CONTOSO0004, CONTOSO0005 //", generated.Source, StringComparison.Ordinal);
    }

    [Fact]
    public void AChangeToABaseClassInAnotherFileChangesTheAgentsState()
    {
        const string Base = """
            using Oagents;
            using Orleans.Durable.Journaling;

            namespace Contoso.Ledger;

            public abstract class LedgerBase(AgentContext context) : Agent(context)
            {
                protected IDurableList<ENTRY> Entries { get; } = context.State.GetOrAddList<ENTRY>("entries");
            }
            """;
        var before = Generation.Parse(Base.Replace("ENTRY", "string", StringComparison.Ordinal), "Contoso.Ledger/LedgerBase.cs");
        var compilation = Generation.Compile("Contoso.Ledger", """
            using Oagents;

            namespace Contoso.Ledger;

            [Agent("ledger")]
            public sealed class LedgerAgent(AgentContext context) : LedgerBase(context);
            """).AddSyntaxTrees(before);
        var first = Generation.Run(compilation);
        Assert.Contains("options.AddState(\"ledger\", \"entries\", global::Oagents.StateKind.List, typeof(string));", first.Source, StringComparison.Ordinal);

        var after = Generation.Parse(Base.Replace("ENTRY", "long", StringComparison.Ordinal), "Contoso.Ledger/LedgerBase.cs");
        var second = first.Driver.RunGenerators(compilation.ReplaceSyntaxTree(before, after), TestContext.Current.CancellationToken).GetRunResult().Results.Single();
        Assert.Contains("options.AddState(\"ledger\", \"entries\", global::Oagents.StateKind.List, typeof(long));", second.GeneratedSources.Single().SourceText.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AChangeElsewhereLeavesTheGeneratedSourceAsItWas()
    {
        var compilation = Generation.Compile("Contoso.Orders", $$"""
            using System.Text.Json.Serialization;
            using Oagents;

            namespace Contoso.Orders;

            [EventType("com.contoso.orders.placed.v1")]
            public sealed record OrderPlaced(string OrderId);

            [JsonSerializable(typeof(OrderPlaced))]
            public sealed class OrdersJsonContext() : JsonSerializerContext(null)
            {
                {{string.Format(Context, "OrdersJsonContext")}}
            }
            """);
        var first = Generation.Run(compilation);
        Assert.NotNull(first.Source);

        var second = first.Driver
            .RunGenerators(compilation.AddSyntaxTrees(Generation.Parse("namespace Contoso.Orders; public sealed class Unrelated;", "Contoso.Orders/Unrelated.cs")), TestContext.Current.CancellationToken)
            .GetRunResult()
            .Results
            .Single();

        Assert.All(
            second.TrackedSteps[RegistrationsGenerator.Steps.Registrations].SelectMany(step => step.Outputs),
            output => Assert.Contains(output.Reason, new[] { IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged }));

        // The source isn't written again; the diagnostics' step runs with every compilation, to locate them in its trees.
        var source = second.TrackedOutputSteps.SelectMany(step => step.Value).Single(step => step.Inputs.Any(input => input.Source.Name == RegistrationsGenerator.Steps.Registrations));
        Assert.All(source.Outputs, output => Assert.Equal(IncrementalStepRunReason.Cached, output.Reason));
    }
}
