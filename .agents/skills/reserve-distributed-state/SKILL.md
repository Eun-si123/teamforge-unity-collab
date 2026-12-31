---
name: reserve-distributed-state
description: Distributed consistency, concurrent editing, synchronization, durable state and recovery.
---

# reserve-distributed-state

Identify authority, ordering, identities, consistency requirements and conflict semantics before choosing a protocol. Model retries, duplicated or reordered messages, stale writers, partitions, clock uncertainty, process death and recovery. Specify what can be acknowledged and when, and how durable state survives a crash. Prefer the simplest mechanism that satisfies actual invariants; do not introduce distributed consensus or CRDTs merely for novelty. Test interleavings and failure injection with deterministic fixtures, then representative multi-peer runs where necessary. Verify convergence, integrity, bounded resource use and previous-state preservation separately.

When a hard ordering or recovery bug justifies explicit state exploration, model the smallest faithful state and events, with separately stated authority, initial conditions, transition obligations, and progress assumptions. Check safety across reachable states/transitions and liveness separately under the stated scheduling/connectivity assumptions. Include both beneficial and adverse schedules; preserve a minimal failing trace and reproduce it through the existing implementation tests. Use a simple exhaustive explorer or the project's existing formal tool if appropriate; formal specification/proof tools are optional and should not be installed by default. A finite model bound is not a product limit. Do not rewrite the property to accept the fix, or claim the real protocol is verified unless its relationship to the model was independently established.

For realtime collaboration, distinguish expiring presence from acknowledged durable edits. Inspect resume cursors/epochs, replay and deduplication boundaries, slow-consumer queues and reconnect backoff. Verify disconnect during an unacknowledged edit, stale client rejoin, duplicate replay, bounded backlog and eventual convergence or explicit conflict recovery. Choose semantics per operation/data type and preserve local unsynced work; do not assume a CRDT or a centralized server is required.
