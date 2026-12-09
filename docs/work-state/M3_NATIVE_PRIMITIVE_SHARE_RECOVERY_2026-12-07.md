# M3 native primitive share recovery — 2026-12-07

Scope: issue [#598](https://github.com/Eun-si123/teamforge-unity-collab/issues/598)
(ordinary Unity Cube/Sphere creation produces a Transform-only remote object; reuse
safe shared primitives transparently).

## Current state before this change

`main` already auto-shares a native Unity `GameObject → 3D Object → Cube/Sphere`
through the signed M3 primitive operation ([#599](https://github.com/Eun-si123/teamforge-unity-collab/pull/599),
[#601](https://github.com/Eun-si123/teamforge-unity-collab/pull/601)). That path is not
what this change replaces. The remaining failure handling was incomplete:

- A native Cube/Sphere that could not be shared reported the generic
  "ordinary Hierarchy Sync carries Transform only" notice, so the user was not told
  which precondition failed (capability not negotiated, no joined Scene, a pending
  shared edit) or that a retry command exists.
- The scan discarded the specific reason (`TryShareNativePrimitive(state, target, out _)`).
- The generic notice was gated once per session, so most later creations were silent.
- After a Coordinator refusal the preserved local object stayed outside the
  authoritative registry, so the next Hierarchy scan submitted the same object again
  under a new operation ID. A permanent refusal therefore looped: new operation,
  conflict, status churn, another operation.

## What changed

- `TeamForgeNativePrimitiveShareLedger` (Editor/PrimitiveSync) keeps, for the current
  session only, the last reported reason per `SceneId`/`ObjectId` and any refusal the
  Coordinator returned. It grants no authority, is never loaded from a peer or from
  disk, and never mutates a GameObject.
- A recognized native Cube/Sphere that cannot be shared now reports the exact reason
  once per object and reason, and names the recovery command
  **GameObject → TeamForge → Share Selected Local Primitive**.
- A refused share is not resubmitted automatically. It is retried by that command, or
  by reconnecting, which clears the ledger because a new connection is a new authority
  and identity epoch.
- The new command reuses the ordinary capture identity, sends the same signed M3
  `create_object` request, and refuses Prefabs, modified primitives, children and
  objects that are already part of the shared Scene. The local object, Mesh, material,
  Collider and Undo history are not rebuilt or replaced.

## Invariants that remain true

- Generic Hierarchy creates still carry Transform only, and `CanShareAsHierarchyOnly`
  is unchanged; a component-bearing object is never published as an invisible impostor.
- Primitive detection stays engine-verified (`TryIdentifyNativeDefault`): name, custom
  mesh, imported material, extra or missing Components, Prefab membership, non-default
  Collider values and non-built-in pipelines are rejected, not guessed.
- M2 Component topology still adopts only the exact native Collider after the signed
  acknowledgement and catalog agree; no Collider is duplicated or adopted by type.
- Feature flags, both-Editor opt-in, signed Project/Scene admission and the Built-in
  Render Pipeline restriction are untouched. This change does not enable the capability
  by default.

## Evidence

- New EditMode regressions (`TeamForgeNativePrimitiveShareRecoveryTests`,
  `TeamForgeHierarchySceneLifecycleTests`) cover: exact-reason reporting, one report per
  unchanged failure, a refused share waiting for an explicit retry, retry unblocking,
  and ledger scoping/clamping. Unity CI on the PR is the authoritative run.

## Still open for #598

- Physical two-Windows-Editor verification of the ordinary Unity Cube flow on an exact
  release package remains NOT RUN. The r11 ZIP is unchanged by this source change, and
  `docs/STATUS.md` keeps FIELD BLOCKED.
- Why the hidden capability is still opt-in (project capability negotiation instead of a
  per-Editor switch) is a product/safety decision this change does not make.
- Other 3D Object primitives (Capsule, Cylinder, Plane, Quad), Prefabs, imported assets
  and URP/HDRP remain unsupported and are preserved locally with an explanation.
