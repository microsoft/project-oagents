# Architecture decision records

Oagents vNext records its architecture decisions as ADRs. The [design plan's decision log](../02-design-plan.md#15-decisions-to-make-together) summarizes them; the ADRs are the record that code, docs and backlog items cite ("per ADR-0004").

## Status

| Status | Meaning |
|---|---|
| **Accepted** | Settled. Changing it takes a new ADR that supersedes this one. |
| **Proposed** | The design plan's recommended default. Work proceeds on it. It becomes Accepted when its confirmation (a spike, a review) holds, or is superseded when the confirmation shows otherwise. |
| **Superseded** | Replaced by the ADR it links to. |

## Records

| ADR | Decision | Status | Confirmation |
|---|---|---|---|
| [ADR-0001](0001-durable-first.md) | Durable-first: `net11.0` and `Microsoft.Orleans.Durable` | Accepted | Phase 0 review (P0-10): go, [review](../04-phase-0-review.md) |
| [ADR-0002](0002-release-alignment.md) | Previews on `net11.0`, 1.0 on .NET 12 LTS | Proposed | Orleans.Durable's stable release plan |
| [ADR-0003](0003-mei-core-and-maf-bridge.md) | `Microsoft.Extensions.AI` core with a bidirectional MAF bridge | Accepted | MAF bridge (P2-12) |
| [ADR-0004](0004-per-topic-transports.md) | Per-topic transports, durable messaging by default | Accepted | Spike S2 (P0-04), [findings](../../../spikes/S2-Messaging/FINDINGS.md) |
| [ADR-0005](0005-json-schema-first.md) | JSON Schema-first payload contracts | Accepted | Schema compatibility suite (P1-04), [guide](../event-types.md) |
| [ADR-0006](0006-expression-language.md) | CEL for every expression, evaluated by Celly behind an Oagents interface | Accepted | Spike S6 (P0-08), [findings](../../../spikes/S6-Expressions/FINDINGS.md); policy hooks (P1-10) |
| [ADR-0007](0007-definition-registry-and-crds.md) | In-cluster registry as runtime truth, CRDs as the Kubernetes authoring surface | Accepted | Spike S5 (P0-07), [findings](../../../spikes/S5-Declarative/FINDINGS.md); operator (P5-02) |
| [ADR-0008](0008-dotnet-operator.md) | The operator is written in .NET | Proposed | Operator (P5-02) |
| [ADR-0009](0009-clean-break.md) | Clean break from today's Oagents, with a migration guide | Proposed | Migration guide (PX-01) |
| [ADR-0010](0010-drop-dapr-variant.md) | Drop the Dapr variant | Proposed | — |
| [ADR-0011](0011-journal-storage.md) | Journal storage off Azure: S3-compatible and Redis now, PostgreSQL upstream | Proposed | Kind deployment (PM-06) |
| [ADR-0012](0012-cel-policies.md) | Built-in CEL policies at runtime; Kyverno or OPA optional at admission | Accepted | Spike S6 (P0-08), [findings](../../../spikes/S6-Expressions/FINDINGS.md); policy hooks (P1-10), [guide](../policies.md) |
| [ADR-0013](0013-v1-pattern-scope.md) | Seven orchestration patterns in v1 | Proposed | Pattern library (P3-03, P3-04) |
| [ADR-0014](0014-explicit-turn-engine.md) | An explicit turn engine on `Microsoft.Extensions.AI` types | Accepted | Spike S1 (P0-03), [findings](../../../spikes/S1-DurableTurn/FINDINGS.md); spike S7 (P0-09), [findings](../../../spikes/S7-MafParity/FINDINGS.md) |
| [ADR-0015](0015-topic-ordering.md) | Unordered topics by default, ordered topics opt-in | Accepted | Spike S2 (P0-04), [findings](../../../spikes/S2-Messaging/FINDINGS.md) |
| [ADR-0016](0016-package-naming.md) | `Oagents.*` packages and namespaces | Accepted | — |
| [ADR-0017](0017-agent-identity.md) | Runtime-minted agent tokens; pod mTLS through SPIFFE or `podCertificate` | Proposed | Identity (P5-05), threat model (PX-02) |
| [ADR-0018](0018-ecosystem-integration.md) | Integrate the Kubernetes agent ecosystem; build only the durable runtime and operator | Proposed | P5-06, P5-07, P6-04 |
| [ADR-0019](0019-maf-workflow-compatibility.md) | MAF workflows: import YAML in Phase 4, evaluate durable execution in Phase 6 | Proposed | P4-08, P6-08 |
| [ADR-0020](0020-event-type-names.md) | Event type names: reverse-DNS prefix and major version | Accepted | Analyzer (P1-03), registry (P1-04) |

## Writing an ADR

- Copy [`template.md`](template.md) to `NNNN-short-title.md`. ADR numbers follow the decision IDs in the design plan (ADR-0020 records D20); a new decision takes the next free number in both places.
- Keep it short: the context that forces the decision, the decision, its consequences, the alternatives and how it will be confirmed.
- Link it from the design plan's decision log and from the backlog items that implement it.
- Never rewrite the decision of an accepted ADR. Supersede it with a new ADR and update both statuses.
