# Marketing sample

The canonical end-to-end sample of Oagents vNext. A team of agents turns a campaign brief into an audited article, an image and a social media post. The sample grows with every phase, and its golden scenario is each phase's acceptance test. **End goal:** it runs on kind with one command and deploys to AKS with `azd up`.

**Current stage: 0.** The scenario, the event contracts and the acceptance harness are in place; the agents arrive in stage 1 (PM-02). The pre-vNext version of the sample is in [`legacy/samples/marketing`](../../legacy/samples/marketing).

| Path | Contents |
|---|---|
| [`SCENARIO.md`](SCENARIO.md) | The golden scenario and its variants, event catalog, campaign view, deterministic mode, stage plan and decisions |
| [`scenario/`](scenario) | The scenarios' briefs, scripted agent responses, expected outcomes and real-model rubric: `golden.json` and `escalation.json` |
| [`src/Marketing.Contracts`](src/Marketing.Contracts) | Event contracts, the v1 event catalog and `CampaignView` |
| [`tests/Marketing.AcceptanceTests`](tests/Marketing.AcceptanceTests) | The acceptance harness, with pluggable targets |

## Running the acceptance tests

```bash
dotnet test --project samples/marketing/tests/Marketing.AcceptanceTests
```

The definition tests (scenario files, event catalog and campaign view) always run. The end-to-end tests (the golden scenario and its escalation and durability variants) run against the target named by `MARKETING_TARGET`: `InProcess` (the default), `Aspire`, `Kind` or `Aks`. `Kind` and `Aks` also read `MARKETING_BASE_URL`. Until the selected target exists, the scenario tests are reported as skipped, together with the stage that adds the target. See [SCENARIO.md](SCENARIO.md#acceptance-harness) for details.
