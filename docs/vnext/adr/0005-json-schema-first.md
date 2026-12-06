# ADR-0005: JSON Schema-first payload contracts

- **Status:** Accepted, confirmed by the schema compatibility suite (P1-04)
- **Date:** 2026-12-02
- **Decision log:** D5 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P1-01 (envelope), P1-03 (payloads' JSON contracts), P1-04 (event-type registry and schema generation), P4-01 (resource schemas), P6-07 (AsyncAPI)

## Context

Event payloads are read by agents in other languages ([design plan §8](../02-design-plan.md#8-cross-language-readiness-design-now-implement-later)), by declarative agents that work on JSON, and by models (structured output, tool schemas). AutoGen chose protobuf first: its portable type names are protobuf descriptor names, which require code generation in every language ([analysis §2.2](../01-analysis.md#22-net-microsoftautogen--the-orleans-gateway-work)). JSON Schema is what model structured output, MCP tool definitions, A2A, OpenAPI and AsyncAPI use, and .NET generates it from types (`JsonSchemaExporter`).

## Decision

Every event type version has a JSON Schema in the event-type registry, referenced from the envelope's `dataschema`. C# records are the authoring surface, and their schemas are generated. JSON is the default content type; protobuf is an optional binary encoding for high-throughput or gRPC consumers.

## Consequences

- Declarative agents and models consume the schemas directly; AsyncAPI documents can be generated (P6-07); other languages validate payloads without code generation.
- JSON costs size and parsing time on hot paths; protobuf remains available there.
- Schema generation must handle polymorphism and nullability, which the compatibility suite's tests cover (P1-04).
- Schemas are generated from each payload's JSON contract, the source-generated `JsonSerializerContext` that lists it, at run time: a schema must follow the contract's naming policy and converters, which only the contract knows. So the source generator registers each payload with its contract (P1-03), and the event-type registry generates the schemas (P1-04).
- Two encodings to test: the envelope round-trips in JSON and protobuf (P1-01).
- JSON Schema covers the contracts that cross the runtime's boundary: events, the journal tap and Oagents-owned state. Durable task state inside the journal stores Orleans-serialized payloads (spike S1), so the raw journal is not a cross-language contract.

## Alternatives considered

- **Protobuf first:** compact and strongly typed, but models, MCP and A2A speak JSON Schema, so every declarative or model-facing use would need a mapping.

## Confirmation

The schema compatibility suite (P1-04) runs in CI. Revisit if a binary encoding becomes the dominant interop need, for example in the worker protocol.

P1-04 built it ([guide](../event-types.md)). The event-type registry, `IEventTypes`, generates each event type's schema from its payload's JSON contract with `JsonSchemaExporter`, and every event that the runtime creates from a payload carries the schema's id as its `dataschema`: `urn:oagents:schema:` and a digest of the schema's RFC 8785 form, which any language computes alike. `EventTypeSchemas.Verify` checks every schema both ways against each revision that the source tree records, polymorphic and nullable payloads included, and the marketing sample's nine event types run it in CI.
