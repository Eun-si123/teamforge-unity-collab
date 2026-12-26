# TeamForge Server

The TeamForge Server is the authoritative realtime/session coordinator and signed Project-metadata coordinator.

This module README describes **server responsibilities and source operation**, not current release readiness. Use [STATUS.md](../docs/STATUS.md) for live readiness and [`release-contract.json`](../release-contract.json) for exact runtime/protocol selections.

## Responsibilities

The server owns:

- HTTP health and WebSocket hosting;
- authentication for configured listeners;
- in-memory Presence/session membership;
- shared Revision ordering;
- Transform and supported Hierarchy authority;
- lock/lease ownership;
- bounded replay/idempotency/tombstone state;
- signed Project/Owner/Publisher/Baseline/Peer metadata coordination.

The server does **not** own:

- Project Manifest/File/Chunk payload storage;
- Project payload relay;
- Unity filesystem activation;
- automatic Internet discovery/NAT traversal/relay.

Project payload bytes move directly between Project Peer processes.
The optional M1 admission path reads an operator-selected existing Project Peer
store to verify signed Scene bytes; it does not serve or relay those bytes.

## Developer commands

```powershell
npm.cmd --prefix server ci --ignore-scripts --workspaces=false
npm.cmd --prefix server test
npm.cmd --prefix server run smoke
npm.cmd --prefix server start
```

Use [`../release-contract.json`](../release-contract.json) for the exact supported developer Node range, bundled Runtime selection and production dependency versions rather than copying them into this README.

## Listen and authentication

Direct source execution reads:

- `TEAMFORGE_HOST` — bind host, default `127.0.0.1`;
- `TEAMFORGE_PORT` — listen port, default `5080`;
- `TEAMFORGE_AUTH_TOKEN` — shared Bearer access code;
- `TEAMFORGE_HEALTH_PATH` — default `/health`;
- `TEAMFORGE_WS_PATH` — default `/ws`.

The packaged Host flow keeps the local bind address separate from the concrete Guest-reachable advertised address. Wildcard addresses are bind values, not remote Guest destinations.

A non-loopback listener requires authentication according to current policy. The shared access-code model is intended for a trusted team/LAN/VPN environment, not an untrusted public-Internet identity system.

## Docker Compose (legacy in-memory Coordinator)

Compose requires a nonempty `TEAMFORGE_AUTH_TOKEN` in the operator's environment or private local environment file. Do not commit or share that file. The published port defaults to IPv4 loopback (`127.0.0.1:5080`); the container itself listens on its internal network. Set `TEAMFORGE_PUBLISH_HOST` to the intended LAN interface only when authenticated LAN access is required. The port can be overridden with `TEAMFORGE_PORT`.

Run `docker compose up --build` from the server directory after configuring the access code. If building the image directly, use `docker build -f server/Dockerfile .` from the repository root so the required Project Peer modules are available. The Dockerfile-specific allowlist excludes local environment files and dependency installs. The default Compose service is read-only, drops Linux capabilities and disables privilege escalation; its existing image runs as the non-root node user. Direct source execution on loopback remains available for deliberate unauthenticated local development.

This Compose profile is memory-resident. It does not enable Collider admission or durable Session storage. Those features require separately reviewed writable database mounts, an existing managed Project store and correct permissions. Do not use this profile to claim durable restart recovery. Treat resolved Compose configuration and container environment inspection as credential-bearing; do not share their output.

### Optional Compose storage for M4

For M4 durable Sessions without experimental Collider/primitive capabilities, combine the two Compose files. Set `TEAMFORGE_DURABLE_STATE_DIR` to an **existing private writable directory** on local disk and `TEAMFORGE_MANAGED_PROJECT_DIR` to the **existing approved managed Project store**. Use absolute host paths. The container's non-root `node` user needs write access to the state directory (including SQLite's journal/WAL files) and only read/search access to the Project store. The overlay will not create missing host directories or grant permissions.

```sh
docker compose -f compose.yaml -f compose.durable.yaml up --build
```

