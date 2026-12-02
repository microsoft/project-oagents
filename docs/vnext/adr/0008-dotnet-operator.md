# ADR-0008: The operator is written in .NET

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D8 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P5-02 (operator, CRDs and validating webhooks)

## Context

The operator reconciles the Oagents CRDs (`OagentsCluster`, `Agent`, `Workflow`, `EventType`, `ModelProvider`, `ToolServer`, `AgentPolicy`) into the definition registry, manages silo pools and serves validating webhooks ([design plan §9.4](../02-design-plan.md#94-operator-and-crds)). The resource models, their JSON Schemas and the validation pipeline are C# (P4-01, P4-03). Go with kubebuilder and controller-runtime is the ecosystem default and has the most mature tooling; kagent's controller is written in Go. .NET has KubeOps and the official Kubernetes client.

## Decision

The operator is written in .NET and shares the resource models, schemas and validation code with the registry and the CLI.

## Consequences

- One stack and one implementation of validation, so the operator, the registry and the CLI cannot drift apart.
- A smaller operator ecosystem, with fewer examples and less tooling than controller-runtime.
- P5-02 must confirm that KubeOps supports `net11.0`; otherwise the operator uses the official Kubernetes client with a thin reconcile loop.

## Alternatives considered

- **Go with kubebuilder:** the best operator tooling, but the resource models and the validation would exist twice, in Go and in C#.

## Confirmation

P5-02 delivers reconciliation, status and webhooks. Revisit if gaps in the .NET operator tooling block it.
