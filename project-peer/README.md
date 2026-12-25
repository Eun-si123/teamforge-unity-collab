# TeamForge Project Peer

Project Peer implements direct Project bootstrap/transfer and Host/Guest orchestration around TeamForge's Project trust, integrity, staging and activation model.

This module README describes **Project Peer responsibilities and source operation**, not current release readiness. Use [STATUS.md](../docs/STATUS.md) for live readiness and [`release-contract.json`](../release-contract.json) for exact runtime/protocol/dependency selections.

## Core boundary

Project payload bytes move directly between Project Peer processes over HTTP. They do **not** pass through the TeamForge Server/Coordinator.

Project Peer owns:

- signed bootstrap/Collaboration Invite validation;
- Host and Guest orchestration bridges;
- deterministic Project manifests and content hashes;
- descriptor/manifest/inventory/chunk transfer;
- retry/resume/source selection/failover behavior;
- filesystem/path safety checks;
- staging and verified immutable Active revisions;
- explicit Project/Owner/Publisher trust checks;
- final verified handoff information for the Launcher/Unity flow.

It does not own realtime Scene authority or silently replace Project trust/identity because a transfer succeeds.

## Developer commands

```powershell
npm.cmd --prefix project-peer ci --ignore-scripts --workspaces=false
npm.cmd --prefix project-peer run check
npm.cmd --prefix project-peer test
npm.cmd --prefix project-peer run smoke
node project-peer/src/cli.mjs --help
```

These commands are for source development and advanced diagnostics. Normal packaged Guests use the Windows Launcher and verified bundled Runtime instead of manually running the CLI.

Exact supported Node/npm/dependency selections belong to [`../release-contract.json`](../release-contract.json).

## Owner-key backup and verified recovery (source CLI)

Back up the existing Owner key of a managed Project to a new file in private
storage, outside the Unity Project and any shared folder:

~~~text
node project-peer/src/cli.mjs owner-key backup --managed-root MANAGED_ROOT --project-id PROJECT_ID --output PRIVATE_BACKUP_FILE
~~~

The backup contains the private signing key. Do not commit it, share it, or
include it in diagnostics. Keep the existing managed Project state and
approved signed metadata as well; the key file alone is not a Project backup.

If the managed Owner key is missing, but the original Project and verified
Owner identity remain available, use that matching backup on the next
intended publication:

~~~text
node project-peer/src/cli.mjs publish --project-root SOURCE_PROJECT --project-id PROJECT_ID --session SESSION_ID --server COORDINATOR_URL --managed-root MANAGED_ROOT --owner-key PRIVATE_BACKUP_FILE
~~~

Use the original Project, managed root, session and Coordinator, and the same
connection options as usual. Project Peer checks the backup against the
existing trusted Owner fingerprint before restoring the key locally. It can
restore the key before the normal publish confirmation; no new revision is
published until you approve the review. Declining publication does not undo an
already completed local key restore. This is not a restore-only command. Stop if the fingerprint does not
match; do not generate a replacement key for an existing share. This does not
rotate the Owner, replace Publisher keys, or recover a lost managed store.

## Recover saved changes into a detached draft

After receiving a newer signed revision, the older managed Project folder remains
available. Save local edits in that folder before recovery. The Windows Launcher
offers **Recover saved work from an older revision…**: choose the project name
and retained revision from a verified local list, then a separate output parent.
The listed signed historical and current identities are rechecked at recovery;
if a new revision was activated, refresh the list. Manual folder browsing remains
available, including for entries omitted by the bridge response budget.
Its verified runtime derives the exact revision and hashes and checks existing Guest trust. An approved
Publisher change does not block recovery: the verified current revision records that approval. It can cancel the
operation without overwriting either original. For advanced source use, choose
the exact revision, manifest hash and descriptor hash from
ProjectSettings/TeamForgeProject.json and a private directory outside the
managed Projects root:

~~~text
node project-peer/src/cli.mjs recover-saved-work --managed-root MANAGED_ROOT --project-uuid PROJECT_UUID --previous-revision NUMBER --previous-manifest-hash SHA256 --previous-descriptor-hash SHA256 --output-parent EXISTING_DIRECTORY
~~~

The command creates a unique TeamForge-Recovery-* folder. It compares saved
file bytes with the retained signed baseline and the current signed revision.
It builds `candidate/` from the latter and non-overlapping local changes;
`unmerged-local/` preserves changed local files and their available asset/meta
companions for detected conflicts. `recovery-review.json` records applied paths,
equal changes, conflicts and deletions. A separate plain-text
recovery-review.txt explains the review workflow and lists related candidate
and preserved Guest paths (including asset/meta companions and recognized
rename aliases), proposed deletions, text merges and reference/dependency
findings. The preview is limited to 200 groups or entries per section,
12 related paths per side/group and 1 MiB overall; omitted entries are
explicit. The groups are review hints, not independently safe resolution
choices. The JSON report remains the completion marker and detailed record,
and both reports describe creation-time evidence, not later edits to the
draft. Canonical GUIDs are read from verified
metadata chunks, with exact .meta hashes as a fallback. This relates moved
assets even when importer settings change and keeps detected duplicate GUID
changes out of the candidate. The report lists recognized, unidentified and
duplicate identities in included metadata, including duplicates already present
in the signed Host revision. It does not establish complete metadata, package, fileID, reference or Unity
import/compile validity. The CLI summary
includes GUID coverage and duplicate counts; inspect the detailed report before
using the draft. See Unity's [asset metadata guidance](https://docs.unity3d.com/Manual/AssetMetadata.html).

