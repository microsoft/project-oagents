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
- Redis holds every journal in memory, so its memory must cover every agent's journal. The provider compacts a journal only when it reaches 128 MB by default; the chart sets a lower threshold, and `maxmemory` with `noeviction`, so that a full Redis refuses writes instead of being killed (spike S4).
- PostgreSQL support follows the upstream timeline.

## Alternatives considered

- **An Oagents-owned PostgreSQL provider:** a maintenance burden that duplicates upstream work.
- **Cloud storage only:** excludes on-premises clusters.

## Confirmation

The kind deployment (PM-06) runs the durability chaos tests on S3-compatible or Redis storage. P0-10 files the upstream PostgreSQL issue; revisit when that provider ships.

Spike S4 ([findings](../../../spikes/S4-Kubernetes/FINDINGS.md)) ran those tests on kind with Redis holding membership, every journal and the Durable Jobs shards: nothing was lost or applied twice. Every append is conditional on the content ETag its writer last saw, so a silo that comes back after being declared dead fails its writes instead of corrupting a journal; the frozen-node scenario checks it after the thaw. The Redis ran with AOF and fsync every second, which can lose the last second of writes if Redis itself crashes; the spike didn't crash Redis. With the provider's default compaction threshold, the journals of repeated runs passed Redis's 2 GiB memory limit: Redis was OOM-killed, then killed again within a second of each restart, and the scenarios stalled. Compacting each journal at 1 MB fixed it, at the cost of rewriting a large state more often ([upstream issue 3](../../../spikes/S4-Kubernetes/UPSTREAM.md)).
