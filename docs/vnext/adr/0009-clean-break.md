# ADR-0009: Clean break from today's Oagents

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D9 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-01 (legacy code moved to `legacy/`, done), PX-01 (migration guide), the PM epic (marketing sample port)

## Context

Today's Oagents is a prototype ([analysis §1](../01-analysis.md#1-oagents-today-baseline)): `net8.0` (end of life), Semantic Kernel 1.10, Orleans 8.1, untyped `Event { Type, Subject, Dictionary<string, string> Data }` events, whole-state persistence, fire-and-forget streams, and every agent type receives every event. Its ideas are right (agents as grains, event-driven by default, session-keyed instances), but its APIs can't carry typed, journaled, effectively-once agents.

## Decision

vNext is a clean break: new packages and APIs, with no compatibility shims. The current code lives in `legacy/`. A migration guide and a `LegacyEvent` payload (a type and a dictionary) ease porting, and the legacy samples are ported, starting with the marketing sample as the canonical end-to-end sample.

## Consequences

- The design is free of legacy constraints.
- Existing users must port their agents; the legacy code stays available for reference but is not maintained.

## Alternatives considered

- **Compatibility shims** (keep the `Agent` and `AiAgent<T>` APIs on top of the new runtime): they would constrain the design and keep untyped events alive.

## Confirmation

The migration guide covers the three legacy samples (PX-01).
