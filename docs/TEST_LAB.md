# TeamForge Test Lab

Test Lab is a **thin scenario runner over TeamForge's existing validators and tests**. It does not replace the Server, Project Peer, Launcher, Unity, chaos, release, or physical field test implementations.

Its purpose is to answer a practical question:

> I changed something — what named validation scenario can I run, and which parts still require another environment or manual evidence?

The canonical scenario definitions live in [`../test-lab.json`](../test-lab.json). The runner lives in [`../scripts/test-lab.mjs`](../scripts/test-lab.mjs).

## Design rules

Test Lab follows a few deliberate rules:

- Existing tests remain the source of actual assertions; Test Lab orchestrates them rather than rewriting them.
- Scenarios have stable names such as `source`, `core`, `launcher`, and `all-local`.
- No automatic retry hides a flaky failure.
- Successful command logs are discarded by default; failed-step logs are retained as bounded evidence.
- `--keep-logs` can retain successful command logs during focused debugging.
- Command steps have a 60-minute safety deadline by default; a scenario can set `timeoutMs` (positive integer up to 3,600,000) for a shorter deadline. A timed-out step fails, retains its bounded log and prevents subsequent steps from running. The runner attempts process-tree termination (POSIX process group / Windows parent-process snapshot with taskkill fallback, each Windows cleanup helper bounded to 8 seconds) and closes lingering output streams after a 2-second POSIX or 10-second Windows cleanup grace; this is not a guarantee against detached descendants. Set shorter deadlines only for commands with known expected durations.
- If a running command is interrupted, the runner records `interruptedSignal`, reports that step as `failed` and leaves later steps `not-run`. On POSIX SIGINT/SIGTERM/SIGHUP, it attempts to terminate its owned process group before producing the summary; on Windows SIGINT/SIGTERM, it attempts a bounded process-tree cleanup, but cannot guarantee removal of detached processes or an externally terminated runner.
- External or manual lanes are never converted into a fake PASS.
- Unity, exact Release, and physical field evidence keep their real environment boundaries.
- A scenario result applies only to the exact commands/evidence that ran.

## Commands

List scenarios:

```powershell
npm run testlab -- list
```

See what a scenario would require without running it:

```powershell
npm run testlab -- plan all-local
npm run testlab -- plan unity
npm run testlab -- plan field
```

Run a local scenario:

```powershell
npm run testlab -- run source
npm run testlab -- run core
npm run testlab -- run launcher
npm run testlab -- run all-local
```

### Batch validation

Pass several scenario names to `plan`, `doctor`, or `run`:

```powershell
npm run testlab -- plan all-local source core launcher
npm run testlab -- doctor source core --json
npm run testlab -- run source core --keep-logs
npm run testlab -- run source field-two-pc-selftest --keep-going
```

Batch `doctor` shows which scenarios are ready on this machine and which have blockers, unverified prerequisites, or unrun external/manual evidence. It checks shared prerequisites once. `--json` includes the individual results in `scenarioReadiness` alongside the existing `scenarios` names. The aggregate status and exit code still describe the whole selection. Doctor never runs or silently drops a scenario.

Use `plan` before selecting lanes for the current machine. The first example plans **10 unique commands instead of 20 separate command launches**. This is not a claim about wall-clock time; the Launcher lane still needs its declared environment. Batch execution runs each shared declared step once and preserves the required order of each scenario. Equal-looking commands declared separately are not treated as the same check. Conflicting scenario orders fail before any command starts.

By default, commands stop on the first failure. With `--keep-going` and at least two distinct scenarios, an ordinary nonzero exit only skips later steps that depend on the failure. Independent checks continue in order, but the batch still exits with status 1. A timeout, interruption or abnormal process exit still stops the whole batch. One `summary.json` records the actual result of each command, the scenarios it served, and a status for each requested scenario. An unrun dependency is not a pass. External/manual work remains incomplete. A batch containing a physical-field scenario can be planned or checked with `doctor`, but cannot be run as a batch; use its dedicated field procedure on the correct machines.

The `core` scenario requires each Node suite to report at least one executed test. An empty discovery or a suite containing only skipped/TODO tests fails that step even if the Node runner would otherwise exit successfully.

Each `run` summary records a `source` receipt: Git commit, tree, and clean/dirty observations before and after execution. A normal Git checkout or linked worktree can report evidence; source exports or separately redirected Git directories without a linked worktree back-reference report unavailable. Only `same-clean-checkout` reports matching clean endpoints; a changed, dirty, or unavailable checkout does not pin the evidence to a Git tree. The receipt does not change test results or exit status. These observations are not an attestation: cleanliness is as reported by Git (for example, its sparse checkout or assume-unchanged settings); ignored files and dependencies are not measured, and a change made and reverted during the run can go unnoticed.

For more than one PR, use an isolated checkout of the intended combined tree. Pin the base and each PR head before combining, check for conflicts, and record the tested tree together with the summary. Use the combined list of touched paths with `scripts/classify-change.mjs --stdin` to help select scenarios (one path per line); the classifier does not execute them. A batch pass describes that combined tree, not any individual PR head, required GitHub checks, a packaged build, or field acceptance.

Keep logs even for successful command steps:

```powershell
npm run testlab -- run launcher --keep-logs
```

A step-log write failure stops the batch without marking the step passed. If the summary can still be written, it records the log error without claiming a complete log.

The verified Node runner rejects a discovered test file that exits successfully without producing its own test summary, even when other files ran and passed. Shared helper modules are not tests; explicitly skipped cases still report their separate status.

Validate the Test Lab configuration itself:

```powershell
npm run testlab:validate
```

Run the Test Lab runner and environment regression tests with `npm run test:testlab`. The same suite is included in `npm test`, the `source` scenario and CI; configuration validation alone does not execute it.

Check the environment before starting a scenario:

```powershell
npm run testlab -- doctor core
npm run testlab -- doctor unity --json
npm run testlab -- doctor unity --unity-root "D:/Unity/Hub/Editor"
npm run testlab -- doctor unity --editor "/opt/Unity/Hub/Editor/6000.3.21f1/Editor/Unity"
```