For unresolved same-path Scene conflicts with unchanged unique metadata and
no grouped path or detected Prefab dependency conflict, the report and
review guide can offer an explicit whole-Scene Guest selection token. After
comparing both versions, repeat the same advanced recovery command with
`--take-guest TOKEN[,TOKEN]` (up to 64 distinct tokens). Recovery reconstructs
a new detached draft from the exact signed revisions and a fresh capture of
the retained saved project, not from the mutable old report or draft. The
tokens bind the entire captured Guest manifest, both signed descriptors and
the exact Scene/meta content; any change in those inputs invalidates them.
Each run starts from the original snapshots; include all earlier selected
tokens again to retain those choices. The selected Guest Scene replaces
the Host Scene only in the new candidate;
the original signed Host Scene and metadata are copied to `replaced-host/`,
the Guest review copy remains in `unmerged-local/`, and the reference audit
runs on the selected result. The earlier draft and both original Projects
remain unchanged. Selection is explicit whole-file replacement, not a
property merge or proof of reference validity. Up to 200 eligible offers are
recorded, with omissions counted. Rename, metadata, deletion, Prefab and
dependency-group conflicts still need separate review. This advanced CLI
does not change the Launcher or authorize activation/rejoin.

For Scene and Prefab files changed on both sides at the same uniquely identified
asset path with unchanged metadata, recovery also attempts a source-preserving
three-way content merge. Independent canonical Unity serialized object properties
can be combined using the exact original signed bytes. Axis-level combination
is limited to built-in Transform position/scale; custom numeric maps and
quaternions remain whole values, even if their keys look like a vector.
Document identity, large fileIDs and untouched property text stay intact.
Both sides may add or remove ordinary GameObjects or components, while
independent surviving properties are merged. Existing members retain their
relative order; new members are inserted before the next surviving original
member or at the end. In the same insertion gap, Host additions precede Guest
additions, with each side's relative order preserved. The graph checks
recognized local fileIDs, reciprocal component ownership, parent/child links,
cycles and SceneRoots membership. Delete-versus-edit,
two-sided additions to the same Component list, incompatible edits to an affected
structure document, unknown reference encodings and stripped/PrefabInstance
structure remain explicit conflicts. Ordinary reparenting and root/child sibling
reorder now merge with independent edits. A moved Transform's local pose and
new parent are kept together; incompatible changes to that same Transform,
competing destinations, cycles, deleted parents, conflicting surviving-member
orders and ambiguous insertion anchors remain conflicts. A one-sided or matching
reorder is preserved. Concurrent independent moves can combine, including
different children moved under the same parent. Scenes use explicit SceneRoots;
legacy multi-root graphs without it and changed legacy m_RootOrder fields
remain unresolved. In ordinary Scenes with explicit SceneRoots, differing
newly allocated colliding IDs can also produce a **review-only collision
proposal**. Host IDs remain fixed; colliding new Guest IDs receive unused
signed-64-bit IDs (stored as exact strings), and recognized local PPtrs,
component ownership and hierarchy links are rewritten together. The report
lists each old/new ID and keeps the original Guest Scene and .meta in
unmerged-local even when the proposal was materialized. The Launcher separately
counts these proposals. Shared-creation intent cannot be established from
fileIDs: identical colliding documents, unknown encodings, Prefab ID collisions
and self-GUID references to colliding IDs remain conflicts. Before accepting a
proposal, recovery streams other included captured Guest files and looks for
literal Scene GUIDs in ASCII, UTF-16 or raw bytes. A match retains the conflict;
this is a conservative screen, not full external/binary dependency resolution.
Review possible duplicated objects and references before using the draft.
Different edits within an unknown
component document are atomic, even when they change separate scalar fields:
a schema is required to establish that they are independent. One-sided
component changes and identical changes still work.
Competing metadata changes, missing historical bytes and unsupported
serialization are also retained separately. The current in-memory merge budget is 32 MiB, 1,000,000
lines (including the two header lines), 100,000 document objects, and
256 Ki UTF-16 code units per line, per input and output. Oversized text
remains recoverable as a conflict rather than allocating unbounded line
arrays. These are conservative engineering bounds, not calibrated Unity
project size limits. Stripped instance bindings are indexed once per merge
rather than rescanning all scene documents for each changed instance.
Before file-level changes are applied, a Prefab dependency review compares
source GUIDs, paths, payload and metadata hashes across the three snapshots.
A changed Guest Scene/Prefab referencing a divergent Host-changed source is
retained as a conflict even when the Host did not edit that dependent file.
Conversely, Guest source changes are withheld if a changed Host Scene/Prefab
expects a different source. The graph now traverses unchanged intermediate
Prefabs in both directions, and withheld sources propagate to other changed
Guest dependents through those same links. The candidate keeps signed Host
versions and Guest asset/metadata copies remain in unmerged-local (Guest
deletions are recorded). Ordinary file conflicts, including folder metadata,
GUID aliases and duplicate identities, can also withhold a changed Prefab
source. The file planner feeds such sources back into the dependency graph
and expands newly affected file groups until no additional units are
withheld. The graph is reused without rereading payloads, and only changed,
divergent Prefab sources need to be indexed under their ancestor paths.
A source whose Guest edit is withheld at this stage is treated
conservatively even if its own content later qualifies for a three-way
merge. Dependent edits remain available separately for review. Unrelated changes and matching source versions still
apply. This is intentionally conservative: a source rename or an unrelated
edit in a dependent file can require review.

