# M5 explicit Collider ledger retirement (issue #560)

**Server-source change. Not a release, packaged or field-verified capability.** The Unity
Editor does not send the new request yet, and baseline rotation is still refused by default.

## Problem

A retained Collider Session ledger is keyed to the signed baseline and admitted Scene that
created it. When that pin diverges, every operation and recovery is refused with
`component_source_epoch_changed`, but the ledger itself was never released:

- the Session keeps one of the 128 retained in-memory ledger slots, so a bounded number of
  diverged Sessions could permanently refuse fresh admission;
- `session.componentPropertySceneId` keeps the Session from being reaped;
- `project_baseline_publish` refuses any different baseline for that Project
  (`component_checkpoint_required`) for as long as the ledger exists.

Dropping the ledger on divergence would be the opposite failure: the process-local ledger is
the only server statement of which Collider values were accepted, so an implicit drop would
silently destroy accepted work.

## Protocol added

`component_ledger_retire` (application opt-in `enableComponentLedgerRetirement`, default off;
durable Sessions refused):

| Field | Meaning |
| --- | --- |
| `type`, `protocolVersion`, `requestId` | Exact envelope |
| `sceneId`, `epoch`, `serverRevision`, `snapshotHash` | The exact retained ledger identity and content digest |
| `confirm` | The literal `retire_ledger` |

The request is accepted only when the caller is the exact current member of the Session that
retains the ledger, the Project's current signed Owner/Publisher baseline still verifies, and
every identity field matches the ledger that is current now. Otherwise it is refused with
`component_ledger_retire_stale_view` and the current identity is returned so the Editor can
review it before retiring.

A successful retirement returns `component_ledger_retired`, a bounded preservation receipt:

- `status`: `checkpoint_handoff` (the ledger still pins the current signed baseline) or
  `stale_ledger_retired` (the pin already diverged);
- the retired `sceneId`, `epoch`, `serverRevision`, `snapshotHash` and `counts`
  (properties / components / tombstones);
- `source`: the retired signed source pin and Scene source hashes;
- `currentBaseline`: the signed baseline that is current now;
- `capacity`: the retained ledger count after release and the 128 limit;
- `preservedAcceptedWork: true`, with `editorApplyVerified: false` and `diskSaved: false` so
  the receipt is never mistaken for a save or apply attestation.

The Session's local property transaction, its `componentPropertySceneId` /
`componentStructureSceneId` markers and its ledger slot are released only after that receipt
is built. Other joined members of the Session receive the same receipt, so no Editor keeps
editing against a released epoch. Releasing the Scene marker returns that Scene to its
pre-join gate: Collider editing needs a fresh join against the current signed bytes, exactly
as before the first admission.

If the retained ledger cannot be described exactly (for example an admitted owner was removed
from the Hierarchy, or the ledger exceeds the snapshot budget), retirement refuses with
`manual_review_required` instead of releasing an unreceipted ledger.

Divergent refusals now carry `stale` (`signed_baseline_replaced` or `scene_changed`) and
`ledger` (the exact identity above), and keep `repair: ledger_retirement_required`. Nothing is
dropped implicitly; a divergent ledger is frozen, so the reported identity cannot change.

## Why rotation stays fail-closed

`inspectBaselinePublication` is unchanged: while any Session ledger pins a different baseline
for that Project, `project_baseline_publish` is refused with `component_checkpoint_required`.
The only way to release that gate is for every retaining Session to retire its ledger
explicitly and first. There is no implicit rotation, no automatic ledger drop, no merge of
retired values into the new baseline and no "force" path. After a retirement the Editors must
rejoin the Scene against the exact new signed bytes; values that the new signed Scene does not
contain are refused as stale signed bytes and are never re-applied.

Durable Sessions are refused (`component_ledger_retire_durable_session`): their SQLite
checkpoint still pins the previous signed Project, so releasing only the in-memory ledger
would not release the durable state. That belongs to the durable Project checkpoint
transition, which is not implemented.

## Verification (automated, this branch)

`server/test/component-collaboration.test.mjs` adds five regression cases:

1. Signed baseline rotation: join on baseline A, accept a Collider edit, the next signed
   baseline publish is refused, a missing confirmation and a wrong digest are refused, the
   explicit retirement returns the accepted identity, the released epoch cannot mutate, the
   next baseline publishes, baseline A's signed bytes are refused, fresh admission of the
   exact baseline B bytes succeeds with a new epoch, the retired edit is not merged, the
   replayed pre-rotation operation is refused, and a late Editor converges on B.
2. A Scene-divergent ledger: the refusal names the exact frozen identity, retirement releases
   it, and the same Session admits the other signed Scene with a new epoch.
3. Capacity reclamation: with all 128 ledger slots retained, a fresh admission is refused;
   one retained Session reconnects, retires and a new Session is admitted.
4. Operator opt-in off: `component_ledger_retire_not_enabled` and the ledger is unchanged;
   a durable Session: `component_ledger_retire_durable_session` and its ledger still recovers.
5. Authority-layer stranded ledger: a real signed baseline replacement accepted by the real
   Coordinator strands the ledger, every recovery/join is refused with the exact identity, the
   explicit retirement preserves it, the retired signed bytes are refused, and re-admission
   uses the new signed bytes.

Full server suite on Node 24.19.0: **481 tests passed, 0 failed**. Node 22 and the packaged
repository validators are CI evidence, not local claims in this note.

## Not claimed

- No Unity Editor sender, dialog or automatic recovery prompt for the request.
- No durable-session or durable Project checkpoint retirement.
- No atomic M4-to-M5 rotation guarantee; retirement is a deliberate operator/Editor handoff,
  not a transaction across the Project store, the Session and the Editors.
- No physical Windows Host/Guest, packaged-artifact or field evidence.
