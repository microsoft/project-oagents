using System.Text.Json;
using Marketing.Agents;
using Marketing.Contracts;
using Marketing.Deterministic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Oagents;
using Oagents.Hosting;
using Oagents.Testing;
using Orleans.Durable.Journaling.Json;

namespace Marketing.AcceptanceTests;

/// <summary>
/// What the agents do besides the scenario's steps: an event that they handled already, under a new id, or an audit of an
/// earlier revision, changes nothing; the writer revises with the auditor's findings; the board applies the events that arrive
/// before the campaign's request, and publishes each change of its view once, in the request's session; and the auditor
/// approves only a revision without findings.
/// </summary>
public sealed class AgentTests
{
    private const string Campaign = "campaign-1";

    private const string Source = "https://contoso.com/marketing/tests";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private static AgentId Board => new(MarketingAgents.CampaignBoard, Campaign);

    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public async Task EventsDeliveredAgainUnderNewIdsChangeNothing(string name)
    {
        var scenario = MarketingScenario.Load(name);
        await using var cluster = await StartAsync(ScriptedModel.Create());
        using var metrics = new MetricRecorder(cluster);
        await cluster.Agents.PublishAsync(new CampaignRequested(Campaign, scenario.Brief), Campaign, CancellationToken);
        var settled = await ReadViewAsync(cluster, MarketingScenario.IsSettled);
        var deliveries = scenario.ExpectedDeliveries(Campaign).Count;
        await HandledAsync(metrics, deliveries);

        // Each event again, to each of its consumers, as a producer that sent it twice would: the latest first, so that the
        // campaign's request comes last, when a board that took it for a new campaign would show the campaign afresh.
        foreach (var marketingEvent in scenario.ExpectedEvents(Campaign).Reverse())
        {
            var descriptor = EventCatalog.V1.Single(descriptor => descriptor.PayloadType == marketingEvent.GetType());
            foreach (var consumer in descriptor.Consumers)
            {
                await cluster.Agents.SendAsync(new AgentId(consumer, Campaign), Again(descriptor.Type, marketingEvent), CancellationToken);
            }
        }

        // The agents handle them, and make nothing of them: they'd handle what they made, too.
        await HandledAsync(metrics, 2 * deliveries);
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal(2 * deliveries, Handled(metrics));
        Assert.Equal(2 * deliveries, cluster.Deliveries.All.Count(delivery => delivery.Receiver.Key == Campaign));
        Assert.Equal(Json(settled), Json(await ReadViewAsync(cluster, MarketingScenario.IsSettled)));
    }

    [Fact]
    public async Task AnAuditOfAnEarlierRevisionChangesNothing()
    {
        // The auditor rejects every revision, so the writer would revise again for any audit that it took for the latest's.
        var scenario = MarketingScenario.Escalation;
        await using var cluster = await StartAsync(ScriptedModel.Create());
        using var metrics = new MetricRecorder(cluster);
        using (cluster.Deliveries.Withhold(delivery => delivery.Receiver.Type == MarketingAgents.Auditor && RevisionOf(delivery) == 2))
        {
            // While the second revision waits for its audit, the writer gets the first's again.
            await cluster.Agents.PublishAsync(new CampaignRequested(Campaign, scenario.Brief), Campaign, CancellationToken);
            await ReadViewAsync(cluster, view => view.Article?.Revision == 2);
            await cluster.Agents.PublishAsync(scenario.ExpectedEvents(Campaign).OfType<ArticleAudited>().First(), Campaign, CancellationToken);
            await HandledAsync(metrics, 3, MarketingAgents.Writer);
            await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
            Assert.DoesNotContain(cluster.Deliveries.All, delivery => RevisionOf(delivery) == 3);
        }

        scenario.AssertOutcome(await ReadViewAsync(cluster, MarketingScenario.IsSettled));
    }

