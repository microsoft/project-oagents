using System.Diagnostics;
using System.Net.Http.Json;
using Spikes.Kubernetes.Tests.Infrastructure;
using Spikes.Streaming.Conversation;
using Spikes.Streaming.Gateway;
using Spikes.Streaming.Hosting;

namespace Spikes.Kubernetes.Tests;

/// <summary>Spike S3's streaming on Kubernetes: a real crash of the conversation's silo, and keep-alives through a proxy.</summary>
public sealed class StreamingTests
{
    private static KindCluster Cluster => KindCluster.Instance;

    [Fact(Timeout = 600_000)]
    public async Task AReplyWhoseSiloIsKilledStreamsAgainOnTheClientsConnection()
    {
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        var conversation = $"c{Guid.NewGuid():N}"[..10];
        var turn = $"{conversation}.m1";
        var clock = Stopwatch.StartNew();
        await using var membership = new MembershipWatch(Cluster, clock);

        // A 30 s reply: 1,500 fragments, one every 20 ms.
        const int Fragments = 1_500;
        using (var submitted = await Cluster.Silos.PostAsJsonAsync($"conversations/{conversation}/messages", new UserMessage(turn, $"fragments={Fragments} delay=20"), GatewayJson.Options, cancellationToken))
        {
            submitted.EnsureSuccessStatusCode();
        }

        var host = (await Cluster.LocateAsync("conversation", conversation, cancellationToken))!;
        var client = new SseClient(Cluster.Silos, conversation, clock);
        var hundredth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = client.ReadAsync(nativeEvent =>
        {
            if (nativeEvent is { Kind: "draft-item", Sequence: 99 })
            {
                hundredth.TrySetResult();
            }

            return SseClient.IsTurnEnd(nativeEvent, turn);
        }, cancellationToken, avoid: host);
        await hundredth.Task.WaitAsync(cancellationToken);

        // The conversation's silo crashes: no shutdown runs, so nothing abandons the draft. The client stays connected to
        // another pod, whose gateway reads the conversation again.
        var pod = await Cluster.SiloPodAsync(host, cancellationToken);
        var silo = membership.AddressOf(pod.Name, clock.Elapsed)!;
        var killed = clock.Elapsed;
        await KindCluster.KillSiloProcessAsync(pod, cancellationToken);
        await reading;

        var lost = client.Events.First(entry => entry.Event.Kind == "draft-item").Event.DraftId!;
        var abandoned = Assert.Single(client.Events, entry => entry.Event.Kind == "draft-abandoned");
        Assert.Equal((lost, "PreviousActivation"), (abandoned.Event.DraftId, abandoned.Event.Reason));
        var replacement = client.Events.First(entry => entry.Event.Kind == "draft-item" && entry.Event.DraftId != lost);
        var reply = Assert.Single(client.Events, entry => entry.Event is { Kind: "entry", Item.Kind: EntryKind.Assistant }).Event.Item!;
        Assert.Equal(new ModelScript(Fragments, TimeSpan.Zero).Text, reply.Text);
        Assert.Equal(replacement.Event.DraftId, reply.Id);
        Assert.Single(client.ServedBy);
        Results.Record("Conversation silo killed mid-reply",
            $"The client read from {client.ServedBy[0]}; the conversation's silo, on {host}, was killed after 100 fragments. The client learned " +
            $"the draft was lost (PreviousActivation) {Results.Seconds(abandoned.At - killed)} after the kill and received the replacement's " +
            $"first fragment after {Results.Seconds(replacement.At - killed)}, on the same connection. Membership declared the silo dead after " +
            $"{Results.Seconds(membership.FirstSeen(silo, "Dead") - killed)}.");
    }

    [Fact(Timeout = 300_000)]
    public async Task KeepAlivesHoldAnIdleStreamOpenThroughAProxyThatClosesIdleResponses()
    {
        KindCluster.SkipUnlessEnabled();
        var cancellationToken = TestContext.Current.CancellationToken;
        await Cluster.ResetAsync(3, cancellationToken);
        using var proxy = new HttpClient { BaseAddress = new("http://localhost:30081/"), Timeout = Timeout.InfiniteTimeSpan };
        var clock = Stopwatch.StartNew();

        // The proxy closes a response that sends nothing for 10 s. With a keep-alive every 4 s, an idle stream stays open.
        var keptAlive = new SseClient(proxy, $"idle-{Guid.NewGuid():N}", clock);
        using var thirtySeconds = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        thirtySeconds.CancelAfter(TimeSpan.FromSeconds(30));
        var closedAt = await keptAlive.ReadUntilClosedAsync("?keepAliveSeconds=4", thirtySeconds.Token)
            .ContinueWith(task => task.IsCanceled ? (TimeSpan?)null : task.Result, TaskScheduler.Default);
        Assert.Null(closedAt);
        Assert.InRange(keptAlive.KeepAlives.Count, 6, 8);

        // With keep-alives every 60 s, the proxy closes it.
        clock.Restart();
        var silent = new SseClient(proxy, $"idle-{Guid.NewGuid():N}", clock);
        var cut = await silent.ReadUntilClosedAsync("?keepAliveSeconds=60", cancellationToken);
        Assert.InRange(cut.TotalSeconds, 9, 15);
        Results.Record("SSE keep-alives through a proxy",
            $"Through a proxy which closes responses idle for 10 s, a stream with a keep-alive comment every 4 s stayed open for 30 s " +
            $"({keptAlive.KeepAlives.Count} keep-alives); one with keep-alives every 60 s was cut after {Results.Seconds(cut)}.");
    }
}
