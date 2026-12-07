# Marketing sample

The canonical end-to-end sample of Oagents vNext. A team of agents turns a campaign brief into an audited article, an image and a social media post. The sample grows with every phase, and its golden scenario is each phase's acceptance test. **End goal:** it runs on kind with one command and deploys to AKS with `azd up`.

**Current stage: 1.** The agents run on the core runtime: code-defined and keyed by campaign, with typed events, subscriptions, durable delivery and journaled state. The deterministic mode's model answers them from the scenario files. They run locally on Aspire, behind the sample's API and the legacy front end, and the acceptance tests run them in-process and on Aspire. The pre-vNext version of the sample is in [`legacy/samples/marketing`](../../legacy/samples/marketing).

| Path | Contents |
|---|---|
| [`SCENARIO.md`](SCENARIO.md) | The golden scenario and its variants, event catalog, campaign view, deterministic mode, stage plan and decisions |
| [`scenario/`](scenario) | The scenarios' briefs, scripted agent responses, expected outcomes and real-model rubric: `golden.json` and `escalation.json` |
| [`src/Marketing.Contracts`](src/Marketing.Contracts) | Event contracts, the v1 event catalog, `CampaignView` and the request for it, and their JSON contracts |
| [`src/Marketing.Agents`](src/Marketing.Agents) | The agents: writer, auditor, graphic designer, community manager and campaign board |
| [`src/Marketing.Deterministic`](src/Marketing.Deterministic) | The deterministic mode's model, which answers each agent from the scenario files' scripts |
| [`src/Marketing.Silo`](src/Marketing.Silo) | An Orleans silo that hosts the agents, with the deterministic mode's model |
| [`src/Marketing.Api`](src/Marketing.Api) | An Orleans client: the sample's API, which submits briefs and reads campaigns, and the front end's SignalR hub, which relays the campaign boards' updates |
| [`src/Marketing.AppHost`](src/Marketing.AppHost) | The Aspire AppHost: Redis for the cluster's membership and the agents' journals, NATS for the boards' updates, two silos, the API and the front end |
| [`src/frontend`](src/frontend) | The legacy sample's Next.js front end, kept working until stage 6 brings an AG-UI one |
| [`src/Marketing.ServiceDefaults`](src/Marketing.ServiceDefaults) | OpenTelemetry for the Aspire dashboard, Orleans' and Oagents' instruments included, and health checks |
| [`schemas/`](schemas) | The recorded revisions of the event types' JSON Schemas, named after the ids that the events' `dataschema` carries, and of the campaign view's, which the board answers its ask with, in the request type's `response` folder ([event types](../../docs/vnext/event-types.md)) |
| [`state-schemas/`](state-schemas) | The recorded revisions of the JSON Schemas of the agents' state, by agent type and name ([the schemas of agents' state](../../docs/vnext/journals.md#the-schemas-of-agents-state)) |
| [`tests/Marketing.AcceptanceTests`](tests/Marketing.AcceptanceTests) | The acceptance harness, with pluggable targets, and the agents' own tests |

## How it works

Each agent is keyed by campaign, so every campaign gets its own agents. They subscribe to the events they handle, and publish theirs on the campaign's topic. Every event also reaches the campaign board.

```mermaid
flowchart LR
    user([user]) -- campaign.requested --> writer
    writer -- article.drafted --> auditor
    auditor -- article.audited --> writer
    writer -- article.finalized --> designer[graphic-designer]
    writer -- article.finalized --> manager[community-manager]
    designer -- image.created --> board[(campaign-board)]
    manager -- social-post.drafted --> board
    writer -- article.escalated --> board
    board -. campaign-view.updated .-> ui([front end])
```

An agent is a class whose handlers subscribe to its events. It asks the model first, then changes its journaled state and publishes its events, which the runtime commits together once the handler returns. The auditor, without its instructions to the model:

```csharp
[Agent(MarketingAgents.Auditor)]
public sealed class AuditorAgent(AgentContext context, IChatClient model) : Agent(context), IHandle<ArticleDrafted>
{
    private readonly IDurableValue<int> _audited = context.State.GetOrAddValue<int>("audited");

    [Subscribe]
    public async ValueTask HandleAsync(ArticleDrafted draft, EventContext context)
    {
        // A revision is audited once: an older one, or one delivered again, isn't.
        if (draft.Revision <= _audited.Value)
        {
            return;
        }

        ChatMessage[] conversation = [new(ChatRole.System, Instructions), new(ChatRole.User, draft.Text)];
        var verdict = (await model.GetResponseAsync<Audit>(conversation, MarketingAgentsJsonContext.Default.Options, cancellationToken: context.CancellationToken)).Result;

        // An approved revision has no findings: a verdict that approves one with findings doesn't approve it.
        _audited.Value = draft.Revision;
        context.Publish(new ArticleAudited(draft.CampaignId, draft.Revision, verdict.Approved && verdict.Findings.Count == 0, verdict.Findings));
    }
}
```

The campaign board folds the events into the campaign's `CampaignView`, and answers `GetCampaign`, an ask, with it. Each time the view changes, the board publishes it for the UI, as `CampaignViewUpdated`, on an ephemeral topic: best effort, on NATS, with the session of the request that started the campaign, which every event of the campaign carries. A silo that hosts the agents needs the JSON contracts of their state for its journals, a chat client, and the ephemeral topic's transport:

```csharp
silo.UseJsonJournalFormat(MarketingAgentsJsonContext.Default)
    .AddOagents(options => options.AddMarketing())        // the boards' updates go on an ephemeral topic
    .AddNatsEphemeralTopics(nats => nats.Url = natsUrl);
silo.Services.AddSingleton(ScriptedModel.Create());       // the deterministic mode's model, until stage 2 brings real ones
```

A client submits a brief by publishing `CampaignRequested` on the new campaign's topic, and reads the campaign by asking its board:

```csharp
await agents.PublishAsync(new CampaignRequested(campaignId, brief), campaignId);
var view = await agents.AskAsync<GetCampaign, CampaignView?>(new AgentId(MarketingAgents.CampaignBoard, campaignId), new GetCampaign());
```

The front end talks to the API's SignalR hub, `/articlehub`, as it did to the legacy sample's. A page joins its session, a new id for each page load, and each message that it sends is a new campaign's brief, which the hub publishes in the page's session. The API's relay watches the boards' updates, and sends the pages of each update's session the messages for what the view shows that the last update didn't: the writer's revisions, the auditor's findings and approvals, the outcome, the image and the post. An update that's lost shows with the next, but for a revision in between, since a view keeps the latest revision only.

## Run it

You need the .NET 11 SDK, Docker, and the [Aspire CLI](https://get.aspire.dev) 17. From this directory:

```bash
aspire run
```

Open the front end at http://localhost:5302, and send the golden scenario's brief from its chat: *"Launch Contoso Stride, our new running shoe made from recycled ocean plastic, to urban runners."* The writer's revisions, the auditor's findings, the image and the post show in the chat as they happen, and the post with its image under "Social Media posts". The AppHost installs the front end's packages first, with npm, so it needs Node.js 18 or later.

Or submit the brief through the API, then read the campaign as it goes:

```bash
curl -X POST http://localhost:5300/api/campaigns -H 'Content-Type: application/json' \
  -d '{ "brief": "Launch Contoso Stride, our new running shoe made from recycled ocean plastic, to urban runners." }'
curl http://localhost:5300/api/campaigns/{campaignId}
```

The deterministic mode's model answers each agent after a second (`Marketing:ModelLatency`), so the campaign is `Ready` about five seconds later. It answers only the scenario files' briefs: another brief's request is dead-lettered. Stop a silo from the dashboard while a campaign runs, and the other silo takes its agents over from their journals, in Redis. See [Running Oagents locally with Aspire](../../docs/vnext/aspire.md) for how the AppHost and the services fit together.

## Running the acceptance tests

```bash
dotnet test --project samples/marketing/tests/Marketing.AcceptanceTests
```

The definition tests (scenario files, event catalog and campaign view), the deterministic model's tests and the agents' own tests always run, and so do the schema tests, which check that the event types' schemas are compatible both ways with the revisions in [`schemas/`](schemas), and the agents' state's with those in [`state-schemas/`](state-schemas): after a compatible change, record its new revision by running the tests with `OAGENTS_RECORD_SCHEMAS=1`, and commit it; a breaking change is a new event type, the next major version, or, for the agents' state, a migration to a new name. The end-to-end tests (the golden scenario and its escalation and durability variants) run against the target named by `MARKETING_TARGET`: `InProcess` (the default), `Aspire`, `Kind` or `Aks`. `Kind` and `Aks` also read `MARKETING_BASE_URL`. Until the selected target exists, the scenario tests are reported as skipped, together with the stage that adds the target. See [SCENARIO.md](SCENARIO.md#acceptance-harness) for details.

With `MARKETING_TARGET=Aspire`, the end-to-end tests start the AppHost, without the front end (`Marketing:FrontEnd=false`), as CI does, and go through the API, whose own test checks its answers to a brief without text and to a campaign that it doesn't have. The front end's test goes through the hub, as the front end does, and checks that a page sees each step of each scenario's campaign, in order. The durability variant stops one of the two silos, cleanly, which may or may not host the campaign's agents: the in-process target's kill is the one that always hits them.

The `InProcess` target runs the agents on two silos in the test's process. Its model takes half a second to answer, as a real one takes its time, so the durability variant's kill lands while the campaign is under way: it kills the silo of the campaign's writer while the writer revises, and the campaign completes on the other silo. The target records the events that the agents accept, so each end-to-end test also checks that each event reached each of its consumers once.
