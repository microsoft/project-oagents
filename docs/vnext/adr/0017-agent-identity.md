# ADR-0017: Runtime-minted agent tokens; pod mTLS through SPIFFE or `podCertificate`

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D17 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P5-05 (workload identity and agent identity tokens), PX-02 (threat model)

## Context

A silo pod hosts many agents, of many types and tenants, so pod identity can't be agent identity ([analysis §5.2](../01-analysis.md#52-identity-and-policy)). Tools, MCP servers, other agents and agentgateway need to authorize and audit by agent and by the user on whose behalf the agent acts. Standards for agent identity are still early: IETF drafts `draft-klrc-aiagent-auth` and `draft-ni-wimse-ai-agent-identity`, the WIMSE working group, and AAIF's Identity & Trust working group.

## Decision

- **Pods** get workload identity: a ServiceAccount with cloud workload identity (Azure Workload Identity, IRSA, GKE Workload Identity) for storage and brokers, and SPIFFE or `podCertificate` for mTLS.
- **Agents** get short-lived signed tokens minted by the runtime. A token carries the agent's claims (type, version, instance) and the user on whose behalf it acts (the envelope's `actor`).

## Consequences

- Gateways and tools can authorize and audit per agent and per user.
- The runtime becomes a token issuer: it needs key management, key rotation and a verification endpoint (JWKS) for verifiers such as agentgateway.
- The claims format has to follow the IETF drafts as they mature.

## Alternatives considered

- **A SPIFFE identity per agent type (SPIRE registrations):** no instance or user context, and a registration for every agent type created at runtime.
- **Pod identity only:** no agent-level authorization or audit.

## Confirmation

P5-05 implements both layers, and the threat model (PX-02) reviews them.