`doctor` checks the running Node version against `release-contract.json`, command availability, declared scenario prerequisites, pinned `ws` installation for core tests, and whether .NET selects a compatible SDK from the checkout (including its global.json rules) where applicable. Requirements are inherited from included scenarios. It discovers Editor candidates in standard Unity Hub locations or supplied `--unity-root` directories. `--editor` overrides `UNITY_EDITOR`; an invalid or different explicit selection cannot fall back to another baseline candidate. Custom Hub locations require `--unity-root` or an explicit Editor path.

This is **environment preflight**, not test evidence. `READY` (exit 0) describes the checked prerequisites only. `BLOCKED` or `INCOMPLETE` exits 2; invalid commands/configuration exit 1. Unity folder names remain unverified version hints, and Unity license/compilation/EditMode tests remain **NOT RUN** even when an executable is discovered. External/manual and physical field lanes stay incomplete. Field preflight finds local Git/SSH but leaves `TEAMFORGE_FIELD_*` configuration (including `TEAMFORGE_FIELD_UNITY_EDITOR`), trusted remote access and physical topology to the owning field runner. Discovery never launches Editors, creates Projects, starts servers or retries tests. It neither installs missing tools nor validates field credentials, dependency integrity, exact Release artifacts or physical PCs. Other discovered Unity versions do not expand the supported version range.

`--json` returns a structured report with `testsExecuted: false`, individual prerequisite statuses and the remaining external lanes. Doctor writes no test-result artifacts. Reports include local executable paths; review them before sharing.

## Configured render-pipeline primitive check

Run this EditMode check in batch mode on a **disposable copy** of a Project that already uses the render pipeline you want to check. Use the exact TeamForge package revision under review and opt it into UPM tests (`"testables": ["com.eunsung.teamforge"]`, retaining any existing entries). Do not change the pipeline, pipeline asset, or a user's working Scene to make this check pass.

```text
<Unity> -batchmode -runTests -testPlatform EditMode -projectPath <disposable-copy> -teamforgeConfiguredPipelineVerification -testFilter EunSung.TeamForge.Tests.TeamForgeConfiguredPrimitivePipelineTests -testResults <pipeline-results.xml>
```

Run stock Built-in, configured URP, and configured HDRP as separate Projects with separate result files. Record the Editor version, package revision, and active pipeline. In each NUnit XML, require **Runnable / Passed** for the row naming that actual pipeline. The other pipeline rows intentionally skip. An exit code of zero, a skipped row, or the default Built-in CI Project is not evidence for URP or HDRP.

The test compares Cube, Sphere, Capsule and Cylinder made through the Editor factory used by Unity's menu with TeamForge's reconstruction in the disposable Project's active Scene. The test destroys its objects and does not save or replace the Scene; the factory can still dirty it or affect Undo. It compares their default mesh, material and rendering-layer mask, and checks that reconstruction adds no Collider, leaving creation to the separate catalog. This does not click the menu, verify rendered pixels, synchronize a Scene over a connection, or replace the coordinated two-PC field check.

## In-Unity two-PC Test Lab (no SSH / Node developer setup)

The **same TeamForge pre-release Unity package** now contains a two-PC connection smoke panel under **Window → TeamForge → Test Lab**, alongside the original same-PC A/B/C clone lab. It is **not a separate downloadable Test Lab edition**.

The single-PC clone lab creates fresh `TF-B-<batch>`, `TF-C-<batch>` (and optional `TF-D-<batch>`) folders on every run. Earlier labs, their edits, and existing `TF-B/C/D` folders are preserved. Clone destinations must be direct directory paths without symbolic links or reparse points. Launcher source aliases remain usable; their physical source directory is checked to reject destinations inside that Project. Use **Cancel** in the copy progress dialog to stop between files (or stop the running Windows copy); package verification after copying is a separate step. A cancelled or failed copy keeps partial folders accessible through **Show Last Lab Folder** and does not launch clone Editors; remove unwanted labs manually after closing their Editors. These local path checks do not protect against another process changing filesystem links during a copy.

For a source checkout that references TeamForge outside the Project through a local `file:` dependency, the clone lab checks the loaded package identity and copies a hash-verified snapshot into each clone's `Packages/com.eunsung.teamforge`. If the loaded TeamForge package is already embedded there while the manifest retains an old external reference, it instead verifies the project-copied package's complete effective inventory and hashes without replacing or repairing its files. It changes only that clone manifest's dependency value to `file:com.eunsung.teamforge`; other manifest bytes and the entire existing lock remain unchanged. Unity UPM owns subsequent local-package resolution and lock updates. Other external local packages require manual embedding **and a project-local manifest reference** first; nested local-package dependencies remain unsupported and produce an actionable refusal. Source package files, earlier clones and source manifest/lock are preserved; `.git` directories and worktree pointer files are omitted from new copies. Snapshot checks use bounded reads and reject static links and special files. Source/standalone fixture checks do not establish that a new Editor has resolved or opened the clone.

1. Open the **same saved Host Project/Scene** (or a verified host copy/sync) with the same TeamForge package on both Unity Editors; back up important work first. The Guest must preserve Project UUID and Scene baseline rather than editing IDs to bypass them.
2. PC A: click **Host: Start**, follow existing authenticated LAN, Windows Firewall, and explicit Publish Review prompts, and wait for Host Ready. Click **Copy TF1**, share that with PC B, then **Copy access code** and share it separately in a trusted channel. The session invite intentionally **does not include a password**.
3. PC B: if the Guest is already connected to the intended Host, click **Run checks** without entering either code again. Otherwise, paste the TF1 session code and separate Host access code into the Test Lab Guest fields and click **Guest: Join & check**. If a different manual access code is already saved, the current source offers **Use for this join** or **Cancel**. The supplied code is scoped to that Host, Project and session; the saved code is not overwritten. To switch sessions, disconnect first and use the new Host's codes. A Project or Scene mismatch stops the join; use the existing TeamForge Home/Project Bootstrap verified copy/sync rather than bypassing validation.
4. PC A: click **Run checks** as well. Both Editors report a live check result. Each check sends its own Ping after connecting and waits for that request's Pong on the same connection; an earlier RTT measurement or another Ping's response cannot satisfy it. A check waits at most 90 seconds for connection, negotiated Presence/Transform/Hierarchy capabilities, this fresh server response, authoritative Hierarchy snapshot, and another TeamForge Presence member. A changed connection fails the attempt; start the check again after reconnecting. A displayed PASS expires when the local connection changes or none of the remote connections observed at PASS remain in Presence. A new or reconnected Editor does not inherit that result. Click **Run checks** again to check the current group.

