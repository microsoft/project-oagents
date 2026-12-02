# ADR-0007: In-cluster registry as runtime truth, CRDs as the Kubernetes authoring surface

- **Status:** Accepted
- **Date:** 2026-12-02
- **Decision log:** D7 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-07 (spike S5), P4-02 (registry), P4-03 (admission), P4-07 (MCP server), P5-02 (operator)

## Context

Agents, workflows and event types must be registrable at runtime, including by coding agents, without redeploying ([design plan §7.2](../02-design-plan.md#72-definition-lifecycle--runtime-registration-without-redeploying)). Oagents must work without Kubernetes (local development, tests, other hosts) and feel native on Kubernetes (GitOps, RBAC, `kubectl`). Kubernetes resources alone can't serve hosts without Kubernetes and would make silos depend on the Kubernetes API. A registry API alone would bypass GitOps and Kubernetes RBAC.

## Decision

The journaled in-cluster `DefinitionRegistry` is the runtime source of truth: immutable versions, rollout, and sessions pinned to versions. On Kubernetes, CRDs are the authoring surface; the operator reconciles them into the registry and writes status back. Without Kubernetes, and for developers and coding agents, a policy-gated API writes to the registry directly. Every path runs the same validation and admission pipeline.

## Consequences

- Definitions behave the same with and without Kubernetes; Kubernetes users get GitOps and `kubectl`, and coding agents get the MCP server and the CLI.
- Silos read definitions from the registry and need no Kubernetes API access.
- Two write paths must not fight. The registry records each definition's origin, and the API must not silently override a definition that a CRD manages. P4-02 and P5-02 specify the rule.
- The operator has to handle a registry that is briefly unavailable, and report it in the resource status.

## Alternatives considered

- **CRDs only:** no path without Kubernetes; silos would watch the Kubernetes API; runtime-generated definitions would need cluster credentials.
- **Registry API only:** no GitOps, and no Kubernetes RBAC on who may define agents.

## Confirmation

Spike S5 (P0-07) proves versioned registration and pinning: a session started on v1 stays on v1 after v2 is registered, and rollback works. The operator (P5-02) proves reconciliation and status.

Spike S5 ([findings](../../../spikes/S5-Declarative/FINDINGS.md)) confirmed it: definitions registered while the silos ran were validated, versioned and run by one generic grain. A session stayed on v1 after v2 was registered, through a deactivation and a crash; a rollback gave new sessions v1 again. Two findings bear on this decision:
- **Both write paths can apply the same content safely.** A version is identified by the digest of its canonical JSON, so registering content the registry already holds adds no version; concurrent registrations of one content created one. The operator can reconcile as often as it likes.
- **The definition format must fit Kubernetes.** A custom resource's `metadata` keeps only `ObjectMeta`'s fields, so a version label goes in `metadata.labels`, and agent type names are DNS subdomains.
