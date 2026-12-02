# ADR-0011: Journal storage off Azure: S3-compatible and Redis now, PostgreSQL upstream

- **Status:** Proposed
- **Date:** 2026-12-02
- **Decision log:** D11 in the [design plan](../02-design-plan.md#15-decisions-to-make-together)
- **Backlog:** P5-01 (Helm chart storage values), PM-06 (kind), PM-07 (AKS), P0-10 (upstream issues)

## Context

Orleans.Durable stores journals in Azure Blob storage (append-blob write-ahead log and checkpoints), Azure Table storage, S3 (including S3 Express One Zone), Redis, or volatile memory for tests. It has no ADO.NET or PostgreSQL provider yet ([analysis §4.2](../01-analysis.md#42-microsoftorleansdurable-alpha-net110-on-main)). On Azure, Blob storage fits (PM-07). On premises and on other Kubernetes clusters, including kind, Oagents needs storage that teams can run themselves, and many of them already run PostgreSQL.

## Decision

Outside Azure, journals go to S3-compatible object storage or Redis; on Azure, to Blob storage. Oagents contributes a PostgreSQL journal provider to `dotnet/orleans` instead of building one inside Oagents.

## Consequences

- Oagents owns no storage provider.
- The S3 provider targets AWS S3, so it must be validated against the S3-compatible stores used on premises.
- Redis used as a journal store must have persistence enabled.
- PostgreSQL support follows the upstream timeline.

## Alternatives considered

- **An Oagents-owned PostgreSQL provider:** a maintenance burden that duplicates upstream work.
- **Cloud storage only:** excludes on-premises clusters.

## Confirmation

The kind deployment (PM-06) runs the durability chaos tests on S3-compatible or Redis storage. P0-10 files the upstream PostgreSQL issue; revisit when that provider ships.
