using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>Upcasters: an agent that handles a later version of an event type takes the earlier versions' events too.</summary>
public sealed class UpcastTests(AgentClusterFixture fixture) : IClassFixture<AgentClusterFixture>
{
    private AgentCluster Cluster => fixture.Cluster;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnAgentThatHandlesALaterVersionTakesTheEarlierVersionsEventsUpcast()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var cashier = new AgentId("cashier", "c-1");
        await Cluster.Agents.SendAsync(cashier, new PaymentTakenV1("o-1", 1250), CancellationToken);
        await Cluster.Agents.SendAsync(cashier, new PaymentTakenV2("o-2", 7.5m), CancellationToken);
        await Cluster.Agents.SendAsync(cashier, new PaymentTaken("o-3", 3m, "USD"), CancellationToken);

        // Each up the chain to the version it handles; the envelope stays as it was published.
        var taken = await Eventually.ReadAsync(() => Cluster.Client.GetGrain<ICashierProbe>("c-1").GetTakenAsync(), taken => taken.Length == 3, cancellationToken: CancellationToken);
        Assert.Equal(
            [
                $"v3 o-1 12.5 EUR from {PaymentTypes.TakenV1}",
                $"v3 o-2 7.5 EUR from {PaymentTypes.TakenV2}",
                $"v3 o-3 3 USD from {PaymentTypes.TakenV3}",
            ],
            taken.Order(StringComparer.Ordinal));

