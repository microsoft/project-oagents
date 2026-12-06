using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;
using Orleans.Durable.Journaling;
using Orleans.Metadata;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Journals name no CLR type, so that renaming or moving a type, or upgrading a dependency, can't stop an agent from recovering
/// its journal (spike S1): the JSON journal writes no type names, and Orleans' binary format writes aliases, which every type
/// and interface that Orleans writes for Oagents has.
/// </summary>
public sealed class JournalTypeNameTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public void EveryTypeAndInterfaceThatOrleansWritesHasAnAliasAndEveryGrainItsType()
    {
        var types = typeof(Agent).Assembly.GetTypes();

        Assert.Empty(SerializedTypes(typeof(Agent).Assembly)
            .Concat(types.Where(type => type.IsInterface && type.IsAssignableTo(typeof(IAddressable))))
            .Where(type => !type.IsDefined(typeof(AliasAttribute), inherit: false))
            .Select(type => type.FullName));
        Assert.Empty(types
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(Grain)))
            .Where(type => !type.GetCustomAttributes(inherit: false).OfType<IGrainTypeProviderAttribute>().Any())
            .Select(type => type.FullName));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("orleans-binary")]
    public async Task JournalsNameNoClrType(string format)
    {
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            messaging: options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(100),
            oagents: options =>
            {
                options.Ordering = new OrderingPolicy { GapTimeout = TimeSpan.FromSeconds(1) };
                options.Subscribe(new Subscription(SubscriptionKind.Fixed, EventTypes.TextShared, "listener", "names-1"));
                options.Subscribe(new Subscription(SubscriptionKind.Fixed, EventTypes.TextShared, "listener", "names-2"));
            },
            configureSilo: silo => silo.Services.Configure<JournaledStateManagerOptions>(options => options.JournalFormatKey = format));
        var recorder = new AgentId("recorder", "names");

        // Every piece of state that the runtime journals: an agent's state, the events it publishes and sends, once for all
        // their receivers; an event scheduled for later; a retry, and a dead letter; an ordered topic's held and missing
        // events; and the subscription registry's subscriptions.
        await cluster.Client.ServiceProvider.GetRequiredService<ISubscriptions>().SubscribeAsync(Subscription.ForType(EventTypes.TickCounted, "recorder"), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("billing", "names"), new OrderPlaced("o-n", "names", 3m), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("reminder", "names"), new OrderPlaced("o-r", "names", 1m), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("flaky", "names"), new Reminded("fail-until-2"), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("flaky", "names"), new Reminded("permanent"), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("broadcaster", "names"), new Reminded($"{EventTypes.TextShared} 2 16"), CancellationToken);
        using (cluster.Deliveries.Withhold(delivery => delivery.Receiver == recorder && delivery.Event.GetData(TestJsonContext.Default.Step)?.Number == 2))
        {
            await cluster.Agents.SendAsync(new AgentId("sequencer", "names"), new Reminded("step 1 3 names"), CancellationToken);
            Assert.Equal(
                ["step 1", "step 3"],
                await Eventually.ReadAsync(() => cluster.Client.GetGrain<IRecorderProbe>("names").GetHandledAsync(), handled => handled.Length == 2, TimeSpan.FromSeconds(30), CancellationToken));
        }

        await Eventually.ReadAsync(() => cluster.Client.GetGrain<ILedgerProbe>("names").GetEntriesAsync(), entries => entries.Length == 1, cancellationToken: CancellationToken);
        await Eventually.ReadAsync(() => cluster.Client.GetGrain<IReminderProbe>("names").GetRunsAsync(), runs => runs.Length == 1, TimeSpan.FromSeconds(30), CancellationToken);
        await Eventually.ReadAsync(() => cluster.Client.GetGrain<IFlakyProbe>("names").GetHandledAsync(), handled => handled is ["fail-until-2 2"], TimeSpan.FromSeconds(30), CancellationToken);
        await Eventually.ReadAsync(
            async () => (await cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>().GetAsync(new AgentId("flaky", "names"), CancellationToken)).Count,
            count => count == 1,
            cancellationToken: CancellationToken);
        foreach (var listener in (string[])["names-1", "names-2"])
        {
            await Eventually.ReadAsync(() => cluster.Client.GetGrain<IListenerProbe>(listener).GetHeardAsync(), heard => heard == 2, cancellationToken: CancellationToken);
        }

        var journals = cluster.Journals.All.Select(journal => string.Concat(journal.Writes.Concat(journal.Snapshots))).Where(text => text.Length > 0).ToList();
        Assert.True(journals.Count >= 10, $"{journals.Count} journals were written.");

        // No type that Orleans serializes for Oagents or the application is named. Errors that a journal keeps as text, such as
        // why a delivery failed, can name anything, and recovery reads no type by them.
        var names = SerializedTypes(typeof(Agent).Assembly).Concat(SerializedTypes(typeof(LedgerEntry).Assembly)).Select(type => type.FullName!).ToList();
        Assert.Contains("Oagents.Runtime.SentEvent", names);
        Assert.All(names, name => Assert.DoesNotContain(journals, journal => journal.Contains(name, StringComparison.Ordinal)));
    }

    private static IEnumerable<Type> SerializedTypes(System.Reflection.Assembly assembly) =>
        assembly.GetTypes().Where(type => type.IsDefined(typeof(GenerateSerializerAttribute), inherit: false));
}