This smoke flow uses the packaged TeamForge Coordinator/Seed and existing Join Code/Host Flow mechanisms. A **smoke PASS** reports only the named observations. It does not prove the peers are physically distinct (two local Editors can also match Presence), mutate or compare Transform/Lock state, perform Launcher install/Project Transfer, inject faults, or close the exact release two-PC field gate. The separate CLI `field-two-pc-automated` suite remains a **developer diagnostic**, not a required install for this Editor smoke flow.

No Test Lab secrets are persisted in the Guest password field by this window; connection credentials are passed to the existing transient Guest settings path. Share the access code separately, and review any logs before sending them to others.

## WP6 read-only Component recovery preview (source-only experiment)

A separate developer panel at **Window → TeamForge → Test Lab: WP6 Recovery Preview**
provides an optional, metadata-only client for the still-experimental
Component recovery request. It is **off by default**, ephemeral (not saved
to Project/User settings), and cannot be activated on an existing connection:
disconnect, explicitly select the opt-in, then reconnect to a source Server
created with `enableComponentRecoveryPreview: true`. The public Host/Launcher
does not enable this server flag.

If the Hello response confirms negotiation, the panel can send a
`component_recovery_preview_request` for the **saved active Scene GUID**.
Before that *real* Editor WebSocket request is enqueued, its Test Lab
source gate requires a **clean loaded active Scene**, a bounded regular
`.unity` file (<=16 MiB), nonredirected parent directories and .meta,
exact on-disk .meta GUID, and matching Unity Editor SerializedProperties
against **all supported BoxCollider/SphereCollider documents** in the
saved Scene. A partial, stale, dirty, redirected, Prefab-derived or
tampered Scene is refused locally: no request ID, pending request or
network data is created. This check is local, and the server is not sent
any Collider values or file hash through the existing six-field request.

It shows the request/refusal/metadata result; it **does not parse or apply
remote Component property values, perform Undo, render missing Mesh data,
seed authoritative Scene state, or synchronize Inspector changes**. No
server-owned live Component seed exists, so ordinary requests will fail
closed as `component_transaction_unseeded` after the Scene Hierarchy
baseline is present. An unseeded Scene is separately refused. Matching
revision/SHA-256 metadata is cached for the current connection only and
cannot be used as Unity authority. The cache is only reused when the
actual local saved Scene AND metadata SHA-256 still match the
previously verified local files, not when the GUID alone matches.
The request now also requires an active Project Transfer registry
snapshot with the **same Project UUID, Baseline revision, Manifest/
Descriptor hash and supported protocol versions** as the local
TeamForge Project descriptor. The local metadata pin retains the
current connection ID, Project/Session ID, Owner/Publisher identity
and Baseline signature string while the request is in flight.
A correlated reply is cached **only after** the loaded Editor's
complete saved Collider witness, both saved file hashes and that
exact Project pin are rechecked. If the Scene becomes dirty,
the saved bytes change, the Project Baseline rotates, the connection
is replaced or the descriptor changes during the request, the
reply is discarded as `STALE` without disconnecting healthy
Presence/Transform collaboration, touching Unity objects or
updating the Server preview cache. No automatic retries occur.

These tests compare the *registered Project metadata*, NOT the
cryptographic validity of a Server/Publisher signature at the
Unity Editor or the inclusion of this Scene in the signed Manifest.
The server now independently enforces a CURRENT Owner/Publisher
Ed25519-signed Project Baseline and the exact registered Project
Coordinator + realtime Session connection for this optional request.
A raw WebSocket client cannot simply spoof the Editor's project
membership: unpublished/tampered Baselines or unregistered Project
members are refused without ending the healthy realtime session.
A valid signed Baseline does not by itself prove a particular Scene
file belongs to the signed Manifest through this route.

The additional **Run installed Project Peer locally and
compare (read only)** button removes manual JSON copying.
It uses the existing pinned TeamForge runtime resolver to
run the fixed Project Peer Active Scene verification CLI
in a bounded, non-shell child process, without auth/Owner
secret environment variables. The returned report is
compared directly to a fresh loaded saved Collider witness
and current Project/Session metadata, without upload.
Positive LOCAL RUNTIME SOURCE MATCH is a point-in-time
local diagnostic, NOT signed Server provenance or remote
Inspector application. Older runtime packages lacking
this CLI or missing signed Active storage are refused
safely, not silently replaced or downloaded.

For a manual, independent local-source comparison run the Project Peer
wp6-scene-source read-only CLI against a previously approved Active
Project. Paste the JSON report into the WP6 Test Lab's Project Peer
Active Scene field and click Compare. The Editor compares the current
connected Project metadata, clean saved Scene path, exact .unity/.meta
hashes, and loaded Collider observations, then rechecks Scene and
Project state before displaying LOCAL REFERENCE MATCH. A modified
report resets the displayed result. This pasted JSON is NOT
authenticated as Project Peer output; matching only means local
metadata consistency, NEVER a Server source proof or Inspector ACK.
No WebSocket request is sent and no report is persisted.

An additional **Server-side protocol foundation** for future
authenticated Project Peer source evidence is available to
explicitly opted-in WP6 WebSocket clients: issue one ephemeral
`component_source_challenge_request` against an exact saved Scene
GUID and then echo that nonce once as
`component_source_challenge_echo`. The signed Project/Publisher
Baseline, exact Editor connection, Session and Scene are pinned
for 15 seconds. Replay, expiration, different connection or
Baseline rotation refuses the echo without changing normal
Presence/Transform state. **The Test Lab now exposes a manual Request + echo one-time
Server Scene challenge (read only) button. It verifies the
current connected signed Project metadata and loaded saved
Collider witness before the request, after the nonce and
after the Server echo result. If changed, it refuses locally.
A valid response only proves a same-socket nonce round-trip,
NOT an authenticated Project Peer source or Inspector apply.
Expired, correlated replies are ignored without hurting
normal Presence/Transform. Unsolicited malformed replies
retain protocol safety handling. There is still NO
authenticated Project Peer file proof to the Server.
** Echoing proves only nonce freshness on the
same authenticated socket, NOT signed Scene inclusion,
loaded Collider values, Undo or Inspector application.