        // An event handled as a later version counts, by its own type and the version it was handled as.
        Assert.Single(metrics.Of("oagents.events.upcast", ("oagents.agent.type", "cashier"), ("oagents.event.type", PaymentTypes.TakenV1), ("oagents.event.upcast_to", PaymentTypes.TakenV3)));
        Assert.Single(metrics.Of("oagents.events.upcast", ("oagents.agent.type", "cashier"), ("oagents.event.type", PaymentTypes.TakenV2), ("oagents.event.upcast_to", PaymentTypes.TakenV3)));
        Assert.Empty(metrics.Of("oagents.events.upcast", ("oagents.event.type", PaymentTypes.TakenV3)));
    }

    [Fact]
    public async Task AnEventGoesUpTheChainToTheFirstVersionThatItsAgentHandles()
    {
        var till = new AgentId("till", "t-1");
        await Cluster.Agents.SendAsync(till, new PaymentTakenV1("o-4", 400), CancellationToken);
        await Cluster.Agents.SendAsync(till, new PaymentTakenV2("o-5", 5m), CancellationToken);
        await Cluster.Agents.SendAsync(till, new PaymentTaken("o-6", 6m, "USD"), CancellationToken);

        var taken = await Eventually.ReadAsync(() => Cluster.Client.GetGrain<ITillProbe>("t-1").GetTakenAsync(), taken => taken.Length == 3, cancellationToken: CancellationToken);
        Assert.Equal(
            [
                $"v2 o-4 4 - from {PaymentTypes.TakenV1}",
                $"v2 o-5 5 - from {PaymentTypes.TakenV2}",
                $"v3 o-6 6 USD from {PaymentTypes.TakenV3}",
            ],
            taken.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ALaterVersionsHandlerComesBeforeTheEnvelopesAndAnAgentWithNeitherDeadLettersTheEvent()
    {
        var drawer = new AgentId("drawer", "d-1");
        await Cluster.Agents.SendAsync(drawer, new PaymentTakenV1("o-7", 700), CancellationToken);
        await Cluster.Agents.SendAsync(drawer, new Reminded("count the drawer"), CancellationToken);

        var taken = await Eventually.ReadAsync(() => Cluster.Client.GetGrain<IDrawerProbe>("d-1").GetTakenAsync(), taken => taken.Length == 2, cancellationToken: CancellationToken);
        Assert.Equal([$"envelope {EventTypes.Reminded}", $"v3 o-7 7 EUR from {PaymentTypes.TakenV1}"], taken.Order(StringComparer.Ordinal));

        // The ledger handles no version of a payment.
        var ledger = new AgentId("ledger", "l-payments");
        await Cluster.Agents.SendAsync(ledger, new PaymentTakenV1("o-8", 800), CancellationToken);
        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLettersOf(ledger), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Contains($"Agent 'ledger/l-payments' has no handler for event", letter.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEventThatCantBeUpcastIsDeadLetteredAtOnce()
    {
        using var metrics = new MetricRecorder(Cluster.Test);
        var cashier = new AgentId("cashier", "c-refund");
        await Cluster.Agents.SendAsync(cashier, new PaymentTakenV1("o-9", -100), CancellationToken);

        var letter = Assert.Single(await Eventually.ReadAsync(() => DeadLettersOf(cashier), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Contains(
            "couldn't be upcast from PaymentTakenV1 to PaymentTaken, which agent 'cashier/c-refund' handles: A payment can't be negative.",
            letter.Reason,
            StringComparison.Ordinal);
        Assert.Single(metrics.Of(
            "oagents.events.handled",
            ("oagents.agent.type", "cashier"),
            ("oagents.event.type", PaymentTypes.TakenV1),
            ("oagents.outcome", "dead_lettered"),
            ("oagents.dead_letter.reason", "unreadable")));
        Assert.Empty(await Cluster.Client.GetGrain<ICashierProbe>("c-refund").GetTakenAsync());
    }

    [Fact]
    public async Task AnUpcastEventFollowsTheRetryPolicyOfTheHandlerThatHandlesIt()
    {
        // The cashier's handler of the latest version makes one attempt, whether it fails before it changes state or after.
        var cashier = new AgentId("cashier", "c-failing");
        await Cluster.Agents.SendAsync(cashier, new PaymentTakenV1("fail-1", 100), CancellationToken);
        await Cluster.Agents.SendAsync(cashier, new PaymentTakenV1("dirty-2", 200), CancellationToken);

        var letters = await Eventually.ReadAsync(() => DeadLettersOf(cashier), letters => letters.Count == 2, cancellationToken: CancellationToken);
        Assert.Equal(2, letters.Count);
        Assert.All(letters, letter => Assert.Equal(1, letter.Attempts));
        Assert.All(letters, letter => Assert.Contains("at 1 attempt(s), all that its retry policy allows", letter.Reason, StringComparison.Ordinal));
        Assert.Empty(await Cluster.Client.GetGrain<ICashierProbe>("c-failing").GetTakenAsync());
    }

    [Fact]
    public void UpcastersMakeChainsOfVersionsBetweenRegisteredEventTypes()
    {
        static OagentsOptions Payments() => new OagentsOptions()
            .AddEventType(PaymentTypes.TakenV1, PaymentsJsonContext.Default.PaymentTakenV1)
            .AddEventType(PaymentTypes.TakenV2, PaymentsJsonContext.Default.PaymentTakenV2)
            .AddEventType(PaymentTypes.TakenV3, PaymentsJsonContext.Default.PaymentTaken);
        static string Refused(OagentsOptions options) => Assert.Throws<InvalidOperationException>(options.BuildEventTypes).Message;

        // Registered again, an upcaster keeps its first registration; a chain of three is fine.
        Payments()
            .AddUpcaster<PaymentTakenV1, PaymentTakenV2>(PaymentTakenV2.Upcast)
            .AddUpcaster<PaymentTakenV1, PaymentTakenV2>(PaymentTakenV2.Upcast)
            .AddUpcaster<PaymentTakenV2, PaymentTaken>(previous => new PaymentTaken(previous.OrderId, previous.Amount, "EUR"))
            .BuildEventTypes();

        Assert.Equal(
            $"{typeof(PaymentTakenV1)} is registered to upcast to {typeof(Reminded)}, but {typeof(Reminded)} has no event type name: give it one with [EventType], or register it with OagentsOptions.AddEventType.",
            Refused(Payments().AddUpcaster<PaymentTakenV1, Reminded>(previous => new Reminded(previous.OrderId))));
        Assert.StartsWith(
            $"{typeof(PaymentTakenV1)} is registered to upcast to itself",
            Refused(Payments().AddUpcaster<PaymentTakenV1, PaymentTakenV1>(previous => previous)),
            StringComparison.Ordinal);
        Assert.Equal(
            $"'{PaymentTypes.TakenV1}' is registered to upcast to '{PaymentTypes.TakenV2}' and to '{PaymentTypes.TakenV3}': an event type upcasts to its next version only, which upcasts to the one after it.",
            Refused(Payments()
                .AddUpcaster<PaymentTakenV1, PaymentTakenV2>(PaymentTakenV2.Upcast)
                .AddUpcaster<PaymentTakenV1, PaymentTaken>(previous => new PaymentTaken(previous.OrderId, previous.Cents / 100m, "EUR"))));
        Assert.StartsWith(
            "The upcasters from '",
            Refused(Payments()
                .AddUpcaster<PaymentTakenV1, PaymentTakenV2>(PaymentTakenV2.Upcast)
                .AddUpcaster<PaymentTakenV2, PaymentTakenV1>(previous => new PaymentTakenV1(previous.OrderId, (int)(previous.Amount * 100)))),
            StringComparison.Ordinal);
        Assert.StartsWith(
            $"'{AskTypes.GetTally}' is registered to upcast to '{PaymentTypes.TakenV1}', but request types aren't upcast",
            Refused(Payments()
                .AddAssembly(typeof(TallyAgent).Assembly)
                .AddUpcaster<GetTally, PaymentTakenV1>(_ => new PaymentTakenV1("tally", 0))),
            StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => Payments().AddUpcaster<AgentEvent, PaymentTakenV1>(_ => new PaymentTakenV1("envelope", 0)));
    }

    private Task<IReadOnlyList<DeadLetter>> DeadLettersOf(AgentId agent) =>
        Cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>().GetAsync(agent, CancellationToken).AsTask();
}