The report includes source paths, reason, dependency depth, bounded samples
and coverage including unique reads, repeated scan reuse, bytes read and graph
edges. When divergent sources exist, it scans canonical text Prefabs (including
unchanged intermediates) and changed Scenes in Assets and embedded Packages.
Identical verified payloads reuse their parsed source links, with a bounded
cache of up to 50,000 entries and 250,000 cached links; the combined dependency
graph is capped at 500,000 edges. Iterative multi-source traversal visits each
reachable GUID/edge a bounded number of times, including cycles. The existing
32 MiB per-file read limit still applies. Unavailable, oversized, partial and
graph-budget-omitted files are explicit coverage limitations, not clean
dependency results. This is not an Editor resolver: arbitrary override-target
GUIDs, binary data, unknown package sources and incomplete graph coverage still require
review. No source is rewritten
and no candidate is activated.

A separate PrefabInstance override merge handles modern v2/v3 property
override lists in Scenes and containing Prefab/Variant files. It resolves
the source GUID against exactly one ordinary, unchanged source Prefab in
the base, Guest, Host and candidate, reads the source object classes and
fileIDs, and compares overrides by source target ID and propertyPath.
Independent known Transform position/scale axes, GameObject names, active
flags and whole Static masks (nonnegative Int32), one-sided changes and
additions/reverts of compatible override rows can be combined. A plain Tag
or canonical Layer (0–31) can join an independent edit on the same GameObject
only when the base, Guest, Host and candidate share the same nonempty
`ProjectSettings/TagManager.asset`. This checks file identity, not whether
a tag is defined or resolves in the Editor. When a semantic merge combines a
saved ordinary GameObject's Tag or Layer with other Scene edits, the candidate's
TagManager must match a side that supplies the changed value. Otherwise the
Scene remains a conflict with the Guest bytes preserved separately. Coupled rotation/Euler groups, differing
unknown fields on the same object, duplicate rows, invalid target IDs,
invalid or changed stripped bindings (including mismatched classes and
duplicate source IDs), invalid parent links or ordinary ancestor cycles,
ambiguous scalar/object-reference rows, changed source Prefabs, unresolved nested source
GUIDs, structural overrides (added/removed GameObjects or Components) and
noncanonical serialization remain conflicts. Nonzero direct instance parents
must be ordinary Transforms with reciprocal root-placeholder links; stripped
parents require nested-instance resolution and remain conflicts. Existing row order is preserved
on one-sided changes; concurrent compatible additions retain Host order
then Guest-only rows. Original property/reference text is not reserialized.
Source schema lookup is bounded to 100,000 indexed objects per merge and a
bounded reusable cache; unavailable schemas retain conflicts. This is not
Editor verification of overrides, nested variants, or imported fileIDs.
See Unity's [Prefab YAML serialization example](https://docs.unity.com/ja-jp/engine/6000.3/manual/working-with-scenes/text-scene-format/yaml-prefab-example)
and [PrefabUtility.SetPropertyModifications](https://docs.unity.com/en-us/engine/6000.3/script-reference/unityeditor/prefabutility/setpropertymodifications).

For a reproducible synthetic merge benchmark (with exact expected output
assertions), run
`node --expose-gc project-peer/scripts/benchmark-recovery-merge.mjs instances 1000`
from the repository root; use `objects 10000` for a mostly unchanged ordinary
Scene. An optional third argument selects an older checkout for comparison.
The script reports the median of three measured runs after one warm-up and
peak process RSS. It does not benchmark disk transfer, Unity import or whole
project recovery.

The report distinguishes property, hierarchy, object-membership and Prefab
override merges and records
reasons for unresolved attempts; the Launcher shows the text-merge count
independently of whole-file changes.
This implementation is not UnityYAMLMerge and does not establish that Unity can
import the result. Competing reparent/reorder semantics, shared Component-list additions, complex serialized properties,
external asset/fileID dependency validation and actual Editor verification
remain open.
Unity provides [Smart Merge](https://docs.unity3d.com/Manual/SmartMerge.html)
for semantic merging; native tool integration/verification remains a follow-up.

The final candidate also receives an **offline reference review** before
materialization. It reads the verified staged/signed bytes of included
Assets, embedded Packages and ProjectSettings and recognizes canonical
Unity multi-document text PPtrs. It indexes document fileIDs and known
metadata GUIDs, reports absent local anchors, absent source-asset (type 2)
anchors, duplicate target GUIDs and previously known GUIDs no longer indexed
in the candidate. Reports include source path, object ID, line, target ID/GUID
and known prior paths where available. Missing-from-index is not a proof
that Unity cannot resolve an asset. Imported artifact IDs (including Prefab
main asset IDs), unknown/registry package GUIDs, built-in/non-asset references
and other non-text targets remain unverified, not incorrectly labelled
confirmed broken. No dependency is silently restored or rewritten.

The Launcher shows possible issues, unverified reference occurrences and
coverage counts separately from merge conflicts. JSON includes exact counts
within recognized coverage and up to 200 issue samples and 200 unverified
samples (built-ins are counted, not sampled). The scanner records partial
encodings, unsupported files and budget omissions; noncanonical text/binary
files and importer metadata are not fully inspected. Current review budgets
are 32 MiB per text file, 256 KiB per line and 500,000 combined indexed
document IDs/recognized references. This is a textual preflight, not a
YAML AST, full dependency graph or Unity AssetDatabase validation. In
particular, zero findings does not prove reference validity. See Unity's
[GUID and local file identifier API](https://docs.unity3d.com/ScriptReference/AssetDatabase.TryGetGUIDAndLocalFileIdentifier.html)
and [direct reference documentation](https://docs.unity.com/en-us/engine/6000.6/manual/assets-and-media/assets-managing-runtime/assets-direct-reference).

Both original Project folders and the managed Active pointer remain unchanged.
The candidate has no signed TeamForge Project identity and is **not** an Active
revision, a publication or a verified semantic Unity merge. Edits saved in the
newer mutable Active folder, unsaved Editor state and excluded local files are
not included. Review conflicts, references, import/compile and script/package
trust before opening or using the draft. It is not launched or published.
The operation requires space for the candidate and temporary captured chunks.
Every actual saved Guest byte is still read and hashed through the normal
stable-source manifest capture. A chunk that is also in the current signed
manifest and passes size/hash verification in the managed cache is reused
read-only instead of being copied into private staging. Missing or corrupt
cache entries at capture time use the actual captured Guest bytes instead,
without modifying or repairing the managed cache. Repeated identical chunks
are staged once per operation. Subsequent reads still verify content; if
required borrowed bytes disappear or become corrupt after capture, the
operation fails safely rather than rereading mutable project files. Retry
can capture those missing chunks from the retained Guest project. This
trades a private duplicate of already-verified current bytes for reliance
on the current cache remaining available through recovery.

The report's captureStorage counts unique staged and reused signed chunks
and their logical byte sizes, plus repeated chunk occurrences and byte sizes.
These are capture-phase counters, not physical disk allocation, total
recovery space, or subsequent semantic-merge output bytes.

Final candidate and conflict-file materialization uses a separate,
operation-local sequential reader. It retains only actual size/hash-verified
chunk bytes with future uses in the two output manifests, up to 16 MiB of
retained payload and 128 entries. Unique chunks stream without occupying
the cache; the last use releases an entry, and least-recently-used entries
are evicted when necessary. Every uncached read still uses the normal
verified ChunkStore, and every reconstructed file still receives its full
size and SHA256 check. A retained verified buffer remains valid even if the
underlying cache file later changes; an evicted or never-read chunk must be
verified on disk. Analysis and capture do not share this cache, and no
output files are hardlinked. The report's materializationReads records
store reads and logical bytes, reused reads/bytes, retained payload peaks,
and evictions. It does not measure physical I/O or total process memory.

An interrupted folder without a complete recovery-review.json is not a
completed result. Normal automatic revision switching, Unity Editor integration,
semantic merge and reference validation remain open under #645.

## WP6: inspect signed Active Scene bytes (read-only, experimental)

After Project Peer completes a signed Active revision, this local-only
diagnostic compares one saved Unity Scene and its metadata with actual
signed Manifest file entries and byte hashes:

~~~powershell
node project-peer/src/cli.mjs wp6-scene-source --managed-root "C:\TeamForgeProjects" --project-uuid "project-uuid" --scene-path "Assets/Scenes/Main.unity" --scene-guid "0123456789abcdef0123456789abcdef"
~~~

Only a bounded (<=16 MiB) Unity text Scene and a <=64 KiB metadata
file with a single matching GUID are supported. The verifier reads
the *actual* Active files through pinned read-only handles and
rechecks source hashes and the Active signed Baseline after I/O.
Missing, changed, symlinked, oversized and invalid sources are refused.

This CLI does not connect to the realtime Server, generate a client
identity or signing key, edit Scenes, or authorize Inspector writes.
The JSON summary contains only project/Scene hashes and Owner/Publisher
key IDs. It is **not itself a signed remote attestation**. This
proves local signed Active-file membership, NOT that the current
Unity Editor loaded the files or that a real Server Session/Editor
apply succeeded. See
[WP6 Active Scene source notes](../docs/work-state/WP6_ACTIVE_PROJECT_PEER_SOURCE_2026-11-09.md).

To also diagnose a changed Prefab in a Guest copy, use the same arguments with
`wp6-prefab-source` in place of `wp6-scene-source`. It checks a saved Scene
(up to 1 MiB) with direct text Prefab instances under an ordinary parent or
listed directly in modern Unity SceneRoots, their source files and metadata
against the signed Active Manifest. The separate local result
counts instances, distinct source files and ordinary siblings; it is not input
for the Editor comparison field. Missing, changed or ambiguous metadata and
unsupported shapes (including nested Prefabs) can prevent this check. Large
projects may exceed the read budget even with a small Scene: the GUID scan
includes metadata across Assets and Packages to reject ambiguous identities.
Preserve local changes before reviewing the Project. This is an offline snapshot
of a saved Guest copy, not a check of all dependencies, loaded objects, current
Server state or live Prefab editing.

## Host contract

The Unity Host bridge uses `src/host-orchestrator-cli.mjs` over bounded NDJSON.

Before a normal Host flow becomes ready, it should require the relevant verified Project/Scene baseline, realtime session, Project/Publisher identity/trust and signed Collaboration Invite contracts.

The local listen/bind address is distinct from the concrete Guest-reachable advertised address. Wildcard/unspecified/loopback addresses must not be silently advertised as remote two-PC Guest destinations.

The direct Seed exposes Project payload through the Project Transfer path. Internet discovery/NAT traversal/relay must not be inferred from the word `P2P`.

Approved/current Baseline loading reads the exact descriptor hash selected by its
pointer. Unrelated partial/damaged descriptor files cannot block that read;
missing or damaged selected metadata still fails closed without substituting a
different file. Draft reads also verify the Project/UUID/Manifest and matching
revision. Hash selectors are validated before constructing metadata paths.

In a running Unity Host session, open TeamForge Home and choose **Review saved
changes** to compare the saved Project files with the exact approved revision
that the Host serves. The review lists additions, changes, and deletions.
The preview worker hashes the saved files and rechecks the approved revision
before returning. Unsaved Editor changes appear after you save and run the
review again. Publication still requires a fresh review and confirmation.

**Source-only Host commit diagnostics:** a failed `commitHost` response additionally
provides an optional fixed `failure.stage` identifier such as
`start_coordinator`, `read_coordinator_baseline`, `restore_approved_baseline`,
`start_or_publish_seed`, or `verify_seed_registration`. It describes the last
Host operation boundary reached, **not** the underlying network or firewall root
cause; the original stable `rawCode`, failure kind and recovery action stay
unchanged. The stage is not an endpoint, credential or captured exception.
Existing released r8 Host bytes do not include this source update.

### WP6 signed Scene asset-source verification (source-only)

`src/wp6-signed-scene-source.mjs` provides a **disconnected, read-only**
Project Peer helper for the next Component collaboration phase. Given a
separately trusted, server-owned **current Project Baseline pin**, a
Publisher-signed Project Descriptor, its canonical matching Manifest and
content-addressed ChunkStore, it re-verifies the Owner/Publisher signature
and reconstructs the exact signed `Assets/**/*.unity` and paired
`.unity.meta` bytes. Every stored chunk is read through the existing
opened-inode, size-checked, SHA-256-verified `ChunkStore`; the Scene
streaming SHA-256 and bounded metadata-file SHA-256 must exactly match the
signed Manifest file entries. Unity's **unique canonical Scene GUID** must
also match the GUID encoded in the verified `.meta` bytes.

The helper refuses missing/damaged metadata, a stale or forged published
Baseline/Owner pin, changed Manifest contents, invalid paths, GUID
collisions or mismatches, missing/corrupt chunks and resource overruns.
It limits Scene hashing to 128 MiB and 2,048 chunks, metadata to 64 KiB,
and does not load the whole Scene file into memory. It reads approved
*stored bytes* rather than a mutable working-project Scene. Tests are in
`test/wp6-signed-scene-source.test.mjs`.

The positive result **`signed_manifest_scene_bytes_verified_unparsed`**
means those exact Scene/metadata bytes are bound to the selected signed
Manifest, **not** that the current Unity Editor has parsed those bytes,
that an in-memory Component snapshot matches their serialized properties,
or that any property write is authorized. It does not activate a Project,
change a Scene, install a Component seed, introduce networking, produce
Publisher signatures or expose the source working file. Before live WP6
sync, the Editor must independently bind its loaded/clean Scene to those
bytes and exact GUID, establish value correspondence, then combine this
evidence with the server-side Publisher approval, Session authority,
revision/lock, Undo and recovery contracts. Neither trust chain can
replace the other.

## Guest contract

The packaged Windows Launcher starts the Guest bridge from a verified Runtime.

The Guest flow validates the bootstrap envelope, signed transfer contract, Project/Owner/Publisher trust, transfer integrity, Active revision and final Unity handoff before the received Project is treated as launchable.

Recovery must not bypass:

- invitation/signature validation;
- Project/Owner/Publisher trust;
- manifest/file/chunk hashes;
- filesystem/path policy;
- staging and immutable activation;
- final Unity handoff validation.

## Coordinator lifecycle

Overlapping `CoordinatorClient.connect()` calls share one handshake. A reconnect
requires a fresh Project registry snapshot; a previous connection's identity,
snapshot and outstanding requests are cleared on close. Late messages or close
callbacks from a retired transport cannot alter its successor. Closing during
the handshake settles it immediately rather than waiting for the deadline;
failed handshakes release their transport and preserve the original error code.
The long-running Seed still reconnects and re-advertises after Coordinator loss.
Invalid advertised Host configuration releases a bound Host or partial Guest
Seed before returning the error, so retrying does not leave an orphan listener.

## Direct transfer

Important source areas:

- `src/direct-transfer-server.mjs` — descriptor/manifest/inventory/chunk source;
- `src/direct-transfer-client.mjs` — direct HTTP source adapter, retries and normalized transport errors;
- transfer/downloader code — concurrency, pacing, resume, retry and source/failover logic;
- `src/content-store.mjs` — content-addressed storage primitives;
- `src/filesystem-safety.mjs` — path/filesystem safety primitives.

Transport success is not the same as activation success. Received content must pass the complete verification/trust/activation policy before becoming the current Active Project.

When every eligible Seed is exhausted for a chunk, the download cancels sibling HTTP requests and pacing/cooldown waits, settles all workers, and reports the original terminal failure. Caller pause/cancel still reaches the same worker group. A recoverable Seed failure continues through the bounded retry/failover path; already verified stored chunks remain available for resume.

The Guest reads Seed membership from its own live Coordinator registry, not from
the snapshot it selected, and stays bound to that snapshot's exact Project,
Baseline and signed publication; a Peer that joined, grew its verified
inventory or left is used only when it still matches that publication. A Seed
can leave or fail a moment before its replacement is announced, so when the
selected Baseline has no eligible Seed, or when a direct-transfer attempt fails
with no registry change yet, the Guest waits a bounded window for the next
validated registry change instead of failing on an already stale view
(`seedRegistryWaitMilliseconds`, 2 s by default, at most two follow-up
attempts). The wait ends early on a qualifying change, a Baseline change
(`project_update_stale`), Coordinator loss or caller cancel; a static snapshot
without a Coordinator never waits. Each follow-up round reuses verified cached
chunks and reads fresh Seed inventories, so it is not a per-chunk poll and no
full inventory is read per chunk.

Retry budgets and exhaustion belong to each source instance, even if two sources
share a display label. Duplicate labels cannot hide a healthy fallback or turn
exhausted discovery into an internal error. Inventory-health replica counts and
speculative Endgame requests still treat a repeated label conservatively.

A failed source request never deletes the shared cache entry for that hash:
another operation may have verified and stored it while the request was in
flight. Failed chunk write/sync/close paths retire only their own temporary
file, retain the first I/O error, and leave other verified content available.

Pause/cancel is checked during cached-chunk and final verification as well as
network transfer. `ManagedProjectStore.activate({ signal, ... })` also checks it
while reconstructing files, after Publisher approval and immediately before the
verified directory move. Cancellation before that boundary preserves the prior
Active pointer, failure staging and verified chunks for retry. Once the final
directory move begins, activation finishes its pointer commit and cleanup;
cancellation is not a rollback of a committed Active revision. A user pause is
not reported as an unavailable network source.

## Session-local transfer measurements

`SwarmDownloader.download()` returns per-peer `chunkAttempts`, `verifiedBytes`,
`successfulRequestMilliseconds` and `requestServiceBytesPerSecond` in `peers`;
advanced CLI `sync` includes these as `peerMetrics`. Counts reset for each download.
Only chunks accepted after SHA-256 verification and storage contribute bytes and
successful request time. Locally resumed chunks contribute neither. The monotonic
request timer excludes pacing, cooldown, hashing and disk writes.

The rate divides verified bytes by summed successful request service time, including
any overlapping requests separately. It is a comparison signal, **not aggregate
link throughput**. Failed requests count as attempts but do not contribute to that
rate; zero measured service time reports zero. By default, scheduling and
concurrency remain unchanged. For a **manual experimental comparison**,
the advanced `sync` CLI accepts
`--peer-selection verified-throughput` (default: `balanced`).
The opt-in scheduler uses only current-download, hash-verified per-peer chunk
service rates to prefer demonstrably faster healthy sources **when retry,
cooldown and in-flight pressure are equal**, and periodically retains the
legacy selection order to avoid locking out an eligible source. Every source
starts unmeasured; corrupt/missing chunks earn no throughput credit. Unsupported
modes fail closed. This does **not** adapt worker concurrency, modify trust or
activation, promise aggregate bandwidth, or change the default Windows
Launcher/Unity handoff. Use matched real-world benchmarks before considering
this a speed improvement or a default behavior.

An additional **opt-in Chunk scheduling order** is available to the advanced
`sync` CLI as `--chunk-order rarest-first` (default: `manifest`).
After already-verified local Chunk resume is accounted for, the experimental
scheduler attempts Chunks with fewer **distinct eligible known advertisers**
first, and preserves original Manifest order for ties. A Chunk absent from all
known inventories but potentially available from an eligible *unknown* inventory
is **not** falsely counted as zero-replica; existing source/Hash validation,
retry and abort rules remain unchanged. Known advertiser counts are an
untrusted scheduling hint, **not verified durability or a recovered proof of
content**. This mode can be combined with `--peer-selection verified-throughput`.
Neither option changes the normal Windows Launcher/Unity path or promises a
measured speedup.

For a separate **experimental concurrency-admission** comparison, the
advanced CLI accepts `--concurrency-mode adaptive` (default: `fixed`).
Adaptive begins with **one** active Chunk job and raises the limit by one
after `2 × current_limit` verified Chunk completions, up to the
`--concurrency` ceiling (1..64). Any failed Chunk attempt halves the
current new-job admission limit (rounded up) and resets the success count.
Existing in-flight attempts are not cancelled or force-retried on adjustment;
the original per-Seed retry/cooldown/Hash/activation checks still decide
whether bytes are safe. Each download starts fresh, with no learned profile
saved across sessions, and the default Windows/Unity Launcher remains
unchanged.

For an optional, bounded **Endgame Mode**, advanced `sync` accepts
`--endgame-mode hedged` (default: `off`). On at most the **final two pending
unique Chunks**, if the selected source has not returned a verified Chunk after
180 ms, it may issue one speculative request to a second *distinct eligible*
Seed. Both replies must match the signed Manifest Chunk length and SHA-256;
only the **first verified** response is stored and announced once, and the
other request is cancelled and settled. A fast primary request, only one
eligible source, or repeated identical Seed IDs do **not** trigger duplication.
Locally verified resume chunks are never re-requested. All existing pacing,
cooldown, retry, cancellation, trust and activation checks still apply.

The read-only `endgame` summary reports `mode`, `speculativeRequests`,
and `speculativeWins` without reporting secrets or URLs. Extra requests can
waste data or CPU; the prototype does **not** promise a faster connection,
generalized torrent endgame or reliable physical speedup. The packaged r8
Windows and Unity Launcher behavior remain unchanged.

The read-only `concurrencyControl` result/CLI JSON exposes
`mode`, `ceiling`, `startingLimit`, `finalLimit`, `peakLimit` and
`reductions`. Limits measure simultaneous *Chunk jobs*, not raw network
sockets or assured bandwidth, and the controller does **not** currently
infer optimal network throughput, latency, battery usage or congestion.
Use matched throughput, completion, failure and resume measurements before
claiming any physical performance benefit.

The same `download()` result now includes `peerInventoryHealth`, also printed
in the CLI's sync JSON output. This **advertised-inventory coverage** counts
manifest-validated unique Chunks covered by known Seed inventory listings,
single/multiple distinct advertiser labels, and inventory sources whose listing
could not be read. A duplicate peer label cannot inflate the multi-advertiser
count. `unadvertisedByKnownPeersChunks` means only that no *known inventory*
advertised the Chunk: unknown inventory sources might still serve it, and even
an advertised Chunk can fail real retrieval/hash verification. Byte-weighted
counterparts (`totalUniqueBytes`, `advertisedBytes`,
`unadvertisedByKnownPeersBytes`, `singleAdvertiserBytes`,
`multipleAdvertiserBytes`, `advertisedByteCoveragePercent`) reveal
whether missing/weakly advertised Chunks represent a disproportionate share
of the actual Manifest bytes. They use **unique Manifest Chunk sizes**, not
on-wire traffic or proven stored replicas. This is not a proven Swarm
durability percentage, scheduling input, transfer success promise, protocol
change, or trust substitute.

## Repeatable loopback transfer benchmark

Run `npm --prefix project-peer run benchmark:transfer -- --size-mib 8 --iterations 3`
for bounded JSON evidence, or add `--smoke` for a small integrity check.
Add `--peer-selection verified-throughput`, `--chunk-order rarest-first`,
`--concurrency-mode adaptive`, `--endgame-mode hedged` or combinations
to run the **same bounded scenarios** with experimental scheduling. The JSON
configuration records each mode and per-run concurrency/endgame telemetry. Compare separate balanced/opt-in runs under equivalent load rather than
treating a synthetic loopback median as a physical speed claim. The
fixture uses generated content, signed metadata, real loopback HTTP transfers,
and the production downloader/store. It rotates four cases: one Seed, two Seeds,
two Seeds with the first quarter of unique chunks preloaded, and two Seeds with
chunk unavailability injected at the first client's request boundary. The
surviving client still uses real HTTP; this injection is not a physical outage.

All cases use concurrency four and the same aggregate offered server byte cap
(8 MiB/s, divided across Seeds). Source loss removes that Seed's capacity. Resume
reports actual reused bytes, which need not be exactly a quarter of file bytes.
Elapsed download time includes inventory, resume validation, network work and
verified storage; fixture creation, metadata discovery, resume preload and the
final read-back audit are excluded. Each case audits every stored chunk's hash.

Defaults are 8 MiB and three iterations; limits are 32 MiB, five iterations and
30 seconds per case after server setup. Destinations and loopback listeners are
removed after use. Output contains no endpoint, transfer token or absolute path.
There is no timing pass threshold: loopback medians help compare controlled
experiments, and cannot establish LAN/VPN performance or justify scheduler changes.

## Windows path-resilience boundary

`src/path-resilience-contract.json` is the shared source-side path-risk contract used by Project Peer/Launcher policy.

A TeamForge-owned short execution alias may be accepted only through the separate identity/path validation contract. Supporting that narrow verified case does **not** make arbitrary external symlinks/junctions/reparse points valid Project roots.

Canonical verified Active Project identity remains distinct from the execution alias used to keep a Unity-visible path within a supported budget.

Publish Manifest construction retains each discovered file's exact device/inode,
size, permission and nanosecond timestamp snapshot. The Owner-key JSON scan and
hashing open a pinned handle, reject a changed identity, and read at most the
discovered byte count. JSON scanning still examines the full file in chunks of
at most 64 KiB. It recognizes literal and Unicode-escaped Owner member names;
whitespace compaction in the decoded inspection window retains key-to-colon
matches across read boundaries without changing source bytes or manifest hashes.
POSIX nonblocking open lets these readers reject a FIFO swapped
in after discovery without waiting for a writer. These reader I/O failures use
path-free diagnostics; ChunkStore and cancellation failures retain their cause.
This detects source changes rather than providing an atomic cross-process
filesystem snapshot. The separate package metadata parsers retain their existing
discovery checks. Discovery identity metadata is not part of the signed manifest.

### Ordinary Git coexistence

Project publication reviews the saved Unity project files under TeamForge's
file policy, not the Git index or commit history. A saved Asset may be included
even if Git ignores it or it is not committed; `.gitignore` is not a TeamForge
sharing-exclusion list. Review the proposed content before approving. Git
repository directories and linked-worktree pointer files are omitted from a
publication. If an external Git checkout changes reviewed source files, the
Host must review the new saved bytes before approving again. Use Git normally
for history, review, and backup; TeamForge does not replace it.

`test/manifest-source-safety.test.mjs` covers native file/parent replacements,
bounded growth, FIFO swaps and error preservation. The Windows Node 22/24 lane
runs it with the existing manifest/path tests; POSIX FIFO cases explicitly skip
on Windows. These source tests do not establish Unity Editor or physical-PC
transfer behavior.

## Advanced CLI

```powershell
node project-peer/src/preflight-cli.mjs inspect --workspace-root <absolute-candidate>
node project-peer/src/cli.mjs publish --launch-settings <absolute-json> --confirm-publish
node project-peer/src/cli.mjs seed --launch-settings <absolute-json>
node project-peer/src/cli.mjs sync --invite <signed-project-invite-file>
```

Publishing remains an explicit action. Secrets/private keys/access codes should not be embedded into public Collaboration Invite/launch-setting data or logs.

Publisher approval and revision review are separate decisions. Source
`sync` with `--approve-publisher` approves the matching Publisher for that
invocation; the flag does not select a particular Manifest or revision.
In a non-interactive receive that requires approval, omitting the flag can
leave the verified download in `AwaitingTrust` (exit code 3), without
replacing the current Active Project. Reusing the Publisher flag in a script
can activate a later verified revision from the same Publisher without a
separate review of its changes. Use the Guest Launcher for an explicit review
of the signed update before replacing an existing Active Project.

## Runtime-only package boundary

Generated bundled Runtime content is a release artifact and is intentionally absent from a normal public source checkout.

Use the public-source validator for a normal checkout. The stronger release validator expects a fully staged candidate tree with generated Runtime/Launcher/release evidence.

See [SOURCE.md](../docs/SOURCE.md) for validation workflow, [architecture.md](../docs/architecture.md) for the complete topology/trust boundaries, and [CODEMAP.md](../CODEMAP.md) for file-level navigation.