The source gate still does **not** authenticate the Editor's
observations to the server or create a post-apply ACK.

This source-only development tool and its Unity protocol/EditMode tests
do **not** count as a passed packaged Windows two-PC field test. The existing
full field test still needs a separate exact release candidate after
trusted Component seeding and reconciliation are implemented.

## Scenario map

| Scenario | Purpose | Important prerequisite / boundary |
| --- | --- | --- |
| `source` | Test Lab regressions + repository workflow/docs/engineering/public-source contracts | No Unity or packaged release required |
| `core` | Server + Project Peer automated tests | Locked npm dependencies installed |
| `launcher` | Runtime loader + Launcher Core + diagnostics privacy contract | .NET 10 SDK for C# tests |
| `launcher-ui` | Native WPF input and MainWindow credential-cleanup tests | Windows x64 + .NET 10 SDK; source UI evidence, separate from exact ZIP/physical testing |
| `all-local` | `source` + `core` + `launcher` | Prepared source checkout; still not Unity/field evidence |
| `realtime-transport-recovery` | Abrupt socket loss and TCP blackhole followed by authoritative Node peer rejoin | Own loopback Server/proxy/peers; no NIC/firewall changes; not Unity automatic reconnect or physical Wi-Fi evidence |
| `authority-chaos` | Multi-seed authority/recovery stress | CI workflow owns server lifecycle/evidence today |
| `unity` | Unity EditMode + real-server E2E | Supported Unity/CI license environment |
| `release` | Staged candidate validation + exact published artifact lane | Fully staged candidate and Windows/exact-artifact environment as applicable |
| `field-two-pc-selftest` | Field runner source regression | Automated configuration, fixture and IPC safety (not physical field evidence) |
| `field-two-pc` | Two real Windows PCs: authenticated Project Peer LAN transfer | Host controls Guest over trusted SSH; physical source-level payload, SHA-256 and resume; not Unity/packaged release |
| `field-realtime-selftest` | Cross-platform harness source regressions | No physical PC or Unity execution required |
| `field-realtime-two-pc` | Unity Editor Host on PC A versus Node Peer on PC B | Real LAN authority/Transform/Lock/Hierarchy contention using existing E2E tests; **not** two Unity Editors or packaged Launcher |
| `field-two-pc-automated` | Combined physical LAN batch | Runs the two narrower source-level physical lanes sequentially; full packaged two-Unity-Editor `field` gate remains separate |
| `field` | Physical multi-PC Windows validation | Full packaged Host/Guest + Unity field lane still requires exact evidence |

For two-PC source-level LAN automation (including the Unity Editor vs physical Node Peer extension), setup prerequisites and strict PASS semantics, see [FIELD_TWO_PC_AUTOMATION.md](FIELD_TWO_PC_AUTOMATION.md). The existing `field` manual gate remains deliberately distinct from this narrower automated lane.

For a remotely managed or headless Guest, first exercise scoped transport failure without cutting its management connection:

```powershell
npm run install:all
npm run testlab -- doctor realtime-transport-recovery
npm run testlab -- run realtime-transport-recovery --keep-logs
```

