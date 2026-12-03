# ADR-0001: Durable-first on `Microsoft.Orleans.Durable`

- **Status:** Accepted; confirmed by the [Phase 0 review](../04-phase-0-review.md) (P0-10) on 2026-12-03: go
- **Date:** 2026-12-02
- **Decision log:** D1 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-01 (toolchain, done), spikes P0-03 … P0-09, P0-10 (go/no-go)

## Context

"Durable by default" is a core principle of vNext ([design plan §2](../02-design-plan.md#2-design-principles)): journaled agent state, effectively-once event handling, timers that survive restarts, and agent turns that resume after a crash without repeating model or tool calls. Two substrates can provide it ([analysis §4](../01-analysis.md#4-orleans-10x-and-microsoftorleansdurable--the-substrate)):

- **Stable Orleans 10.4** (`net10.0` LTS) offers whole-state persistence, `JournaledGrain` (whose built-in log-consistency providers keep snapshots or the whole log in one record) and streams without exactly-once delivery. Durable messaging, durable timers and durable execution would have to be built in Oagents, or delegated to an external engine such as Temporal.
- **`Microsoft.Orleans.Durable`** on Orleans `main` provides exactly those primitives: journaling (event-sourced durable collections and `IDurableLog<T>` with streaming drafts), a transactional per-grain inbox and outbox, durable jobs, and durable tasks (replayed executions with signals, delays, cancellation and versioning). It is alpha and `net11.0`-only, and on 2026-12-02 it is published only on the Orleans nightly feed (consolidated in dotnet/orleans#11717 on 2026-11-21).

## Decision

vNext is built durable-first: it targets `net11.0` and builds on `Microsoft.Orleans.Durable`, behind a thin Oagents seam so that application code depends on Oagents abstractions rather than on alpha Orleans APIs. The exact nightly build is pinned in `Directory.Packages.props` and upgraded deliberately.

## Consequences

- Durable by default becomes cheap: per-step recorded turns, transactional messaging and durable timers come from the substrate, and the API is shaped once instead of migrating from a stopgap durability stack.
- Oagents can act as an early design partner for Orleans.Durable and feed gaps back upstream.
- APIs and persisted formats may still change. Mitigations: the seam, pinned builds, and versioned schema fixtures for journaled state (P1-04).
- `net11.0` is a short-term-support release (supported until 2028-11); [ADR-0002](0002-release-alignment.md) aligns 1.0 with .NET 12 LTS.
- Builds depend on the nightly feed; NuGet package source mapping pins every `Microsoft.Orleans.*` package to it.
- There is no PostgreSQL journal provider yet; see [ADR-0011](0011-journal-storage.md).

## Alternatives considered

- **Stable-first:** `net10.0` LTS and Orleans 10.4, with Oagents' own inbox, outbox and workflow engine (or Temporal), migrating later. The safer short-term bet, but it means building, and later discarding, a parallel durability stack, or operating a second system.
- **Hybrid:** the core multi-targets `net10.0` and `net11.0` on stable primitives, with durable features in a `net11.0`-only package. It doubles the transport and state implementations and weakens durable by default.

## Confirmation

P0-10 consolidates spikes S1–S7 (P0-03 … P0-09) into a go/no-go. If the answer is no, a new ADR supersedes this one with the documented fallback, stable-first. Revisit also if the direction or timeline of Orleans.Durable changes materially.

**The Phase 0 review (2026-12-03): go.** The spikes met all their acceptance criteria on `Microsoft.Orleans.Durable` `10.0.0-nightly.20261130.2.alpha.1`, and none of the 21 problems they found in Orleans blocks D1: each has a workaround in Oagents or a design rule that avoids it. The [review](../04-phase-0-review.md) records:

- the evidence, spike by spike;
- the conditions that keep the go valid: a narrow surface of Orleans.Durable in application code, deliberate upgrades, stable persisted names, upstream engagement, and packages on NuGet before Oagents' first preview;
- when to reopen D1;
- what the fallback, stable-first, would take. It gets more expensive with every application built on Oagents.
