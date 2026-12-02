# ADR-0018: Integrate the Kubernetes agent ecosystem; build only the durable runtime and operator

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D18 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P5-06 (agentgateway), P5-07 (sandboxed code execution), P6-04 (kagent interoperability)

## Context

The Kubernetes agent ecosystem matured in Q4 2026 ([analysis §5.1](../01-analysis.md#51-kubernetes-native-agent-platforms-and-components)):

- **kagent 1.0:** CRDs and an A2A gateway.
- **Agent Substrate 1.0:** sandboxed compute actors.
- **agentgateway 1.8:** a Gateway API proxy that understands LLM, MCP and A2A traffic, with CEL authorization.
- **agent-sandbox 1.0:** gVisor and Kata sandboxes.

None of them provides durable, event-sourced, stateful agent execution, which is where Oagents differentiates ([analysis §7](../01-analysis.md#7-where-oagents-can-excel)).

## Decision

Oagents integrates with these projects:

- agentgateway for ingress and egress policy on LLM, MCP and A2A traffic.
- agent-sandbox, or Agent Substrate, for code execution.
- A2A for interoperability with kagent; running Oagents as a kagent Harness is evaluated.

Oagents builds only the durable runtime and its operator.

## Consequences

- Focus on the differentiator, and reuse of maturing CNCF and Linux Foundation components.
- Oagents depends on their versions and APIs and must test the integrations on kind.
- Deployments without these components need sensible defaults.

## Alternatives considered

- **Build equivalents** (gateway policy, sandboxing): a large scope, and worse than the specialized projects.

## Confirmation

P5-06 and P5-07 deliver the gateway and sandbox integrations, and P6-04 shows A2A calls in both directions and documents the Harness evaluation.
