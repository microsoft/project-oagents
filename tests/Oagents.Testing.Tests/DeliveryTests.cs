using Microsoft.Extensions.DependencyInjection;
using Oagents.Runtime;
using Orleans.Durable.Messaging;
using Orleans.Durable.Messaging.Configuration;
using static Oagents.Testing.Tests.Kit;

namespace Oagents.Testing.Tests;

/// <summary>The cluster records the events that the agents' inboxes accept, and withholds the deliveries that a test says to.</summary>
public sealed class DeliveryTests
{
    private static readonly AgentId Ponger = new("ponger", "p-1");
    private static readonly AgentId Sink = new("sink", "p-1");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecordsEachEventThatAnInboxAcceptsOnce()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);

        // A delivery that's already recorded, and one that's still to come.
        var ping = AgentEvent.Create("ping-1", "com.contoso.kit.pinged.v1", "https://tests.contoso.com", new Pinged("hello"), KitJsonContext.Default.Pinged);
        var waiting = cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);
        await cluster.Agents.SendAsync(Ponger, ping, CancellationToken);
        var pinged = await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == Ponger, cancellationToken: CancellationToken);
        var pong = await waiting;

        Assert.Equal(("ping-1", "https://tests.contoso.com"), (pinged.Event.Id, pinged.Event.Source));
        Assert.Equal(Sink, pong.Receiver);
        Assert.Equal("oagents://local/ponger/p-1", pong.Event.Source);
        Assert.Equal(new Ponged("hello", 1, 1), PongOf(pong));

        // The same event again is a duplicate, which the inbox accepted already.
        await cluster.Agents.SendAsync(Ponger, ping, CancellationToken);
        Assert.Equal([Ponger, Sink], cluster.Deliveries.All.Select(delivery => delivery.Receiver));
    }

    [Fact]
    public async Task AWaitForADeliveryThatDoesntComeTimesOut()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);
        await cluster.Agents.SendAsync(Ponger, new Pinged("hello"), CancellationToken);
        await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken);

        var timeout = await Assert.ThrowsAsync<TimeoutException>(
            () => cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver.Type == "nobody", TimeSpan.FromMilliseconds(200), CancellationToken));

        Assert.StartsWith("No delivery matched within 00:00:00.2000000. 2 deliveries, the last:", timeout.Message, StringComparison.Ordinal);
        Assert.Contains($"com.contoso.kit.pinged.v1 '", timeout.Message, StringComparison.Ordinal);
        Assert.Contains($"com.contoso.kit.ponged.v1 '", timeout.Message, StringComparison.Ordinal);
        Assert.Contains($"from oagents://local/ponger/p-1 to {Sink}", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWaitWhoseMatchThrowsFailsWithoutFailingTheDelivery()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);
        var waiting = cluster.Deliveries.WaitForAsync(_ => throw new InvalidOperationException("The match fails."), cancellationToken: CancellationToken);

        await cluster.Agents.SendAsync(Ponger, new Pinged("hello"), CancellationToken);

        Assert.Equal("The match fails.", (await Assert.ThrowsAsync<InvalidOperationException>(() => waiting)).Message);
        Assert.Equal(new Ponged("hello", 1, 1), PongOf(await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken)));
    }

    [Fact]
    public async Task AWithheldDeliveryArrivesOnceTheTestStopsWithholdingIt()
    {
        await using var cluster = await Cluster()
            .ConfigureSilo(silo => silo.Services.Configure<DurableMessagingOptions>(options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(100)))
            .StartAsync(CancellationToken);
        var withheld = 0;

        using (cluster.Deliveries.Withhold(delivery => IsPong(delivery) && Interlocked.Increment(ref withheld) > 0))
        {
            await cluster.Agents.SendAsync(Ponger, new Pinged("held"), CancellationToken);

            // The ponger's outbox delivers the pong again and again, and the test withholds it each time.
            Assert.True(await Eventually.ReadAsync(() => Task.FromResult(Volatile.Read(ref withheld)), attempts => attempts >= 3, cancellationToken: CancellationToken) >= 3);
            Assert.DoesNotContain(cluster.Deliveries.All, IsPong);
        }

        Assert.Equal(new Ponged("held", 1, 1), PongOf(await cluster.Deliveries.WaitForAsync(IsPong, cancellationToken: CancellationToken)));
    }

    [Fact]
    public async Task AMessageThatIsntAnEventGoesOnToItsAgentWhichDeadLettersIt()
    {
        await using var cluster = await Cluster().StartAsync(CancellationToken);
        var inbox = cluster.Client.GetGrain<IMessagingExtension>(cluster.Client.ServiceProvider.GetRequiredService<IAgentIdResolver>().GetGrainId(Ponger));
        var unreadable = new InboxMessage
        {
            Envelope = new Envelope { MessageId = MessageId.Create("unreadable-1"), Subject = AgentEventProtobufFormat.MediaType, Payload = [] },
            SentAt = DateTimeOffset.UtcNow,
        };

        // The inbox accepts it, and the agent dead-letters it unread, as it would outside the test cluster, which records no delivery.
        Assert.True(await inbox.DeliverAsync(unreadable, CancellationToken) is DeliveryResult.Accepted);
        var letter = Assert.Single(await Eventually.ReadAsync(
            () => cluster.DeadLetters.GetAsync(Ponger, CancellationToken).AsTask(), letters => letters.Count > 0, cancellationToken: CancellationToken));
        Assert.Contains("isn't an event in the CloudEvents protobuf format", letter.Reason, StringComparison.Ordinal);
        Assert.Empty(cluster.Deliveries.All);
    }
}
