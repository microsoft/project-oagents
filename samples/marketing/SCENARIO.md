# Marketing sample — canonical scenario

> **Stage 0 (PM-01):** this specification, the event contracts and the acceptance harness. The agents arrive in stage 1 (PM-02).

The marketing sample is the single end-to-end sample used to build and test Oagents vNext ([design plan §14.1](../../docs/vnext/02-design-plan.md)). It grows with every phase, and the golden scenario below is the acceptance test of each phase. **End goal:** the sample runs locally on kind with one command and deploys to AKS with `azd up`.

## Cast

| Agent | Keyed by | Responsibility |
|---|---|---|
| `writer` | campaign | Drafts the campaign article and revises it until the auditor approves, at most `maxRevisions` times; then finalizes it |
| `auditor` | campaign | Reviews each draft against brand and compliance rules |
| `graphic-designer` | campaign | Creates the campaign image from the final article |
| `community-manager` | campaign (brand from stage 3) | Writes the social media post from the final article |
| `campaign-board` | campaign | Folds the campaign's events into the `CampaignView` that the UI and the tests read |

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

**Invariants** (every run, scripted or with a real model): at most `maxRevisions` revisions; every revision is audited, and the writer revises only after a rejection; the article is finalized once, and the image and the post are made from it, exactly once each; redelivered events change nothing; the scenario completes within `timeoutSeconds`.

**Deterministic runs** also match [`scenario/golden.json`](scenario/golden.json) exactly: two revisions, one finding, the flagged claim gone from the final article, and `#ContosoStride` in the post.

**Durability variant** (from stage 1): kill a silo right after step 3. The outcome must be identical, with nothing lost or duplicated.

## Event catalog v1

| CloudEvents type | Payload | Producer | Consumers |
|---|---|---|---|
| `marketing.campaign.requested.v1` | `CampaignRequested(CampaignId, Brief)` | user (via the API) | writer, campaign-board |
| `marketing.article.drafted.v1` | `ArticleDrafted(CampaignId, Revision, Text)` | writer | auditor, campaign-board |
| `marketing.article.audited.v1` | `ArticleAudited(CampaignId, Revision, Approved, Findings)` | auditor | writer, campaign-board |
| `marketing.article.finalized.v1` | `ArticleFinalized(CampaignId, Revision, Text, OpenFindings)` | writer | graphic-designer, community-manager, campaign-board |
| `marketing.image.created.v1` | `ImageCreated(CampaignId, ImageUri, Prompt)` | graphic-designer | campaign-board |
| `marketing.social-post.drafted.v1` | `SocialPostDrafted(CampaignId, Text)` | community-manager | campaign-board |

The C# contracts are in [`src/Marketing.Contracts`](src/Marketing.Contracts). They replace the legacy `EventTypes` enum and its `Dictionary<string, string>` payloads.

Planned additions:

| Stage | Events |
|---|---|
| 2 | `marketing.social-post.approval-requested.v1`, `marketing.social-post.approved.v1`, `marketing.social-post.published.v1` |
| 3 | `marketing.campaign.completed.v1`, `marketing.follow-up.scheduled.v1`, `marketing.engagement.observed.v1` |
| 4 | `marketing.social-post.localized.v1` (from the runtime-added translator) |
| 6 | an external legal reviewer publishes `marketing.article.audited.v1` as a second auditor; `marketing.engagement.scored.v1` from the Python sentiment agent |

## Campaign view

`CampaignView` is what the UI shows and what the acceptance tests assert on. It is a pure fold over the campaign's events (`CampaignView.Start` + `Apply`). The fold is idempotent and ignores stale drafts, so at-least-once delivery cannot change the outcome. Its status is derived from its content:

| Status | When |
|---|---|
| `Drafting` | No final article yet, and the current revision has no open findings |
| `Revising` | The audit of the current revision has findings |
| `Finalized` | The article is final; the image or the post is still missing |
| `Ready` | Final article, image and post are all present |

Stage 2 adds `AwaitingApproval` and `Published`.

## Deterministic mode

CI runs the scenario without model keys:

- **Stage 1:** scripted responses per agent and call, read from `golden.json`.
- **Stage 2 onward:** fixtures replayed from recorded journals.
- **Images:** the graphic designer returns the placeholder `placeholder:campaign-image`.

Real-model runs (stage 2 onward) assert the invariants only.

## Acceptance harness

[`tests/Marketing.AcceptanceTests`](tests/Marketing.AcceptanceTests) drives the sample the way the UI does, against a pluggable target:

| `MARKETING_TARGET` | System under test | Available from |
|---|---|---|
| `InProcess` (default) | In-process Orleans test cluster | stage 1 (PM-02) |
| `Aspire` | The Aspire AppHost | stage 1 (PM-02) |
| `Kind` | The sample on kind, at `MARKETING_BASE_URL` | stage 5a (PM-06) |
| `Aks` | The sample on AKS, at `MARKETING_BASE_URL` | stage 5b (PM-07) |

HTTP targets use the sample's API:

| Request | Response |
|---|---|
| `POST /api/campaigns` with `{ "brief": "…" }` | `202 { "campaignId": "…" }` |
| `GET /api/campaigns/{campaignId}` | `200` with the `CampaignView`, or `404` |
| `POST /api/campaigns/{campaignId}/approval` with `{ "approved": true }` (stage 2) | `202` |

Until the selected target exists, the scenario tests are reported as skipped with the stage that enables them. The definition tests (script, catalog and view) always run.

## Stages

| Stage | Item | Phase | The sample gains | Acceptance |
|---|---|---|---|---|
| 0 | PM-01 | P0 | This specification, contracts, harness | Definition tests in CI |
| 1 | PM-02 | P1 | Code-defined agents on the core runtime; UI via a SignalR bridge; Aspire | Golden and durability variant, `InProcess` in CI and `Aspire` locally |
| 2 | PM-03 | P2 | Real models, image tool, streaming, approval before publishing, budgets | + approval round-trip; real model locally, replay fixtures in CI; a crash mid-turn repeats no model or tool call |
| 3 | PM-04 | P3 | Campaign as a durable workflow; autonomous community manager | + restarts mid-run; follow-ups on schedule within budget (accelerated time) |
| 4 | PM-05 | P4 | Declarative definitions; a coding agent adds a translator at runtime | YAML variant; the translator joins new campaigns while running ones stay pinned |
| 5a | PM-06 | P5 | One-command install on kind with dashboards and autoscaling | `Kind` in CI, including a pod kill |
| 5b | PM-07 | P5 | `azd up` to AKS | `Aks` with a real model |
| 6 | PM-08 | P6 | AG-UI front end; A2A legal reviewer; Python sentiment agent; publishing via MCP | `Kind` with the legal reviewer as a second auditor and the Python agent |