Set the access code just as for the default service. The image still runs non-root, with a read-only root filesystem and loopback publication by default. The Project store is mounted read-only and is not approved or created by starting the service. Keep the same private state directory and approved store for a restart, and never open one database from two running Coordinators. The overlay does not enable experimental features or migrate a database from a different feature profile. To stop and return to in-memory operation, bring down the durable configuration before starting the base service; this does not delete the host database. See [M4 Coordinator restart recovery](#m4-coordinator-restart-recovery).


## Authority / state boundary

- Session authority and Project Coordinator registries are memory-resident during operation. Opt-in M4 recovery stores committed Session state and its signed Project publication record in SQLite.
- The Session Authority core owns collaboration transitions; the socket host should execute effects rather than duplicate authority rules.
- The Project Coordinator carries signed metadata and coordination state, not Project payload bytes.

## Networking boundary

Current Project Peer payload transfer requires direct peer reachability. The Server does not imply or provide WebRTC, ICE/STUN/TURN, relay, discovery, NAT traversal or automatic transport fallback.

See [architecture.md](../docs/architecture.md) for the complete topology and authority/trust boundaries.

## Packaged Host defaults (M1–M4)

The Unity Host flow starts its own Coordinator with M1–M4 enabled. It passes
the Host Editor's own capabilities, so the Coordinator never requires one the
Host cannot offer. Shared Cube, Sphere, Capsule and Cylinder (M3) work in Built-in, URP and HDRP
Projects. Only a custom scriptable pipeline that defines no default 3D
material runs without it. Turning a capability off in **Window → TeamForge →
Collider Collaboration** before **Start collaboration** also turns it off for
that Host's Coordinator; the toggles reset to on when the Editor restarts.

The Host keeps its durable Session database in
`TeamForgeProjects/.teamforge-coordinator/sessions/`. A Host restart with
unchanged saved source resumes that Session. Publishing a changed Baseline
first moves the whole directory to `.teamforge-coordinator/archived-sessions/`,
because a running M4 to M5 checkpoint transition does not exist yet. Nothing
is deleted, and confirmed edits that were not saved in the Host's Scene stay
only in that archive. Setting `TEAMFORGE_DURABLE_SESSION_DB` in the Editor's
environment makes the database an operator decision: the Host never archives
it, and an empty value turns M4 off.

## M1 Collider collaboration: explicit source operation

Use the same source revision on the Coordinator and both Editors. Publish and
approve the saved non-Prefab Scene through the existing signed Project Peer
flow first. The Coordinator must have local read access to **that Publisher's
managed Project store**. Its filesystem path is operator configuration, never a
client-supplied wire field.

For a source Coordinator on Windows PowerShell:

```powershell
$env:TEAMFORGE_COMPONENT_PROPERTY_SYNC = "1"
$env:TEAMFORGE_COMPONENT_PROJECT_ROOT = "C:\TeamForgeProjects"
npm.cmd --prefix server start
```

Choose the actual existing managed store, and retain the usual listen/auth
configuration for LAN operation. The feature defaults off; an enabled feature
with a missing/nonabsolute store fails at startup. These options also reach the
existing authenticated lifecycle child; no new server deployment is performed
by the source change.

In each source Unity Editor:

1. Open **Window → TeamForge → Collider Collaboration** and check that
   **Enable when connecting** is on (the default), then connect to the same
   signed Project and Session using the existing TeamForge connection flow.
2. Open the saved Scene. A connected Editor joins it automatically once its
   Project and Hierarchy snapshot are current; **Join active Scene / reconnect**
   is only needed after a paused request. The first admission requires a
   clean saved Scene matching the actual signed stored `.unity`/`.meta` bytes;
   a Scene with unsaved changes is joined after it is saved. A refused first
   admission leaves the Scene unjoined, so ordinary edits continue.
3. Select the owning GameObject and acquire its normal TeamForge lock. Edit
   Is Trigger, Center and Size/Radius repeatedly in the Inspector. Subsequent
   edits do not require saving. Center values must be finite and within
   ±100,000; Size/Radius within 0–100,000. That is where Unity's Inspector
   starts warning about float precision, so ordinary level geometry (a
   500-unit floor) is admitted and edited normally.
4. Use **Undo my shared edit / Redo my shared edit** for conditional own
   compensation. A newer edit to the same property prevents compensation.
5. After a rejection or reconnect, review the recovery inbox's local/shared
   values, select/acquire the target and explicitly resubmit or export/discard.
   The bounded project `Library` recovery file preserves unconfirmed values
   across domain reload/reopen; it is not durable server/session storage.

`supportsComponentPropertySync` negotiates this path independently of future
structure sync. Messages are `component_scene_join`, `component_property_set`,
`component_snapshot_request`, `component_apply_report` and the corresponding
snapshot/applied/rejected/report-ack responses. They carry exact IDs, request
and operation IDs, shared revision, epoch and source pin; properties retain
native JSON boolean/number/vector values. The portable SHA-256 snapshot digest
binds source, epoch, revision and typed rows with binary32 numeric encoding;
it checks response consistency, not a new Publisher signature or disk-save
attestation. The server still checks authenticated membership and current
GameObject lease on writes and uses the common operation history for retries.

Current M1 is one Scene per Session, at most 128 retained in-memory Sessions,
512 Colliders and 1536 properties, with bounded common replay history. Peers
must negotiate and join the Scene before editing it. Add/remove and deletion
of an admitted Collider owner or ancestor are refused until M2. Saved runtime
values may differ from the original signed Scene when rejoining an existing
ledger with the same exact Component identities. A restarted server cannot
recover those commits until M4. Current Unity/package/field evidence is in
[STATUS](../docs/STATUS.md); Node peer tests are not two-Unity proof.
While a Project retains an M1 ledger, publishing a different baseline is refused
with `component_checkpoint_required` and existing shared edits remain available.
A Session whose ledger no longer matches the signed baseline or its admitted
Scene is also refused with the exact ledger identity rather than having its work
dropped. An embedding application may opt in to the explicit
`component_ledger_retire` request (`enableComponentLedgerRetirement`, off by
default; no environment switch and no Unity Editor sender yet): it requires the
exact `sceneId`/`epoch`/`serverRevision`/`snapshotHash` and the `retire_ledger`
confirmation, returns a bounded preservation receipt and only then releases the
ledger and its capacity slot. Durable Sessions and any different signed baseline
stay fail-closed. See
[M5 Collider ledger retirement](../docs/work-state/M5_COLLIDER_LEDGER_RETIREMENT_2026-12-07.md).

## M2 shared Collider add and remove

Set `TEAMFORGE_COMPONENT_STRUCTURE_SYNC=1` alongside the property setting and
managed store above. In each Editor, enable **Enable shared add/remove** in
**Collider Collaboration** before connecting. Editors need the structure
capability and must join the Scene before acquiring edit authority. A clean
signed Scene can initially contain zero Colliders.

When joining an existing structure Session for the first time, open the clean
signed Scene before connecting. The Editor records its saved source before the
Hierarchy snapshot applies and verifies that the saved files still match when
you join Collider collaboration.

Select and lock a GameObject, then choose **Add shared BoxCollider** or **Add
shared SphereCollider**. The server commits the structure change and each joined
Editor applies it. Use the shared Component list to remove the intended Collider.
Each addition gets its own identity, including multiple Colliders of the same
type on one GameObject. Save the Scene to retain the local objects across reopen.
TeamForge stores the mapping to their local saved IDs in the project's Library.

Use **Undo my shared edit / Redo my shared edit** for conditional own changes.
If a newer edit prevents compensation or acceptance is unconfirmed, review the
status and recovery inbox after synchronizing again. To delete an owning
GameObject through Hierarchy collaboration, remove its shared Colliders first.
Unity can refuse an exact removal when a local Component requires that Collider.
The Editor reports the conflict and preserves local state for reconciliation.

## M3 shared Cube, Sphere, Capsule and Cylinder

Set `TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC=1` alongside both Collider settings and
the managed signed Project store. In each participating Editor, enable
**Enable shared Cube, Sphere, Capsule and Cylinder** in **Collider Collaboration** before
connecting. This path needs a saved Scene outside Prefab Mode. It works with the
Built-in Render Pipeline, URP and HDRP: each Editor gives the primitive the
active pipeline's own default 3D material, as Unity's GameObject → 3D Object
menu does. No material is sent over the wire. Editors that participate in Hierarchy or Transform
collaboration must negotiate the shared primitive capability on this server.

With the active Scene joined (automatic once connected), choose **GameObject →
TeamForge → Create Shared Cube**, **Sphere**, **Capsule** or **Cylinder**. The same items are in
the Hierarchy Create menu; a right-click on a shared GameObject creates the
primitive as its child, with that parent's layer as Unity's own creation gives
it. When the Coordinator
accepts the operation, each Editor applies the built-in Mesh and Renderer and
the exact shared Collider Unity gives that shape: BoxCollider for Cube,
SphereCollider for Sphere, and CapsuleCollider for Capsule and Cylinder (Unity
has no cylinder Collider). A CapsuleCollider also shares its height and axis
(X, Y or Z). Use the usual GameObject lock
to move the object or edit its Collider. A late join or reconnect reads the same
shape and current Collider catalog. Save the Scene to retain the local objects
across reopen.

Lock a shared primitive and use **GameObject → TeamForge → Delete Selected Shared
Primitive** to remove its GameObject and shared Colliders in one revision. A subtree with shared
Colliders on ordinary GameObjects still requires those Colliders to be removed
first. The catalog also supports removing an individual Collider without
deleting the visual object. Shared primitive templates use Unity's built-in
references. Current verification and package status are in [STATUS](../docs/STATUS.md).

### Ordinary Plane and Quad creation

In a joined saved Scene, use **GameObject → 3D Object → Plane** or **Quad**.
Each participating Hierarchy Editor must negotiate stock surfaces. Use Built-in,
URP with the package Lit default or HDRP with the package DefaultHDMaterial.
The receiver uses its own pipeline default and the engine mesh for both rendering and the
single MeshCollider. The protocol carries no material or mesh asset. Custom
materials, replacement meshes, custom probe settings and rendering layer
overrides stay local.
Use the same pipeline configuration on both Editors for matching visuals.
Physical two-PC operation has not been verified.

### Ordinary Unity Cube, Sphere, Capsule and Cylinder creation

In a joined saved Scene, **GameObject → 3D Object → Cube**, **Sphere**,
**Capsule** or **Cylinder** is shared
through the same signed operation as the TeamForge menu above when the object is an
unmodified built-in primitive at the Scene root or under a GameObject that is
already shared (for example after a right-click on it), and every participating Editor has
negotiated the shared primitive capability. The local object, its built-in Mesh,
material, Collider and Undo state stay in place while the Coordinator approves the
Scene identity and Component catalog. Anything else (an unsupported 3D Object primitive,
a modified Cube, a child of a Prefab instance or of an object that is not shared yet,
or a Prefab instance) is never guessed from its name: the
Editor reports why it was not shared in the TeamForge status and preserves the
local object, including every Component.

A shared-capable primitive that was preserved locally can be retried without deleting and
recreating it. Select it and use **GameObject → TeamForge → Share Selected Local
Primitive** once the reported cause is fixed, or reconnect to try again in the new
session. A request the Coordinator refused is not resubmitted automatically under
a new operation ID; the exact reason stays visible until an explicit retry or a
reconnect.

## M4 Coordinator restart recovery

Set `TEAMFORGE_DURABLE_SESSION_DB` to an absolute path on the Coordinator's
local disk and set `TEAMFORGE_COMPONENT_PROJECT_ROOT` to the approved managed
Project store. Use one running Coordinator per database. Enable the desired
Collider and primitive capabilities before the first Session and keep them
enabled when reopening their saved state.

Approve the signed Project from the normal Host flow, then join its Session
with compatible Editors. Reconnect after approval if the Editor opened before
the managed publication was ready. Shared writes store their current state
and operation result in one SQLite transaction before the Coordinator reports
acceptance. The configured database and Project store are needed to reopen the
same Session after stopping or restarting the Coordinator.

Every restart assigns a fresh authority epoch. Editors join again and acquire
fresh GameObject locks. The shared Hierarchy, Transforms, Collider values and
logical identities resume from the last committed checkpoint. Save the Scene
in Unity to persist its local native state. Use Collider Collaboration to review
unconfirmed values before resubmitting them. A storage failure closes editing
connections and preserves the previous recoverable checkpoint. The Coordinator
reports incompatible or corrupted state before listening.

Open **Window → TeamForge → Session Recovery** to review a preserved local
Transform alongside the confirmed pose for its exact GameObject. Restore the
shared pose for that target, acquire its current TeamForge lock, and resubmit
the reviewed local pose. A changed shared revision requires another review.
The Project Library retains the intent until its desired pose is confirmed or
you explicitly discard it.

The **Hierarchy names** section in **Session Recovery** can also preserve an
unconfirmed rename of an existing shared GameObject. Compare the local name
with the current shared name, restore the shared name on that object, then
acquire its current lock and resubmit the reviewed name. This workflow needs
support negotiated by both the Coordinator and Editor in a durable Session.
The archive is local to the exact signed Project and durable Session lineage.

The same window can preserve a pending move of an existing shared GameObject
to a different parent in the same saved Scene. Review the saved destination,
sibling position and local pose alongside the current shared placement. Restore
the shared placement on the exact object, acquire its current lock and resubmit
the reviewed move once both sides negotiate reparent recovery. A missing or
replaced parent, a competing lock or a changed shared revision requires further
review. Save the Scene to keep the resulting native placement on disk.

When the Coordinator and Editor negotiate sibling order recovery, **Session
Recovery** can retain a single unconfirmed move among the roots of a saved
Scene or the children of one shared parent. Compare the saved and shared
order, restore shared order if needed, acquire the moved object's current
lock and explicitly resubmit. The operation preserves local poses. If the
shared group changed since capture, the saved order remains available for
manual review.

The **Delete Selected Shared Primitive** command preserves a deletion request
for a childless shared Cube or Sphere in a durable Session. When disconnected
from a previously verified Session it records the request in the Project
Library and keeps the native object. Rejoin the same Session and open
**Session Recovery** to select the exact primitive, acquire its current lock,
and submit at the reviewed Session revision. The Coordinator commits the
GameObject and Collider deletion together. If the connection drops after that
commit, the next authoritative snapshots reconcile the deletion and resolve
the preserved request.

## Disconnected WP6 Component identity experiment

`src/component-foundation.mjs` validates canonical saved Scene Component
GlobalObjectIds before the separate structural/property candidate validators.
It requires identifier type `2`, a non-null Scene GUID, a nonzero local file ID
and canonical decimal local/prefab IDs within Unity's unsigned 64-bit range.
It preserves full file-ID precision as strings; null/asset IDs, leading zero
aliases and overflowing values are refused rather than normalized.

`src/component-operation-preflight.mjs` separately classifies structural and
typed property retries in the Session-wide operation-ID namespace. Property
identity includes the exact path, kind and value; Vector3 axis order is
canonical and JSON numeric zero semantics are preserved. A matching fingerprint
also needs a complete, consistent hypothetical applied record; no ACK is returned.
`src/component-authority-preflight.mjs` checks current registered membership,
the prepared baseline and exact policy, and an owned unexpired Scene/GameObject
lease for new candidates. A replacement connection needs its own authoritative
lease. These read-only checks reserve nothing and cannot commit an edit.

`src/component-property-foundation.mjs` can also prepare a same-Session frozen
typed property snapshot and inspect one exact target. Snapshots reject duplicate
Component/path records and apply explicit count policy plus prototype ceilings
of 2,048 records and 768 KiB canonical UTF-8 bytes. Target lookup revalidates the
current revision, owner and typed policy; it never substitutes another property
or returns a repair message. Values remain local prototype test data, not a live
authoritative seed. See `test/component-property-snapshot.test.mjs` for byte/count,
identity, immutable-value and target-isolation evidence. The same module can
compare two genuine snapshots prepared for the identical Session, revision and
Component baseline, reporting immutable changed and observed-only records. This
comparison rechecks current owner and typed policy; absence in one partial
observation is not deletion, and comparison is not a cross-revision repair,
network ACK or Unity operation.

The same disconnected module additionally supports a **three-way observation**
of one locally prepared baseline plus independent local and remote observations
from the exact same Session, revision and Component baseline. It reuses the
pairwise owner/policy/identity checks, reports immutable
`observedLocalOnly`, `observedRemoteOnly`, `observedConvergent`,
`observedDivergent` and `observedIncomplete` records, and counts unchanged
properties. **Missing** properties are incomplete evidence, not deletion.
Even 'convergent' is an observation, not permission to commit, ACK, merge,
repair or perform an Inspector write; future runtime authority and Unity
reconciliation remain separate work.

A separate **local-only** stateful experiment in
`src/component-property-transaction.mjs` now models a bounded *atomic*
property commit after a genuine same-Session prepared property seed. It
requires an authenticated, currently registered writer holding a live
Scene/object lock; known exact Component/property identity and typed policy;
a current shared revision; and a new Session-wide operation ID. Only its own
previously committed result can be replayed. It advances the shared Session
revision and stores an operation history entry, while rejecting stale or
externally advanced seeds, collisions and full history without evicting
unrelated operations. Explicit retirement drops only the local simulator ledger;
it retains committed Session revision/history and requires a fresh verified seed. A property cannot be introduced without a verified
seed; values are cloned and snapshot size is bounded. Automated regression
tests are in `test/component-property-transaction.test.mjs`.

### WP6 complete saved-Scene Collider observation gate (local-only)

`src/component-collider-completeness.mjs` adds a strict gate ahead of
the existing **local simulation**, not a general-purpose source of truth:
`inspectCompleteSavedColliderObservation` checks that a genuine
same-Session, same-revision prepared Component identity baseline has **one
exact, complete set** of three typed `SerializedProperty` observations for
**every** supported saved `BoxCollider`/`SphereCollider`. It rejects unknown
Component types, non-Scene or Prefab-backed IDs, missing Scene/owner
membership, missing/extra/incorrect property paths, broad-but-insufficient
prototype policies, negative sizes/radii, nonfinite/out-of-range values,
duplicate or absent observations, 512+1 supported Components and cross-Session
or stale clones. The result contains bounded counts and existing canonical
fingerprints, not any claim that a network peer supplied verified project
bytes. A separate `seedCompleteSavedColliderTransactionForLocalTest` only
enters the previously isolated simulator **after** that check passes; the
older generic simulator API is unchanged for other experiments.

This is a **completeness** predicate, not Publisher-signature attestation,
saved Unity Scene file provenance, Editor authorization, wire dispatch or
live Inspector mutation. In particular, passing it does not prove the
prepared observations reflect a real Project. No new packets, locks,
revisions or Unity edits are enabled. See
`test/component-collider-completeness.test.mjs` for both negative and
local commit-simulation evidence.

### WP6 Ed25519 Publisher approval of a complete local observation (source only)

`src/component-publisher-observation-approval.mjs` extends the **strict**
complete local Collider gate above with a narrowly scoped Publisher
**approval signature**. For a server-owned active Editor connection present
in both the Project Coordinator and realtime Session Authority registries,
it re-verifies the currently registered signed Project Baseline Descriptor
and Owner-authorized Publisher key. The signature is domain-separated and
binds Project ID/UUID, Session ID, exact current connection ID, published
Baseline revision and manifest/descriptor hashes, Scene GUID, realtime
revision and SHA-256 of the already-prepared exact Component identity and
property fingerprints. Ed25519 signatures must be canonical base64.
Cross-Editor replays, cloned/malformed approvals, stale Baselines,
altered observation values or Publisher keys fail closed. No property
values or signing keys are included in the approved result.

The result explicitly says
`publisher_approved_local_observation_scene_bytes_unverified`.
**Crucially, a signature is approval by a Publisher key holder, not proof
that observed values match the signed Project manifest's actual Unity
Scene bytes.** The Project Coordinator's manifestHash authenticates the
published manifest, but does not itself bind an independently signed
Collider fingerprint to a file's parsed Scene contents. This source-only
helper neither sends nor receives a new protocol message, installs a
trusted property transaction, writes a Component, persists credentials,
starts Undo or grants authority. It has no automatic Unity editor
signature producer. Tests use ephemeral generated test-only keys and
registered in-memory Coordinator/Session fixtures; see
`test/component-publisher-observation-approval.test.mjs`.

### WP6 Publisher-bound local Collider ledger lifecycle (source-only)

`src/component-publisher-ledger-lifecycle.mjs` is a **strictly
disconnected** experimental integration of the existing
Publisher-signed **complete** Collider observation with the
existing Session-authoritative **local** property transaction.
It does not add a new server packet or claim real Unity Editor
Scene-byte provenance.

`beginPublisherApprovedColliderLedgerForLocalTest` accepts only
the genuine prepared same-Session identity/property snapshot,
currently registered real Project Coordinator and realtime
Session Authority connection, current Owner-authorized Publisher
Ed25519 approval and bounded allowlisted property policy.
After full verification, it seeds the existing local transaction
*once* and returns an opaque WeakMap-backed handle. Cloned handles
and invalid signatures cannot create or use a ledger.

`commitPublisherApprovedColliderLedgerForLocalTest` rechecks
the **current exact Project and realtime membership**, the signed
Baseline revision/hash/Owner/Publisher pin, and current seeded
Session ledger **for every operation**. A rotated/revoked
Publisher/Baseline, changed connection or unrelated Session
revision is detected on the next inspection/commit or approved begin;
that operation retires the stale local ledger and requires a fresh signed
observation. A still-valid ledger cannot be silently replaced. Each seed
has an opaque transaction identity so a retired Publisher handle cannot
operate on, or delete, an independently re-seeded ledger. The existing
transaction retains ownership of
the shared revision, per-object lock/expiry, typed target,
operation history and matching replay. It returns the actual
server-created applied record; a client cannot supply an
`applied` receipt or force a new revision through this helper.
Successful results explicitly expose `sceneBytesAttested: false`.

An existing historical committed revision cannot be undone
simply by deleting this *local* ledger: retirement removes its
preview/seed state but leaves the Session history unchanged.

`inspectPublisherApprovedColliderNextDeliveryForLocalTest` is the
next **receiver-side delivery-order contract** in the same disconnected
simulator. It accepts a current registered Project+Hierarchy-capable
recipient connection object and a *caller-supplied known revision
cursor*. The original Publisher/Project ledger is revalidated for
every read. The function emits **at most one** exact server-authored
`component_property_applied` record for `knownRevision + 1`, using
the original in-memory ledger's committed-record identity and current
Session operation history. It never synthesizes a missing intermediate
revision, rewrites the shared operation history, trusts a client-sent
`applied` record or sends a WebSocket message. A missing/overwritten
revision or an invalid cursor requests `resnapshot_required` rather
than pretending the client is synchronized. Output is bounded to
8 KiB, tied to the recipient's active connection ID and pinned
Project/Session/Baseline, and explicitly marks
`sceneBytesAttested: false`.

**Important:** a recipient saying it knows revision N is not evidence
that its Unity Scene applied revisions through N. Neither the
`publisher_bound_local_next_applied_unverified` result nor the
`publisher_bound_local_delivery_current_unverified` status is a
signed delivery receipt, a trusted ACK, or a command that may be
applied to a live Unity Scene. Actual Editor source attestation,
authenticated opt-in transport, post-apply verification, Undo,
reconnect and recovery remain separate WP6 gates.

`inspectPublisherApprovedColliderReceiverObservationForLocalTest`
adds a bounded **full-state reconciliation classifier** in that
disconnected simulation. The recipient must be the same exact
registered Project/Session member as for ordered delivery, and
the observation must be a private-registry-prepared, same-Session,
same-revision **complete** saved-Scene Collider snapshot. It
compares every exact Component/owner/property identity and typed
value against the current server-created ledger (not just a
peer-supplied digest or cursor). A missing or extra property,
stale revision, changed project baseline or forged snapshot
fails closed; changed values produce a mismatch count and
`manual_reconcile_required`, **not** automatic overwrite.
Exact equality reports
`publisher_bound_local_receiver_observation_matches_unverified`
with a deterministic server-ledger fingerprint and explicit
`editorApplyVerified: false` / `sceneBytesAttested: false`.

This remains an offline *simulation*. A malicious remote client
could claim to have observed matching values, and a trusted
same-process test can construct those prepared snapshots. A
matching comparison never increments a receiver's cursor,
records an ACK, proves Unity Undo/reimport state, or enables a
network Inspector write. Real post-apply success requires a
separately authenticated Editor/source evidence channel and
reconnect repair logic.
Do not wire this helper into WebSocket or Unity Inspector apply.
Publisher approval by itself does **not** prove a Collider snapshot
matches signed `.unity` Scene content; it does not bind the
Project Peer source witness to this Session, or authenticate
actual Editor delivery/Undo, lease epochs or reconnect. The
implemented handle is **not a production security token**;
it exists only inside disposable in-memory integration tests.
See the publisher-observation test suite's lifecycle cases.

### WP6 signed Scene source ↔ Publisher observation *monorepo test bridge*

The monorepo test-only helper
`../scripts/wp6-source-approval-bridge.mjs` connects the two
independently verified experiments for the first time. It does not
accept a claimed Scene-file hash: it derives a current Server-owned
Project/Owner pin, checks a current registered Publisher's signed
complete Collider observation, then calls the **real Project Peer**
signed Scene/.meta byte verifier against stored content-addressed
chunks and rechecks Publisher/Session/Baseline authority after the
asynchronous file reads. Success is explicitly
`signed_scene_bytes_and_publisher_observation_same_baseline_values_unverified`.

That result proves both pieces refer to the same signed Baseline
and Scene GUID **not that their Collider property values correspond**:
the latter still requires an authenticated Unity serialized-value
witness. The helper is not imported by production Server runtime and
does not create a WebSocket route or grant write permissions.
See `test/wp6-project-source-approval-bridge.test.mjs` and
`../docs/work-state/WP6_CROSS_SOURCE_APPROVAL_BRIDGE_2026-11-09.md`.
This integration branch depends on both #511 (Project Peer) and
#517 (Publisher-approved Server reconciliation).

The follow-on offline-only Scene-value bridge
`../scripts/wp6-signed-collider-value-bridge.mjs` goes beyond common
file identity: it reads the *actual signed and verified stored*
`.unity` bytes (max 16 MiB) and uses a narrow strict Unity text
Collider parser to compare the whole allowlisted serialized Scene
with the exact Publisher-approved complete property snapshot.
Missing/changed/unsupported values or owners fail closed; signed
negative local fileIDs are matched to unsigned
`GlobalObjectId.targetObjectId` values. A positive result means
**stored signed Scene values match signed Publisher observation**,
but it deliberately reports
`editorApplyVerified: false` and `networkWriteAuthorized: false`.
No Editor-origin source/value attestation or real-time protocol is
implemented. See `docs/work-state/WP6_SIGNED_COLLIDER_VALUES_2026-11-09.md`.


The next test-only gate, `../scripts/wp6-source-gated-local-ledger.mjs`,
combines the real signed stored Scene Collider-value check with
the Publisher-bound local Session transaction. Unlike the older
Publisher-only simulator, this **new entrypoint refuses to seed**
the local component ledger unless the fully reconstructed signed
Scene contains precisely the approved Box/SphereCollider values.
A frozen WeakMap-backed handle exposes read, bounded commit,
one-revision recipient delivery, full receiver comparison and
explicit retirement; it never exposes the underlying internal ledger.
All existing per-object lock, revision and replay checks stay in the
Server's original transaction implementation.

This remains a **separate offline test entrypoint**, not an update
to the live Server protocol or a security claim about Editor-applied
state. The flag `storedSceneValuesCheckedAtAdmission` describes
only the initial stored file, not a continuously synchronized
Unity Editor. Any actual remote Editor operation needs a separately
authenticated current Scene/Undo/post-apply protocol. See
`docs/work-state/WP6_SOURCE_GATED_LEDGER_ADMISSION_2026-11-09.md`.

The `SessionAuthority` now also has explicit `*ForLocalTest` methods to
exercise this transaction against an **actual registered Session** with
Hierarchy seeding, a live Transform lock and the shared Session revision.
The adapter checks active session membership and Hierarchy capability before
committing; a normal Transform update invalidates an older Component view
until an explicit retirement/reseed. These methods do not appear in
`dispatch()` or the WebSocket routing table and emit no Component packets to
connected peers. `test/component-session-adapter.test.mjs` tests the
integration and negative compatibility/absence of an exposed operation.

The separate `src/component-property-recovery-preview.mjs` provides a
**read-only, local Session recovery preview** for a valid registered editor
with Hierarchy capability. Its validated `SessionAuthority` entrypoint is
`inspectComponentRecoveryPreview`. It is used by the **explicitly negotiated**
read-only WebSocket preview handler, but has no generic mutation/seed dispatch
command; default and legacy sockets never gain that read capability.
A caller provides a canonical Scene, request ID, last observed revision and
optional 64-character SHA-256 fingerprint. The preview returns a deterministic
fingerprint and immutable known property observations; it omits repeated data
only when both the revision **and** fingerprint match. Responses are bounded
by a configurable UTF-8 byte ceiling (maximum 256 KiB). Unknown/replaced
connections, non-Hierarchy peers, wrong Scenes, malformed requests and
externally advanced Session revisions fail closed. These values come from a
local experimental fixture seed and are **not a network-backed, authoritative
late-join snapshot**, nor proof that a Unity client may apply them. Regression
coverage includes matching retries, content mismatch, late read after a local
commit, cross-user membership, revoked connections, hostile request shapes,
size limits and unrelated Transform activity.

### Opt-in read-only Component recovery preview transport (source only)

The WebSocket Server now exposes a narrow **read-only** request path solely for
an explicitly enabled developer server and a Hierarchy-capable client that
explicitly requests it. Production/default creation leaves it off.
A source caller must pass `createTeamForgeServer({ enableComponentRecoveryPreview: true })`;
there is **no environment variable, packaged default or automatic activation**.
The client must also send `supportsComponentRecoveryPreview: true` in
`hello` along with Presence, Transform and Hierarchy support. The Server
returns `componentRecoveryPreviewEnabled: true/false` only for such an opt-in
request; legacy Hello replies and existing `supportsComponentSync` /
`supportsInspectorSync` spoofing semantics remain unchanged.

After an accepted, negotiated Hello, a client may send exactly:
`{ "type":"component_recovery_preview_request","protocolVersion":1,
"requestId":"...","sceneId":"...","knownRevision":0,
"knownFingerprint":"" }`. Server membership, field validation and a
64 KiB per-response limit are enforced before any reply. This real
WebSocket route also checks the CURRENT Project Coordinator registration,
exact connection and realtime Session, Project Transfer capability and
cryptographically verifies the Owner/Publisher-signed Project Baseline
and any Publisher delegation. Absent or tampered Project membership or
Baseline is refused without dropping the healthy realtime connection.
See src/component-recovery-project-gate.mjs and
docs/work-state/WP6_SERVER_READONLY_PROJECT_PROVENANCE_GATE_2026-11-09.md.
The signed Baseline does not attest any particular .unity file or prove
a remote Editor applied a value. The read-only result
uses type `component_recovery_preview` with status
`local_preview_resnapshot` or `local_preview_unchanged`; denial is a normal
correlated `error` message. The request is `unsupported_message` unless
both sides opted in. **No Component/property seed exists in deployed socket
sessions**: after the Project registration and signed Baseline checks,
an opted-in request with no authoritative Hierarchy Scene seed returns `component_recovery_scene_unseeded`; after a legitimate Hierarchy
seed, a request returns `component_transaction_unseeded`. Neither case may
fabricate Inspector data or modify Unity state.
No client can upload a trusted seed over the socket and no Component write
or Unity/Undo operation is accepted. See
`test/component-recovery-wire.test.mjs` for real WebSocket negative
compatibility and explicit-opt-in coverage.

### One-time Project/Scene source freshness challenge (opt-in, *unverified*)

For future WP6 Project Peer↔Editor provenance work, the **same already
explicitly negotiated read-only Test Lab capability** permits a new
bounded one-time **nonce freshness probe**. This is a real Server
WebSocket path, not a production source-attestation or write route:

- Editor sends exactly
  `{"type":"component_source_challenge_request","protocolVersion":1,"requestId":"...","sceneId":"0123456789abcdef0123456789abcdef"}`
  after both server and client opted in and registered a current
  Hierarchy+Project Transfer member with a cryptographically valid
  current Owner/Publisher signed Project Baseline.
- Server emits `component_source_challenge` with a fresh 256-bit
  cryptographic nonce, the canonical Scene GUID, signed Project
  UUID/Revision/Manifest and Descriptor digest and an expiration
  timestamp. It stores one outstanding challenge per **exact current
  connection object** (15 second maximum) with the current
  Project/Session/Connection, realtime Session revision,
  Publisher/Owner key, delegation and
  Baseline signature pin. Duplicate outstanding requests are refused.
- The requester may send exactly
  `{"type":"component_source_challenge_echo","protocolVersion":1,"requestId":"...","sceneId":"...","nonce":"64-lowercase-hex"}`.
  A same-connection, still-unexpired, same-Scene and same-signed-Baseline
  reply is consumed once, resulting in
  `component_source_challenge_echo_result` with status
  `same_connection_challenge_echo_unverified`. The Server burns a
  challenge before validating the presented nonce or current epoch:
  wrong nonce, expiry, replay, forged connection, Scene change or
  Owner/Publisher rotation cannot reuse that nonce.
- This handshake is **a same-socket freshness echo only**. Neither a
  nonce nor its echo proves that a signed Scene file was loaded, that
  a trusted Project Peer generated evidence, or that Inspector values
  match. Every response states `sceneBytesAttested:false`,
  `editorApplyVerified:false` and `networkWriteAuthorized:false`.
  The Server **does not accept** Scene bytes, Collider observations,
  a client assertion of source evidence, a Component mutation, a
  post-apply ACK or Scene write through these message types.
  An explicitly opted-in Unity Test Lab client now also
  supports this nonce issue-and-echo handshake, with
  complete local saved Scene and Project rechecks before
  each response. This is still NOT verified Project Peer
  source attestation to the Server.

All requests and negative tests live in
`server/src/component-source-challenge.mjs`,
`server/test/component-source-challenge.test.mjs` and real
`server/test/component-recovery-wire.test.mjs`. Default feature
remains OFF, and no environment variable silently turns it on.
See
`docs/work-state/WP6_LIVE_PROJECT_SCENE_CHALLENGE_2026-11-10.md`.

The local-only adapters and read-only preview above remain separate from the
M1 production admission path. Their fixture handles, format-valid IDs and
nonce echoes cannot authorize M1 writes. Only the independently verified signed
Scene admission and negotiated runtime ledger described above can do that.

The identity check is format validation, not proof that an ID resolves to the claimed
Component, owner or trusted project. A prefab-instance ID does not enable
Prefab editing. Existing pre-wire classifiers cannot enable any Component
write; the optional read-only recovery request does not mutate Unity or
the Session. See
[the feature roadmap](../docs/ROADMAP.md#approved-feature-milestones-continuous-collider-editing-to-project-collaboration)
for the remaining authority, identity and reconciliation prerequisites, and
[Unity's GlobalObjectId reference](https://docs.unity3d.com/6000.3/Documentation/ScriptReference/GlobalObjectId.html)
for the native identity format.
