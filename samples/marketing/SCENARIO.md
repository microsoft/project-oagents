# Marketing sample — canonical scenario

> **Stage 1 (PM-02):** the agents on the core runtime, in deterministic mode, which run locally on Aspire behind the sample's API and the legacy front end; the acceptance tests run them in-process and on Aspire, in CI. Stage 0 (PM-01) wrote this specification, the event contracts and the acceptance harness.

The marketing sample is the single end-to-end sample used to build and test Oagents vNext ([design plan §14.1](../../docs/vnext/02-design-plan.md)). It grows with every phase, and the golden scenario below is the acceptance test of each phase. **End goal:** the sample runs locally on kind with one command and deploys to AKS with `azd up`.

## Cast

| Agent | Keyed by | Responsibility |
|---|---|---|
| `writer` | campaign | Drafts the campaign article and revises it after each rejection, up to `maxRevisions` revisions; finalizes the approved revision, or escalates the last one |
| `auditor` | campaign | Reviews each draft against brand and compliance rules |
| `graphic-designer` | campaign | Creates the campaign image from the final article |
| `community-manager` | campaign (brand from stage 3) | Writes the social media post from the final article |
| `campaign-board` | campaign | Folds the campaign's events into the `CampaignView` that the UI and the tests read, and pushes its changes to the UI |

Events travel on topic `(type, source = campaign id)`, so every campaign gets its own agent instances. Subscriptions replace the legacy sample's "every agent receives every event" and its `NOTFORME` prompt trick.

## Golden scenario: launch a campaign

Brief: *"Launch Contoso Stride, our new running shoe made from recycled ocean plastic, to urban runners."*

| # | What happens | Visible in `CampaignView` |
|---|---|---|
| 1 | The user submits the brief | `Drafting` |
| 2 | `writer` drafts revision 1 | article r1 |
| 3 | `auditor` flags an unsubstantiated superlative | one finding, `Revising` |
| 4 | `writer` revises: revision 2 drops the claim | article r2, `Drafting` |
| 5 | `auditor` approves r2; `writer` finalizes it | final article, `Finalized` |
| 6 | `graphic-designer` creates the image | image |
| 7 | `community-manager` writes the post | social post, `Ready` |

**Invariants** (every run, scripted or with a real model):