    [Fact]
    public async Task TheWriterRevisesWithTheAuditorsFindings()
    {
        var scenario = MarketingScenario.Golden;
        List<ChatMessage[]> writes = [];
        var model = ScriptedModel.Create().AsBuilder().Use((messages, options, next, cancellationToken) =>
        {
            if (messages.First().Text == WriterAgent.Instructions)
            {
                lock (writes)
                {
                    writes.Add([.. messages]);
                }
            }

            return next(messages, options, cancellationToken);
        }).Build();
        await using var cluster = await StartAsync(model);

        await cluster.Agents.PublishAsync(new CampaignRequested(Campaign, scenario.Brief), Campaign, CancellationToken);
        await ReadViewAsync(cluster, MarketingScenario.IsSettled);

        // The conversation so far: the brief, then the first revision, and the auditor's findings.
        var revising = Assert.Single(writes, messages => messages.Length > 2);
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.User], revising.Select(message => message.Role));
        Assert.Equal([WriterAgent.Instructions, scenario.Brief, scenario.Script.Writer[0]], revising.Take(3).Select(message => message.Text));
        Assert.All(scenario.Script.Auditor[0].Findings, finding => Assert.Contains(finding, revising[3].Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheBoardAppliesTheEventsThatArriveBeforeTheRequest()
    {
        var scenario = MarketingScenario.Golden;
        await using var cluster = await StartAsync(ScriptedModel.Create());
        using var metrics = new MetricRecorder(cluster);

        // The board's request is late, so the writer's first revision reaches the board before it: the board fails the
        // revision, and the runtime retries it.
        Task publishing;
        var requested = TypeOf<CampaignRequested>();
        using (cluster.Deliveries.Withhold(delivery => delivery.Receiver.Type == MarketingAgents.CampaignBoard && delivery.Event.Type == requested))
        {
            publishing = cluster.Agents.PublishAsync(new CampaignRequested(Campaign, scenario.Brief), Campaign, CancellationToken).AsTask();
            await Eventually.ReadAsync(
                () => Task.FromResult(metrics.Of("oagents.events.handled", ("oagents.agent.type", MarketingAgents.CampaignBoard), ("oagents.outcome", "retried")).Length),
                retried => retried > 0,
                cancellationToken: CancellationToken);
            Assert.Null(await cluster.Agents.AskAsync<GetCampaign, CampaignView?>(Board, new GetCampaign(), CancellationToken));
        }

        await publishing;
        scenario.AssertOutcome(await ReadViewAsync(cluster, MarketingScenario.IsSettled));
    }

    [Fact]
    public async Task TheBoardPublishesEachChangeOnceInTheRequestsSession()
    {
        // The updates go to an agent that the test subscribes to them, as the API's relay watches them on NATS.
        const string Session = "session-1";
        var scenario = MarketingScenario.Golden;
        await using var cluster = await StartAsync(ScriptedModel.Create(), options => options.Subscribe(CampaignViewUpdated.TypeName, UiProbeAgent.Type));
        using var metrics = new MetricRecorder(cluster);
        var brief = new CampaignRequested(Campaign, scenario.Brief);
        var request = AgentEvent.Create("request-1", TypeOf<CampaignRequested>(), Source, brief, MarketingJsonContext.Default.CampaignRequested) with
        {
            Subject = Campaign,
            SessionId = Session,
        };
        await cluster.Agents.PublishAsync(request, CancellationToken);
        var settled = Json(await ReadViewAsync(cluster, MarketingScenario.IsSettled));

        // From the campaign's start to its end, and every event of the campaign carried the request's session over, so every
        // update has it, as the relay needs.
        var updates = await Eventually.ReadAsync(() => Task.FromResult(Updates(cluster)), updates => updates.Any(update => update.View == settled), cancellationToken: CancellationToken);
        Assert.Contains(Json(CampaignView.Start(brief)), updates.Select(update => update.View));
        Assert.Contains(settled, updates.Select(update => update.View));
        Assert.All(updates, update => Assert.Equal(Session, update.Session));
        Assert.Equal(updates.Count, updates.Select(update => update.View).Distinct().Count());

        // The board's events again change nothing, so it publishes nothing.
        var handled = scenario.ExpectedEvents(Campaign).Count;
        await HandledAsync(metrics, handled, MarketingAgents.CampaignBoard);
        foreach (var marketingEvent in scenario.ExpectedEvents(Campaign))
        {
            await cluster.Agents.SendAsync(Board, Again(TypeOf(marketingEvent), marketingEvent), CancellationToken);
        }

        await HandledAsync(metrics, 2 * handled, MarketingAgents.CampaignBoard);
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal(updates.Count, Updates(cluster).Count);
    }

    [Fact]
    public async Task TheAuditorApprovesOnlyARevisionWithoutFindings()
    {
        // The model approves the first revision, yet finds something; and rejects the second, yet finds nothing.
        using var model = new FakeChatClient(request => request.Messages[^1].Text == "Meet Contoso Stride."
            ? """{ "approved": true, "findings": [ "No call to action." ] }"""
            : """{ "approved": false, "findings": [] }""");
        await using var cluster = await StartAsync(model);

        await cluster.Agents.PublishAsync(new ArticleDrafted(Campaign, 1, "Meet Contoso Stride."), Campaign, CancellationToken);
        await cluster.Agents.PublishAsync(new ArticleDrafted(Campaign, 2, "Meet Contoso Stride, again."), Campaign, CancellationToken);
        foreach (var expected in new ArticleAudited[] { new(Campaign, 1, Approved: false, ["No call to action."]), new(Campaign, 2, Approved: false, []) })
        {
            var audit = await cluster.Deliveries.WaitForAsync(
                delivery => delivery.Receiver.Type == MarketingAgents.Writer && RevisionOf(delivery) == expected.Revision, cancellationToken: CancellationToken);
            Assert.Equal(Json(expected), Json(audit.Event.GetData(MarketingJsonContext.Default.ArticleAudited)!));
        }
    }

    private static Task<OagentsTestCluster> StartAsync(IChatClient model, Action<OagentsOptions>? configure = null) =>
        new OagentsTestClusterBuilder()
            .ConfigureOagents(configure ?? (_ => { }))
            .ConfigureSilo(silo =>
            {
                silo.UseJsonJournalFormat(MarketingAgentsJsonContext.Default);
                silo.Services.AddSingleton(model);
            })
            .StartAsync(CancellationToken);

    // The board's updates that the probe took: their session, and their view's JSON.
    private static List<(string? Session, string View)> Updates(OagentsTestCluster cluster) =>
    [
        .. cluster.Deliveries.All
            .Where(delivery => delivery.Receiver == new AgentId(UiProbeAgent.Type, Campaign))
            .Select(delivery => (delivery.Event.SessionId, Json(delivery.Event.GetData(MarketingAgentsJsonContext.Default.CampaignViewUpdated)!.View))),
    ];

    private static async Task<CampaignView> ReadViewAsync(OagentsTestCluster cluster, Func<CampaignView, bool> done)
    {
        var view = await Eventually.ReadAsync(
            async () => await cluster.Agents.AskAsync<GetCampaign, CampaignView?>(Board, new GetCampaign(), CancellationToken),
            view => view is not null && done(view),
            cancellationToken: CancellationToken);
        Assert.True(view is not null && done(view), $"The campaign's view didn't get there: {view}");
        return view;
    }

    private static int Handled(MetricRecorder metrics, string? agentType = null) =>
        (int)metrics.Of("oagents.events.handled", ("oagents.outcome", "completed"))
            .Where(measurement => agentType is null || measurement.Tag("oagents.agent.type") == agentType)
            .Sum(measurement => measurement.Value);

    private static async Task HandledAsync(MetricRecorder metrics, int count, string? agentType = null)
    {
        var handled = await Eventually.ReadAsync(() => Task.FromResult(Handled(metrics, agentType)), handled => handled >= count, cancellationToken: CancellationToken);
        Assert.True(handled >= count, $"The agents handled {handled} events, not {count}.");
    }

    // The revision that an event is about: a revision's draft or audit.
    private static int? RevisionOf(Delivery delivery) =>
        delivery.Event.Type == TypeOf<ArticleDrafted>() ? delivery.Event.GetData(MarketingJsonContext.Default.ArticleDrafted)!.Revision
        : delivery.Event.Type == TypeOf<ArticleAudited>() ? delivery.Event.GetData(MarketingJsonContext.Default.ArticleAudited)!.Revision
        : null;

    private static string TypeOf<TEvent>() => EventCatalog.V1.Single(descriptor => descriptor.PayloadType == typeof(TEvent)).Type;

    private static string TypeOf(IMarketingEvent marketingEvent) => EventCatalog.V1.Single(descriptor => descriptor.PayloadType == marketingEvent.GetType()).Type;

    // The same content as an event of the scenario's, under a new id.
    private static AgentEvent Again(string type, IMarketingEvent marketingEvent) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Type = type,
        Source = Source,
        Subject = Campaign,
        DataContentType = AgentEvent.JsonContentType,
        Data = JsonSerializer.SerializeToUtf8Bytes(marketingEvent, marketingEvent.GetType(), MarketingJsonContext.Default),
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, value.GetType(), MarketingJsonContext.Default);
}

/// <summary>Takes the campaign boards' updates, which the tests find among the deliveries, where a test subscribes it to them.</summary>
[Agent(Type)]
public sealed class UiProbeAgent(AgentContext context) : Agent(context), IHandle<CampaignViewUpdated>
{
    /// <summary>The probe's agent type.</summary>
    public const string Type = "ui-probe";

    /// <inheritdoc />
    public ValueTask HandleAsync(CampaignViewUpdated update, EventContext context) => ValueTask.CompletedTask;
}
