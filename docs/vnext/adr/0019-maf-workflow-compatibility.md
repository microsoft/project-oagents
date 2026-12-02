# ADR-0019: MAF workflows: import YAML in Phase 4, evaluate durable execution in Phase 6

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D19 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P4-08 (MAF declarative YAML import and export), P6-08 (MAF workflows on durable tasks)

## Context

MAF workflows are typed executor graphs that an in-process, superstep-based (Pregel-style) engine runs. MAF also has declarative YAML workflows with Power Fx expressions, and the seam `IWorkflowExecutionEnvironment`, of which only an in-process implementation ships. MAF's Durable Task extension maps workflows onto Durable Task orchestrations ([analysis §3.4](../01-analysis.md#34-workflows), [§3.5](../01-analysis.md#35-declarative-agents-and-workflows), [§3.7](../01-analysis.md#37-the-durable-task-extension-microsoftagent-framework-durable-extension)). Teams on MAF are natural adopters of Oagents.

## Decision

- **Phase 4:** import and export MAF declarative YAML (a mapped subset) as Oagents definitions.
- **Phase 6:** evaluate executing MAF `Workflow` graphs durably on Orleans, through an `IWorkflowExecutionEnvironment` on durable tasks.
- Until then, the Oagents workflow model stays compatible with typed executor graphs.

## Consequences

- MAF users can bring their definitions, and there is a path to running MAF workflows durably.
- MAF actions must be mapped to Oagents, and the gaps documented. Their Power Fx expressions are translated to CEL when they're imported ([ADR-0006](0006-expression-language.md)): spike S6 translated 137 of the 138 in MAF's samples and tests, and the 138th isn't valid Power Fx ([findings](../../../spikes/S6-Expressions/FINDINGS.md#mafs-expressions)).

## Alternatives considered

- **No compatibility:** loses MAF users.
- **Full execution compatibility now:** a large effort before Oagents' own workflow engine exists.

## Confirmation

P4-08 round-trips MAF YAML. P6-08 prototypes the execution environment and assesses its fidelity and effort.
