# ADR-0020: Event type names: reverse-DNS prefix and major version

- **Status:** Accepted (settled in the review of [#120](https://github.com/microsoft/project-oagents/pull/120))
- **Date:** 2026-12-02
- **Decision log:** D20 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P1-03 (analyzer), P1-04 (event-type registry), PM-01 (marketing sample, done)

## Context

The CloudEvents specification says that `type` SHOULD be prefixed with a reverse-DNS name, whose domain identifies the organization that defines the event's semantics. Its primer recommends keeping `type` unchanged for compatible payload changes and changing it for incompatible ones, while producers publish the old and the new event for a while. Oagents events cross organizations (A2A agents, the journal tap, agents in other languages), and journals store type names, so renaming them later is a migration.

## Decision

An event type name has three parts:

1. The reverse-DNS name of the organization that defines the event.
2. A dot-separated name of lowercase words (hyphens allowed within a word) that ends in a past-tense verb.
3. The major version.

Examples: `com.contoso.marketing.article.drafted.v1`, and for Oagents' own events, `io.oagents.budget.exhausted.v1`.

A compatible payload change keeps the type. A breaking change gets the next major version, which is published alongside the old one for a transition period.

## Consequences

- Names are globally unique and follow the CloudEvents recommendation. Prefix subscriptions can select an organization or a domain (`com.contoso.marketing.*`).
- Names are longer in code, YAML and dashboards.
- An analyzer enforces the convention where code writes a name, and notes a name that doesn't end in a past-tense verb (P1-03); the event-type registry enforces it where an event type is registered (P1-04).

## Alternatives considered

- **Short names** (`claims.submitted.v1`, the previous convention): no organization, so names can collide once events cross organizations.
- **Unversioned types, with the version only in `dataschema`:** breaking changes would still need a new type, under a new name.

## Confirmation

The marketing sample uses the convention and tests it (PM-01). The analyzer checks every event type name that code writes ([OAG0008, OAG0011](../diagnostics.md#oag0008)), and the registry every event type it registers.

P1-04 eases the transition from one major version to the next: the next version's payload declares an upcaster from the one before it (`IUpcastFrom`), so an agent that handles only the next version takes the earlier version's events, from producers that haven't moved yet and from inboxes, streams and dead letters, while both exist ([event types](../event-types.md#upcasters)). Subscriptions don't follow upcasters: an agent receives an earlier version's events where it subscribes to them, so one that subscribes to a single version gets no fact twice from producers that publish both for a while.
