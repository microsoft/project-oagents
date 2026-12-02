# ADR-0010: Drop the Dapr variant

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D10 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-01 (legacy code moved to `legacy/`, done)

## Context

Today's Oagents ships an Orleans variant and a Dapr variant (`Oagents.Dapr`: actors and pub/sub). vNext's value rests on Orleans primitives that have no Dapr equivalent in .NET: journaling, the transactional inbox and outbox, and durable tasks inside the actor runtime. Dapr Agents, a Python framework, now covers durable agents on Dapr ([analysis §5.1](../01-analysis.md#51-kubernetes-native-agent-platforms-and-components)).

## Decision

vNext runs on Orleans only. The Dapr variant stays in `legacy/` and is not ported. Systems built on Dapr interoperate with Oagents through standards: CloudEvents on stream topics, A2A and MCP.

## Consequences

- One runtime to make excellent.
- Users of the Dapr variant must move to the Orleans runtime, or interoperate through those protocols.

## Alternatives considered

- **Keep a Dapr variant:** it doubles the runtime work and can't offer the same semantics without Orleans.Durable.

## Confirmation

Revisit only if Dapr gains equivalent durable primitives for .NET and users ask for them.
