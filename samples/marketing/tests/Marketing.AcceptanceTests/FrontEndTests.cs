extern alias api;

using System.Threading.Channels;
using api::Marketing.Api;
using Marketing.AcceptanceTests.Targets;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Marketing.AcceptanceTests;

/// <summary>
/// The legacy front end's hub shows a page each step of the campaigns that it submits, as the front end uses it. It runs against
/// the targets that have the API, selected by <c>MARKETING_TARGET</c>.
/// </summary>
public sealed class FrontEndTests
{
    [Fact]
    public async Task APageSeesEachStepOfTheCampaignsThatItSubmits()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var kind = MarketingTargets.Selected;
        if (kind == MarketingTargetKind.InProcess)
        {
            Assert.Skip("The InProcess target has no API: select one that has, such as MARKETING_TARGET=Aspire.");
        }

        if (MarketingTargets.UnavailableReason(kind) is { } reason)
        {
            Assert.Skip(reason);
        }

        await using var target = await MarketingTargets.StartAsync(kind, cancellationToken);
        var api = Assert.IsAssignableFrom<HttpTarget>(target).Api;
        var received = Channel.CreateUnbounded<FrontEndMessage>();
        await using var hub = new HubConnectionBuilder().WithUrl(new Uri(api.BaseAddress!, "/articlehub")).Build();
        hub.On<FrontEndMessage>("ReceiveMessage", message => received.Writer.TryWrite(message));
        await hub.StartAsync(cancellationToken);

        // A page needs a session, and a campaign a brief.
        var noSession = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("ConnectToAgent", " ", cancellationToken));
        Assert.Contains("A page needs a session", noSession.Message, StringComparison.Ordinal);
        var noBrief = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("ProcessMessage", new FrontEndMessage("page-1", " ", FrontEndMessages.Writer), cancellationToken));
        Assert.Contains("A campaign needs a brief.", noBrief.Message, StringComparison.Ordinal);

        // A page session for each scenario, whose campaigns run at once: each session's messages come to the page that joined it.
        var scenarios = MarketingScenario.AllNames.Select(MarketingScenario.Load).ToDictionary(_ => Guid.NewGuid().ToString());
        foreach (var (userId, scenario) in scenarios)
        {
            await hub.InvokeAsync("ConnectToAgent", userId, cancellationToken);
            await hub.InvokeAsync("ProcessMessage", new FrontEndMessage(userId, scenario.Brief, FrontEndMessages.Writer), cancellationToken);
        }

        var expected = scenarios.SelectMany(session => FrontEndMessagesTests.Steps(session.Value, session.Key)).ToList();
        var messages = new List<FrontEndMessage>();
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(scenarios.Values.Max(scenario => scenario.Timeout));
            try
            {
                while (messages.Count < expected.Count)
                {
                    messages.Add(await received.Reader.ReadAsync(deadline.Token));
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Assert.Fail($"The page got {messages.Count} of {expected.Count} messages: {string.Join(", ", messages.Select(message => message.Agent))}.");
            }
        }

        // Each agent's messages, in order; what different agents say can interleave, such as the image and the post.
        foreach (var group in expected.GroupBy(message => (message.UserId, message.Agent)))
        {
            Assert.Equal(group, messages.Where(message => (message.UserId, message.Agent) == group.Key));
        }

        // And nothing more.
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        Assert.False(received.Reader.TryRead(out var extra), $"An extra message: {extra}");
    }
}
