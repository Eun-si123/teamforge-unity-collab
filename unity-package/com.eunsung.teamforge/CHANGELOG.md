# Changelog

## Unreleased source-only M1/M2/M3 collaboration

- A teammate's moves made while you are in Play Mode now show in your Scene when Play Mode ends. Before, a Transform the Coordinator confirmed during Play Mode, including the whole snapshot sent when the connection resumed after Play Mode's domain reload, was written to Play Mode's throwaway copy of the Scene, or to nothing, and Unity then put the old Editor Scene back while TeamForge counted that revision as applied, so those objects stayed out of date until the next reconnect. The Editor now holds the newest confirmed Transform of each object while Play Mode is active and writes it to the Editor Scene once Edit Mode is back, with the same identity, parent and unsaved-edit checks as on arrival; a new snapshot or connection replaces what is held. Your own edits are still not shared from Play Mode. Unity EditMode CI only, with Play Mode stood in for; a real Play Mode round trip and physical two-PC checks are NOT RUN. (#1143)
- A large selection now moves smoothly for everyone watching, and a Coordinator that keeps its Session on disk no longer stalls while it is moved. Before, each of 64 selected objects was sent only once every 6.4 seconds at the default 10 updates a second, and with durable recovery on the Coordinator saved its whole Session once per object, about 1 second of blocked work for every Editor each time the group was sent in a synthetic 2,000-object Scene, and about 2.3 seconds in an 8,000-object one. Editors and Coordinators that both batch now send every tracked object on one shared tick, every `ceil(N/8)/rate` seconds instead of `N/rate`, so each of 64 objects updates eight times as often for the same message budget, and the Coordinator saves a batch's confirmed moves in one checkpoint and replies after it is on disk. Without batching nothing changes. Node tests and Unity EditMode CI only; physical two-PC checks NOT RUN. (#1143)
- You can now move up to 64 selected objects together, not just 8. Before, Transform Sync refused any selection of more than 8 objects, and even a selection of a few dozen would have sent one message per object for every lock, move and release, more than the Coordinator's 60 messages a second, so it closed the connection. Editors and Coordinators that both have this change now send those messages several to a frame (`realtime_batch`), and the Coordinator grants each connection 64 locks instead of 8 (`TEAMFORGE_MAX_LOCKS_PER_CONNECTION` still sets it; an Editor follows the value its Coordinator reports, up to 256). With an older Coordinator or Editor the limit stays 8 and nothing changes on the wire. Node tests and Unity EditMode CI only; physical two-PC checks NOT RUN. (#1143)
- Ctrl+Z keeps undoing your own moves after a reconnect. Before, every Transform the Coordinator sent again on reconnect or late join cleared the local Undo history of that object even when nothing had changed, so a short network drop erased your Undo for everything you had moved. Now an unchanged value whose last writer is you leaves your Undo in place, and undoing it sends your earlier value through the usual Lock path like any other edit. A value that changed, or an unchanged value last written by someone else, still clears that object's Undo so an older local value cannot overwrite the shared one. Remote moves still add nothing to your Undo, and conflict-aware Undo across users and shared team history remain open (#650). Unity EditMode test in CI only; physical two-PC checks are NOT RUN.
- With durable recovery on, a confirmed move in a large Scene now saves about three times as fast on the Coordinator. Before, every save wrote out the exact text of every object and every moved object's Transform again, even when only one of them had changed. The Coordinator now keeps a frozen copy of each object and Transform as it was last saved, compares it with the current values on every save, and reuses the saved text of the ones that did not change; anything that changed, by any path, is written out again. Every confirmed edit is still saved before it is acknowledged, the stored bytes are identical to a full encoding, and the same size and depth limits are refused as before. A synthetic 8,000-object Scene with 2,000 moved objects saved a move in about 36 ms instead of about 105 ms in a Linux container, and a 2,000-object Scene in about 15 ms instead of about 40 ms. Node host tests only; Unity Editor and physical two-PC checks are NOT RUN.
- With durable recovery on, each confirmed edit in a large Scene now saves about a fifth faster on the Coordinator. Before, every save parsed the Session's whole stored checkpoint twice more, once to read its revision and once to hand back a copy nobody used, about 10 ms each for an 8,000-object Scene. A save now parses the stored checkpoint only when it reads the checkpoint itself, and a checkpoint it did not write still gets the full integrity check. A synthetic 8,000-object Scene with 2,000 moved objects saved in about 105–125 ms instead of about 145 ms in a Linux container; Transform updates still save the whole checkpoint each time. Node host tests only; Unity Editor and physical two-PC checks are NOT RUN.
- A Host that keeps its Session on disk no longer stops every Editor when a large Scene has many moved objects. Before, saving the Session refused any checkpoint holding more than 250,000 JSON values even when it was well under its 16 MiB size limit, so a Scene of about 8,000 objects stopped after roughly 3,000 of them had been moved: the Coordinator disconnected every Editor and asked for a restart. The size limit now bounds the save on its own, and a Session at the default 8,192 objects with all of them moved is saved, reopened and restored. Node host tests only; Unity Editor and physical two-PC checks are NOT RUN.
- A saved Prefab instance in a shared Scene can now be edited like other objects, within Unity's own Prefab rules. Before, any object that was part of a Prefab instance refused every Hierarchy edit (rename, show/hide, Tag/Layer/Static, reparent, reorder and delete) with "outside Phase 4 MVP scope", a remote deletion of a whole instance was refused, and a name received from another Editor was not recorded as a Prefab override, so an ordinary level built from Prefabs could hardly be edited together. Now every object in an instance can be renamed, shown or hidden and given Tag/Layer/Static, and each change is recorded as a Prefab override so it survives a save and a Prefab refresh. Only the outermost instance root can be moved to another parent, reordered or deleted (deleting it removes the whole instance, also on an Editor that catches up after reconnecting, whatever order the deleted objects arrive in; a deletion that names objects inside an instance without its root, or that would also remove an object added only locally under it, is refused before anything is removed); the place of an object inside an instance comes from the Prefab asset, so moving, reordering or deleting it alone is still refused locally and remotely, as Unity itself refuses it without unpacking. Prefab Mode edits change the Prefab asset and stay refused, and creating a new Prefab instance in a shared Scene is unchanged (#600). A rejected rename, show/hide or settings change on an instance object now restores the shared value instead of stopping sync. The crash-recovery archives for rename, reparent and reorder still do not cover Prefab instances, so an edit to one that is in flight when the Editor closes is not replayed. Evidence: Unity EditMode tests in CI only; physical two-Editor test NOT RUN.
- Moving objects in a large Scene no longer slows the Coordinator down in step with the Scene's size. Before, every accepted move and lock re-serialized the whole Hierarchy and every moved object's Transform to confirm that a late joiner could still receive them, which took about 12 ms per move with 8,000 objects. The Coordinator now measures each part once and adds only what a move changes, so in a loopback benchmark a move took about 0.07 ms with 8,000 objects, and with 6,000 different objects moved. The same byte counts are refused as before, and the send boundary still measures each real message. A move refused because the Hierarchy snapshot would grow too large now names the size the move would need; before, it named the size of the restored Hierarchy, which could be below the limit it reported. Node host tests only; Unity Editor and physical two-PC checks are NOT RUN.
- Renaming, showing or hiding, setting Tag/Layer/Static and reordering objects in a large Scene no longer slows the Coordinator down in step with the Scene's size. Before, every Hierarchy edit copied every object, re-serialized and sorted the whole Hierarchy to confirm that a late joiner could still receive it, and walked every object's parent chain, which took about 22 ms per rename with 8,000 objects in a loopback benchmark. The Coordinator now copies only the objects an edit changes, adds only their change to the remembered snapshot size, and checks only what an edit can break: a new object checks its own depth, a deletion, which removes whole subtrees, needs no check, and a moved object checks how deep its subtree now reaches, and only when it lands deeper than before; with 8,000 objects a rename then took about 1 ms, a new object about 1.7 ms instead of 3.6 ms, a deletion about 2.4 ms instead of 4.3 ms and a move to another parent about 1.6 to 2 ms instead of 3.4 to 4.6 ms. The same byte counts, cycles, missing parents and depth limits are refused as before. Such a refusal now reports the object as it was committed; before, it carried the rejected change (for example the refused name at the next revision) beside the current server revision. Node host tests only, including a randomized comparison of every edit's size with a fresh measurement; Unity Editor and physical two-PC checks are NOT RUN.
- Editors that take message parts now keep sharing moves after about 1,500 different objects were moved in one Session. Before, the late-join Transform snapshot had to fit one 900 KiB message even after the Hierarchy could travel in parts, so with real Unity IDs the move of roughly the 1,500th different object was refused with `snapshot_size_limit`. The Coordinator now sends that snapshot in parts to Editors that negotiated them, within the same assembled budget as the Hierarchy (4 MiB by default, about 6,800 moved objects), and the retained-Transform count rises from 2,048 to 8,192 to match the Hierarchy object limit. While any Editor in the Session that receives Transforms cannot take parts, the single-message budget stays and the refusal says to update TeamForge there; an older Editor joining a Session already past one message is told to update instead of receiving a partial Transform state. The Unity package accepts a Transform snapshot in parts and handles it once whole. Server tests move 2,000 objects with real-sized IDs between Editors that take parts, send the snapshot in parts to a late Editor, refuse an older late Editor with the remedy, and hold a Session with an older Editor to one message. A Unity EditMode test covers a Transform snapshot handled once whole and other messages refused in parts; a real large Scene in Unity and physical two-PC tests were **NOT RUN**.
- The Coordinator can now share a Hierarchy larger than one WebSocket message. Before, a Session's whole Hierarchy had to fit one 1 MiB message and at most 2,048 GameObjects, so a larger Scene could not use Hierarchy sync, and therefore not Collider collaboration either. Editors that negotiate the new `message_part` capability now exchange a large Hierarchy snapshot or seed as consecutive parts that are joined and then applied all at once, up to 4 MiB by default (`TEAMFORGE_MAX_HIERARCHY_ASSEMBLED_BYTES`, at most 16 MiB). The object limit rises to 8,192 and the tombstone limit to 16,384; the byte budgets still bound both. While any Editor in the Session cannot take parts, the Session keeps the single-message budget and a larger seed or edit is refused with a reason that names the older Editor; an older Editor that joins a Session already past one message is told to update instead of being sent a message it cannot read. The durable checkpoint limit rises from 8 MiB to 16 MiB so a full assembled Hierarchy still fits beside the other snapshots. The Unity package negotiates parts: it joins a snapshot that arrives in parts before handling it, and splits a seed larger than the server's inbound message limit into parts. A Unity Editor connected to an older server keeps the single-message limit, and a seed too large for it is now logged with its size and limit instead of being dropped without a word. Server tests cover a 6,000-object Scene shared in parts, a mixed Session refused with a reason, an older Editor told to update, and malformed or unnegotiated parts. Unity EditMode tests cover splitting and joining with quotes, controls, Korean, emoji and lone surrogates, out-of-order and over-budget parts, a large seed sent in parts only when negotiated, and a snapshot handled once whole; a real large Scene in Unity and physical two-PC tests were **NOT RUN**.
- Several objects selected right after they were created or duplicated, or selected before the Session's Hierarchy arrived, now start sharing their moves as soon as the server accepts them. Before, only a single selected object was picked up this way, so after Ctrl+D on a group, or a late join with a group selected, the group's moves stayed local until the user selected it again. Each selected object is picked up when its own acceptance arrives; objects already tracked keep their locks and pending moves instead of being restarted. Unity EditMode covers a two-object selection accepted one object at a time; a real Unity Ctrl+D group and two physical PCs are **not run**.
- Moving several selected objects together is now shared. Before, Transform Sync tracked only a selection of exactly one GameObject, so a group moved with the Move tool stayed local, with no revert, and other Editors never saw it. Up to 8 selected GameObjects are now tracked together; 8 matches the Coordinator's default per-connection lock limit. Each object takes its own lock and goes through the same identity, parent, conflict and Collider readiness checks as a single selection, and lock, error and Transform messages are applied to the object they name. The selected objects share one update rate, so a group drag sends no more messages per second than one object. An object the server refuses for its lock limit is reverted with a reason and is not retried every frame (before, the same refusal repeated each frame for a single selection too). A selection of more than 8 is still refused as a whole. Acceptance is per object, not atomic: one object of a group can be refused while the others are shared. The Scene view "view only" label still covers only the active object. Unity EditMode tests cover routing, the lock-limit stop, the shared rate and the selection summary; Unity Editor and physical two-PC tests were **NOT RUN** for this change.
- Capsule and Cylinder can now be shared like Cube and Sphere: from **GameObject → 3D Object**, from **GameObject → TeamForge → Create Shared Capsule/Cylinder**, under a shared parent, in Built-in, URP and HDRP. Unity gives both shapes a CapsuleCollider, so CapsuleCollider joins Box and SphereCollider in Collider collaboration with its radius, height and axis (X/Y/Z); **Add shared CapsuleCollider** is in the Collider window too. Before, a Capsule or Cylinder stayed local with a notice. The Unity and server Collider types now each come from one contract, so a new type is added in one place. This also fixed four places that assumed three values per Collider; with one CapsuleCollider in a Scene they would have refused the snapshot in Unity and refused Coordinator restart recovery. Server tests cover creation, edits, the axis range, the saved Scene comparison and restart recovery; Unity CI covers identification, values and a real-server Cylinder create/delete. Plane and Quad (MeshCollider) are not shared yet; physical Editors remain **NOT RUN**.
- A connected Editor now joins Collider collaboration for its clean saved active Scene by itself. Before, each person had to open **Window → TeamForge → Collider Collaboration** and press **Join active Scene / reconnect**; without that, a native Cube/Sphere stayed local and, once another Editor had joined, this Editor's moves and renames in that Scene were held back. A join that only raced another Editor's join or a concurrent edit is retried up to five times with a growing pause. A first join the server refuses returns the Scene to the unjoined state, so other editing continues; it is tried again after a save, reopen, reconnect or another Editor's join. A Scene with unsaved changes still waits for a save. The production Unity Editor+Node M1 E2E now relies on this automatic join; physical Editors remain **NOT RUN**.
- Box/SphereCollider values may now be up to ±100,000 (Size/Radius 0–100,000) instead of ±100. Before, a saved Scene with one Collider past 100 units (for example a large floor) could not join Collider collaboration at all, which also disabled shared Cube/Sphere for that Scene. 100,000 is where Unity's Inspector warns about float precision. The server's Collider types, defaults and limit now live in one contract module that admission, live edits, structure changes and the signed Scene comparison share. Server tests cover the new boundary; Unity EditMode tests are updated for it.
- A large saved Scene now joins Collider collaboration. Before, the Coordinator refused any saved Scene longer than 131,072 text lines, which an ordinary level reaches at about 1,200 to 1,400 rendered objects (each Cube is about 90 to 110 lines), even though the Scene was well under the 16 MiB size limit and the Unity Editor itself accepted it. The Coordinator now reads the Scene one line at a time within the same 16 MiB limit. A saved Unity 6 Scene of 4,096 rendered Cubes with 512 BoxColliders (about 10 MB, 380,000 lines) passes in a local server test. Collider collaboration still needs every Collider owner in Hierarchy sync, which holds at most 2,048 GameObjects in a Session, so that limit binds before the Unity Editor's own 4,096-object Scene limit; the 512-Collider limit also still applies. Unity Editor and physical two-PC tests were **NOT RUN** for this change.
- A saved Scene with up to the documented 512 Box/SphereColliders now joins Collider collaboration. Before, a real Scene was refused from about 250 Colliders: Unity's 19-digit file IDs make each Collider about 1 KB of property data, the server held that data to 256 KiB, and the Editor refused a full snapshot over 512 KiB. The server's property byte budgets now fit 1536 of the largest valid rows, so the 512-Collider limit is the one that applies, and the Editor reads snapshots up to its 1 MiB received-message limit. Server tests admit 512 Box Colliders with large file IDs over the real WebSocket path, share an edit, and still refuse 513; Unity EditMode tests are updated for the new frame limit. Physical Editors remain **NOT RUN**.
- A long Session keeps sharing moves after more than 512 different objects were moved. Before, the server kept a confirmed Transform for at most 512 objects per Session, so the 513th different object anyone moved was refused until a new Session started; with durable recovery this lasted across Coordinator restarts. The count now matches the 2,048-object Hierarchy limit, and the late-join Transform message budget is what ends growth, at about 1,500 objects with real Unity IDs, with a reason that names that budget. The durable Session checkpoint limit is raised from 2 MiB to 8 MiB at the same time. Its contents are bounded by three Editor snapshots of at most 1 MiB plus owner lists, and a checkpoint over the limit stops realtime editing for every Editor: in a local run, a Scene with 512 Colliders, 2,048 named objects and about 600 moved objects passed 2 MiB and stopped the Coordinator with `durable_storage_unavailable`. Server tests move 600 objects, reach the byte limit, and store a checkpoint above the worst case. Physical Editors remain **NOT RUN**.
- With durable recovery on, each confirmed edit in a large Scene now saves about three times as fast on the Coordinator. Before, a checkpoint above 512 KiB (about 1,000 objects in a synthetic Scene, fewer with moved objects and Colliders) was read back and fully re-validated on every edit, and writing the checkpoint's exact text spent most of its time on per-property bookkeeping. In a synthetic 2,048-object benchmark that held the Coordinator for about 78 ms per edit instead of about 24 ms, delaying every Editor in the Session. The stored text is unchanged, and a changed or damaged stored checkpoint is still refused.
- Shared Cube/Sphere can now be created under an existing shared GameObject, not only at the Scene root. Unity's own right-click → 3D Object → Cube/Sphere on a shared parent is shared in place as that parent's child, and **Create Shared Cube/Sphere** is also in the Hierarchy Create menu and honours the clicked parent. Like Unity's own creation, a child takes its parent's layer (a floor on a `Ground` layer gives its new Cube that layer), and every Editor materializes the shared copy with the parent's layer too. A parent that is a Prefab instance or not shared yet is refused with a reason and the local object is kept. The Unity Editor+Node E2E now exercises both paths; physical Editors remain **NOT RUN**.
- Shared Cube/Sphere now works in URP and HDRP Projects, not only in the Built-in Render Pipeline. A native Cube/Sphere is recognized by the active pipeline's own default 3D material, and remote copies receive that same local default. Only a custom scriptable pipeline that defines no default 3D material omits the capability. Unity CI covers this with a minimal scriptable pipeline; URP/HDRP Editors themselves were not run.
- The Unity Host flow now starts its Coordinator with M1–M4 on by default, matched to the Host Editor's own capabilities. A Project that cannot offer shared Cube/Sphere runs without it instead of failing to connect. Publishing a changed Baseline archives the previous durable Session (nothing is deleted) because a running M4→M5 transition does not exist yet. Unity CI only; two physical Windows Editors remain **NOT RUN**.
- M3 (PR #569) adds opt-in built-in Cube/Sphere create/delete and exact Hierarchy/Collider identity. Actual three-version Unity Editor+Node CI passed; two physical Windows Editors and a new exact package remain **NOT RUN**. Published r10 is unchanged.

### M1/M2 Collider collaboration

- M1 (PR #533) adds explicitly enabled Collider property sharing with signed saved Scene admission, Authority/lock checks, bounded recovery review and conditional own Undo/Redo.
- M2 (PR #559, including #565) adds explicitly enabled shared Box/SphereCollider add/remove, exact runtime identity and late Editor admission after retained Hierarchy applies. The source-head Editor+Node CI passed, but two physical Windows Editors and an exact new packaged candidate are still **NOT RUN**. The immutable published r10 ZIP does not include M1 or M2; readiness stays **FIELD BLOCKED**.

## 0.5.1 stabilization lineage — WP4 / WP5 / WP5.1

TeamForge remains on product version `0.5.1` while the Windows Host/Guest candidate has continued through several stabilization work packages. Product version `0.5.1` alone therefore does not identify a byte-identical packaged candidate. The current source-controlled release identity is `0.5.1-wp5.1-path-resilience`; use `release-contract.json` plus the exact packaged artifact SHA-256 for current candidate identity.

### WP5.1 Path Resilience — current 0.5.1 candidate lineage

- Added a shared Windows path-resilience contract and conservative high-risk path budget for Unity execution/package-cache headroom.
- Added Launcher path-capability probing and verified execution-path routing so a long canonical Active path can use a bounded TeamForge-owned short execution alias when the platform/filesystem supports the required junction semantics.
- Kept external symlink/reparse-point rejection separate from TeamForge-owned execution aliases; aliases are identity-bound and revalidated immediately before Unity launch.
- Added Unity package-cache environment relocation under the managed short execution root rather than weakening project containment or final handoff checks.
- Added automatic path-strategy diagnostics/recovery guidance for exhausted or unsafe path conditions.
- Hardened Windows LAN hosting so the Seed remembers its last exact port (default `5091`), falls back to one OS-assigned port when that preferred port is occupied, and reconciles one named exact Seed firewall rule rather than accumulating port exceptions; the Advanced UI now defaults to removing the two named TeamForge LAN rules after a clean Host stop, exposes an on/off preference plus an info explanation, and retains explicit manual removal.
- Added static/regression coverage for the shared path contract, `longPathAware` launcher manifest, removal of receive-time blanket path rejection, execution-alias verification, and continued rejection of unrelated reparse points.
- Preserved Realtime Protocol v1, Project Transfer Protocol v1, Project Manifest Schema v1, direct HTTP Project Peer payload transport, trust/activation rules, and the existing server-authority model.
- Current release state remains **FIELD BLOCKED**; source/static/automated qualification is not a substitute for exact-candidate Unity/two-PC field validation.

### WP5 Diagnostics & Recovery UX

- Added stable beginner-facing recovery/error presentations for version mismatch, invalid/damaged invites, access-code failures, unreachable Host/Coordinator, Project/Owner conflicts, baseline updates, Unity discovery/version failures, unsafe destinations, damaged Runtime, transfer failure, and lifecycle/port conflicts.
- Added bounded current-run diagnostic history and copyable diagnostic context with access codes, tokens, private keys, Authorization values, and caller-supplied secrets redacted.
- Kept recovery actions state-driven and fail-closed: retry/re-enter/paste-new-invite/open-existing-verified-project actions do not silently overwrite trust bindings, bypass Scene baseline validation, or kill unknown processes.
- Preserved a previously verified Active project when a newer required revision cannot be downloaded, while allowing verified downloaded data to be reused where supported.
- Added Project Peer and Launcher regression coverage for version mismatch, secret-safe diagnostics, preserved previous Active state, damaged-invite refusal, stable Scene/Host codes, bounded diagnostic history, and non-destructive recovery behavior.
- WP5 did not change the Realtime/Project Transfer protocol versions, Project Manifest schema, payload route, trust model, or activation contract.

### WP4 / release-contract stabilization — 2026-08-15

- Repaired WP4 Host Ready so it fails closed without a signed
  `teamforge-bootstrap-invite-v1` Collaboration Invite.
- Separated Coordinator listen/bind from the advertised Guest endpoint and
  rejected wildcard or loopback addresses for two-PC invites.
- Moved the TF1-only Session Invite under Advanced and preserved it for
  already-provisioned matching Projects.
- Added a single release contract, security-patched Node floors, current
  runtime/tool provenance, CWD-independent smoke gates, and short Windows
  release-root/path-budget validation.
- Removed the obsolete Phase 3 Windows validator and generated runtime-only npm
  manifests without dead development script declarations.
- Preserved Realtime Protocol v1, Project Transfer Protocol v1, Manifest Schema
  v1, direct HTTP payload transfer, and existing authority/security invariants.
- WP4 remained FIELD BLOCKED until its exact two-PC Windows checklist; later WP5/WP5.1 work does not retroactively convert candidate-specific historical evidence into a current-candidate PASS.

## UX Pass 2 Hotfix2 - 2026-08-10

- Fixed Quick A/B/C Lab clone startup so B/C carry the exact host saved Scene baseline (path/GUID/SHA-256), verify it in the clone, and open that Scene before realtime connection.
- B now waits one additional Editor update after Scene load before auto-connect so Scene/Hierarchy callbacks settle; C opens the same baseline Scene but intentionally remains offline for Late Join.
- Clone preparation waits for Unity compile/AssetDatabase update to finish, retries bounded transient startup failures, and fails closed on dirty local Scene state or baseline identity/hash mismatch.
- Home now shows `Collaboration partially ready` when realtime is connected but the authoritative Hierarchy snapshot has not been accepted.
- Added regression coverage/validator wiring for baseline-aware clone bootstrap and exact Scene opening. Coordinator, Project Peer and protocol v1 remain unchanged.

## UX Pass 2 Hotfix1 - 2026-08-10

- Fixed Unity C# compiler error CS0177 in Scene baseline validation by separating the missing-file branch from `TryHashFile(..., out error)` instead of short-circuiting them with `||`.
- Added a repository-validator regression that rejects the short-circuit pattern and requires an actionable missing-baseline error path.
- Investigated `(GetStatus) Cannot get non-existing progress id ...`: TeamForge does not call `UnityEditor.Progress.GetStatus`/lifecycle APIs; Unity has tracked the same Progress Window failure mode independently. Keep it as an external Unity Editor diagnostic unless a TeamForge action produces a reproducible package-owned stack trace.
- Coordinator, Project Peer, realtime protocol, hierarchy authority, transform/lock behavior, and invite format are unchanged.

## UX Pass 2 - 2026-08-09

- Reduced the normal collaboration surface to `Start Collaboration`, `Join from Clipboard`, `Connect Current`, `Copy Invite`, and `Leave`; transport/identity fields remain available only under manual/advanced settings.
- Bound new `TF1.` invites to the exact saved Scene baseline using Scene asset GUID + SHA-256, and reject mismatched Project/Scene state before realtime connection rather than waiting for `GlobalObjectId` snapshot warnings.
- Added a local invite-baseline cache under `UserSettings` so a host can copy the same invite again after realtime edits make the Scene dirty without silently changing the session baseline.
- Added a one-click Standard A/B/C Test Lab: B auto-connects, C intentionally stays offline for Late Join, clones preserve the saved baseline, Windows uses `robocopy` when available, and clone auto-connect now waits/retries through import/compile/update startup.
- Expanded TeamForge Doctor with saved Scene baseline fingerprinting, safe-fix actions, Project Bootstrap/Test Lab status, and friendlier connection diagnostics.
- Expanded developer scripts with `dev`, `verify`, `unity-test`, and authenticated LAN startup helpers; Unity EditMode tests can be launched headlessly from the full workspace.
- Coordinator and Project Peer source remain byte-for-byte unchanged from UX Pass 1 / Hotfix6; realtime protocol remains v1.

## UX Pass 1 - 2026-08-09

- Added a Quick Start collaboration home screen while preserving the full Advanced diagnostics/bootstrap UI.
- Added secret-free `TF1.` join codes for Server/Project/Session handoff.
- Added TeamForge Doctor checks for Unity/package/project identity/Scene/settings/auth/path/realtime state.
- Added Test Lab to create and launch clean B/C/D Unity Editor copies from one saved baseline. Test Lab now requires a saved Scene baseline and can keep the last clone offline for a real Late Join check.
- Added environment-token fallback for launched test Editors without putting credentials into join codes/bootstrap JSON.
- Downgraded the expected `hierarchy_object_deleted` stale-edit rejection from generic Error logging to a clear Warning.
- Added Windows `Start-TeamForge-Local.cmd` and `scripts/teamforge.ps1` developer helpers in the full workspace candidate.
- Realtime protocol remains v1; Coordinator and Project Peer source are unchanged from Hotfix6.

## 0.5.0 - 2026-08-07

- Added Phase 4 Hierarchy Synchronization for GameObject create/delete/rename/reparent/sibling order.
- Added additive Protocol v1 hierarchy capability, server-authoritative hierarchy snapshots, tombstones and conflict handling.
- Added logical `tf:` identities for session-created objects without Scene metadata Components.
- Integrated hierarchy create/reparent/delete with Phase 2 Transform baseline and Basic Lock conflict policy.
- Added Phase 2-only authority guard for Phase 4 authoritative Scenes.
- Added hierarchy status/diagnostics and EditMode test source.
- Preserved Phase 3 Direct P2P payload architecture and closure fixes.
- Persistent server restart recovery remains out of scope until Phase 5.

## 0.4.1 - 2026-08-04

- Fix Unity 6000.3.21f1 CS0104 by fully qualifying `UnityEditor.PackageManager.PackageInfo` in EditMode tests.
- Distinguish a missing verified baseline from a retained baseline whose direct seeds are offline.
- Add Unity/status and repository-validator regressions for both field defects.
- Include direct and unlisted Embedded UPM packages in deterministic Project Baselines.
- Reject escaping Local Package paths, intermediate symlinks/junctions, missing Package lock metadata, and Owner identity JSON.
- Add bounded Direct Transfer retry, Retry-After handling, exponential backoff, jitter, peer failover, pacing, and secret-free diagnostics.
- Add Embedded Package Publish-to-Sync regression coverage and Editor package/menu surface tests.

## 0.4.0 - 2026-08-03

- Added additive Realtime Protocol v1 negotiation for `supportsProjectTransfer` / `projectTransferEnabled`.
- Added metadata-only Project Coordinator DTOs and capability-gated routing for registry, peer, baseline, and sync-required events.
- Added fail-closed Project UUID, baseline, SHA-256, Ed25519 SPKI shape/key-ID, version, endpoint, inventory, timestamp, and relative-path validation.
- Added an atomic in-memory Project registry that rejects invalid snapshots, revision rollback, same-revision forks, and mismatched selectable seeds.
- Added a secret-free `ProjectSettings/TeamForgeProject.json` identity descriptor, created only after explicit seed-source approval and never automatically overwritten.
- Added signed sidecar invite import shape validation, Owner fingerprint review, managed-staging guidance, and secret-free project-peer launch-settings export.
- Invite application now requires a fully stopped connection, cancels pending Assembly Reload resume, clears the previous Bearer Token, and never connects automatically.
- Added Project Bootstrap UI and read-only diagnostics without Project payload transfer, key generation, automatic scanning, publish, download, or activation inside Unity.
- Added Unity EditMode test sources for DTO round trips, atomic registry behavior, UUID/hash/version/path validation, invitation interoperability, and payload-field exclusion.
- Preserved Phase 0 Ping/Pong, Phase 1 Presence, and Phase 2 Transform/lock behavior under Realtime Protocol v1.

## 0.3.0 - 2026-08-02

- Added capability-negotiated Transform Sync for saved Scene GameObjects.
- Added server-authoritative revisions, idempotent operation IDs, and in-memory late-join snapshots.
- Added GameObject-wide lease locks with renewal, conflict denial, disconnect cleanup, and timeout release.
- Added throttled local Transform capture and remote apply suppression for position, rotation, and scale.
- Added selected-lock controls, status, revision diagnostics, server tests, and Unity EditMode test sources.
- Added clean Scene/Object/parent baselines preserved across reconnect and Assembly Reload; blocked new objects, multi-selection, Prefab Stage, and hierarchy drift.
- Added dirty-snapshot conflict protection, target-specific stale Undo cleanup, Prefab instance override recording, and graceful final-send disconnect draining.
- Bounded retained session state, snapshots, locks, outbound buffers, Hello time, and WebSocket heartbeat lifetime.
- Preserved Phase 0 Ping/Pong and Phase 1 Presence client behavior through Protocol v1 capability negotiation.

## 0.2.0 - 2026-08-02

- Added project/session-scoped Presence snapshots and join/update/leave events.
- Added stable per-project editor identity, user color, selection, active Scene, heartbeat, and Scene View camera sharing.
- Added remote selection wireframe/name overlays and teammate navigation actions.
- Added server-side identity validation, session isolation, and stale-connection supersession for Assembly Reload recovery.
- Added Presence server tests and Unity EditMode test sources while preserving Phase 0 Hello/Ping/Pong behavior.

## 0.1.0 - 2026-08-02

- Added Unity 6.3 LTS Editor-only UPM package.
- Added UI Toolkit collaboration and diagnostics window.
- Added configurable ClientWebSocket transport with Hello and Ping/Pong protocol v1.
- Added RTT measurement, manual disconnect, bounded exponential reconnect delay, and Assembly Reload resume intent.
- Added local UserSettings persistence and optional Bearer Token header.
- Added EditMode tests for URI construction, protocol serialization, and identity validation.

### 0.5.0 Hotfix3 field stabilization - 2026-08-08

- Re-arm Transform selection tracking after an authoritative Hierarchy create admits the currently selected logical object into the baseline.
- Preserve an in-flight local Transform delta against the server-approved create Transform so it is sent after lock acquisition instead of being silently adopted.
- Add an EditMode regression for create-to-Transform continuity and repository validation for the integration wiring.

### 0.5.0 Hotfix4 test-harness stabilization - 2026-08-08

- Make the new create-to-Transform EditMode regression deterministic by explicitly invoking selection tracking after assigning the test GameObject instead of relying on synchronous `Selection.selectionChanged` timing.
- No TeamForge runtime, protocol, server, Project Peer, dependency, or persistent identity behavior changed from Hotfix3.

### 0.5.0 Hotfix5 Transform/Hierarchy coherence - 2026-08-08

- Keep authoritative Hierarchy Transform fields current when accepted Transform updates arrive on the server.
- Prevent remote rename/reorder acknowledgement from overwriting a peer's live Transform with stale Hierarchy coordinates.
- Add server/Unity regressions for rename and late-join Transform coherence.

### 0.5.0 Hotfix6 offline tombstone reconciliation - 2026-08-08

- Apply authoritative tombstone deletes before the reconnect dirty-Scene safety gate so an offline-edited object that was deleted by another peer cannot remain alive locally.
- Allow reconnect to continue when the remaining dirty Scene's live Hierarchy and Transform still exactly match authority, preserving unrelated component-only dirty state.
- Keep fail-closed protection when any remaining live object has unsaved rename/reparent/reorder/Transform divergence or an unknown local object.
- Add EditMode regressions for tombstone dominance and dirty-live-state safety.
