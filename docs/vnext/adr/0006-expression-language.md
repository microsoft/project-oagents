# ADR-0006: CEL for every expression, evaluated by Celly behind an Oagents interface

- **Status:** Accepted
- **Date:** 2026-12-02
- **Decision log:** D6 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P0-08 (spike S6), P1-10 (policy hooks and the expression engine), P3-02 and P4-05 (workflow conditions and mappings), P4-01 (schemas), P4-03 (validation), P4-07 (MCP server), P4-08 (MAF import)

## Context

Oagents evaluates expressions in five places:

- workflow `when`, `switch` and loop conditions;
- the approval rules of agents' tools;
- `AgentPolicy` rules ([ADR-0012](0012-cel-policies.md));
- content filters on subscriptions;
- the mappings that pass values between workflow steps.

People and coding agents write them, and the registry validates them when definitions are registered ([design plan §7.2](../02-design-plan.md#72-definition-lifecycle--runtime-registration-without-redeploying)). Silos evaluate them for every event, call and step. So each evaluation must be fast and bounded, and must give the same answer when a durable workflow replays.

The candidates were CEL, Power Fx (which MAF's declarative workflows use) and JSONata or JMESPath. Spike S6 ([findings](../../../spikes/S6-Expressions/FINDINGS.md)) compared:

- CEL in three .NET implementations (Celly, Cel.NET, TELUS' Cel) and Power Fx;
- 29 tasks from the marketing sample, the design plan and `AgentPolicy`;
- 13 common mistakes;
- hostile expressions;
- MAF's own 138 expressions;
- answers written by a high-capability and a lightweight model.

## Decision

- **One language: CEL** ([cel-spec](https://github.com/cel-expr/cel-spec)), for conditions, approval rules, policies, filters and mappings.
- **One engine: Celly**, behind an Oagents interface (`IExpressionEvaluator`: compile, bind, evaluate).
  - Celly is pinned, and CI runs cel-spec's conformance suite and S6's corpus against it.
  - Cel.NET, which also passes the corpus, is the fallback.
- **The Oagents CEL environment:**
  - **Typing:** variables are typed by their JSON Schemas (ADR-0005). Objects become struct types the checker knows; `integer` is int, `number` is double, and `date-time` is a timestamp. A missing field is an error unless the expression asks `has()` first.
  - **Numbers:** comparisons across int, uint and double are declared, equality included. Arithmetic across them stays an error, as the specification says.
  - **Libraries:** strings, math, optionals, bindings and two-variable comprehensions, plus Kubernetes' list functions.
  - **Determinism:** no clock, randomness or identifiers. Time and other context arrive as variables.
- **Bounded at registration and at evaluation:**
  - **Registration:** an expression compiles against its variables' schemas, and its estimated cost, from the schemas' size bounds and payload limits, stays within a budget.
  - **Evaluation:** every evaluation has an iteration budget, and a deadline as a backstop.
- **Errors say how to fix them:** the validator adds fixes to the engine's messages for common mistakes, such as `100.0` for an integer literal in double arithmetic, `==` for `=`, and the CEL equivalents of Power Fx functions.
- **Power Fx only at the edge:** importing MAF definitions translates their Power Fx to CEL (P4-08). An expression that can't be translated is rejected with the construct named, and differences in meaning are reported. Oagents doesn't evaluate Power Fx.

## Consequences

- **One language, shared with the ecosystem:** policies, conditions and filters use the language of Kubernetes admission and agentgateway's authorization, and the tooling built for it, such as cel-expr's skills for coding agents. Implementations in Go, Java, C++, Python, C, Rust and JavaScript let CLIs, editors and workers in other languages check and evaluate the same expressions (§8).
- **Safe answers:**
  - **Fail closed:** a rule on data it didn't expect fails instead of passing.
  - **Exact text:** comparisons are case-sensitive.
  - **Deterministic:** a replayed condition gives the same answer.
- **Speed:** evaluation takes 0.2 to 1.6 µs. Policies and filters can run for every message.
- **CEL's strict numbers:** authors meet them; `args.amount + 100` needs `100.0` when `amount` is a `number`. The validator's messages carry the fix.
- **Schemas need size bounds** (`maxItems`, `maxLength`), or payload limits that stand in for them, for cost estimates to be bounded, as Kubernetes requires of CRDs with CEL rules.
- **A young dependency:**
  - **The risk:** Google publishes no CEL for .NET. Celly is five months old and has one maintainer, and spike S6 found four issues in it.
  - **Containment:** the interface, the pinned version, conformance and corpus tests in CI, upstream fixes (P0-10), a fork if needed (it's Apache-2.0), and Cel.NET as a fallback.
  - **Until Celly derives sizes:** Oagents derives the sizes of bound and iteration variables for cost estimates itself.
- **MAF compatibility comes by translation, not identity:**
  - **Coverage:** S6 translated 137 of MAF's 138 expressions mechanically. The 138th isn't valid Power Fx.
  - **Differences:** where Power Fx means something else (case-insensitive tests, blanks, 1-based positions), the translation keeps Power Fx's meaning or notes the difference.
- **Given up from Power Fx:** its single number type, its familiarity to Power Platform makers, and running MAF's expressions unchanged.

## Alternatives considered

- **Power Fx for everything:**
  - **One language:** .NET only. Python reaches it through a bridge, and MAF's Python samples have already drifted into a dialect that Power Fx rejects.
  - **Fail-open semantics for policies:** blanks count as 0 or false, and `in`, `StartsWith` and `EndsWith` ignore case.
  - **Not deterministic by default:** `Rand()`, `Now()`, `GUID()`.
  - **Slower and heavier:** 5 to 10 times slower to evaluate, with 10 to 20 times the allocations.
  - **A sandbox with gaps:** `Sequence()` ignores budgets and deadlines, and long operator chains crash the process when the length limit is raised.
  - **Not the ecosystem's language:** neither Kubernetes nor agentgateway uses it.
- **CEL for policies and Power Fx for workflows:** two languages with different semantics, and two engines to sandbox. ADR-0012 warned against it.
- **Cel.NET as the engine:** it passes the corpus. But it has no evaluation budgets or cost estimates, takes a millisecond to compile, barely scales across cores, and depends on Avro, gRPC, Newtonsoft.Json and NodaTime.
- **TELUS' Cel**, the most downloaded:
  - no type checker;
  - non-standard semantics: it adds int and double;
  - a backtracking regular expression engine;
  - a process crash on deep nesting.
- **JSONata or JMESPath:** query and transformation languages, with no type checking against schemas and no use in policy. CEL's `map` and `filter` macros cover the mappings Oagents needs.

## Confirmation

Spike S6 ([findings](../../../spikes/S6-Expressions/FINDINGS.md)), then:

- **P1-10:** the engine and the policy hooks;
- **P3-02 and P4-05:** workflow conditions and mappings;
- **P4-03:** validation with cost budgets;
- **P4-08:** the MAF import.

Revisit if Celly stalls and its issues aren't fixed (fork it or move to Cel.NET behind the interface), or if an official .NET implementation of CEL appears.