- At most `maxRevisions` revisions. Every revision is audited, and the writer revises only after a rejection.
- The article is finalized only after the auditor approves it. The image and the post are made from it, exactly once each.
- If the auditor still rejects revision `maxRevisions`, the writer escalates instead: the campaign waits in `NeedsReview`, with no image and no post.
- Redelivered events change nothing, and the campaign settles (`Ready` or `NeedsReview`, with each revision's audit) within `timeoutSeconds`.

**Deterministic runs** also match their scenario file exactly. For the golden scenario ([`scenario/golden.json`](scenario/golden.json)) that means two revisions, one finding, the flagged claim gone from the final article, and `#ContosoStride` in the post.

**Real-model runs** (from stage 2) cannot match exact text. They assert the invariants, and an LLM judge built on `Microsoft.Extensions.AI.Evaluation` grades the scenario's `rubric` (for example, "the final article makes no unsubstantiated superlative or absolute claims"); every item must pass. Real-model runs are not part of PR CI.

**Durability variant** (from stage 1): kill a silo right after step 3. The outcome must be identical, with nothing lost or duplicated.

**Escalation variant** ([`scenario/escalation.json`](scenario/escalation.json), deterministic mode only): the brief insists on calling Contoso Stride "the most sustainable shoe in the world". The writer keeps the claim, the auditor rejects all three revisions, and the writer escalates revision 3. The campaign waits in `NeedsReview`; from stage 2, a person finalizes the revision anyway or cancels the campaign.

## Event catalog v1

Event types follow the Oagents naming convention (design plan §4.2, decision D20): the reverse-DNS name of the organization that defines the event, a dot-separated name ending in a past-tense verb, and the major version. A compatible payload change keeps the type; a breaking change gets the next major version, published alongside the old one for a while.

| CloudEvents type | Payload | Producer | Consumers |
|---|---|---|---|
| `com.contoso.marketing.campaign.requested.v1` | `CampaignRequested(CampaignId, Brief)` | user (via the API) | writer, campaign-board |
| `com.contoso.marketing.article.drafted.v1` | `ArticleDrafted(CampaignId, Revision, Text)` | writer | auditor, campaign-board |
| `com.contoso.marketing.article.audited.v1` | `ArticleAudited(CampaignId, Revision, Approved, Findings)` | auditor | writer, campaign-board |
| `com.contoso.marketing.article.finalized.v1` | `ArticleFinalized(CampaignId, Revision, Text)` | writer | graphic-designer, community-manager, campaign-board |
| `com.contoso.marketing.article.escalated.v1` | `ArticleEscalated(CampaignId, Revision, Text, Findings)` | writer | campaign-board |
| `com.contoso.marketing.image.created.v1` | `ImageCreated(CampaignId, ImageUri, Prompt)` | graphic-designer | campaign-board |
| `com.contoso.marketing.social-post.drafted.v1` | `SocialPostDrafted(CampaignId, Text)` | community-manager | campaign-board |

The C# contracts are in [`src/Marketing.Contracts`](src/Marketing.Contracts). They replace the legacy `EventTypes` enum and its `Dictionary<string, string>` payloads.

Planned additions, all prefixed with `com.contoso.marketing.`:

| Stage | Events |
|---|---|
| 2 | `social-post.approval-requested.v1`, `social-post.approved.v1`, `social-post.published.v1`; `campaign.cancelled.v1` when a person cancels an escalated campaign |
| 3 | `campaign.completed.v1`, `follow-up.scheduled.v1`, `engagement.observed.v1` |
| 4 | `social-post.localized.v1` (from the runtime-added translator) |
| 6 | an external legal reviewer publishes `article.audited.v1` as a second auditor; `engagement.scored.v1` from the Python sentiment agent |

## Campaign view

`CampaignView` is what the UI shows and what the acceptance tests assert on. The `campaign-board` agent keeps it: a pure fold over the campaign's events (`CampaignView.Start` + `Apply`). The fold is idempotent and ignores stale drafts, so at-least-once delivery cannot change the outcome. The board answers `GetCampaign` (`com.contoso.marketing.campaign-view.requested.v1`), an ask, with the view, or with nothing while it has no request for the campaign. Each time the view changes, the board publishes it for the UI, as `CampaignViewUpdated` (`com.contoso.marketing.campaign-view.updated.v1`), on an ephemeral topic: best effort, with the whole view, so a UI that misses an update catches up with the next. It's not in the catalog, since it's no event between the cast's agents, and it carries the session of the request that started the campaign, which the API's hub sets to the page's and the relay sends the update's messages to. The user's request reaches the board another way than the agents' events do, which can arrive first: the board fails such an event, and the runtime retries it until the request is in. Its status is derived from its content:

| Status | When |
|---|---|
| `Drafting` | No final article yet, and the current revision has no open findings |
| `Revising` | The audit of the current revision has findings |
| `NeedsReview` | The writer escalated: the auditor still rejected the last allowed revision |
| `Finalized` | The article is final; the image or the post is still missing |
| `Ready` | Final article, image and post are all present |

Stage 2 adds `AwaitingApproval`, `Published` and `Cancelled`.

## Deterministic mode

CI runs the scenarios without model keys:

- **Stage 1:** scripted responses per agent and call, from the scenario file whose brief matches the campaign's brief. The agents ask an `IChatClient`, which in deterministic mode is `ScriptedModel` ([`src/Marketing.Deterministic`](src/Marketing.Deterministic)): a `FakeChatClient` (`Oagents.Testing`) that answers from the request alone, the same on every silo and at every attempt. It knows the agent by the instructions that the request starts with; the scenario by the brief, which only the writer gets, or by the revision that the request is about; and the writer's call by the revisions in its conversation. Briefs and revisions are therefore unique across scenario files. A request that no scenario answers fails permanently, so its event is dead-lettered. The model can take its time to answer, as a real one does: the `InProcess` target's takes half a second.
- **Stage 2 onward:** fixtures replayed from recorded journals.
- **Images:** the graphic designer returns the placeholder `placeholder:campaign-image`.

## Acceptance harness

[`tests/Marketing.AcceptanceTests`](tests/Marketing.AcceptanceTests) drives the sample the way the UI does, against a pluggable target:

| `MARKETING_TARGET` | System under test | Available from |
|---|---|---|
| `InProcess` (default) | In-process Orleans test cluster of two silos | stage 1 (PM-02) |
| `Aspire` | The Aspire AppHost: Redis and NATS in Docker, two silos and the API | stage 1 (PM-02) |
| `Kind` | The sample on kind, at `MARKETING_BASE_URL` | stage 5a (PM-06) |
| `Aks` | The sample on AKS, at `MARKETING_BASE_URL` | stage 5b (PM-07) |

HTTP targets use the sample's API:

| Request | Response |
|---|---|
| `POST /api/campaigns` with `{ "brief": "…" }` | `202 { "campaignId": "…" }` |
| `GET /api/campaigns/{campaignId}` | `200` with the `CampaignView`, or `404` |
| `POST /api/campaigns/{campaignId}/approval` with `{ "approved": true }` (stage 2) | `202` |

The end-to-end tests run the golden scenario and its escalation and durability variants. Until the selected target exists, they are reported as skipped with the stage that enables them. A target that can inject faults runs the durability variant. The `InProcess` target kills the silo of the campaign's writer, which is revising the article by then. The `Aspire` target stops one of its two silos, cleanly, as a rolling update does: it can't tell which one hosts the campaign's agents, so the stop may move them, or leave them on the other silo. A target that records the events its agents accept also shows that a run loses and duplicates nothing: each event reaches each of its consumers in the catalog once. The definition tests (scenario files, event catalog and campaign view) always run, and so do the deterministic model's and the agents' own tests. On a target with the API, the API's test checks its answers to what the scenarios don't send: `400` for a brief without text, and `404` for a campaign that it doesn't have; and the front end's test goes through the API's SignalR hub, as the front end does, and checks that a page sees each step of each scenario's campaign, in order. CI runs the end-to-end tests in-process, then the end-to-end, API and front end tests on Aspire, and builds the front end.

## Stages

| Stage | Item | Phase | The sample gains | Acceptance |
|---|---|---|---|---|
| 0 | PM-01 | P0 | This specification, contracts, harness | Definition tests in CI |
| 1 | PM-02 | P1 | Code-defined agents on the core runtime; UI via a SignalR bridge; Aspire | Golden scenario with the escalation and durability variants: `InProcess` and `Aspire` in CI |
| 2 | PM-03 | P2 | Real models, image tool, streaming, approval before publishing, a person resolves escalations, budgets | + approval and escalation round-trips; real model graded by the rubric locally, replay fixtures in CI; a crash mid-turn repeats no model or tool call |
| 3 | PM-04 | P3 | Campaign as a durable workflow; autonomous community manager | + restarts mid-run; follow-ups on schedule within budget (accelerated time) |
| 4 | PM-05 | P4 | Declarative definitions; a coding agent adds a translator at runtime | YAML variant; the translator joins new campaigns while running ones stay pinned |
| 5a | PM-06 | P5 | One-command install on kind with dashboards and autoscaling | `Kind` in CI, including a pod kill |
| 5b | PM-07 | P5 | `azd up` to AKS | `Aks` with a real model |
| 6 | PM-08 | P6 | AG-UI front end; A2A legal reviewer; Python sentiment agent; publishing via MCP | `Kind` with the legal reviewer as a second auditor and the Python agent |

## Decisions

Settled in the review of PM-01 ([#120](https://github.com/microsoft/project-oagents/pull/120)):

| Topic | Decision | Why |
|---|---|---|
| Event type names | Reverse-DNS prefix and major version, framework-wide (design plan, D20) | CloudEvents recommends it; names stay unique when events cross organizations (A2A agents, the journal tap, other languages); journals store type names, so they are fixed before anything is journaled |
| Campaign view | A `campaign-board` agent per campaign | A read model is an ordinary agent, with subscriptions, journaled state and UI push, and needs no new framework concept |
| Real-model checks | Invariants plus a rubric graded with `Microsoft.Extensions.AI.Evaluation` | Real models don't reproduce exact text, and invariants alone would pass a poor campaign |
| Revision limit | Escalate to a person; no image or post | When the loop doesn't converge, a person decides (as when a budget is exhausted), and no assets are made from rejected copy |
