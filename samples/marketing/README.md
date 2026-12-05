# Marketing sample

The canonical end-to-end sample of Oagents vNext. A team of agents turns a campaign brief into an audited article, an image and a social media post. The sample grows with every phase, and its golden scenario is each phase's acceptance test. **End goal:** it runs on kind with one command and deploys to AKS with `azd up`.

**Current stage: 1, part 1 of 2.** The agents run on the core runtime: code-defined and keyed by campaign, with typed events, subscriptions, durable delivery and journaled state. The deterministic mode's model answers them from the scenario files, and the acceptance tests run them in an in-process cluster. Part 2 adds the API, the UI and the Aspire AppHost. The pre-vNext version of the sample is in [`legacy/samples/marketing`](../../legacy/samples/marketing).

| Path | Contents |
|---|---|
| [`SCENARIO.md`](SCENARIO.md) | The golden scenario and its variants, event catalog, campaign view, deterministic mode, stage plan and decisions |
| [`scenario/`](scenario) | The scenarios' briefs, scripted agent responses, expected outcomes and real-model rubric: `golden.json` and `escalation.json` |
| [`src/Marketing.Contracts`](src/Marketing.Contracts) | Event contracts, the v1 event catalog, `CampaignView` and the request for it, and their JSON contracts |
| [`src/Marketing.Agents`](src/Marketing.Agents) | The agents: writer, auditor, graphic designer, community manager and campaign board |
| [`src/Marketing.Deterministic`](src/Marketing.Deterministic) | The deterministic mode's model, which answers each agent from the scenario files' scripts |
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

The campaign board folds the events into the campaign's `CampaignView`, and answers `GetCampaign`, an ask, with it. A silo that hosts the agents needs the JSON contracts of their state for its journals, and a chat client:

```csharp
silo.UseJsonJournalFormat(MarketingAgentsJsonContext.Default);
silo.Services.AddSingleton(ScriptedModel.Create());   // the deterministic mode's model, until stage 2 brings real ones
```

A client submits a brief by publishing `CampaignRequested` on the new campaign's topic, and reads the campaign by asking its board:

```csharp
await agents.PublishAsync(new CampaignRequested(campaignId, brief), campaignId);
var view = await agents.AskAsync<GetCampaign, CampaignView?>(new AgentId(MarketingAgents.CampaignBoard, campaignId), new GetCampaign());
```

## Running the acceptance tests

```bash
dotnet test --project samples/marketing/tests/Marketing.AcceptanceTests
```

The definition tests (scenario files, event catalog and campaign view), the deterministic model's tests and the agents' own tests always run. The end-to-end tests (the golden scenario and its escalation and durability variants) run against the target named by `MARKETING_TARGET`: `InProcess` (the default), `Aspire`, `Kind` or `Aks`. `Kind` and `Aks` also read `MARKETING_BASE_URL`. Until the selected target exists, the scenario tests are reported as skipped, together with the stage that adds the target. See [SCENARIO.md](SCENARIO.md#acceptance-harness) for details.

The `InProcess` target runs the agents on two silos in the test's process. Its model takes half a second to answer, as a real one takes its time, so the durability variant's kill lands while the campaign is under way: it kills the silo of the campaign's writer while the writer revises, and the campaign completes on the other silo. The target records the events that the agents accept, so each end-to-end test also checks that each event reached each of its consumers once.
