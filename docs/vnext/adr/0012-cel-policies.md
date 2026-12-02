# ADR-0012: Built-in CEL policies at runtime; Kyverno or OPA optional at admission

- **Status:** Proposed; depends on ADR-0006 (expression language, spike S6)
- **Date:** 2026-12-02
- **Decision log:** D12 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-08 (spike S6), P1-10 (interceptors and policy hooks), P4-03 (admission), P5-02 (webhooks)

## Context

Runtime policy decisions happen on every invocation, publish and tool call: who may invoke which agent, which topics an agent may publish or subscribe to, which tools and egress destinations it may use, and which budget caps apply ([design plan §4.8](../02-design-plan.md#48-interceptors-and-policy-hooks), [§9.3](../02-design-plan.md#93-networking-identity-and-access-control)). They must be fast and evaluated in process, where routing happens. Kubernetes uses CEL in `ValidatingAdmissionPolicy`, and agentgateway authorizes with CEL. Kyverno and OPA, both CNCF graduated, are common for admission control. An external engine such as OPA or Cedar adds a network hop or a sidecar to every decision.

## Decision

`AgentPolicy` resources hold CEL expressions that the runtime (through interceptors) and the gateway evaluate in process. On Kubernetes, Kyverno or OPA remain optional for admission of the Oagents CRDs.

## Consequences

- Policies use the same expression language as Kubernetes and agentgateway, without an extra hop per decision.
- The runtime needs a mature .NET CEL implementation, which spike S6 evaluates.
- If ADR-0006 chooses Power Fx for workflow expressions, Oagents would have two expression languages; S6 has to weigh policies explicitly.

## Alternatives considered

- **External OPA or Cedar at runtime:** latency on every call, and one more component to operate.

## Confirmation

Spike S6 (P0-08) confirms a .NET CEL implementation, and P1-10 implements the policy hooks. Revisit if S6 rejects CEL.