The server-owned `realtime-transport-recovery.test.mjs` fixture creates an authenticated disposable Server and TCP forwarder on OS-assigned loopback ports. It drops or blackholes only its own Guest connection while an unaffected observer keeps the Session alive. It verifies connection-loss lock cleanup before rejoin, fresh authoritative state, replay of an applied but unacknowledged operation without an extra revision, conflicting replay refusal and continued supported mutations. The fixture owns bounded waits and closes its sockets/listeners; no existing Server, NIC, firewall or remote-access setting is changed. Normal Server tests also run these cases. Test Lab retains the ordinary structured command result and optional bounded logs. PASS is automated **Node transport fault evidence**, not Unity automatic retry, disconnected UI, actual Wi-Fi interruption, physical two-PC recovery or packaged Release evidence; those parts of [#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457) remain separate.

The [Unity CI workflow](../.github/workflows/unity-tests.yml) runs the same Realtime Authority and Lock Contention E2E flows against the recorded `6000.3.21f1` baseline, the `6000.3.28f1` LTS patch and the `6000.6.8f1` Update release under TeamForge's experimental compatibility policy. Refresh the two additional selections in place to keep three versions and six matrix cells. Each matrix job uses an isolated checkout; each flow runs one Editor at a time, keeping the workflow's existing maximum of two concurrent Editors. Baseline check/artifact names are preserved, and each additional Editor has separate names and evidence. A failing matrix cell does not automatically retry or cancel its sibling. A configured matrix is not execution evidence: inspect each exact-commit result and actual Editor version. The [compatibility policy](compatibility.md#unity-compatibility) keeps 6000.6 source admission experimental; this does not change the recorded release Editor, supported minimum, packaged candidate or physical field readiness.

Only baseline Authority CI is configured to export one fresh Test Lab clone and open it in a **second, sequential Editor** after the original Editor finishes and the E2E shutdown step runs. The owning `TeamForgeCloneEditorProbeTests` fixture uses the existing copier and verified package snapshot, without a clone bootstrap or Editor launch command. Host checks bind source/package/manifest/initial lock hashes and fresh NUnit XML to a unique run/attempt receipt. The pinned baseline Editor may initialize its three observed Linux SDK dependencies at version 1.1.0; a canonical manifest fingerprint still requires every original field to remain unchanged. The exporter checks source bytes before/after copying, and subsequent stages require that exact initialized source manifest. The separate Editor must execute exactly its intended probe and report an actual embedded `PackageInfo` rooted inside that clone. UPM may update its own TeamForge lock record; unrelated lock entries and source files must remain unchanged. The clone runs after the source Editor has closed. Concurrent Editors, physical PCs and packaged releases still require separate verification. Missing or skipped selected tests, zero-test runs and wrong-test evidence never count as PASS; intentional ignores elsewhere in the source suite do not replace either required test. A license/import failure does not establish that the probe ran. There is no automatic retry or guarantee that a failed license return releases a seat.

After the embedded package check, the baseline clone also exercises an explicit
version change. The signed Collider fixture first completes its usual restart
and recovery in A. A new rename is saved and disconnected before the next
poll. The original scene and A’s recovery record remain in the disposable
source project. B imports the same signed seed ID into the actual clone path
under a second signed manifest and a new durable authority. A Node participant
checks one B rename and a fresh snapshot. The relay counts submitted edits
through disconnect, including attempts rejected by the Coordinator. The clone
then checks A’s recovery file again.

After the clone passes, the baseline job starts a fresh Editor on the original
project. Before starting a peer, it opens the saved Scene offline and verifies
the local name, GlobalObjectId and review entry in `return-a-offline.json`.
The recovery test reconnects to A’s original database, checks the shared name,
restores it, locks the target and resubmits the reviewed name. The peer rejects
any submission before review and requires exactly one acknowledged rename.
Compare `return-a-result.json` with the Editor’s operation ID and
`version-b-after-return.json` with the earlier B revision and hierarchy.
The return requires its own NUnit XML. After the acknowledged return, the
same Editor saves a second A rename on the same object. The first explicit
review stops at the relay before the Coordinator receives the command. The
unchanged A snapshot must keep the draft for review. On the next review,
the relay withholds only the matching rename receipt while the independent
participant observes the commit. Both attempts reopen A’s original database
and hold the new hierarchy snapshot until Unity verifies the recovery record
on disk and in memory. Only the matching new name clears the draft. Compare
`return-a-uncommitted-result.json` and `return-a-lost-result.json` for the
operation, request, revision and reconnect write counts. B is checked after
both attempts. The signed fixture uses a fresh Coordinator and a reconnect
in the same returning Editor. A second Editor process restart after receipt
loss, Launcher handover, live migration and two physical PCs remain separate
checks.

The host boundary regressions run before any Editor in that cell. On Linux with Bash and Python 3, run them separately with `python3 -m unittest discover -s scripts -p test_unity_clone_probe.py`; they use synthetic XML and temporary files, not Unity. CI retains logs, XML and bounded receipts under nonce-specific evidence paths, uploads them, then removes only that run's owned clone using a path-checked privileged cleanup command because container output can be root-owned. It does not upload the complete clone or remove earlier labs. Static path checks do not guarantee protection against another process changing filesystem links during execution.

Both Unity flows prepare disk space before pulling the Editor image. `scripts/prepare-unity-runner.sh` runs only on disposable GitHub-hosted Linux runners. It preserves all SDKs if Docker already has at least 80 GiB free; otherwise, it removes only the fixed allowlist of unused host SDKs (.NET, Android, Haskell, Swift, PowerShell, CodeQL and Azure CLI). On either path it still requires at least 30 GiB free on Docker storage before starting the Editor. Node, system Python, the workspace, Docker data and the rest of the toolcache are preserved. It refuses local or self-hosted execution. Docker capacity is printed before and after cleanup, including when insufficient capacity blocks the job before Editor execution; this threshold is a prerequisite check, not a guarantee of successful image extraction. Host tests mock every cleanup command and never remove installed SDKs.

## Result and evidence behavior

Each `run` creates a directory under:

```text
test-results/test-lab/<timestamp>-<scenario>-<unique-suffix>/
```

The suffix is allocated atomically so simultaneous runs (including runs started within the same second) retain separate evidence. Each run writes its own `summary.json`.

A command step that fails retains a bounded log for investigation. A command step that passes removes its log unless `--keep-logs` was requested. This keeps the common success path lightweight while preserving failure evidence.

Individual step logs are capped so a runaway process does not silently create an unbounded diagnostic artifact.

**Test Lab logs are not privacy-redacted support bundles.** They contain whatever stdout/stderr the underlying developer command emitted, are kept only as local ignored test output by default, and must be reviewed before sharing. Do not run tests with real credentials in their output or assume the runner can sanitize arbitrary child-process text. The Launcher **Save support bundle** feature has a separate default-redaction contract and should not be confused with Test Lab logs.

The scenario status is one of:

- `passed` — every required Test Lab command step completed successfully and no external/manual step remained;
- `failed` — at least one command step failed;
- `incomplete` — the local commands may have succeeded, but an external/manual evidence lane is still required.

`incomplete` deliberately uses a non-zero exit status. This prevents a script from treating “Unity/field evidence was not run” as success.

## Suggested one-batch physical validation for the next exact Windows candidate

This is a **preparation/order guide**, not current release readiness or a claim that the listed feature exists in the last published ZIP. The canonical blockers and release identity belong to [STATUS.md](STATUS.md); each GitHub Issue owns its detailed repro. It is reasonable to defer all hands-on work until one **new, immutable, exact-validated candidate** is selected. Do not treat r8 physical observations or green source CI as results for that future artifact.

**Before touching either PC:** record the exact candidate tag/commit, ZIP filename and SHA-256, Unity Editor version, Launcher/Runtime identity, Windows versions and test network topology in a *private/local* field log. Use disposable backed-up Projects and a clean Launcher extraction. Keep real access codes, invitation contents, private machine paths, addresses and unredacted diagnostics out of public issues. Verify the packaged Unity source/Launcher are from that **same candidate**; a mixed-source experiment needs a separate evidence label. Run the ordinary `source`, `core`, `launcher`, `unity` and exact `release` gates where supported **before** the physical batch, not as replacements for it.

From a checkout that records the intended **published** candidate, generate the
private worksheet with `npm run --silent testlab -- field-sheet "path to candidate.zip"`.
The local SHA-256 must match that checkout's `builds/published-candidate.json`.
All steps start at **NOT RUN**. The command does not extract or run the package,
check the newest remote release, or replace the field observations below.
Redirect its output to a local Markdown file if you want to keep a copy.
The worksheet reviewer accepts UTF-8 and BOM-marked UTF-16, including output redirected by Windows PowerShell.
After the batch, run `npm run --silent testlab -- field-review "private worksheet.md"`
to check the candidate identity, flag incomplete setup and observations, and see
the reported outcome of each step without printing private notes. Keep the generated
headings, prompts and footer intact. Edit the `Status:` and observation fields in place;
put what you observed in the corresponding field; repeating only the outcome
(e.g. `PASS`) does not fill it in. Exit 0 means all
rows are marked PASS and filled in, 2 means incomplete or unsuccessful, and 1
means invalid input. This is a completeness check, not proof that any test ran or passed.

<!-- testlab:field-worksheet:start -->

| Order | Hands-on scenario | Required observation / failure proof |
| --- | --- | --- |
| 0. Clean Windows Launcher boot | On a supported Windows x64 VM or PC with no separately installed Node.js/npm/.NET runtime or SDK, launch the official extracted Guest Launcher as a standard user from a writable path with spaces and Unicode. Close it, move the entire extracted folder, and launch again | Record whether the normal GUI actually opens both times without installing prerequisites or elevating for setup. A CLI runtime self-test is not this result, and GUI launch alone does not prove Guest bootstrap or Unity |
| 1. Host onboarding | First-run authentication generation, existing-code preservation, mask/reveal/copy/rotation while stopped; correct Host-vs-Guest field; auto route vs manually selected adapter; incomplete IPv4 refusal | Host must not silently change a working secret or infer a missing IP. Record the *error code and stage*, never the secret |
| 2. Host network/security | Authenticated LAN with Private/LocalSubnet firewall rule inspection, expected Coordinator listener and actual Seed port; verify a Public profile is not silently opened | Record allowed/refused connection **from the intended Guest**, not just a Host self-test. Never weaken firewall/auth merely to obtain PASS |
| 3. Fresh Guest bootstrap | Same-version signed Invite preview, Publisher/Project trust confirmation, empty managed root, direct chunk receive/hash/activation, short/long-path handling, Unity launch and realtime join | Verify the published Baseline, verified Active revision and Editor collaboration; a Host Ready label alone is insufficient |
| 4. Retry and recovery | Interrupted transfer and resumable download, same-invite credential retry, changed-invite code clearing, Host Stop/Start, Seed port collision/fallback, process-loss Project identity fence, Existing-Active verified relaunch | Confirm the previous verified Active survives failures and only TeamForge-owned resources are cleaned up |
| 5. Realtime collaboration | Two Editors present, selection/camera, Transform and locks under contention, same-Scene supported Hierarchy actions, late join, reconnect and foreign-lock notification | Compare observed authority/revision, ownership, saved Scene state and recovery; do not assume Component/Inspector/Prefab sync exists |
| 6. Negative boundary & cleanup | Malformed address, mismatched project/invite, absent Seed after apparent Ready, Guest unreachable due to routing/profile, second stop/start and final firewall cleanup | Capture sanitized stable failure codes and whether retries truly recover without bypassing identity/trust/hash checks |

<!-- testlab:field-worksheet:end -->

**Keep Editor options and Host options separate.** For the immutable r11 candidate, before connecting either disposable Editor, enable Collider properties → shared add/remove → shared Cube/Sphere in that order. Those toggles do not configure the Coordinator started by the Host Editor. Use the [r11 Coordinator options](https://github.com/Eun-si123/teamforge-unity-collab/blob/v0.5.1-prealpha-wp5.1-r11/server/README.md#m1-collider-collaboration-explicit-source-operation) in the process environment used to launch the Host Editor only, with the absolute approved managed Project store. For the M4 restart subtest, [configure the local SQLite path and managed root](https://github.com/Eun-si123/teamforge-unity-collab/blob/v0.5.1-prealpha-wp5.1-r11/server/README.md#m4-coordinator-restart-recovery), then restart the owned Coordinator against the same database. Verify the same signed Session restores confirmed edits under a new authority epoch, not old locks. Do not set machine-wide defaults or share the database between Coordinators. These r11 requirements do not define defaults for later source or packages.

**Primitive evidence is candidate-specific.** Use the [exact candidate's documented M3 scope](STATUS.md) to choose the creation command. The r11 ZIP includes the opt-in TeamForge shared Cube/Sphere command; ordinary Unity-menu Cube/Sphere auto-sharing arrived after r11 in [#601](https://github.com/Eun-si123/teamforge-unity-collab/pull/601). Run and record these paths separately rather than substituting one for the other. On the receiving Editor, inspect the actual MeshFilter, MeshRenderer and matching Box/SphereCollider, not just the object name or Transform. Unsupported Prefab or custom Component behavior is a separate boundary. A Test Lab connection smoke PASS does not validate any primitive creation path.

### Representative product journeys

Use these to choose evidence across the existing field rows, not as new worksheet rows, a separate test harness or release claims. Test the intended supported journey on the **same immutable candidate** (including matching runtime/package), with ordinary Editor and Launcher actions.

| Workload | Normal successful result to observe |
| --- | --- |
| Small or indie project | Fresh Host and Guest join, verified project import, create/edit/move multiple objects using native tools, save/reopen, reconnect and continue collaboration without manual project repair. |
| Medium project | Representative existing assets, references, Prefabs, multiple Scenes and concurrent edits; normal multi-selection, Undo/Redo and deselection; Project refresh/rejoin preserves accepted and local dirty changes. |
| Large project | Representative asset/metadata volume and object count; verified first join and subsequent change transfer, sustained edit and release bursts, reconnect and resume stay responsive, without silent loss or forced disconnection during supported operations. |

Record fixture scale (bytes/files, objects/Scenes, peers and edit burst), expected workflow budget, observed join/import/propagation/recovery time and CPU/RAM/disk/network constraints as relevant. Use realistic disposable fixtures, not token-sized samples relabeled as large projects. For material limits, test immediately below, at and above the effective cross-layer boundary, including completion/release, and record whether over-limit behavior is safe, recoverable and understandable. A successful refusal is a negative test, not evidence that the ordinary task works. Supported scope is measured, not unlimited.

Include ordinary external source edits as part of the claimed workflow: use existing Git tools against a disposable branch, save scripts/assets from outside the Editor as an AI-assisted developer would, and verify .meta/GUID references, import/compile and domain reload, local dirty-work preservation and consistent reconnect. Distinguish supported Git coexistence from live synchronization, signed Project refresh, local-only work and explicit conflicts; do not replace Git or conceal uncommitted edits.

For a remote-collaboration readiness claim, the successful journey must be observed by **two physical PCs with independent Unity Editors across separate networks**, using only authorized connectivity; same-machine Editors, LAN-only results and a Node peer are useful narrower evidence. Preserve earlier exact-scoped results, state which journey and scale remain unverified, and use the existing field log and STATUS for readiness. If a second PC or remote network is unavailable, record NOT RUN instead of substituting a smoke test. The readiness claim does not depend on any particular participant.

### Reuse the same lab session for open acceptance checks

These are observations to attach to existing worksheet rows, **not additional
rows or completed evidence**. Follow each flow only if the exact candidate
contains it. Use test-only credentials, disposable Scenes and harmless files.

- **Rows 2–3 / Host self-connection and Guest reachability ([#223](https://github.com/Eun-si123/teamforge-unity-collab/issues/223)):**
  Use this check only if the candidate contains the Host local-route fix from
  [#630](https://github.com/Eun-si123/teamforge-unity-collab/pull/630). The published
  r11 source predates that fix. After starting collaboration, record whether
  the Host Editor itself connects and can run
  Test Lab checks; a Launcher or bridge Ready label is not a connection result.
  Separately record whether the other PC can join using the unchanged
  Guest-advertised route. If the Guest cannot join, record that outcome and its
  sanitized error code without treating the Host result as a Guest pass.
  Use the existing test network and firewall rules; if a distinct Guest route
  cannot be exercised safely, record that route as **NOT RUN**.
- **Row 3 / Guest join ([#302](https://github.com/Eun-si123/teamforge-unity-collab/issues/302)):**
  On the disconnected Guest, preserve a different test-only saved manual code.
  Cancel the one-join prompt first and confirm no join. Then explicitly choose
  **Use for this join**, confirm that the intended session connects and the saved
  manual code was not replaced. Once connected, run checks without another join.
  Record those observations separately from the actual edits and transfers.
- **Row 4 / Launcher retry ([#225](https://github.com/Eun-si123/teamforge-unity-collab/issues/225)):**
  With the same verified invite and the session-only retry option enabled, check
  a cancellation or temporary connection failure, then retry without entering
  the test code again. Change the invite identity, opt out or close the window
  and check that a stale code is not reused. Do not include test secrets in
  evidence, local worksheets or exported diagnostics.
- **Row 5 / native handles ([#79](https://github.com/Eun-si123/teamforge-unity-collab/issues/79)):**
  While one Editor holds the shared object's lock, try ordinary move gestures
  and rapid reselection on the other. Check the view-only/owner cue, whether
  navigation and selection still work, and whether the actual shared value stays
  unchanged. After release, verify the other Editor can move the object. Record
  native handles separately from any already-installed custom tool, Play/reload
  or Undo checks; leave untried combinations **NOT RUN**.
- **Row 6 / diagnostics save ([#711](https://github.com/Eun-si123/teamforge-unity-collab/issues/711)):**
  In the actual Windows Launcher dialog, choose an existing disposable archive
  and confirm its bytes stay unchanged without misleading overwrite guidance.
  Retry with a new name. Record permission refusal and a collision after dialog
  selection separately if safely exercised; do not edit permissions or create
  that race on a working Project. Keep any exported archive private.

For **each row and each retry**, mark `PASS`, `FAIL`, `BLOCKED`, or `NOT RUN`; attach exact candidate identity, steps, expected/actual result, timestamps and sanitized diagnostics/screenshots. A blocked earlier stage leaves dependent later stages **NOT RUN**, not PASS. If a fix requires rebuilding, assign the next distinct artifact identity and rerun the affected end-to-end steps, preserving prior failed evidence. Do not test future WP6 Component synchronization, no-code trusted LAN or one-paste scoped invites as existing features before their own explicit release gates are implemented.

At the end, update [STATUS.md](STATUS.md) with verified capability/readiness changes only, and link detailed evidence from the relevant Issue or dated field record. This document provides **execution order**, not a second current-status table.

## Why Unity and field tests are not hidden behind one local command

A convenient command must not erase an important environment boundary.

For example, `unity` points to the repository's real Unity workflow instead of printing PASS on a machine that never opened Unity. Likewise, `field` describes the required physical evidence but cannot satisfy it.

This is consistent with TeamForge's broader evidence model: **automation proves what it actually executed, not a stronger real-world claim.**

## Relationship to `quality-gates.json`

[`../quality-gates.json`](../quality-gates.json) answers **which validation lanes a changed path should trigger or review**.

Test Lab answers **how a contributor can discover and run named validation scenarios**.

The classifier is advisory about semantic risk, and Test Lab is an executor/planner. Neither may claim an external Unity, exact Release, security, or physical field lane passed without real evidence from that lane.

## Adding or changing a scenario

Treat Test Lab changes as test-infrastructure changes:

1. Start with [ENGINEERING_GUIDE.md](ENGINEERING_GUIDE.md) and a Change Plan for a non-trivial change.
2. Prefer referencing an existing test command/workflow instead of copying its assertions into Test Lab.
3. Give the scenario or step a stable, purpose-oriented name rather than a work-package-specific name.
4. Mark environment-dependent work as `external` or `manual` when the runner cannot execute it faithfully.
5. Do not add automatic retries just to make a flaky scenario green.
6. Run `npm run testlab:validate` and the relevant underlying tests.
7. Keep failure artifacts bounded, avoid real secrets in test output, and review retained logs before sharing.

If Test Lab starts accumulating domain-specific assertion logic, move that logic back into the owning module's test suite and leave Test Lab as orchestration.

## Explicit Windows Host LAN configuration check

In the current source, open **Window > TeamForge > Collaboration > Health > Check LAN configuration** on the Host PC. The action reads local Windows profile and named firewall-rule fields without elevation or changing rules. Ordinary Doctor/UI refresh does not launch this check.

- Before Host starts, the selected canonical IPv4 and Coordinator port can be inspected; the Seed port remains unbound/unverified. DNS/IPv6, ambiguous/nonlocal addresses and malformed or mismatched listeners remain unverified rather than being guessed.
- While Host is Ready, the check retains its exported startup configuration and reported bound Seed port, including a fallback port. Later settings edits are shown as pending; they do not substitute a preferred port for the running Seed.
- The profile must resolve from the exact preferred IPv4 on one connected interface. Rule observations cover one named enabled inbound Allow rule with Private profile, TCP local port, LocalSubnet remote scope and blocked edge traversal; extra/broad values and duplicate matches are rejected. Other Windows policy or application/service filters may still affect connectivity.
- Results show the last attempt time. Recheck after interface, profile or firewall changes; this is a local snapshot, **not proof that a Guest can connect or that a timeout was caused by a firewall**. Stop, target/settings changes, window close and UI rebuild invalidate/cancel obsolete checks. Cancelled/unknown checks are not reported as PASS.
- **Copy Report** includes only bounded observations, ports, codes and timestamp from the current snapshot. The LAN report omits addresses, adapter/SSID names, authentication data and raw PowerShell output.

Developer checks include `TeamForgeHostLanDiagnosticsTests`, the Home view/report tests and `node --test project-peer/test/host-lan-diagnostics.test.mjs`. The latter executes actual generated scripts under mocked Windows cmdlets in the Windows CI lane; default non-Windows runs skip it. Mocked scripts, isolated C# tests and Unity automation remain separate from real Windows policy and the [physical field matrix](#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate). This source feature does not change the immutable r9 package or current release readiness.

### Compare selected edits between Editors

**Check the candidate first.** The published r11 ZIP does not include this
comparison tool. To include comparisons in a packaged field round, wait for a
newer exact-validated candidate that contains it and use that same candidate on
both PCs. Use the [candidate-specific field checklist](#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate);
a connection smoke pass or an automated source run cannot fill these observations.

In **Window → TeamForge → Test Lab**, choose **Compare edits between Editors**.
Use the same candidate label on both Editors and keep both connected. Perform the
ordinary edit, select the same shared object on both, and wait for synchronization.
Choose **Copy selected observation** on one Editor, share that code privately, then
paste it into the other Editor and choose **Compare with current selection**.
Use a new code after a revision or connection change, including after reconnecting.
To check several objects in one copy, select the same set of up to 16 shared objects
on both Editors; selection order does not matter. The result names the differing
property group, not which item differed. If a group differs, compare objects
individually to narrow it down. A partial Collider result explicitly leaves those
unsupported configurations unverified. For the four-step batch, keep the same
1–16 shared objects in one saved Scene so its save and reopen can be observed. A Collider-only edit needs
full Collider coverage to qualify as an observed change in the batch.

The comparison distinguishes Hierarchy, Transform (rounded to five decimal places),
renderer/mesh presence, built-in Cube/Sphere/Capsule/Cylinder/Plane/Quad mesh references,
and basic Box/Sphere/Capsule Collider values. For a shared Built-in Plane or Quad,
the stock MeshCollider must match the render mesh and the accepted template.
A local override leaves that comparison incomplete. In particular, Capsule and Cylinder
can have identical Collider values but different built-in meshes. Other meshes
are marked as uncovered; this is not a comparison of geometry, vertex overrides
or materials. Use the same Test Lab version on both Editors: older presence-only
codes are not comparable. Kept summaries without the **Visual scope** line predate
this check and cannot establish mesh identity. A visual change alone cannot qualify as the batch edit,
but a changed visual observation after reopening or reconnecting is flagged.

For a RectTransform, the Transform group compares anchored position (including Z),
both anchors, pivot and size delta alongside rotation and scale. Different Game
view sizes alone can change local position, so that derived position is not used
for UI objects. Both connections must support UI layout. Older position-only
codes cannot be compared for those selections. If the last shared pose has only
a local position and that position differs after a viewport resize, the existing
readiness check still reports **NOT READY**. A match is not a comparison of
rendered pixels or proof that UI layout was sent.

For multiple Colliders on one object, it pairs values by shared component ID, not Inspector
order. This requires a ready shared Collider catalog in the active Scene and an
exact match for every Collider on that object. Extra, missing or unresolved
components leave the group uncovered. The code contains
digests, not raw object names, session IDs, join information or access codes. It does
not send network requests, modify the Project, or write files. Codes are unsigned
observations, not authenticated reports. The candidate label is supplied by the person
running the check, not a measurement of the ZIP. A **MATCH** only compares the two live
observations: it does not assert that an edit occurred, that it was saved to disk,
that the Editors are on different machines, or that a material, Prefab or Launcher
workflow passed. Keep the manual field gates separate.

To collect the same selection as a batch, keep the Compare Edits window open and
use **Record** with a newly copied code from the other Editor after each action.
The worksheet rejects reuse within the batch, but does not prove when a peer
created its code:

1. Record the baseline before changing anything.
2. Perform the edit normally. Record the matching changed value after it settles.
3. Save and reopen the Scene in the recording Editor, then record the match again.
4. Reconnect only the recording Editor to the same live session and compare with
   the same peer. Use **Copy batch summary** to copy the four outcomes together.

A comparable mismatch stays in the batch, even after a matching retry. If both
Editors agree after reopen or reconnect but no longer show the recorded edit, the
step reports **STATE CHANGED**. If a comparable check finds a different local value
after saving and reopening, restore the intended value, then save and reopen
again before recording a match. If **Record** observes a different local value
after reconnecting, reconnect that Editor again after restoring the edit.
**Compare with current selection** can still check live equality immediately.
A peer-only mismatch can be retried with a fresh code on the same connection.
Test Lab cannot detect a correction made before the first comparable observation.
Missing or invalid observations are not mismatches.
After 128 recorded attempts, keep or copy the summary before starting another batch.

For one report across several selections or workflows, choose **Keep batch and
start another** after each batch. An incomplete batch or a disagreement can also
be kept; unrun checkpoints still say **NOT RUN**. **Copy kept batches** copies up
to 16 numbered summaries together, without the raw comparison codes, Scene/object
names, or machine identities. Paste the report into your private field log and
label the scenarios there. New summaries show the selection size, not the number
of edited objects. After a matching edit they also show which observed groups
changed (Hierarchy, Transform, or fully covered Collider), not the precise
operation or affected objects. Kept summaries survive a script reload or reopening
the window in the same Editor session; the current unkept batch does not.
Copy the report before quitting Unity. A combined report keeps batches with the
same operator-entered candidate label only. If the label changes, copy and clear
the old report before keeping the new batch; the current batch is not discarded.
Reports kept by older versions remain copyable but cannot accept more batches.
Neither the label nor its fingerprint appears in the copied report, and the
label does not verify a package or archive.

This does not save, reopen or reconnect for you. It observes the recording
Editor's save and subsequent clean Scene-open events, plus the live value. It does not
read the saved bytes or prove persistence without the server. It also does not
prove Host restart recovery or that the Editors are on two physical machines.
