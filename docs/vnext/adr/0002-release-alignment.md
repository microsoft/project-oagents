# ADR-0002: Previews on `net11.0`, 1.0 on .NET 12 LTS

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D2 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** —

## Context

[ADR-0001](0001-durable-first.md) puts vNext on `net11.0`, a short-term-support release supported until 2028-11, and on `Microsoft.Orleans.Durable`, which is alpha. A 1.0 release promises stable APIs and stable persisted formats, and Oagents cannot promise more than its substrate does. The next long-term-support release, .NET 12, ships in November 2027.

## Decision

Oagents ships previews on `net11.0`, in lockstep with Orleans.Durable previews. It ships 1.0 on .NET 12 LTS, once Orleans.Durable is stable. Until then, package versions stay prerelease (`0.x`).

## Consequences

- 1.0 on an LTS release gives adopters three years of platform support.
- 1.0 follows the substrate's stabilization, so persisted journals don't break after 1.0.
- There is no 1.0 for about a year. Early adopters run previews, and each preview must state whether its journal format is compatible with the previous one.

## Alternatives considered

- **1.0 on `net11.0`:** an earlier 1.0, but with a short support window and on an alpha substrate.

## Confirmation

Accept once Orleans.Durable publishes a stable release plan. Revisit if it stabilizes on `net11.0` well before .NET 12, or slips past it.
