# TeamForge 2026-12-10 multilingual source-delta review

Review scope: the English STATUS change for the 2026-12-10 source checkpoint. This is not a product release.

Facts checked against GitHub and the source before writing:

- #620 was closed unmerged on 2026-12-05 and consolidated into #817.
- #817 was closed unmerged on 2026-12-08.
- #815 merged on 2026-12-02.
- r11 (2026-11-21) is still the latest published release, and r10 (2026-11-04) is still the latest physical two-PC evidence.
- `handleProjectBaselinePublish` still refuses a changed Baseline with `durable_checkpoint_required` while a durable Session retains the previous one.
- The packaged Host flow on `main` and at the r11 tag calls `ensureCoordinator` without any M1–M4 environment.

The Korean STATUS received the same checkpoint paragraph and M5 table correction.

The 14 other published long-form locales received a localized dated correction at the top. It covers the closed integration candidates, the missing M4→M5 transition, the packaged Host configuration gap, Draft #1124, and no new package or physical test. The correction is marked as taking precedence over the older snapshot below it. Older text was not rewritten. These are AI-assisted factual-delta translations, not native-speaker certification.

The 20 homepage manifests contain no references to #620, #817, M4, M5, SQLite or r11. Their copy was preserved, and only the exact STATUS review pin advanced. The 15 STATUS reviewed-source pins in the locale registry advanced to the edited English blob.

No Pages deployment, native-speaker review, packaged release, Unity or physical Windows testing is claimed.

## Follow-up after #1124 merged (2026-12-10)

[#1124](https://github.com/Eun-si123/teamforge-unity-collab/pull/1124) merged into `main` on 2026-12-10. Its required CI and Unity Tests passed on the merged head; the EditMode results were 914 total, 910 passed, 0 failed and 4 environment skips.

- The English and Korean checkpoint paragraphs now say that the packaged Host flow on `main` turns M1–M4 on by default. When it publishes a changed Baseline, it moves the previous Session store into an archive instead of hitting `durable_checkpoint_required`. r11 still lacks this.
- The English and Korean capability rows for M1–M3 and M4 no longer call them source opt-ins.
- The 14 other locales had their single "Draft #1124 proposes" clause replaced with the merged behavior, again as an AI-assisted factual delta.
- The homepage copy is unchanged; only the STATUS review pins advanced again.

M1–M4 default-on still has no Unity Editor pair, packaged-ZIP or physical two-PC evidence.

## Live Coordinator versus a fresh Host start (2026-12-10 UTC)

The dated source checkpoint now separates the server guard in a running durable M4 Session from the bundled Host's pre-start archive when publishing a new Baseline. The unchanged-Baseline reuse path leaves the Session store in place, and the capability rows scope default-on to current `main`, not the r11 ZIP. The old #620 Draft note remains a dated snapshot. Reviewed the English delta against the server publish guard and Host Orchestrator's publication mode and wrote the equivalent live-session clarification in all 15 localized STATUS pages. The unchanged homepage copy was checked for affected claims before advancing its source pin. This is an AI-assisted factual delta, not native-speaker review, new runtime validation, or release/field evidence.

## Primitive workflow additions from #1144 (2026-12-10 UTC)

The dated source checkpoint and the Collider/primitive capability row now describe what #1144 adds on `main`: shared Cube/Sphere creation in URP and HDRP projects, creation under a shared parent with the parent's layer, Collider values up to ±100,000, and automatic Collider join once connected with a saved active Scene. They also state the remaining limits: a copy with a changed material or Collider arrives elsewhere as an empty object, and other primitive shapes, Prefabs and multi-Scene editing are unsupported. Reviewed the English delta against the Unity primitive template runtime, the Collider admission service and the server Collider contract, and wrote the equivalent sentence in all 15 localized STATUS pages. The unchanged homepage copy was checked for affected claims before advancing its source pin. This is an AI-assisted factual delta, not native-speaker review, new runtime validation, or release/field evidence.

## 2026-12-11 source checkpoint (2026-12-11 UTC)

A new dated English and Korean checkpoint paragraph records five #1143 changes merged on 2026-12-11: #1153 (shared GameObject active checkbox), #1155 (older Hierarchy Editors refused when an inactive object exists), #1154 (512-Collider Scenes within the property byte budgets), #1156 (about 1,500 distinct moved objects per Session and an 8 MiB durable checkpoint) and #1157 (no YAML line-count cap on large saved Scenes). It also names the limit that still binds: Collider collaboration needs every Collider owner in Hierarchy sync, which holds at most 2,048 GameObjects in a Session. Reviewed the English delta against the merged PR descriptions, `server/src/policy-profile.mjs`, `server/src/durable-session-store.mjs`, `server/src/serialized-collider-scene.mjs` and the Hierarchy object limit in `server/src/hierarchy-model.mjs`, and wrote the equivalent dated block at the top of the 14 other localized STATUS pages. The unchanged homepage copy was checked for affected claims before advancing its source pin. This is an AI-assisted factual delta, not native-speaker review, new runtime validation, or release/field evidence.

## Later Prefab and multipart workflow checkpoint (2026-12-11 UTC)

Reviewed #1170 saved Prefab instance edits, outermost-root placement/deletion and both tombstone orders; #1171 local-only child protection in live apply and catch-up; and #1166/#1168 negotiated multipart Hierarchy/Transform scope. Current mainline and automated evidence remain separate from r11, native Prefab instantiation, full large-Scene Editor behavior, and physical two-PC acceptance. The earlier capacity checkpoint remains historical. English and all 15 maintained STATUS translations now carry that same limited scope, with exact PR links and the distinct field limits. These are AI-assisted semantic delta reviews, not independent native-speaker review.

The 20 localized homepage manifests and English homepage were reviewed against the delta: they do not claim these exact Prefab, multipart or prior capacity details. Homepage copy and all non-STATUS pins are untouched. Only the reviewed STATUS pins for the unchanged homepage copy and the revised STATUS documents were advanced. The five English-fallback long-form locales still do not publish a localized STATUS page.
