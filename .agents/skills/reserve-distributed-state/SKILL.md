---
name: reserve-distributed-state
description: Distributed consistency, concurrent editing, synchronization, durable state and recovery.
---

# reserve-distributed-state

Identify authority, ordering, identities, consistency requirements and conflict semantics before choosing a protocol. Model retries, duplicated or reordered messages, stale writers, partitions, clock uncertainty, process death and recovery. Specify what can be acknowledged and when, and how durable state survives a crash. Prefer the simplest mechanism that satisfies actual invariants; do not introduce distributed consensus or CRDTs merely for novelty. Test interleavings and failure injection with deterministic fixtures, then representative multi-peer runs where necessary. Verify convergence, integrity, bounded resource use and previous-state preservation separately.

For realtime collaboration, distinguish expiring presence from acknowledged durable edits. Inspect resume cursors/epochs, replay and deduplication boundaries, slow-consumer queues and reconnect backoff. Verify disconnect during an unacknowledged edit, stale client rejoin, duplicate replay, bounded backlog and eventual convergence or explicit conflict recovery. Choose semantics per operation/data type and preserve local unsynced work; do not assume a CRDT or a centralized server is required.
