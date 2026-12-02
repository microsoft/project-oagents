# ADR-0013: Seven orchestration patterns in v1

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D13 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P3-03 (sequential, concurrent, router, handoff), P3-04 (group chat, reviewer loop, planner/magentic)

## Context

AutoGen and MAF converged on a common set of multi-agent patterns: sequential, concurrent, conditional routing, handoff, group chat, generator–critic loops and Magentic-style planners ([analysis §6](../01-analysis.md#6-synthesis--the-absolute-minimum-feature-set-for-an-agentic-framework-2026)). In Oagents, every pattern costs code, YAML, tests and documentation, because whatever is common in C# must be expressible in YAML ([design plan §2](../02-design-plan.md#2-design-principles)).

## Decision

v1 ships seven patterns, in code and in YAML: Sequential, Concurrent, Router, Handoff, Group chat, Reviewer loop and Planner/Magentic. Other patterns, such as supervisor and hierarchical teams, come later or are composed from these.

## Consequences

- v1 covers the patterns that users of AutoGen and MAF expect.
- Supervisor hierarchies are built from workflows until they become a pattern of their own.

## Alternatives considered

- **Everything in the AutoGen and MAF catalogs:** too much scope for v1.
- **Only sequential and concurrent:** not credible next to AutoGen and MAF.

## Confirmation

P3-03 and P3-04 deliver the patterns. The marketing sample exercises the reviewer loop (writer and auditor) and concurrency (image and post).
