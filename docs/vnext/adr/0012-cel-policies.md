# ADR-0012: Built-in CEL policies at runtime; Kyverno or OPA optional at admission

- **Status:** Accepted; spike S6 confirmed a .NET CEL implementation, [ADR-0006](0006-expression-language.md) chose CEL for every expression, and P1-10 implemented the runtime's policies
- **Date:** 2026-12-02
- **Decision log:** D12 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-08 (spike S6), P1-10 (interceptors and policy hooks), P4-03 (admission), P5-02 (webhooks)

## Context

Runtime policy decisions happen on every invocation, publish and tool call: who may invoke which agent, which topics an agent may publish or subscribe to, which tools and egress destinations it may use, and which budget caps apply ([design plan §4.8](../02-design-plan.md#48-interceptors-and-policy-hooks), [§9.3](../02-design-plan.md#93-networking-identity-and-access-control)). They must be fast and evaluated in process, where routing happens. Kubernetes uses CEL in `ValidatingAdmissionPolicy`, and agentgateway authorizes with CEL. Kyverno and OPA, both CNCF graduated, are common for admission control. An external engine such as OPA or Cedar adds a network hop or a sidecar to every decision.

## Decision

`AgentPolicy` resources hold CEL expressions that the runtime (through interceptors) and the gateway evaluate in process. On Kubernetes, Kyverno or OPA remain optional for admission of the Oagents CRDs.

## Consequences

- **The ecosystem's language:** policies use the same expression language as Kubernetes and agentgateway, without an extra hop per decision.
- **The engine:** Celly, in the environment that ADR-0006 defines. Spike S6 ([findings](../../../spikes/S6-Expressions/FINDINGS.md)) measured a policy such as "the caller is in one of two groups" at about 1 µs, and 6.5 million evaluations a second on 10 cores.
- **Policies fail closed:** a rule on data its author didn't expect fails instead of passing, and text comparisons are exact. In S6, Power Fx would have let a missing field count as false, and matched `GENERATE_IMAGE` against an allow-list of `generate_image`.
- **One language:** ADR-0006 chose CEL for workflow expressions too, so policies and workflows share it, and its engine and limits.
- **A shape for `AgentPolicy`:** [CEL Policy](https://github.com/cel-expr/cel-policy) is a YAML format for rules with variables and first-match outcomes, with its own conformance suite. It's a candidate for `AgentPolicy` (P4-01).

## Alternatives considered

- **External OPA or Cedar at runtime:** latency on every call, and one more component to operate.

## Confirmation

Spike S6 (P0-08) confirmed a .NET CEL implementation ([findings](../../../spikes/S6-Expressions/FINDINGS.md)). P1-10 implemented the policy hooks ([guide](../policies.md)): `AgentPolicy` rules, evaluated in process where agents and clients publish, send and ask, where agents receive, and where processes subscribe, which fail closed, with interceptors beside them. A check, which binds only what its rules read, takes 1.4 to 9 µs with 1 to 10 policies, its binding included, against S6's microsecond for an evaluation of values bound once ([baseline](../performance-baseline.md#7-policies-and-interceptors-p1-10)). `AgentPolicy` resources, which the gateway evaluates too, come with P4-01 and P2-11.
