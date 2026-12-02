# ADR-0016: `Oagents.*` packages and namespaces

- **Status:** Accepted
- **Date:** 2026-12-02
- **Decision log:** D16 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-01 (projects created with these names, done)

## Context

The packages need a name before any of them ships. The options were `Oagents.*`, `Microsoft.Oagents.*`, or a new name.

## Decision

Packages and namespaces are named `Oagents.*`: `Oagents.Abstractions`, `Oagents.Runtime`, `Oagents.AI` and so on. Related names follow suit: the CRD API group is `oagents.io`, and Oagents' own event types are `io.oagents.*` ([ADR-0020](0020-event-type-names.md)).

## Consequences

- Short names that keep the project's identity.
- The `Microsoft.` reserved prefix on nuget.org doesn't cover these package IDs, so the `Oagents` prefix should be reserved before the first public preview.

## Alternatives considered

- **`Microsoft.Oagents.*`:** ties publishing to Microsoft's reserved prefix and its requirements.
- **A new name:** loses the project's continuity.

## Confirmation

P0-01 created the projects under these names. Reserving the package ID prefix is the remaining step.
