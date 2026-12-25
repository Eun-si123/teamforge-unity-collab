import { constants } from "node:fs";
import { createHash, randomUUID } from "node:crypto";
import { link, lstat, mkdir, open, opendir, realpath, rename, rm, rmdir, unlink } from "node:fs/promises";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { ChunkStore } from "./content-store.mjs";
import { SHA256_PATTERN, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { createDescriptor, validateDescriptor } from "./descriptor.mjs";
import { fail } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { summarizeCheckpointReview } from "./host-checkpoint-preview.mjs";
import { loadIdentity, signText, verifyText } from "./identity.mjs";
import { loadLaunchSettings } from "./launch-settings.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { buildManifest, validateManifest } from "./manifest.mjs";
import { verifyPrivateCheckpointContent } from "./private-checkpoint-content.mjs";
import { stageExactManagedDraftContent } from "./private-managed-draft-content.mjs";
import { replacePrivateCheckpointRecord } from "./private-checkpoint-record.mjs";
import { ProjectPeerEngine } from "./project-peer.mjs";
import { withProcessBoundLock } from "./process-bound-lock.mjs";
import { acquireOwnedGenerationWriterFences } from "./owned-generation-writer-fence.mjs";
import { assertPublicationMetadataFits, writePublicationMetadata } from "./publication-metadata.mjs";
import { assertPrivateTransitionMetadata } from "./private-transition-bundle.mjs";
import { createPrivateReadinessRound, verifyPrivateReadinessSet } from "./private-readiness.mjs";
import { loadStoredPublication, readPublishedBaseline } from "./stored-publication.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";
import { openWindowsHostCheckpointSlot, openWindowsHostBundleSlot, validateWindowsCheckpointSlotId, windowsPrivateSuccessorReviewBinding } from "./windows-private-checkpoint-slot.mjs";
import { createWindowsPrivateCheckpointStore } from "./windows-private-checkpoint-store.mjs";
import { openBundledWindowsPrivateStorage, openBundledWindowsManagedGeneration, openBundledWindowsManagedRoute, inspectBundledWindowsZeroWalGeneration } from "./windows-private-storage-bundle.mjs";
import { requireLinuxPrivateStorage, isOwnedStorageEntry, isOwnerStorageDirectory, isOwnerStorageFile,
  openPrivateStorageRead, PrivateCheckpointChunkStore, syncPrivateStorageDirectory as syncDirectory } from "./private-storage-policy.mjs";

const sameDirectory = (a, b) => a.isDirectory() && b.isDirectory() && a.dev === b.dev && a.ino === b.ino;

const matches = (value, pin) => value?.projectUuid === pin.projectUuid &&
  value.baselineRevision === pin.revision && value.manifestHash === pin.manifestHash &&
  value.descriptorHash === pin.descriptorHash;
function stale() { fail("host_checkpoint_stale", "The pinned Host baseline changed."); }
function assertReviewedSource(input, actualManifestHash) {
  if (input.reviewedManifestHash !== undefined && input.reviewedManifestHash !== actualManifestHash)
    fail("checkpoint_review_changed", "Saved Project files changed since review. Preview them again before preparing.");
}
function contains(parent, child) {
  const relative = path.relative(parent, child);
  return relative === "" || (!path.isAbsolute(relative) && relative !== ".." && !relative.startsWith(".." + path.sep));
}

async function readPinned(input, pin) {
    const { launchSettingsPath, launchSettingsDigest, projectUuid } = input;
    const launch = await loadLaunchSettings(launchSettingsPath, { requireSeedSource: true });
    if (launch.digest !== launchSettingsDigest || launch.settings.projectUuid !== projectUuid) stale();
    const [source, published] = await Promise.all([
      readUnityProjectDescriptor(launch.sourceProjectRoot, {
        explicitPath: launch.projectDescriptorPath, expectedProjectUuid: projectUuid, required: true,
      }),
      readPublishedBaseline({ managedRoot: launch.managedRoot, projectUuid }),
    ]);
    if (!matches(source.descriptor, pin) || !matches(published, pin)) stale();
    return { launch, source, published };
  }
async function readPinnedCommitted(input,pin,{expectedManifestHash,expectedDescriptorHash}){
  const {launchSettingsPath,launchSettingsDigest,projectUuid}=input;
  const launch=await loadLaunchSettings(launchSettingsPath,{requireSeedSource:true});
  if(launch.digest!==launchSettingsDigest||launch.settings.projectUuid!==projectUuid)stale();
  const [source,published]=await Promise.all([
    readUnityProjectDescriptor(launch.sourceProjectRoot,{explicitPath:launch.projectDescriptorPath,expectedProjectUuid:projectUuid,required:true}),
    readPublishedBaseline({managedRoot:launch.managedRoot,projectUuid}),
  ]);
  const successor={projectUuid,revision:pin.revision+1,manifestHash:expectedManifestHash,descriptorHash:expectedDescriptorHash};
  if(!matches(published,successor)||(!matches(source.descriptor,pin)&&!matches(source.descriptor,successor)))stale();
  return {launch,source,published};
}
async function inspectPrivateRoot(directory, launch) {
  const root = await assertNoRedirectedDirectorySegments(directory);
  const hostRoots = await Promise.all([launch.managedRoot, launch.sourceProjectRoot]
    .map(p => assertNoRedirectedDirectorySegments(p)));
  const info = await lstat(root);
  if (!isOwnerStorageDirectory(info) ||
      hostRoots.some(p => contains(p, root) || contains(root, p)) ||
      contains(root, launch.filePath)) {
    fail("invalid_checkpoint_directory", "Checkpoint requires its own private directory outside the Host project and cache.");
  }
  return { root, info };
}

async function entryOrMissing(filename) {
  return lstat(filename, { bigint: true }).catch(error => {
    if (error.code !== "ENOENT") throw error;
    return null;
  });
}

// Validate the complete, bounded staging layout before deleting anything.
// Never recurse through an unfamiliar entry, link or nested directory.
async function retireStagedChunks(chunkRoot, identity, refuse) {
  const buckets = [];
  let count = 0;
  const owned = info => isOwnedStorageEntry(info) && info.dev === identity.dev;
  function safeFile(info, expected) {
    return isOwnerStorageFile(info) && owned(info) && (!expected || (info.ino === expected.ino && info.dev === expected.dev));
  }
  async function unchangedDirectory(target, expected) {
    const current = await lstat(target, { bigint: true });
    if (!sameDirectory(current, expected) || !owned(current)) refuse();
  }
  await unchangedDirectory(chunkRoot, identity);
  for await (const entry of await opendir(chunkRoot)) {
    if (!/^[a-f0-9]{2}$/.test(entry.name) || !entry.isDirectory()) refuse();
    const full = path.join(chunkRoot, entry.name);
    const info = await lstat(full, { bigint: true });
    if (!isOwnerStorageDirectory(info) || !owned(info)) refuse();
    const files = [];
    for await (const child of await opendir(full)) {
      const validName = /^[a-f0-9]{64}(?:\.[1-9][0-9]*\.[a-f0-9-]{36}\.tmp)?$/.test(child.name) &&
        child.name.startsWith(entry.name);
      if (++count > 65_536 || !validName || !child.isFile()) refuse();
      const filename = path.join(full, child.name);
      const found = await lstat(filename, { bigint: true });
      if (!safeFile(found)) refuse();
      files.push({ filename, found });
    }
    buckets.push({ full, info, files });
  }
  await unchangedDirectory(chunkRoot, identity);
  for (const { full, info, files } of buckets) {
    await unchangedDirectory(full, info);
    for (const { filename, found } of files) {
      if (!safeFile(await lstat(filename, { bigint: true }), found)) refuse();
      await unlink(filename);
    }
    await rmdir(full);
  }
  await rmdir(chunkRoot);
}

async function reserveChunkAttempt(root, info, pin, launchSettingsDigest) {
  const markerPath = path.join(root, ".prepare-chunks.json");
  const chunkRoot = path.join(root, "chunks");
  const bytes = Buffer.from(JSON.stringify({ schemaVersion: 1, rootDev: String(info.dev),
    rootIno: String(info.ino), pin, launchSettingsDigest }));
  const uncertain = () => fail("checkpoint_slot_occupied", "A private checkpoint or unrecognized local preparation is present.");
  await assertNoRedirectedDirectorySegments(root);
  if (!sameDirectory(info, await lstat(root))) uncertain();
  const marker = await entryOrMissing(markerPath);
  const chunks = await entryOrMissing(chunkRoot);
  if (marker) {
    const regularOwner = entry => isOwnerStorageFile(entry) && entry.size === BigInt(bytes.length);
    if (!regularOwner(marker)) uncertain();
    const handle = await openPrivateStorageRead(markerPath);
    try {
      const opened = await handle.stat({ bigint: true });
      const buffer = Buffer.alloc(bytes.length + 1);
      if (!regularOwner(opened) || marker.ino !== opened.ino || marker.dev !== opened.dev ||
          (await handle.read(buffer, 0, buffer.length, 0)).bytesRead !== bytes.length ||
          !bytes.equals(buffer.subarray(0, bytes.length))) uncertain();
    } finally { await handle.close(); }
    if (chunks) {
      await assertNoRedirectedDirectorySegments(chunkRoot);
      const current = await entryOrMissing(chunkRoot);
      if (!current || !sameDirectory(chunks, current) || !isOwnerStorageDirectory(current) || await entryOrMissing(path.join(root, "candidate.json")))
        uncertain();
      // No candidate record exists and this exact reservation is ours. The
      // process-bound lock excludes a live writer; only discard its staging.
      await retireStagedChunks(chunkRoot, current, uncertain);
    }
    return markerPath;
  }
  if (chunks) uncertain(); // Never claim pre-existing, unmarked content.
  const temporary = `${markerPath}.${randomUUID()}.tmp`;
  try {
    const handle = await open(temporary, "wx", 0o600);
    try { await handle.writeFile(bytes); await handle.sync(); }
    finally { await handle.close(); }
    await rename(temporary, markerPath);
  } finally { await rm(temporary, { force: true }); }
  return markerPath;
}

// Internal, single-slot primitive. Caller must supply a dedicated private
// directory. Deliberately no overwrite, promotion, deletion, or network API.
export async function preparePrivateHostCheckpoint(input, { directory, maxChunkBytes, signal }) {
  requireLinuxPrivateStorage();
  const { launchSettingsDigest, projectUuid, revision, manifestHash, descriptorHash } = input;
  const pin = { projectUuid, revision, manifestHash, descriptorHash };
  if (!UUID_PATTERN.test(projectUuid ?? "") || ![launchSettingsDigest, manifestHash, descriptorHash]
    .every(value => typeof value === "string" && SHA256_PATTERN.test(value)) ||
    !Number.isSafeInteger(revision) || revision < 1 || revision === Number.MAX_SAFE_INTEGER ||
    !Number.isSafeInteger(maxChunkBytes) || maxChunkBytes <= 0) {
    fail("invalid_host_checkpoint_request", "Exact baseline and local chunk budget are required.");
  }
  signal?.throwIfAborted();
  const before = await readPinned(input, pin);
  const { launch } = before;
  const { root, info } = await inspectPrivateRoot(directory, launch);
  const approved = await loadStoredPublication({ managedRoot: launch.managedRoot,
    projectId: launch.settings.projectId, projectUuid, manifestHash, requireApproved: true });
  if (!matches(approved.descriptor, pin) || approved.descriptor.ownerKeyId !== before.published.ownerKeyId ||
      approved.descriptor.unityVersion !== before.source.descriptor.unityVersion) stale();
  const engine = new ProjectPeerEngine({ managedRoot: launch.managedRoot });
  const owner = await loadIdentity(engine.ownerKeyPath(projectUuid));
  if (owner.keyId !== approved.descriptor.ownerKeyId || owner.publicKey !== approved.descriptor.ownerPublicKey) stale();
  return withProcessBoundLock(path.join(root, ".prepare.lock"), async () => {
    const chunkRoot = path.join(root, "chunks");
    if (await entryOrMissing(path.join(root, "candidate.json"))) {
      fail("checkpoint_slot_occupied", "A private checkpoint is already present.");
    }
    signal?.throwIfAborted();
    const markerPath = await reserveChunkAttempt(root, info, pin, launchSettingsDigest);
    await mkdir(chunkRoot, { mode: 0o700 });
    const chunkIdentity = await lstat(chunkRoot, { bigint: true });
    async function assertPrivateDirectories() {
      await assertNoRedirectedDirectorySegments(chunkRoot);
      if (!sameDirectory(info, await lstat(root)) || !sameDirectory(chunkIdentity, await lstat(chunkRoot, { bigint: true }))) {
        fail("checkpoint_directory_changed", "Private checkpoint directory changed during preparation.");
      }
    }
    const store = new PrivateCheckpointChunkStore(chunkRoot);
    let written = 0;
    const countedChunks = new Set();
    let committing = false;
    let recovery;
    try {
      await assertPrivateDirectories();
      const scan = store => buildManifest({ projectRoot: launch.sourceProjectRoot, projectUuid,
        baselineRevision: revision + 1, chunkSize: approved.manifest.chunkSize, store,
        checkPublicationBudget: true, signal, retainSourceCheck: true });
      const candidate = await scan({ async put(bytes, hash) {
        // The private content-addressed store writes identical chunks once.
        // Count unique payload bytes, not the sum of file references. Keep
        // ChunkStore.put's full hash verification on every reference.
        if (!countedChunks.has(hash)) {
          written += bytes.length;
          if (written > maxChunkBytes) fail("checkpoint_storage_budget", "Private checkpoint exceeds the local chunk budget.");
          countedChunks.add(hash);
        }
        // ChunkStore's general-use bucket creation uses the process umask.
        // Give private staging buckets an explicit restrictive mode instead.
        await mkdir(path.dirname(store.pathForHash(hash)), { recursive: true, mode: 0o700 });
        await store.put(bytes, hash);
      } });
      assertReviewedSource(input, candidate.manifestHash);
      if (isDeepStrictEqual(candidate.manifest.files, approved.manifest.files)) {
        fail("checkpoint_no_saved_changes", "The approved baseline already contains these files.");
      }
      const descriptor = createDescriptor({ projectId: launch.settings.projectId, projectUuid,
        baselineRevision: revision + 1, manifestHash: candidate.manifestHash,
        unityVersion: approved.descriptor.unityVersion, ownerIdentity: owner });
      assertPublicationMetadataFits({ descriptor, manifest: candidate.manifest });
      const record = Buffer.from(JSON.stringify({ schemaVersion: 1, pin, launchSettingsDigest,
        descriptor, manifest: candidate.manifest }));
      recovery = { expectedManifestHash: candidate.manifestHash, expectedDescriptorHash: descriptor.descriptorHash };
      await replacePrivateCheckpointRecord(root, record, {
        maxBytes: 2 * SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, signal,
        async verify(bytes) {
          await assertPrivateDirectories();
          const staged = JSON.parse(bytes);
          validateDescriptor(staged.descriptor, { expectedProjectId: launch.settings.projectId,
            expectedProjectUuid: projectUuid, trustedOwnerKeyId: approved.descriptor.ownerKeyId,
            expectedManifestHash: candidate.manifestHash });
          validateManifest(staged.manifest, { expectedProjectUuid: projectUuid, expectedManifestHash: candidate.manifestHash });
          await verifyPrivateCheckpointContent(staged.manifest, store, signal);
          const fresh = await scan({ put() {} });
          if (fresh.manifestHash !== candidate.manifestHash) stale();
          const after = await readPinned(input, pin);
          if (!isDeepStrictEqual(after.published, before.published) || after.source.digest !== before.source.digest) stale();
          await fresh.assertSourceUnchanged(signal);
          // From here a commit may have occurred even if lock cleanup reports
          // failure. Preserve the chunks for explicit later inspection.
          await assertPrivateDirectories();
          committing = true;
        },
      });
      return { state: "prepared_locally", shared: false, revision: revision + 1,
        manifestHash: candidate.manifestHash, descriptorHash: descriptor.descriptorHash };
    } catch (error) {
      if (committing) throw Object.assign(new Error("Private candidate commit needs exact readback.", { cause: error }),
        { code: "checkpoint_commit_unconfirmed", recovery: Object.freeze(recovery) });
      throw error;
    } finally {
      // Containment check for cooperative callers, not a defense against an
      // adversarial same-UID rename between checks and filesystem operations.
      if (!committing && await assertPrivateDirectories().then(() => true, () => false)) {
        const retired = await retireStagedChunks(chunkRoot, chunkIdentity,
          () => fail("checkpoint_slot_occupied", "Private staging contains unrecognized local data."))
          .then(() => true, () => false);
        if (retired) await rm(markerPath, { force: true });
      }
    }
  }, { busyCode: "checkpoint_slot_occupied", busyMessage: "A private checkpoint is being prepared." });
}

// Resolve an ambiguous commit without creating a lock, repairing any chunk,
// or publishing the candidate. Both expected hashes come from the attempt.
export function readPrivateHostCheckpoint(input, options) {
  return readCandidate(input, options, "read");
}

// After lost stdout, authenticate the one committed slot against the exact
// approved baseline. This discovers a candidate, not a specific attempt ID.
export function recoverPrivateHostCheckpoint(input, { directory, signal }) {
  return readCandidate(input, { directory, signal }, "recover");
}

// Verify the exact private candidate against a fresh saved-source scan. This
// is a point-in-time comparison, not a reservation or permission to publish.
export function checkPrivateHostCheckpoint(input, options) {
  return readCandidate(input, options, "check-current");
}

// Review the persisted, verified successor only if it still matches the saved
// source. This is not a reservation, publication approval or active-session cut.
export function reviewPrivateHostCheckpoint(input, options) {
  return readCandidate(input, options, "review");
}

function readinessContext(input, descriptor) {
  return {projectId:descriptor.projectId,projectUuid:descriptor.projectUuid,
    previousDescriptorHash:input.descriptorHash,candidateDescriptorHash:descriptor.descriptorHash,
    candidateManifestHash:descriptor.manifestHash,revision:descriptor.baselineRevision,
    ownerKeyId:descriptor.ownerKeyId,publisherKeyId:descriptor.publisherKeyId};
}

// Only issue a new round from the actual saved, signed successor. The
// participant keys and stage IDs must have been separately enrolled by the
// Owner; no network discovery or activation occurs.
export async function createPrivateHostReadinessRound(input, options, participants) {
  input={...input};
  options={...options};
  participants=structuredClone(participants);
  const {descriptor,launch}=await readCandidate(input,options,"readiness");
  const owner=await loadIdentity(new ProjectPeerEngine({managedRoot:launch.managedRoot}).ownerKeyPath(descriptor.projectUuid));
  if (owner.keyId !== descriptor.ownerKeyId || owner.publicKey !== descriptor.ownerPublicKey) stale();
  options.signal?.throwIfAborted();
  return createPrivateReadinessRound({context:readinessContext(input,descriptor),participants,ownerIdentity:owner});
}

// Host rechecks its exact reviewed source, then verifies the complete Owner
// round against a locally retained roster and round ID. Even complete matching
// observations do not freeze the Editors or establish a durable server cut.
export async function reviewPrivateHostReadiness(input, options, proof) {
  const { expectedRoster, expectedRoundId, challenge, receipts } = structuredClone(proof);
  input={...input};
  options={...options};
  const {descriptor}=await readCandidate(input,options,"readiness");
  options.signal?.throwIfAborted();
  const result=verifyPrivateReadinessSet({challenge,expectedRoster,expectedRoundId,receipts,
    expectedContext:readinessContext(input,descriptor)});
  return {...result,hostSavedCandidateMatches:true};
}

async function readCandidate(input, { directory, expectedManifestHash, expectedDescriptorHash, signal }, mode) {
  requireLinuxPrivateStorage();
  const recover = mode === "recover";
  const review = mode === "review";
  const committed=mode==="committed";
  const exportBundle = mode === "export" || committed;
  const checkCurrent = review || exportBundle || mode === "check-current" || mode === "readiness";
  const { projectUuid, launchSettingsDigest, revision, manifestHash, descriptorHash } = input;
  const pin = { projectUuid, revision, manifestHash, descriptorHash };
  const supplied = [launchSettingsDigest, manifestHash, descriptorHash];
  if (!recover) supplied.push(expectedManifestHash, expectedDescriptorHash);
  if (!UUID_PATTERN.test(projectUuid ?? "") ||
      !supplied.every(value => typeof value === "string" && SHA256_PATTERN.test(value)) ||
      !Number.isSafeInteger(revision) || revision < 1 || revision === Number.MAX_SAFE_INTEGER) {
    fail("invalid_host_checkpoint_request", "Exact baseline and candidate digests are required.");
  }
  signal?.throwIfAborted();
  const pinned=()=>committed?readPinnedCommitted(input,pin,{expectedManifestHash,expectedDescriptorHash}):readPinned(input,pin);
  const before = await pinned();
  const { launch } = before;
  const { root, info } = await inspectPrivateRoot(directory, launch);
  const approved = await loadStoredPublication({ managedRoot: launch.managedRoot,
    projectId: launch.settings.projectId, projectUuid, manifestHash, descriptorHash, requireApproved: !committed });
  if (!matches(approved.descriptor, pin) || approved.descriptor.ownerKeyId !== before.published.ownerKeyId ||
      approved.descriptor.unityVersion !== before.source.descriptor.unityVersion) stale();

  const filePath = path.join(root, "candidate.json");
  const chunkPath = await assertNoRedirectedDirectorySegments(path.join(root, "chunks"));
  const chunks = await lstat(chunkPath);
  if (!isOwnerStorageDirectory(chunks))
    fail("invalid_checkpoint_directory", "Unsafe private checkpoint chunk directory.");
  const sameFile = (a, b) => isOwnerStorageFile(a) && isOwnerStorageFile(b) && a.dev === b.dev && a.ino === b.ino &&
    a.size === b.size && a.uid === b.uid && a.mode === b.mode;
  const bad = () => fail("invalid_checkpoint_record", "Private checkpoint record is invalid or changed.");
  const limit = 2 * SIGNED_PUBLICATION_METADATA_LIMIT_BYTES;
  const initial = await lstat(filePath);
  if (!isOwnerStorageFile(initial) ||
      initial.size < 1 || initial.size > limit) bad();
  const handle = await openPrivateStorageRead(filePath);
  try {
    const read = async () => {
      if (!sameFile(initial, await handle.stat())) bad();
      const bytes = Buffer.alloc(initial.size + 1);
      let offset = 0;
      while (offset < bytes.length) {
        const { bytesRead } = await handle.read(bytes, offset, bytes.length - offset, offset);
        if (!bytesRead) break;
        offset += bytesRead;
      }
      if (offset !== initial.size || !sameFile(initial, await handle.stat())) bad();
      return bytes.subarray(0, offset);
    };
    const bytes = await read();
    let staged;
    try { staged = JSON.parse(bytes); } catch { bad(); }
    if (staged?.schemaVersion !== 1 || !isDeepStrictEqual(staged.pin, pin) ||
        staged.launchSettingsDigest !== launchSettingsDigest ||
        (!recover && staged.descriptor?.descriptorHash !== expectedDescriptorHash) ||
        staged.descriptor?.baselineRevision !== revision + 1 ||
        staged.manifest?.baselineRevision !== revision + 1 ||
        staged.descriptor?.unityVersion !== approved.descriptor.unityVersion ||
        staged.descriptor?.ownerPublicKey !== approved.descriptor.ownerPublicKey) bad();
    const verifiedManifestHash = recover ? staged.descriptor.manifestHash : expectedManifestHash;
    validateDescriptor(staged.descriptor, { expectedProjectId: launch.settings.projectId,
      expectedProjectUuid: projectUuid, trustedOwnerKeyId: approved.descriptor.ownerKeyId,
      expectedManifestHash: verifiedManifestHash });
    validateManifest(staged.manifest, { expectedProjectUuid: projectUuid, expectedManifestHash: verifiedManifestHash });
    const store = new PrivateCheckpointChunkStore(chunkPath);
    await verifyPrivateCheckpointContent(staged.manifest, store, signal);
    const current = checkCurrent
      ? await buildManifest({ projectRoot: launch.sourceProjectRoot, projectUuid,
        baselineRevision: revision + 1, chunkSize: approved.manifest.chunkSize,
        store: { put() {} }, checkPublicationBudget: true, signal, retainSourceCheck: true })
      : null;
    const summary = review && current.manifestHash === verifiedManifestHash
      ? summarizeCheckpointReview(new ProjectPeerEngine({ managedRoot: launch.managedRoot }),
        approved.manifest, staged.manifest)
      : null;
    const after = await pinned();
    if (!isDeepStrictEqual(after.published, before.published) || after.source.digest !== before.source.digest) stale();
    await assertNoRedirectedDirectorySegments(chunkPath);
    if (!sameDirectory(info, await lstat(root)) || !sameDirectory(chunks, await lstat(chunkPath)) ||
        !sameFile(initial, await lstat(filePath)) || !bytes.equals(await read())) bad();
    if (current) {
      let fileDelta;
      if (current.manifestHash !== verifiedManifestHash) {
        const engine = new ProjectPeerEngine({ managedRoot: launch.managedRoot });
        const { addedCount, changedCount, deletedCount } =
          engine.summarizePublicationChanges(current.manifest, staged.manifest);
        fileDelta = { added: addedCount, changed: changedCount, deleted: deletedCount };
      }
      await current.assertSourceUnchanged(signal);
      if (fileDelta)
        fail("checkpoint_source_differs", "Saved Project files differ from the private checkpoint.", { fileDelta });
    }
    signal?.throwIfAborted();
    if (exportBundle) return { descriptor: staged.descriptor, manifest: staged.manifest, store, root, launch, source:before.source, published:before.published };
    if (mode === "readiness") return {descriptor:staged.descriptor,launch};
    if (review) {
      return { state: "private_review_ready", shared: false, baseline: pin,
        candidate: { revision: revision + 1, manifestHash: verifiedManifestHash,
          descriptorHash: staged.descriptor.descriptorHash }, ...summary };
    }
    return { state: checkCurrent ? "source_matches_candidate" : recover ? "recovered_locally" : "prepared_locally",
      shared: false, revision: revision + 1,
      manifestHash: verifiedManifestHash, descriptorHash: staged.descriptor.descriptorHash };
  } finally { await handle.close(); }
}

// A local, explicitly chosen hand-carried bundle only: neither Seed nor
// Guest active-pointer selection is authorized by this operation.
export async function exportPrivateHostCheckpoint(input, { bundleRoot, ...options }) {
  const { descriptor, manifest, store, root, launch } = await readCandidate(input, options, "export");
  const chunks = assertPrivateTransitionMetadata(descriptor, manifest);
  if (typeof bundleRoot !== "string" || !path.isAbsolute(bundleRoot) ||
      path.resolve(bundleRoot) !== bundleRoot || [root, launch.managedRoot, launch.sourceProjectRoot, launch.filePath]
        .some(other => contains(other, bundleRoot) || contains(bundleRoot, other))) {
    fail("invalid_checkpoint_directory", "Use a distinct private bundle folder outside Host source, cache and checkpoint.");
  }
  const parent = await assertNoRedirectedDirectorySegments(path.dirname(bundleRoot));
  const parentInfo = await lstat(parent);
  if (!isOwnerStorageDirectory(parentInfo))
    fail("invalid_checkpoint_directory", "Bundle parent must be an existing owner-private directory.");
  options.signal?.throwIfAborted();
  try { await mkdir(bundleRoot, { mode: 0o700 }); }
  catch (error) {
    if (error.code === "EEXIST") fail("checkpoint_bundle_occupied", "The bundle directory already exists.");
    throw error;
  }
  const bundleInfo = await lstat(bundleRoot);
  const chunkRoot = path.join(bundleRoot, "chunks");
  await mkdir(chunkRoot, { mode: 0o700 });
  const chunkInfo = await lstat(chunkRoot);
  const verifyDestination = async () => {
    await assertNoRedirectedDirectorySegments(chunkRoot);
    if (!sameDirectory(parentInfo, await lstat(parent)) ||
        !sameDirectory(bundleInfo, await lstat(bundleRoot)) ||
        !sameDirectory(chunkInfo, await lstat(chunkRoot)))
      fail("checkpoint_directory_changed", "Bundle path changed during export.");
    options.signal?.throwIfAborted();
  };
  const target = new PrivateCheckpointChunkStore(chunkRoot);
  for (const { hash, size } of chunks) {
    await verifyDestination();
    await mkdir(path.dirname(target.pathForHash(hash)), { recursive: true, mode: 0o700 });
    await target.put(await store.read(hash, size), hash);
  }
  // Verify exported file hashes, not just individual chunk digests.
  for (const file of manifest.files) {
    let size = 0;
    const hash = createHash("sha256");
    for (const chunk of file.chunks) {
      await verifyDestination();
      const bytes = await target.read(chunk.hash, chunk.size);
      size += bytes.length;
      hash.update(bytes);
    }
    if (size !== file.size || hash.digest("hex") !== file.fileHash)
      fail("checkpoint_content_changed", "Exported file content failed verification.");
  }
  await verifyDestination();
  await writePublicationMetadata(path.join(bundleRoot, "manifest.json"), manifest, { isManifest: true });
  // Fresh exact source and A pin after all bytes were copied. If anything
  // changed, leave the incomplete private bundle without a descriptor.
  const rechecked = await readCandidate(input, options, "export");
  if (!isDeepStrictEqual(rechecked.descriptor, descriptor) || !isDeepStrictEqual(rechecked.manifest, manifest)) stale();
  await verifyDestination();
  await writePublicationMetadata(path.join(bundleRoot, "descriptor.json"), descriptor);
  await syncDirectory(bundleRoot);
  return { state: "private_candidate_exported", shared: false, editorResumePermitted: false,
    revision: descriptor.baselineRevision, manifestHash: descriptor.manifestHash, descriptorHash: descriptor.descriptorHash };
}

// A durable intent is a historical observation only. It is stored beside
// (not inside) the candidate payload, with no shared pointer or B route.
// The next transition must acquire a new offline fence and validate A again.
const transitionLimit = 256 * 1024;
const transitionKind = "teamforge-private-offline-transition-intent-v1";
const intentFailure = () => fail("private_transition_intent_conflict",
  "The private transition intent is invalid, occupied or differs from this exact review.");
const intentText = body => JSON.stringify(body);
const boundedIdentity = v => typeof v === "string" && v.length > 0 && v.length <= 256 && v.isWellFormed();
function normalizeCut(descriptor, cut) {
  if (!Array.isArray(cut) || !cut.length || cut.length > 1024) intentFailure();
  const seen = new Set();
  const rows = cut.map(row => {
    const {scope,epoch,lineageId,revision,checksum} = row ?? {};
    if (scope?.projectUuid !== descriptor.projectUuid || scope?.projectId !== descriptor.projectId ||
        !boundedIdentity(scope.sessionId) || !boundedIdentity(epoch) || !boundedIdentity(lineageId) ||
        !Number.isSafeInteger(revision) || revision < 0 || typeof checksum !== "string" ||
        !SHA256_PATTERN.test(checksum) || seen.has(scope.sessionId)) intentFailure();
    seen.add(scope.sessionId);
    return {scope:{projectId:scope.projectId,sessionId:scope.sessionId,projectUuid:scope.projectUuid},
      epoch,lineageId,revision,checksum};
  });
  return rows.sort((a,b) => a.scope.sessionId < b.scope.sessionId ? -1 : a.scope.sessionId > b.scope.sessionId ? 1 : 0);
}
async function intentDirectory(root, create) {
  const directory = path.join(root, ".offline-transition");
  if (create) await mkdir(directory, {mode:0o700}).catch(error => {
    if (error.code !== "EEXIST") throw error;
  });
  await assertNoRedirectedDirectorySegments(directory);
  const info = await lstat(directory);
  if (!isOwnerStorageDirectory(info)) intentFailure();
  return {directory,info};
}
async function readPrivateTransitionRecord(filename) {
  const initial = await entryOrMissing(filename);
  if (!initial) return null;
  if (!isOwnerStorageFile(initial) || initial.size < 1n || initial.size > BigInt(transitionLimit)) intentFailure();
  const handle = await openPrivateStorageRead(filename);
  let record;
  try {
    const opened = await handle.stat({bigint:true});
    if (!isOwnerStorageFile(opened) || opened.dev !== initial.dev || opened.ino !== initial.ino || opened.size !== initial.size) intentFailure();
    const buffer=Buffer.alloc(Number(initial.size)+1);
    let offset=0;
    while(offset<buffer.length) {
      const {bytesRead}=await handle.read(buffer,offset,buffer.length-offset,offset);
      if(!bytesRead) break;
      offset+=bytesRead;
    }
    const after=await entryOrMissing(filename);
    if(offset!==Number(initial.size) || !isOwnerStorageFile(after) || after.dev!==initial.dev || after.ino!==initial.ino ||
        after.size!==initial.size) intentFailure();
    try { record=JSON.parse(buffer.subarray(0,offset)); } catch { intentFailure(); }
  } finally { await handle.close(); }
  return record;
}

async function readIntentRecord(directory, descriptor, input) {
  const record=await readPrivateTransitionRecord(path.join(directory,"candidate.json"));
  return record ? validateHistoricalIntentRecord(record,descriptor,input) : null;
}
function validateHistoricalIntentRecord(record,descriptor,input) {
  const {body,signature}=record ?? {};
  if (body?.kind!==transitionKind || !verifyText(descriptor.ownerPublicKey,intentText(body),signature) ||
      body.previousDescriptorHash!==input.descriptorHash || body.previousManifestHash!==input.manifestHash ||
      body.launchSettingsDigest!==input.launchSettingsDigest || body.projectUuid!==descriptor.projectUuid ||
      body.projectId!==descriptor.projectId || body.candidateDescriptorHash!==descriptor.descriptorHash ||
      body.candidateManifestHash!==descriptor.manifestHash || body.revision!==descriptor.baselineRevision ||
      body.phase!=="historical_offline_preparation" ||
      !Number.isSafeInteger(body.observedAt) || body.observedAt<=0 ||
      !isDeepStrictEqual(body.checkpoints,normalizeCut(descriptor,body.checkpoints))) intentFailure();
  // A signed past round is inspected at its observation time, never accepted
  // as a currently fresh readiness challenge or permission to activate.
  verifyPrivateReadinessSet({...body.proof,expectedContext:readinessContext(input,descriptor),now:body.observedAt});
  return body;
}
function historicalIntent(body) {
  return {state:"private_transition_prepared",roundId:body.proof.expectedRoundId,
    previousDescriptorHash:body.previousDescriptorHash,candidateDescriptorHash:body.candidateDescriptorHash,
    candidateManifestHash:body.candidateManifestHash,checkpoints:body.checkpoints,
    historicalOnly:true,freshOfflineCutRequired:true,commitPermitted:false,editorResumePermitted:false};
}

function buildHistoricalIntent(input,descriptor,proof,checkpoints,observedAt) {
  verifyPrivateReadinessSet({...proof,expectedContext:readinessContext(input,descriptor),now:observedAt});
  return {kind:transitionKind,phase:"historical_offline_preparation",projectId:descriptor.projectId,
    projectUuid:descriptor.projectUuid,previousDescriptorHash:input.descriptorHash,previousManifestHash:input.manifestHash,
    launchSettingsDigest:input.launchSettingsDigest,candidateDescriptorHash:descriptor.descriptorHash,
    candidateManifestHash:descriptor.manifestHash,revision:descriptor.baselineRevision,observedAt,
    proof:{challenge:proof.challenge,expectedRoster:[...proof.expectedRoster].sort((a,b)=>a.participantId<b.participantId?-1:a.participantId>b.participantId?1:0),
      expectedRoundId:proof.expectedRoundId,receipts:[...proof.receipts].sort((a,b)=>a.participantId<b.participantId?-1:a.participantId>b.participantId?1:0)},
    checkpoints:normalizeCut(descriptor,checkpoints)};
}
// Called only from the owner-local Host's verified fenced observation. It
// never creates a B Session database, publishes anything or authorizes resume.
export async function persistPrivateOfflineTransition(input, options, proof, checkpoints) {
  input={...input}; options={...options}; proof=structuredClone(proof); checkpoints=structuredClone(checkpoints);
  const {descriptor,launch,root}=await readCandidate(input,options,"export");
  const rootInfo=await lstat(root);
  const owner=await loadIdentity(new ProjectPeerEngine({managedRoot:launch.managedRoot}).ownerKeyPath(descriptor.projectUuid));
  if(owner.keyId!==descriptor.ownerKeyId || owner.publicKey!==descriptor.ownerPublicKey) stale();
  const body=buildHistoricalIntent(input,descriptor,proof,checkpoints,Date.now());
  const {directory,info}=await intentDirectory(root,true);
  const checkDirectory=async()=>{
    await assertNoRedirectedDirectorySegments(directory);
    if(!sameDirectory(info,await lstat(directory)) || !sameDirectory(rootInfo,await lstat(root))) intentFailure();
  };
  return withProcessBoundLock(path.join(directory,".intent.lock"),async()=>{
    await checkDirectory();
    const current=await readIntentRecord(directory,descriptor,input);
    if(current) {
      // Retry exactly the same round/cut, preserving the prior signed bytes.
      if(!isDeepStrictEqual({...body,observedAt:current.observedAt},current)) intentFailure();
    } else {
      const bytes=Buffer.from(JSON.stringify({body,signature:signText(owner,intentText(body))}));
      await replacePrivateCheckpointRecord(directory,bytes,{maxBytes:transitionLimit,signal:options.signal,
        async verify(saved) {
          if(!saved.equals(bytes)) intentFailure();
          await checkDirectory();
          const checked=await readCandidate(input,options,"export");
          if(!isDeepStrictEqual(checked.descriptor,descriptor) || checked.root!==root) stale();
          await checkDirectory();
          verifyPrivateReadinessSet({...proof,expectedContext:readinessContext(input,descriptor),now:Date.now()});
        }});
    }
    // Existing helper syncs file data before rename. Flush both directory
    // entries; a process crash after rename may be safely retried.
    await syncDirectory(directory);
    await syncDirectory(root);
    await checkDirectory();
    const retained=await readIntentRecord(directory,descriptor,input);
    if(!retained || !isDeepStrictEqual({...body,observedAt:retained.observedAt},retained)) intentFailure();
    return historicalIntent(retained);
  },{busyCode:"checkpoint_busy",busyMessage:"Another private transition preparation is active."});
}

export async function readPrivateOfflineTransition(input,options) {
  const {descriptor,root}=await readCandidate(input,options,"export");
  const {directory,info}=await intentDirectory(root,false);
  const body=await readIntentRecord(directory,descriptor,input);
  await assertNoRedirectedDirectorySegments(directory);
  if(!body || !sameDirectory(info,await lstat(directory))) intentFailure();
  return historicalIntent(body);
}

// Build the actual empty B generation in owner-private storage using the
// same SQLite schema/binding as the Coordinator. Never create a managed
// generation route or start a writer here. The directory becomes visible
// only after the store is closed, verified and synced.
export async function preparePrivateOfflineGeneration(input,options) {
  input={...input}; options={...options};
  const {descriptor,root}=await readCandidate(input,options,"export");
  const {directory,info}=await intentDirectory(root,false);
  const databaseName="durable-sessions.sqlite";
  const generation=path.join(directory,"generation");
  const {openDurableSessionStore,verifyEmptyDurableSessionGeneration}=await import("../../server/src/durable-session-store.mjs");
  const reject=()=>fail("private_generation_conflict","The private successor Session generation is unavailable or not empty.");
  async function checkParent() {
    await assertNoRedirectedDirectorySegments(directory);
    if(!sameDirectory(info,await lstat(directory))) reject();
    const current=await readIntentRecord(directory,descriptor,input);
    if(!current) reject();
    return current;
  }
  async function verifyGeneration(target) {
    await assertNoRedirectedDirectorySegments(target);
    const dir=await lstat(target);
    if(!isOwnerStorageDirectory(dir)) reject();
    // The only expected entry is the closed, unaliased database. A WAL,
    // temporary file or foreign entry in the final directory is ambiguous.
    let count=0;
    for await(const entry of await opendir(target)) {
      if(entry.name!==databaseName || !entry.isFile() || ++count!==1) reject();
    }
    if(count!==1) reject();
    const database=path.join(target,databaseName);
    const prior=await lstat(database,{bigint:true});
    if(!isOwnerStorageFile(prior) || prior.size<=0n) reject();
    try { verifyEmptyDurableSessionGeneration(database,descriptor.descriptorHash); }
    catch { reject(); }
    const after=await lstat(database,{bigint:true});
    if(prior.dev!==after.dev || prior.ino!==after.ino || !sameDirectory(dir,await lstat(target))) reject();
    const handle=await openPrivateStorageRead(database,{nonBlocking:false});
    try { await handle.sync(); } finally { await handle.close(); }
    await syncDirectory(target);
  }
  return withProcessBoundLock(path.join(directory,".generation.lock"),async()=>{
    const initial=await checkParent();
    const existing=await entryOrMissing(generation);
    if(!existing) {
      const staging=path.join(directory,`.generation-${randomUUID()}.tmp`);
      await mkdir(staging,{mode:0o700});
      const database=path.join(staging,databaseName);
      const store=openDurableSessionStore({filePath:database,
        generationDescriptorHash:descriptor.descriptorHash});
      try { if(store.loadAll().length!==0) reject(); }
      finally { store.close(); }
      await verifyGeneration(staging);
      // A failed attempt leaves only its private, random staging directory.
      // The process lock and last existence check protect cooperating writers.
      // Linux rename cannot replace a nonempty directory; an unrelated local
      // same-UID process racing an empty directory is outside this lock.
      const rechecked=await readCandidate(input,options,"export");
      if(!isDeepStrictEqual(rechecked.descriptor,descriptor) ||
          !isDeepStrictEqual(await checkParent(),initial) ||
          await entryOrMissing(generation)) reject();
      options.signal?.throwIfAborted();
      await rename(staging,generation);
    }
    await verifyGeneration(generation);
    await syncDirectory(directory);
    if(!isDeepStrictEqual(await checkParent(),initial)) reject();
    return {...historicalIntent(initial),generationPrepared:true,
      generationDescriptorHash:descriptor.descriptorHash};
  },{busyCode:"checkpoint_busy",busyMessage:"Another private Session generation preparation is active."});
}

// Stage the exact signed B in the managed cache after the offline observation.
// This operation does not select, approve, seed or activate B. A historical
// observation is only provenance; a subsequent cutover needs fresh authority.
export async function stagePrivateManagedDraft(input, options) {
  return stageLinuxPrivateManagedDraft(input,options);
}
async function stageLinuxPrivateManagedDraft(input, options, recovery) {
  input={...input}; options={...options};
  const {descriptor,manifest,store,root,launch}=await readCandidate(input,options,"export");
  const {directory:intent,info:intentInfo}=await intentDirectory(root,false);
  const initialIntent=await readIntentRecord(intent,descriptor,input);
  if(!initialIntent) intentFailure();
  const initial=await readPinned(input,input);
  const metadata=new ProjectPeerEngine({managedRoot:launch.managedRoot}).metadataRoot(descriptor.projectUuid);
  const target=new ChunkStore(path.join(metadata,"chunks"));
  const managed=new ManagedProjectStore({managedRoot:launch.managedRoot,projectUuid:descriptor.projectUuid,chunkStore:target});
  const chunks=assertPrivateTransitionMetadata(descriptor,manifest);
  const folders=[metadata,target.root,path.join(metadata,"manifests"),path.join(metadata,"descriptors")];
  const conflict=()=>fail("private_managed_draft_conflict","Managed candidate storage differs from the exact reviewed draft.");
  const identities=await Promise.all(folders.map(async folder=>{
    await assertNoRedirectedDirectorySegments(folder);
    const information=await lstat(folder);
    if(!isOwnerStorageDirectory(information,{forbiddenMode:0o002})) conflict();
    return information;
  }));
  const checkDirectories=async()=>{
    for(const [index,folder] of folders.entries()){
      await assertNoRedirectedDirectorySegments(folder);
      if(!sameDirectory(identities[index],await lstat(folder))) conflict();
    }
    options.signal?.throwIfAborted();
  };
  const lockOptions={busyCode:"published_pointer_busy",busyMessage:"Another approved Baseline pointer update is in progress.",
    requireCrashReleasedMutex:Boolean(recovery)};
  await checkDirectories();
  for(const lock of [path.join(metadata,"published.lock"),managed.activationLockPath]){
    const entry=await entryOrMissing(lock);
    if(entry && (!isOwnerStorageFile(entry,{forbiddenMode:0,requireSingleLink:false}) || entry.size>4096n)) conflict();
  }
  return withProcessBoundLock(path.join(metadata,"published.lock"),()=>withProcessBoundLock(managed.activationLockPath,async()=>{
    await checkDirectories();
    const active=await managed.current();
    if(active && !matches(active,input)) conflict();
    const recheck=async()=>{
      const after=await readPinned(input,input);
      if(!isDeepStrictEqual(initial.published,after.published) || initial.source.digest!==after.source.digest ||
         !isDeepStrictEqual(active,await managed.current())) stale();
      await assertNoRedirectedDirectorySegments(intent);
      if(!sameDirectory(intentInfo,await lstat(intent)) ||
         !isDeepStrictEqual(initialIntent,await readIntentRecord(intent,descriptor,input))) intentFailure();
      await checkDirectories();
      await recovery?.recheck();
    };
    await recheck();
    // Never repair or replace a pre-existing managed chunk here. Write a
    // new inode and link without replacement, then read through ChunkStore.
    const buckets=new Set();
    for(const {hash,size} of chunks){
      await checkDirectories();
      const destination=target.pathForHash(hash),bucket=path.dirname(destination);
      await assertNoRedirectedDirectorySegments(bucket);
      if(!recovery)await mkdir(bucket,{recursive:true,mode:0o700});
      await assertNoRedirectedDirectorySegments(bucket);
      if(!await entryOrMissing(destination)){
        if(recovery)conflict();
        const bytes=await store.read(hash,size);
        const temporary=path.join(bucket,`.draft-${randomUUID()}.tmp`);
        const handle=await open(temporary,"wx",0o600);
        try{
          try{await handle.writeFile(bytes);await handle.sync();}finally{await handle.close();}
          await checkDirectories();
          await assertNoRedirectedDirectorySegments(bucket);
          await link(temporary,destination).catch(error=>{if(error.code!=="EEXIST")throw error;});
        } finally{await unlink(temporary);}
      }
      await target.read(hash,size);
      buckets.add(bucket);
    }
    if(!recovery){
      for(const bucket of buckets) await syncDirectory(bucket);
      await syncDirectory(target.root);
    }
    // A full-file hash catches inconsistent manifest references even when
    // all independently content-addressed chunks were already present.
    for(const file of manifest.files){
      let size=0; const digest=createHash("sha256");
      for(const chunk of file.chunks){
        await checkDirectories();
        const bytes=await target.read(chunk.hash,chunk.size);
        size+=bytes.length;digest.update(bytes);
      }
      if(size!==file.size || digest.digest("hex")!==file.fileHash) conflict();
    }
    await recheck();
    const manifestPath=path.join(metadata,"manifests",manifest.manifestHash+".json");
    const descriptorPath=path.join(metadata,"descriptors",descriptor.descriptorHash+".json");
    if(!recovery){
      await writePublicationMetadata(manifestPath,manifest,{isManifest:true});
      await syncDirectory(path.dirname(manifestPath));
    }
    const verified=await readCandidate(input,options,"export");
    if(!isDeepStrictEqual(verified.descriptor,descriptor) || !isDeepStrictEqual(verified.manifest,manifest) || verified.root!==root) stale();
    await recheck();
    if(!recovery){
      await writePublicationMetadata(descriptorPath,descriptor);
      await syncDirectory(path.dirname(descriptorPath));
      await syncDirectory(metadata);
    }
    const staged=await loadStoredPublication({managedRoot:launch.managedRoot,projectId:descriptor.projectId,
      projectUuid:descriptor.projectUuid,manifestHash:manifest.manifestHash,descriptorHash:descriptor.descriptorHash,requireApproved:false});
    if(!isDeepStrictEqual(staged.descriptor,descriptor) || !isDeepStrictEqual(staged.manifest,manifest)) conflict();
    await recheck();
    await installUnroutedManagedGeneration({root,launch,descriptor,recheck,signal:options.signal,recovery});
    return {managedDraftPrepared:true,managedDraftDescriptorHash:descriptor.descriptorHash,
      managedDraftManifestHash:manifest.manifestHash,managedGenerationPrepared:true,
      shared:false,commitPermitted:false,editorResumePermitted:false};
  },{busyCode:"activation_busy",busyMessage:"Another Project activation is already in progress.",
    requireCrashReleasedMutex:Boolean(recovery)}),lockOptions);
}

// Copy the verified closed B store into the descriptor-addressed Host
// generation location, while deliberately leaving the route absent. The
// published/activation locks are held by the caller; no B writer is started.
async function installUnroutedManagedGeneration({root,launch,descriptor,recheck,signal,recovery}){
  const {verifyEmptyDurableSessionGeneration}=await import("../../server/src/durable-session-store.mjs");
  const databaseName="durable-sessions.sqlite";
  const privateDirectory=path.join(root,".offline-transition","generation");
  const coordinatorRoot=path.join(launch.managedRoot,".teamforge-coordinator");
  const namespace=path.join(coordinatorRoot,"generations");
  const generation=path.join(namespace,descriptor.descriptorHash);
  const route=path.join(coordinatorRoot,"generation-routes",descriptor.projectUuid,descriptor.descriptorHash);
  const reject=()=>fail("private_managed_generation_conflict","Managed Session generation differs from the exact empty staged B or has a route.");
  await assertNoRedirectedDirectorySegments(namespace);
  const namespaceInfo=await lstat(namespace),coordInfo=await lstat(coordinatorRoot);
  if([namespaceInfo,coordInfo].some(info=>!isOwnerStorageDirectory(info))) reject();
  async function routeAbsent(){
    await assertNoRedirectedDirectorySegments(path.dirname(route));
    if(await entryOrMissing(route)) reject();
    await assertNoRedirectedDirectorySegments(namespace);
    if(!sameDirectory(namespaceInfo,await lstat(namespace)) ||
       !sameDirectory(coordInfo,await lstat(coordinatorRoot))) reject();
    await recheck();
    signal?.throwIfAborted();
  }
  async function verifiedBytes(folder){
    await assertNoRedirectedDirectorySegments(folder);
    const dir=await lstat(folder);
    if(!isOwnerStorageDirectory(dir)) reject();
    let count=0;
    for await(const entry of await opendir(folder)){
      if(entry.name!==databaseName || !entry.isFile() || ++count!==1) reject();
    }
    if(count!==1) reject();
    const database=path.join(folder,databaseName);
    const prior=await lstat(database,{bigint:true});
    if(!isOwnerStorageFile(prior) || prior.size<1n || prior.size>16n*1024n*1024n) reject();
    const same=(a,b)=>a.isFile() && b.isFile() && a.dev===b.dev && a.ino===b.ino &&
      a.size===b.size && a.mtimeNs===b.mtimeNs && a.mode===b.mode;
    const handle=await openPrivateStorageRead(database);
    try{
      if(!same(prior,await handle.stat({bigint:true}))) reject();
      const bytes=Buffer.alloc(Number(prior.size)+1);
      let offset=0;
      while(offset<bytes.length){
        const {bytesRead}=await handle.read(bytes,offset,bytes.length-offset,offset);
        if(!bytesRead)break;
        offset+=bytesRead;
      }
      if(offset!==Number(prior.size))reject();
      try{verifyEmptyDurableSessionGeneration(database,descriptor.descriptorHash);}catch{reject();}
      if(!same(prior,await handle.stat({bigint:true})) ||
         !same(prior,await lstat(database,{bigint:true})) || !sameDirectory(dir,await lstat(folder))) reject();
      await handle.sync();
      await syncDirectory(folder);
      return bytes.subarray(0,offset);
    } finally{await handle.close();}
  }
  await routeAbsent();
  const source=await verifiedBytes(privateDirectory);
  if(recovery){
    // The explicit interrupted-start retry is verification-only and can
    // never create a missing B. Its caller owns both descriptor fences and
    // strict publication/activation locks before entering this callback.
    const previousDir=path.join(namespace,recovery.previousDescriptorHash);
    const folders=[previousDir,generation];
    const identities=[];
    for(const folder of folders){
      await assertNoRedirectedDirectorySegments(folder);
      const info=await lstat(folder,{bigint:true});
      if(!isOwnerStorageDirectory(info))reject();
      identities.push(info);
      for await(const entry of await opendir(folder)){
        if(!entry.isFile()||![databaseName,databaseName+"-wal",databaseName+"-shm"].includes(entry.name))reject();
        if(!isOwnerStorageFile(await lstat(path.join(folder,entry.name),{bigint:true})))reject();
      }
    }
    const checkPair=async()=>{
      await routeAbsent();await recovery.recheckFence();
      for(let i=0;i<folders.length;i++){
        const info=await lstat(await assertNoRedirectedDirectorySegments(folders[i]),{bigint:true});
        if(!sameDirectory(identities[i],info)||info.birthtimeNs!==identities[i].birthtimeNs)reject();
      }
    };
    const prior=path.join(previousDir,databaseName),candidate=path.join(generation,databaseName);
    const {inspectPrivateZeroWalGeneration,recoverPrivateZeroWalGeneration}=await import("../../server/src/durable-session-store.mjs");
    await checkPair();
    try{
      inspectPrivateZeroWalGeneration(prior,recovery.previousDescriptorHash,{expectedCut:recovery.checkpoints});
      inspectPrivateZeroWalGeneration(candidate,descriptor.descriptorHash,{expectedBytes:source});
      await checkPair();
      recoverPrivateZeroWalGeneration(prior,recovery.previousDescriptorHash,{expectedCut:recovery.checkpoints});
      await checkPair();
      recoverPrivateZeroWalGeneration(candidate,descriptor.descriptorHash,{expectedBytes:source});
    }catch{reject();}
    await checkPair();
  }
  if(!await entryOrMissing(generation)){
    if(recovery)reject();
    const staging=path.join(namespace,`.private-generation-${randomUUID()}.tmp`);
    await mkdir(staging,{mode:0o700});
    const destination=await open(path.join(staging,databaseName),"wx",0o600);
    try{await destination.writeFile(source);await destination.sync();}finally{await destination.close();}
    if(!source.equals(await verifiedBytes(staging))) reject();
    await routeAbsent();
    if(!source.equals(await verifiedBytes(privateDirectory)) || await entryOrMissing(generation)) reject();
    // Same-filesystem staged rename, no route marker. As with the private
    // generation, non-cooperating same-account directory races are not a
    // supported threat model. Interrupted random staging folders are retained.
    await rename(staging,generation);
  }
  if(!source.equals(await verifiedBytes(generation)) ||
      !source.equals(await verifiedBytes(privateDirectory))) reject();
  await syncDirectory(namespace);
  await routeAbsent();
}

// Historical receipt is written only after the authenticated close reply and
// clean process exit observed by the owning Host. It is never authority to
// publish or to infer that another Host has not restarted A since then.
export async function persistPrivateClosedA(input,options,checkpoints){
  const {descriptor,root,launch}=await readCandidate(input,options,"export");
  const {directory,info}=await intentDirectory(root,false);
  const cut=normalizeCut(descriptor,checkpoints);
  const intent=await readIntentRecord(directory,descriptor,input);
  if(!intent || !isDeepStrictEqual(intent.checkpoints,cut))intentFailure();
  const owner=await loadIdentity(new ProjectPeerEngine({managedRoot:launch.managedRoot}).ownerKeyPath(descriptor.projectUuid));
  if(owner.keyId!==descriptor.ownerKeyId || owner.publicKey!==descriptor.ownerPublicKey)stale();
  const dbPath=path.join(launch.managedRoot,".teamforge-coordinator","generations",input.descriptorHash,"durable-sessions.sqlite");
  const {verifyClosedDurableSessionCut}=await import("../../server/src/durable-session-store.mjs");
  const observedAt=Date.now();
  const body={kind:"teamforge-private-closed-a-v1",previousDescriptorHash:input.descriptorHash,
    candidateDescriptorHash:descriptor.descriptorHash,projectUuid:descriptor.projectUuid,
    roundId:intent.proof.expectedRoundId,checkpoints:cut,observedAt,commitPermitted:false,editorResumePermitted:false};
  const receipt=path.join(directory,"closed-a.json");
  const reject=()=>fail("private_closed_a_conflict","Closed A receipt or database differs from the verified cut.");
  return withProcessBoundLock(path.join(directory,".closed-a.lock"),async()=>{
    const recheck=async()=>{
      await assertNoRedirectedDirectorySegments(directory);
      if(!sameDirectory(info,await lstat(directory))) reject();
      if(!isDeepStrictEqual(await readIntentRecord(directory,descriptor,input),intent)) reject();
      const checked=await readCandidate(input,options,"export");
      if(checked.root!==root||!isDeepStrictEqual(checked.descriptor,descriptor))stale();
      try{verifyClosedDurableSessionCut(dbPath,input.descriptorHash,cut);}catch{reject();}
    };
    await recheck();
    // Never replace existing receipt or assume an unconfirmed exit was
    // successful. Repeated receipt generation is intentionally refused.
    if(await entryOrMissing(receipt))reject();
    const value=Buffer.from(JSON.stringify({body,signature:signText(owner,intentText(body))}));
    const temp=path.join(directory,`.closed-a-${randomUUID()}.tmp`);
    const file=await open(temp,"wx",0o600);
    try{
      try{await file.writeFile(value);await file.sync();}finally{await file.close();}
      await recheck();
      await link(temp,receipt);
      await syncDirectory(directory);
    }finally{await unlink(temp);}
    return {closedReceiptRecorded:true,closedReceiptHash:createHash("sha256").update(value).digest("hex"),
      historicalOnly:true,commitPermitted:false,editorResumePermitted:false};
  },{busyCode:"checkpoint_busy",busyMessage:"Another closed A receipt is active."});
}


// Historical receipt validation and exact staged input for a fenced startup.
// It does not itself reserve A or grant B publication/admission.
async function readClosedPrivateSuccessor(input,options,{committed=false}={}){
  const {descriptor,manifest,root,launch,source,published}=await readCandidate(input,options,committed?"committed":"export");
  const {directory,info}=await intentDirectory(root,false);
  const intent=await readIntentRecord(directory,descriptor,input);
  const record=await readPrivateTransitionRecord(path.join(directory,"closed-a.json"));
  const body=record?.body;
  if(!intent || !body || body.kind!=="teamforge-private-closed-a-v1" ||
     !verifyText(descriptor.ownerPublicKey,intentText(body),record.signature) ||
     body.previousDescriptorHash!==input.descriptorHash || body.candidateDescriptorHash!==descriptor.descriptorHash ||
     body.projectUuid!==descriptor.projectUuid || body.roundId!==intent.proof.expectedRoundId ||
     !Number.isSafeInteger(body.observedAt) || body.observedAt<intent.observedAt ||
     body.commitPermitted!==false || body.editorResumePermitted!==false ||
     !isDeepStrictEqual(body.checkpoints,intent.checkpoints))
    fail("private_closed_a_conflict","The exact signed historical closed A receipt is missing or invalid.");
  await assertNoRedirectedDirectorySegments(directory);
  if(!sameDirectory(info,await lstat(directory)))intentFailure();
  return {descriptor,manifest,root,launch,source,published,directory,record,body,intent};
}

export async function verifyPrivateSuccessorStart(input,options,{recoverZeroWal=false}={}){
  const {descriptor,manifest,root,launch,directory,record,body,source,published,intent}=await readClosedPrivateSuccessor(input,options);
  const {verifyClosedDurableSessionCut}=await import("../../server/src/durable-session-store.mjs");
  const rootPath=await assertNoRedirectedDirectorySegments(launch.managedRoot);
  const generations=path.join(rootPath,".teamforge-coordinator","generations");
  const prior=path.join(generations,input.descriptorHash,"durable-sessions.sqlite");
  let fence;
  try{
    if(recoverZeroWal){
      fence=await acquireOwnedGenerationWriterFences(rootPath,[input.descriptorHash,descriptor.descriptorHash]);
      const directoryIdentity=await lstat(directory,{bigint:true});
      const initialIntent=await readIntentRecord(directory,descriptor,input);
      if(!isDeepStrictEqual(initialIntent,intent))intentFailure();
      const recheck=async()=>{
        await fence.recheck();
        const fresh=await readPinned(input,input);
        if(!isDeepStrictEqual(fresh.published,published)||fresh.source.digest!==source.digest)stale();
        await assertNoRedirectedDirectorySegments(directory);
        const info=await lstat(directory,{bigint:true});
        if(!sameDirectory(directoryIdentity,info)||info.birthtimeNs!==directoryIdentity.birthtimeNs||
           !isDeepStrictEqual(await readPrivateTransitionRecord(path.join(directory,"closed-a.json")),record)||
           !isDeepStrictEqual(await readIntentRecord(directory,descriptor,input),initialIntent))intentFailure();
      };
      // Linux's content-addressed managed chunks may retain a valid hard
      // link from a killed stage. Reuse its existing hash policy, rather than
      // the native Windows single-link cache policy; only read existing bytes.
      await stageLinuxPrivateManagedDraft(input,options,{previousDescriptorHash:input.descriptorHash,
        checkpoints:body.checkpoints,recheckFence:fence.recheck,recheck});
    }else{
      verifyClosedDurableSessionCut(prior,input.descriptorHash,body.checkpoints);
      // Normal staging path is unchanged. Explicit interrupted recovery
      // never repairs missing content or creates a new managed generation.
      await stagePrivateManagedDraft(input,options);
    }
    const current=await readCandidate(input,options,"export");
    if(!isDeepStrictEqual(current.descriptor,descriptor)||!isDeepStrictEqual(current.manifest,manifest))stale();
    const after=await readPrivateTransitionRecord(path.join(directory,"closed-a.json"));
    if(!isDeepStrictEqual(record,after))intentFailure();
    await fence?.recheck();
    verifyClosedDurableSessionCut(prior,input.descriptorHash,body.checkpoints);
    return {launch,descriptor,database:path.join(generations,descriptor.descriptorHash,"durable-sessions.sqlite"),
      cut:{projectId:descriptor.projectId,previousDescriptorHash:input.descriptorHash,
        candidateDescriptorHash:descriptor.descriptorHash,checkpoints:body.checkpoints}};
  }catch(error){
    if(["durable_generation_fence_busy","durable_generation_fence_unverified"].includes(error?.code))
      fail("private_successor_conflict","The reviewed Session generations are busy or their exclusion could not be verified.");
    throw error;
  }finally{await fence?.close();}
}

// Internal shared definitions for the separately owned successor commit.
export {readClosedPrivateSuccessor, matches as matchesPrivateBaselinePin,
  entryOrMissing as inspectPrivatePathEntry, syncDirectory as syncPrivateDirectory};


// Development-only Windows Host preparation. No Bridge routing, publication,
// Editor launch, B selection or platform gate is changed by this function.
// This pins the saved/published A, not a realtime Coordinator cut. A new
// revision may use an explicitly different UUID slot; automatic disposal
// and activation remain outside this proof.
export async function prepareWindowsPrivateHostCheckpoint(input, {runtimeRoot,manifestSha256,maxChunkBytes,signal,slotId}={}) {
  if(process.platform!=="win32") fail("checkpoint_platform_unverified","Packaged Windows private storage is required.");
  const pin=validateWindowsPrepareInput(input,maxChunkBytes);
  signal?.throwIfAborted();
  validateWindowsCheckpointSlotId(slotId);
  await readPinned(input,pin);
  const projectSlot=await openWindowsHostCheckpointSlot(input,{runtimeRoot,manifestSha256,create:true});
  let slot=projectSlot,primary;
  try {
    // Each explicitly selected attempt is isolated, but the project-wide
    // lease still excludes concurrent Host preparation across the attempts.
    if(slotId!==undefined) {
      await projectSlot.client.acquirePrepareLease();
      slot=await openWindowsHostCheckpointSlot(input,{runtimeRoot,manifestSha256,create:true,slotId});
    }
    return await prepareWindowsHostCheckpointInSlot(input,{client:slot.client,maxChunkBytes,signal});
  } catch(error) { primary=error;throw error; }
  finally {
    let closeFailure;
    for(const owned of slot===projectSlot?[projectSlot]:[slot,projectSlot]) {
      try { await owned.client.close(); }
      catch(error) { closeFailure??=error; }
    }
    if(!primary&&closeFailure) throw closeFailure;
  }
}

function validateWindowsBaselineInput(input) {
  const {projectUuid,revision,manifestHash,descriptorHash,launchSettingsDigest}=input??{};
  if(typeof projectUuid!=="string" || !UUID_PATTERN.test(projectUuid) || projectUuid!==projectUuid.toLowerCase() ||
      ![manifestHash,descriptorHash,launchSettingsDigest].every(value=>typeof value==="string"&&SHA256_PATTERN.test(value)) ||
      !Number.isSafeInteger(revision)||revision<1||revision===Number.MAX_SAFE_INTEGER)
    fail("invalid_host_checkpoint_request","Exact baseline is required.");
  return Object.freeze({projectUuid,revision,manifestHash,descriptorHash});
}

function validateWindowsPrepareInput(input,maxChunkBytes) {
  const pin=validateWindowsBaselineInput(input);
  if(!Number.isSafeInteger(maxChunkBytes)||maxChunkBytes<1||maxChunkBytes>1024**3)
    fail("invalid_host_checkpoint_request","Bounded private chunk budget is required.");
  return pin;
}

// A read-only review of an explicitly selected candidate. No directories,
// leases, chunks or records are created, and no publication is authorized.
export function reviewWindowsPrivateHostCheckpoint(input,options) {
  return withWindowsPrivateHostSlot(input,options,reviewWindowsHostCheckpointInSlot);
}

async function withWindowsPrivateHostSlot(input,{runtimeRoot,manifestSha256,slotId,expectedManifestHash,expectedDescriptorHash,signal}={},use) {
  if(process.platform!=="win32") fail("checkpoint_platform_unverified","Packaged Windows private storage is required.");
  input={...input};
  validateWindowsBaselineInput(input);
  validateWindowsReviewDigests(expectedManifestHash,expectedDescriptorHash);
  validateWindowsCheckpointSlotId(slotId);
  signal?.throwIfAborted();
  const slot=await openWindowsHostCheckpointSlot(input,{runtimeRoot,manifestSha256,slotId,create:false});
  let primary;
  try {
    return await use(input,{client:slot.client,root:slot.root,expectedManifestHash,expectedDescriptorHash,signal});
  } catch(error) {primary=error;throw error;}
  finally {
    try {await slot.client.close();}
    catch(error) {if(!primary)throw error;}
  }
}

function validateWindowsReviewDigests(expectedManifestHash,expectedDescriptorHash) {
  if(![expectedManifestHash,expectedDescriptorHash].every(v=>typeof v==="string"&&SHA256_PATTERN.test(v)))
    fail("invalid_host_checkpoint_request","Exact candidate digests are required.");
}

export function reviewWindowsHostCheckpointInSlot(input,options) {
  return withVerifiedWindowsHostCheckpoint(input,options,({pin,descriptor,manifest,approved,engine})=>{
    const {addedCount,changedCount,deletedCount}=engine.summarizePublicationChanges(manifest,approved.manifest);
    return {state:"private_review_ready",shared:false,commitPermitted:false,editorResumePermitted:false,
      baseline:pin,candidate:{revision:descriptor.baselineRevision,manifestHash:descriptor.manifestHash,
        descriptorHash:descriptor.descriptorHash},fileDelta:{added:addedCount,changed:changedCount,deleted:deletedCount},
      ...summarizeCheckpointReview(engine,approved.manifest,manifest)};
  });
}

function windowsReadinessContext(pin,descriptor) {
  return {projectId:descriptor.projectId,projectUuid:descriptor.projectUuid,
    previousDescriptorHash:pin.descriptorHash,candidateDescriptorHash:descriptor.descriptorHash,
    candidateManifestHash:descriptor.manifestHash,revision:descriptor.baselineRevision,
    ownerKeyId:descriptor.ownerKeyId,publisherKeyId:descriptor.publisherKeyId};
}

// Readiness is a historical observation only. The caller must enroll the
// exact participant roster independently; neither method allows activation.
export function createWindowsPrivateHostReadinessRound(input,options,participants) {
  participants=structuredClone(participants);
  return withWindowsPrivateHostSlot(input,options,(pin,slot)=>createWindowsHostReadinessRoundInSlot(pin,slot,participants));
}

export function reviewWindowsPrivateHostReadiness(input,options,proof) {
  proof=structuredClone(proof);
  return withWindowsPrivateHostSlot(input,options,(pin,slot)=>reviewWindowsHostReadinessInSlot(pin,slot,proof));
}

export async function createWindowsHostReadinessRoundInSlot(input,options,participants) {
  participants=structuredClone(participants);
  const result=await withVerifiedWindowsHostCheckpoint(input,options,async({pin,descriptor,engine,signal})=>{
    const owner=await loadIdentity(engine.ownerKeyPath(descriptor.projectUuid));
    if(owner.keyId!==descriptor.ownerKeyId||owner.publicKey!==descriptor.ownerPublicKey) stale();
    signal?.throwIfAborted();
    return createPrivateReadinessRound({context:windowsReadinessContext(pin,descriptor),participants,ownerIdentity:owner});
  });
  assertWindowsReadinessFresh(result);
  return result;
}

function assertWindowsReadinessFresh(challenge) {
  const now=Date.now();
  if(now<challenge.body.issuedAt||now>=challenge.body.expiresAt)
    fail("private_readiness_invalid","The reviewed inactive candidate or participant receipt is invalid or stale.");
}

export async function reviewWindowsHostReadinessInSlot(input,options,proof) {
  const {challenge,expectedRoster,expectedRoundId,receipts}=structuredClone(proof);
  const result=await withVerifiedWindowsHostCheckpoint(input,options,({pin,descriptor})=>({
    ...verifyPrivateReadinessSet({challenge,expectedRoster,expectedRoundId,receipts,
      expectedContext:windowsReadinessContext(pin,descriptor)}),
    hostSavedCandidateMatches:true
  }));
  assertWindowsReadinessFresh(challenge);
  return result;
}

// Historical-only Windows record storage. The fixed descendant has its own
// native directory identity and kernel-owned lease; it never reuses the
// candidate/intent records of the selected Host attempt.
async function withWindowsOfflineRecordSlot(source,options,create,use) {
  const name=".offline-transition";
  const identity=await source.client[create?"ensureDirectory":"inspectDirectory"](name);
  const root=path.join(source.root,name);
  const client=await openBundledWindowsPrivateStorage({runtimeRoot:options.runtimeRoot,
    manifestSha256:options.manifestSha256,privateRoot:root,expectedRoot:identity});
  let primary;
  try { return await use(client,root); }
  catch(error){primary=error;throw error;}
  finally{try{await client.close();}catch(error){if(!primary)throw error;}}
}

async function readWindowsHistoricalRecord(client,descriptor,input) {
  const bytes=await client.readCheckpointRecord("candidate",transitionLimit);
  if(!bytes)return null;
  let record;
  try{record=JSON.parse(bytes);}catch{intentFailure();}
  return validateHistoricalIntentRecord(record,descriptor,input);
}

async function persistVerifiedWindowsHistoricalIntent(input,{descriptor,engine,assertFresh,signal},client,body) {
  const owner=await loadIdentity(engine.ownerKeyPath(descriptor.projectUuid));
  if(owner.keyId!==descriptor.ownerKeyId||owner.publicKey!==descriptor.ownerPublicKey)stale();
  await client.acquirePrepareLease();
  // A separate unexpected record in this fixed historical slot is never
  // interpreted as the transition. No overwrite or deletion on conflict.
  if(await client.readCheckpointRecord("intent",transitionLimit))intentFailure();
  const prior=await readWindowsHistoricalRecord(client,descriptor,input);
  if(prior) {
    if(!isDeepStrictEqual({...body,observedAt:prior.observedAt},prior))intentFailure();
  }else{
    const bytes=Buffer.from(JSON.stringify({body,signature:signText(owner,intentText(body))}));
    if(bytes.length>transitionLimit)intentFailure();
    const stage=".candidate-"+randomUUID()+".tmp";
    await client.writeStage(stage,bytes);
    if(!(await client.read(stage,transitionLimit)).equals(bytes))intentFailure();
    await assertFresh();
    signal?.throwIfAborted();
    try{
      verifyPrivateReadinessSet({...body.proof,expectedContext:readinessContext(input,descriptor),now:Date.now()});
      await client.seal(stage,bytes);
      if(!(await client.readCheckpointRecord("candidate",transitionLimit))?.equals(bytes))intentFailure();
      await assertFresh();
    }catch(error){
      throw Object.assign(new Error("Private Windows historical record seal or final review is unconfirmed.",{cause:error}),
        {code:"private_transition_intent_unconfirmed"});
    }
  }
  await assertFresh();
  const retained=await readWindowsHistoricalRecord(client,descriptor,input);
  if(!retained||!isDeepStrictEqual({...body,observedAt:retained.observedAt},retained))intentFailure();
  return historicalIntent(retained);
}

// Only the owner-local fence records historical evidence. This path
// does not enable complete Windows generation preparation, controlled
// shutdown, SQLite generation or publication in the Host.
export async function persistWindowsPrivateOfflineTransition(input,options,proof,checkpoints) {
  input={...input};options={...options};proof=structuredClone(proof);checkpoints=structuredClone(checkpoints);
  let retained;
  try {
    return await withWindowsPrivateHostSlot(input,options,(pin,source)=>
      withVerifiedWindowsHostCheckpoint(pin,source,async verified=>{
        const body=buildHistoricalIntent(pin,verified.descriptor,proof,checkpoints,Date.now());
        return withWindowsOfflineRecordSlot(source,options,true,async client=>
          retained=await persistVerifiedWindowsHistoricalIntent(pin,verified,client,body));
      }));
  }catch(error){
    if(retained)throw Object.assign(new Error("Private Windows historical record final review is unconfirmed.",{cause:error}),
      {code:"private_transition_intent_unconfirmed"});
    throw error;
  }
}
export function readWindowsPrivateOfflineTransition(input,options) {
  input={...input};options={...options};
  return withWindowsPrivateHostSlot(input,options,(pin,source)=>
    withVerifiedWindowsHostCheckpoint(pin,source,verified=>
      withWindowsOfflineRecordSlot(source,options,false,async client=>{
        if(await client.readCheckpointRecord("intent",transitionLimit))intentFailure();
        const retained=await readWindowsHistoricalRecord(client,verified.descriptor,pin);
        if(!retained)intentFailure();
        return historicalIntent(retained);
      })));
}

// A closed, unselected SQLite generation is a distinct fixed child of the
// signed historical record. No managed-generation route, Host shutdown,
// publication, or activation follows from its presence.
const windowsGenerationLimit=1024*1024;
const windowsGenerationName="durable-sessions.sqlite";
function windowsGenerationConflict() {
  fail("private_generation_conflict","The private Windows successor Session generation is unavailable or not empty.");
}
export function prepareWindowsPrivateOfflineGeneration(input,options) {
  input={...input};options={...options};
  return withWindowsPrivateHostSlot(input,options,(pin,source)=>
    withVerifiedWindowsHostCheckpoint(pin,source,verified=>
      withWindowsOfflineRecordSlot(source,options,false,async (history,historyRoot)=>{
        const {descriptor,assertFresh,signal}=verified;
        const initial=await readWindowsHistoricalRecord(history,descriptor,pin);
        if(!initial||await history.readCheckpointRecord("intent",transitionLimit))intentFailure();
        const name="generation";
        const identity=await history.ensureDirectory(name);
        const root=path.join(historyRoot,name);
        const client=await openBundledWindowsPrivateStorage({runtimeRoot:options.runtimeRoot,
          manifestSha256:options.manifestSha256,privateRoot:root,expectedRoot:identity});
        let primary;
        try{
          await client.acquirePrepareLease();
          if(await client.readCheckpointRecord("intent",transitionLimit)||
              await client.readCheckpointRecord("candidate",transitionLimit))windowsGenerationConflict();
          const {initializeReservedEmptyDurableSessionGeneration,verifyEmptyDurableSessionGeneration}=await import("../../server/src/durable-session-store.mjs");
          const check=async()=>{
            await assertFresh();
            if(!isDeepStrictEqual(await readWindowsHistoricalRecord(history,descriptor,pin),initial)||
                await history.readCheckpointRecord("intent",transitionLimit))intentFailure();
          };
          const verify=async bytes=>{
            if(!bytes||!bytes.length||bytes.length>windowsGenerationLimit)windowsGenerationConflict();
            // Native read checks exact owner, ACL, regular file and bytes.
            // SQLite read-only inspection verifies the real schema and B
            // descriptor binding, and refuses sidecars. Re-read afterward.
            if(!(await client.readCheckpointRecord("generation",windowsGenerationLimit))?.equals(bytes))windowsGenerationConflict();
            try{verifyEmptyDurableSessionGeneration(path.join(root,windowsGenerationName),descriptor.descriptorHash);}
            catch{windowsGenerationConflict();}
            if(!(await client.readCheckpointRecord("generation",windowsGenerationLimit))?.equals(bytes))windowsGenerationConflict();
            await check();
          };
          await check();
          let bytes=await client.readCheckpointRecord("generation",windowsGenerationLimit);
          if(!bytes){
            // SQLite on Windows can reject a nested path even when the
            // native helper can create it. Put the temporary empty store
            // under the already pinned, owner-private attempt slot rather
            // than beneath the historical record and generation slot. The
            // final database name and all native validation stay unchanged.
            const temporary=".g-"+randomUUID().replaceAll("-","");
            const tempName="g.db";
            const tmpIdentity=await source.client.ensureDirectory(temporary);
            if(!tmpIdentity.created)windowsGenerationConflict();
            const database=path.join(source.root,temporary,tempName);
            // Explicit native owner and protected DACL from CREATE_NEW;
            // a default-owner Node-created scratch is not trusted.
            await source.client.reserveGenerationScratch(temporary+"\\"+tempName);
            let store;
            try{store=initializeReservedEmptyDurableSessionGeneration({filePath:database,generationDescriptorHash:descriptor.descriptorHash});}
            catch(error){throw Object.assign(new Error(`Unable to open the private empty generation (path length ${database.length}).`,{cause:error}),
              {code:"private_generation_open_failed"});}
            try{if(store.loadAll().length!==0)windowsGenerationConflict();}
            finally{store.close();}
            verifyEmptyDurableSessionGeneration(database,descriptor.descriptorHash);
            // The new store has no user rows; native read still has to verify
            // its inherited owner-private ACL and file identity.
            bytes=await source.client.read(temporary+"\\"+tempName,windowsGenerationLimit);
            const rechecked=await source.client.inspectDirectory(temporary);
            if(rechecked.volume!==tmpIdentity.volume||rechecked.index!==tmpIdentity.index)windowsGenerationConflict();
            await check();signal?.throwIfAborted();
            const stage=".candidate-"+randomUUID()+".tmp";
            await client.writeStage(stage,bytes);
            if(!(await client.read(stage,windowsGenerationLimit)).equals(bytes))windowsGenerationConflict();
            await check();signal?.throwIfAborted();
            try{await client.sealGeneration(stage,bytes);await verify(bytes);}
            catch(error){throw Object.assign(new Error("Private Windows generation seal or verification is unconfirmed.",{cause:error}),
              {code:"private_generation_unconfirmed"});}
          }else await verify(bytes);
          return {...historicalIntent(initial),generationPrepared:true,generationDescriptorHash:descriptor.descriptorHash};
        }catch(error){primary=error;throw error;}
        finally{try{await client.close();}catch(error){if(!primary)throw error;}}
      })));
}

// Materialize only signed candidate content into the ordinary managed cache.
// B's protected empty SQLite generation stays in the native private slot;
// this operation cannot install a managed generation, route, or approval.
export function stageWindowsPrivateManagedContent(input,options) {
  return stageWindowsPrivateManaged(input,options,false);
}

// Separate owner-local stage that may install the exact empty B database.
// No managed route, Host close, approval or activation is granted.
export function stageWindowsPrivateManagedDraft(input,options) {
  return stageWindowsPrivateManaged(input,options,true);
}

// The committed path is verification-only: B is already selected, but
// must remain unrouted. It never writes/recreates content or a generation.
export function verifyWindowsPrivateCommittedUnrouted(input,options) {
  return stageWindowsPrivateManaged(input,options,true,true,true);
}
// Internal evidence-only recovery preflight. A historical receipt no longer
// requires a clean current A merely to be authenticated; neither generation
// is admitted or repaired by this function. No public Bridge operation.
export function inspectWindowsPrivateCommittedInterruption(input,options) {
  return stageWindowsPrivateManaged(input,options,false,true,true,true);
}
// Explicit owner-local reconciliation only. The pair is acquired from the
// authenticated candidate and remains held after native slots/metadata
// locks close, until the caller's clean leases and route CAS complete.
export async function withWindowsPrivateCommittedRecovery(input,options,finish){
  if(typeof finish!=="function")windowsGenerationConflict();
  let fence,context;
  try{
    const observed=await stageWindowsPrivateManaged(input,options,false,true,true,true,async({launch,pin,descriptor})=>{
      const managedRoot=await realpath(await assertNoRedirectedDirectorySegments(launch.managedRoot));
      fence=await acquireOwnedGenerationWriterFences(managedRoot,[pin.descriptorHash,descriptor.descriptorHash]);
      context=Object.freeze({managedRoot,previousDescriptorHash:pin.descriptorHash,
        descriptorHash:descriptor.descriptorHash,recheckFence:fence.recheck});
      return fence.recheck;
    });
    if(!fence||!context||observed.descriptorHash!==context.descriptorHash||
      observed.previousDescriptorHash!==context.previousDescriptorHash||
      !SHA256_PATTERN.test(observed.closedReceiptHash??""))windowsGenerationConflict();
    await context.recheckFence();
    // Keep the exact historical cut that authorized cleanup, not just
    // the two descriptor hashes, across the metadata-lock handoff.
    return await finish(Object.freeze({...context,closedReceiptHash:observed.closedReceiptHash}));
  }catch(error){
    if(["durable_generation_fence_busy","durable_generation_fence_unverified"].includes(error?.code))
      fail("private_successor_conflict","The reviewed Windows Session generations are busy or their exclusion could not be verified.");
    throw error;
  }finally{await fence?.close();}
}
function stageWindowsPrivateManaged(input,options,installGeneration,verifyOnly=false,committed=false,inspectInterrupted=false,acquireRecoveryFence) {
  if((committed&&!verifyOnly)||(inspectInterrupted&&(!committed||!verifyOnly||installGeneration))||
     (acquireRecoveryFence!==undefined&&(!inspectInterrupted||typeof acquireRecoveryFence!=="function")))windowsGenerationConflict();
  input={...input};options={...options};
  return withWindowsPrivateHostSlot(input,options,(pin,source)=>
    withVerifiedWindowsHostCheckpoint(pin,source,verified=>
      withWindowsOfflineRecordSlot(source,options,false,async(history,historyRoot)=>{
        const {descriptor,manifest,store,launch,signal,assertFresh}=verified;
        const initial=await readWindowsHistoricalRecord(history,descriptor,pin);
        if(!initial||await history.readCheckpointRecord("intent",transitionLimit))intentFailure();
        const name="generation", identity=await history.inspectDirectory(name);
        const root=path.join(historyRoot,name);
        const client=await openBundledWindowsPrivateStorage({runtimeRoot:options.runtimeRoot,
          manifestSha256:options.manifestSha256,privateRoot:root,expectedRoot:identity});
        let primary;
        try{
          const bytes=await client.readCheckpointRecord("generation",windowsGenerationLimit);
          if(!bytes||!bytes.length)windowsGenerationConflict();
          const {verifyEmptyDurableSessionGeneration}=await import("../../server/src/durable-session-store.mjs");
          const route=path.join(launch.managedRoot,".teamforge-coordinator","generation-routes",descriptor.projectUuid,descriptor.descriptorHash);
          const check=async()=>{
            await assertFresh();
            if(!isDeepStrictEqual(await readWindowsHistoricalRecord(history,descriptor,pin),initial)||
                await history.readCheckpointRecord("intent",transitionLimit))intentFailure();
            await assertNoRedirectedDirectorySegments(path.dirname(route));
            if(await entryOrMissing(route))windowsGenerationConflict();
            if(await client.readCheckpointRecord("intent",transitionLimit)||await client.readCheckpointRecord("candidate",transitionLimit)||
                !(await client.readCheckpointRecord("generation",windowsGenerationLimit))?.equals(bytes))windowsGenerationConflict();
            try{verifyEmptyDurableSessionGeneration(path.join(root,windowsGenerationName),descriptor.descriptorHash);}
            catch{windowsGenerationConflict();}
            if(!(await client.readCheckpointRecord("generation",windowsGenerationLimit))?.equals(bytes))windowsGenerationConflict();
            signal?.throwIfAborted();
          };
          await check();
          const recheckFence=acquireRecoveryFence?await acquireRecoveryFence({launch,pin,descriptor}):undefined;
          await recheckFence?.();
          let interruption;
          const result=await stageExactManagedDraftContent({managedRoot:launch.managedRoot,pin,descriptor,manifest,store,signal,assertFresh:check,verifyOnly,
            requireCrashReleasedMutex:Boolean(recheckFence),
            ...(inspectInterrupted?{afterContent:async recheck=>{
              interruption=await inspectWindowsCommittedGenerationPair({launch,pin,descriptor,intent:initial,history,historyRoot,bytes,options,recheck,recheckFence});
            }}:installGeneration?{afterContent:recheck=>installWindowsManagedGeneration({launch,descriptor,bytes,options,recheck,signal,verifyOnly})}:{})});
          const staged=await loadStoredPublication({managedRoot:launch.managedRoot,projectId:descriptor.projectId,
            projectUuid:descriptor.projectUuid,manifestHash:manifest.manifestHash,descriptorHash:descriptor.descriptorHash,requireApproved:inspectInterrupted});
          if(!isDeepStrictEqual(staged.descriptor,descriptor)||!isDeepStrictEqual(staged.manifest,manifest))
            fail("private_managed_draft_conflict","Managed candidate storage differs from the exact reviewed draft.");
          await check();
          return inspectInterrupted?interruption:result;
        }catch(error){primary=error;throw error;}
        finally{try{await client.close();}catch(error){if(!primary)throw error;}}
      }),{committed}));
}

// Both native observations bracket both independent logical observations.
// Caller holds the publication and activation mutexes. Observation-only
// mode never changes a file. An explicit reconciliation additionally
// supplies the held generation fence; only that path may allow SQLite to
// remove empty sidecars, not publication or admission by itself.
async function inspectWindowsCommittedGenerationPair({launch,pin,descriptor,intent,history,historyRoot,bytes,options,recheck,recheckFence}) {
  const slot="closed-a",identity=await history.inspectDirectory(slot);
  const runtime={runtimeRoot:options.runtimeRoot,manifestSha256:options.manifestSha256};
  const client=await openBundledWindowsPrivateStorage({...runtime,privateRoot:path.join(historyRoot,slot),expectedRoot:identity});
  let primary;
  try{
    const raw=await client.readCheckpointRecord("candidate",transitionLimit);
    const receipt=verifyWindowsClosedReceipt(raw,pin,descriptor,intent);
    const verifyHistoryAndRoute=async()=>{
      await recheckFence?.();
      await recheck();
      if(await client.readCheckpointRecord("intent",transitionLimit)||
         !(await client.readCheckpointRecord("candidate",transitionLimit))?.equals(raw))windowsClosedAConflict();
      const route=await openBundledWindowsManagedRoute({...runtime,managedRoot:launch.managedRoot,
        projectUuid:descriptor.projectUuid,descriptorHash:descriptor.descriptorHash,mode:"absent"});
      await route.client.close();
    };
    const inspect=(descriptorHash,successor)=>inspectBundledWindowsZeroWalGeneration({...runtime,
      managedRoot:launch.managedRoot,descriptorHash,successor});
    const db=descriptorHash=>path.join(launch.managedRoot,".teamforge-coordinator","generations",descriptorHash,windowsGenerationName);
    const {inspectPrivateZeroWalGeneration,recoverPrivateZeroWalGeneration}=await import("../../server/src/durable-session-store.mjs");
    await verifyHistoryAndRoute();
    const previous=await inspect(pin.descriptorHash,false),successor=await inspect(descriptor.descriptorHash,true);
    if(successor.databaseLength!==bytes.length)windowsGenerationConflict();
    try{
      inspectPrivateZeroWalGeneration(db(pin.descriptorHash),pin.descriptorHash,{expectedCut:intent.checkpoints});
      inspectPrivateZeroWalGeneration(db(descriptor.descriptorHash),descriptor.descriptorHash,{expectedBytes:bytes});
    }catch{windowsGenerationConflict();}
    const checkedPrevious=await inspect(pin.descriptorHash,false),checkedSuccessor=await inspect(descriptor.descriptorHash,true);
    if(!isDeepStrictEqual(previous,checkedPrevious)||!isDeepStrictEqual(successor,checkedSuccessor))windowsGenerationConflict();
    await verifyHistoryAndRoute();
    if(recheckFence){
      // Both stores, their native observations, the exact signed cut and
      // retained empty image have been established BEFORE either SQLite
      // open. We hold the cooperating pair and metadata locks. Refuse
      // any changed observation; only SQLite may clean empty sidecars.
      const dirs=await Promise.all([pin.descriptorHash,descriptor.descriptorHash].map(async hash=>{
        const dir=path.dirname(db(hash));
        return {dir,identity:await lstat(await assertNoRedirectedDirectorySegments(dir),{bigint:true})};
      }));
      const checkDirectories=async()=>{
        for(const {dir,identity} of dirs){
          const current=await lstat(await assertNoRedirectedDirectorySegments(dir),{bigint:true});
          if(!current.isDirectory()||current.isSymbolicLink()||!sameDirectory(identity,current)||
             current.birthtimeNs!==identity.birthtimeNs)windowsGenerationConflict();
        }
      };
      const sameMain=(before,after)=>before.databaseToken===after.databaseToken&&before.databaseLength===after.databaseLength;
      const clean=observation=>observation.walToken===null&&observation.shmToken===null;
      const pre=await Promise.all([inspect(pin.descriptorHash,false),inspect(descriptor.descriptorHash,true)]);
      if(!isDeepStrictEqual(pre,[previous,successor]))windowsGenerationConflict();
      await verifyHistoryAndRoute();await checkDirectories();
      // On a late non-cooperating writer, a prior valid cleanup may have
      // removed only an empty sidecar. Never admit B until both main files
      // are revalidated and both generations are clean.
      if(previous.walToken!==null){
        recoverPrivateZeroWalGeneration(db(pin.descriptorHash),pin.descriptorHash,{expectedCut:intent.checkpoints});
      }
      const cleanedPrevious=await inspect(pin.descriptorHash,false);
      if(!sameMain(previous,cleanedPrevious)||!clean(cleanedPrevious))windowsGenerationConflict();
      if(!isDeepStrictEqual(await inspect(descriptor.descriptorHash,true),successor))windowsGenerationConflict();
      await verifyHistoryAndRoute();await checkDirectories();
      if(successor.walToken!==null){
        recoverPrivateZeroWalGeneration(db(descriptor.descriptorHash),descriptor.descriptorHash,{expectedBytes:bytes});
      }
      const cleanedSuccessor=await inspect(descriptor.descriptorHash,true);
      if(!sameMain(successor,cleanedSuccessor)||!clean(cleanedSuccessor))windowsGenerationConflict();
      if(!isDeepStrictEqual(await inspect(pin.descriptorHash,false),cleanedPrevious))windowsGenerationConflict();
      inspectPrivateZeroWalGeneration(db(pin.descriptorHash),pin.descriptorHash,{expectedCut:intent.checkpoints});
      inspectPrivateZeroWalGeneration(db(descriptor.descriptorHash),descriptor.descriptorHash,{expectedBytes:bytes});
      if(!isDeepStrictEqual(await inspect(pin.descriptorHash,false),cleanedPrevious)||
         !isDeepStrictEqual(await inspect(descriptor.descriptorHash,true),cleanedSuccessor))windowsGenerationConflict();
      await verifyHistoryAndRoute();await checkDirectories();
    }
    return Object.freeze({interruptedGenerationsObserved:true,historicalOnly:true,
      descriptorHash:descriptor.descriptorHash,previousDescriptorHash:pin.descriptorHash,
      closedReceiptHash:receipt.closedReceiptHash,
      previousWal:previous.walToken!==null,successorWal:successor.walToken!==null,
      commitPermitted:false,editorResumePermitted:false});
  }catch(error){primary=error;throw error;}
  finally{try{await client.close();}catch(error){if(!primary)throw error;}}
}

// The ordinary managed parents are never adopted as private or repaired.
// The native helper creates/reopens only the descriptor-addressed protected
// child after checking the existing parent owner/trust, then seals exact B
// bytes with its root-bound lease. Cooperating publication/activation locks
// are held by the caller; no SQLite writer or B route is started here.
async function installWindowsManagedGeneration({launch,descriptor,bytes,options,recheck,signal,verifyOnly=false}){
  const {verifyEmptyDurableSessionGeneration}=await import("../../server/src/durable-session-store.mjs");
  const namespace=path.join(launch.managedRoot,".teamforge-coordinator","generations");
  const reject=()=>fail("private_managed_generation_conflict","Managed Session generation differs from the exact empty staged B or has a route.");
  await assertNoRedirectedDirectorySegments(namespace);
  const parent=await lstat(namespace,{bigint:true});
  if(!parent.isDirectory()||parent.isSymbolicLink()||parent.ino<=0n)reject();
  const assertParent=async()=>{
    await assertNoRedirectedDirectorySegments(namespace);
    if(!sameDirectory(parent,await lstat(namespace,{bigint:true})))reject();
    await recheck();signal?.throwIfAborted();
  };
  await assertParent();
  const {root,client}=await openBundledWindowsManagedGeneration({runtimeRoot:options.runtimeRoot,
    manifestSha256:options.manifestSha256,managedRoot:launch.managedRoot,descriptorHash:descriptor.descriptorHash,create:!verifyOnly});
  let primary;
  try{
    if(!verifyOnly)await client.acquirePrepareLease();
    // Deterministic private staging name for this exact B: an interrupted
    // completed staging write can be sealed again; never replace bad bytes.
    const stage=".g.tmp"; // the descriptor-addressed root is already unique
    const inspect=async(finalExpected)=>{
      await assertParent();
      const names=new Set();
      for await(const entry of await opendir(root)){
        if(!entry.isFile()||![".prepare.windows.lock",windowsGenerationName,stage].includes(entry.name))reject();
        names.add(entry.name);
      }
      if(!names.has(".prepare.windows.lock")|| (finalExpected&&(!names.has(windowsGenerationName)||names.has(stage))) ||
         (names.has(windowsGenerationName)&&names.has(stage)))reject();
      return names;
    };
    const verify=async()=>{
      await inspect(true);
      if(!(await client.readCheckpointRecord("generation",windowsGenerationLimit))?.equals(bytes))reject();
      try{verifyEmptyDurableSessionGeneration(path.join(root,windowsGenerationName),descriptor.descriptorHash);}catch{reject();}
      if(!(await client.readCheckpointRecord("generation",windowsGenerationLimit))?.equals(bytes))reject();
      await assertParent();
    };
    if(verifyOnly){await verify();return;}
    const names=await inspect(false);
    const prior=await client.readCheckpointRecord("generation",windowsGenerationLimit);
    if(prior){if(!prior.equals(bytes))reject();await verify();return;}
    if(names.has(windowsGenerationName))reject();
    if(!names.has(stage))await client.writeStage(stage,bytes);
    if(!(await client.read(stage,windowsGenerationLimit)).equals(bytes))reject();
    await assertParent();
    await client.sealManagedGeneration(bytes);
    await verify();
  }catch(error){primary=error;throw error;}
  finally{try{await client.close();}catch(error){if(!primary)throw error;}}
}

// A signed native Windows close receipt is a historical record, never an
// activation decision. The only writer is the owner-local Host after an
// authenticated graceful stop and confirmed process exit. A later reader
// may verify an existing receipt, but cannot synthesize a missing one.
function windowsClosedAConflict(){
  fail("private_closed_a_conflict","Closed A receipt or database differs from the verified cut.");
}
function windowsClosedReceiptBody(pin,descriptor,intent,observedAt){
  return {kind:"teamforge-private-closed-a-v1",previousDescriptorHash:pin.descriptorHash,
    candidateDescriptorHash:descriptor.descriptorHash,projectUuid:descriptor.projectUuid,
    roundId:intent.proof.expectedRoundId,checkpoints:intent.checkpoints,observedAt,
    commitPermitted:false,editorResumePermitted:false};
}
function verifyWindowsClosedReceipt(raw,pin,descriptor,intent){
  if(!raw||raw.length>transitionLimit)windowsClosedAConflict();
  let record;try{record=JSON.parse(raw);}catch{windowsClosedAConflict();}
  const {body,signature}=record??{};
  if(!body||!Number.isSafeInteger(body.observedAt)||body.observedAt<intent.observedAt||
      !isDeepStrictEqual(body,windowsClosedReceiptBody(pin,descriptor,intent,body.observedAt))||
      !verifyText(descriptor.ownerPublicKey,intentText(body),signature))windowsClosedAConflict();
  return {closedReceiptRecorded:true,closedReceiptHash:createHash("sha256").update(raw).digest("hex"),
    historicalOnly:true,commitPermitted:false,editorResumePermitted:false};
}

export function persistWindowsPrivateClosedA(input,options,checkpoints,confirmedStop){
  // This is an internal observed-stop result, not a Bridge request or user
  // assertion. The independent SQLite check below must still establish
  // the exact closed durable cut. Never retry a failed stop by writing a receipt.
  if(confirmedStop?.stopped!==true||confirmedStop.owned!==true||confirmedStop.graceful!==true||
     confirmedStop.forced!==false||confirmedStop.method!=="private_pause_stop"||
     confirmedStop.exitCode!==0||confirmedStop.signal!==null)windowsClosedAConflict();
  return withWindowsClosedAReceipt(input,options,checkpoints,true,async({pin,descriptor,intent,engine,client,check,signal})=>{
    const owner=await loadIdentity(engine.ownerKeyPath(descriptor.projectUuid));
    if(owner.keyId!==descriptor.ownerKeyId||owner.publicKey!==descriptor.ownerPublicKey)stale();
    await client.acquirePrepareLease();await check();
    if(await client.readCheckpointRecord("candidate",transitionLimit)||await client.readCheckpointRecord("intent",transitionLimit))windowsClosedAConflict();
    const observedAt=Date.now();
    if(observedAt<intent.observedAt)windowsClosedAConflict();
    const body=windowsClosedReceiptBody(pin,descriptor,intent,observedAt);
    const bytes=Buffer.from(JSON.stringify({body,signature:signText(owner,intentText(body))}));
    if(bytes.length>transitionLimit)windowsClosedAConflict();
    const stage=".candidate-"+randomUUID()+".tmp";
    await client.writeStage(stage,bytes);
    if(!(await client.read(stage,transitionLimit)).equals(bytes))windowsClosedAConflict();
    await check();signal?.throwIfAborted();
    try{
      await client.seal(stage,bytes);
      const retained=await client.readCheckpointRecord("candidate",transitionLimit);
      if(!retained?.equals(bytes))windowsClosedAConflict();
      const result=verifyWindowsClosedReceipt(retained,pin,descriptor,intent);
      await check();return result;
    }catch(error){throw Object.assign(new Error("Private Windows closed A receipt could not be confirmed.",{cause:error}),
      {code:"private_closed_a_unconfirmed"});}
  });
}

export function readWindowsPrivateClosedA(input,options){
  return withVerifiedWindowsClosedReceipt(input,options,({result})=>result);
}

function withVerifiedWindowsClosedReceipt(input,options,use,heldReview,committed=heldReview?.committed??false){
  return withWindowsClosedAReceipt(input,options,null,false,async({pin,descriptor,manifest,launch,source,published,intent,client,check})=>{
    await check();
    if(await client.readCheckpointRecord("intent",transitionLimit))windowsClosedAConflict();
    const raw=await client.readCheckpointRecord("candidate",transitionLimit);
    const result=verifyWindowsClosedReceipt(raw,pin,descriptor,intent);
    if(!(await client.readCheckpointRecord("candidate",transitionLimit))?.equals(raw))windowsClosedAConflict();
    const value=await use({result,pin,descriptor,manifest,launch,source,published,intent,record:JSON.parse(raw)});
    if(!(await client.readCheckpointRecord("candidate",transitionLimit))?.equals(raw))windowsClosedAConflict();
    await check();return value;
  },heldReview,committed);
}

// Initial closed verification for an already approved B. No override of the
// held-review check, receipt creation or normal startup is permitted.
export function readWindowsPrivateCommittedSuccessor(input,options){
  return withVerifiedWindowsClosedReceipt(input,options,({result,pin,descriptor,manifest,launch,source,published,record})=>({
    descriptor,manifest,launch,source,published,record,body:record.body,closedReceiptHash:result.closedReceiptHash,
    cut:{projectId:descriptor.projectId,candidateDescriptorHash:descriptor.descriptorHash,previousDescriptorHash:pin.descriptorHash,
      checkpoints:record.body.checkpoints,closedReceiptHash:result.closedReceiptHash,reviewBinding:windowsPrivateSuccessorReviewBinding(input,options)}
  }),undefined,true);
}

// Live owner-local commit uses a historical receipt reader under the A lease
// already held by its child, not another SQLite connection to the live
// stores. Closed startup and historical receipt writing still require
// the independent closed cut check. No publication is performed here.
export function readWindowsPrivateSuccessorHeld(input,options,{cut,authorize,committed=false}={}){
  if(typeof authorize!=="function"||!cut||typeof committed!=="boolean")windowsClosedAConflict();
  const expected=structuredClone(cut);
  if(expected.reviewBinding!==windowsPrivateSuccessorReviewBinding(input,options))windowsClosedAConflict();
  return withVerifiedWindowsClosedReceipt(input,options,({result,descriptor,manifest,launch,source,published,record})=>{
    if(result.closedReceiptHash!==expected.closedReceiptHash)windowsClosedAConflict();
    return {descriptor,manifest,launch,source,published,record,body:record.body,closedReceiptHash:result.closedReceiptHash};
  },{cut:expected,authorize,committed});
}

// Windows owner-local blocked startup; require the exact historical receipt
// and existing protected B generation, never reconstruct or select B here.
// The child independently takes the old SQLite writer lease before starting.
export function verifyWindowsPrivateSuccessorStart(input,options){
  input={...input};options={...options};
  return withVerifiedWindowsClosedReceipt(input,options,async({result,pin,descriptor,launch,intent})=>{
    await stageWindowsPrivateManaged(input,options,true,true);
    const root=await realpath(await assertNoRedirectedDirectorySegments(launch.managedRoot));
    // Native parent trust is checked before the blocked process can open B.
    // Unlike a plain missing stat, an untrusted or missing route parent is
    // not treated as evidence that the exact marker is safely absent.
    const absentRoute=await openBundledWindowsManagedRoute({runtimeRoot:options.runtimeRoot,manifestSha256:options.manifestSha256,
      managedRoot:root,projectUuid:descriptor.projectUuid,descriptorHash:descriptor.descriptorHash,mode:"absent"});
    await absentRoute.client.close();
    return {launch,descriptor,database:path.join(root,".teamforge-coordinator","generations",descriptor.descriptorHash,windowsGenerationName),
      cut:{projectId:descriptor.projectId,previousDescriptorHash:pin.descriptorHash,candidateDescriptorHash:descriptor.descriptorHash,
        checkpoints:intent.checkpoints,closedReceiptHash:result.closedReceiptHash,reviewBinding:windowsPrivateSuccessorReviewBinding(input,options)}};
  });
}

function withWindowsClosedAReceipt(input,options,checkpoints,create,use,heldReview,committed=heldReview?.committed??false){
  if(create&&(heldReview!==undefined||committed))windowsClosedAConflict();
  input={...input};options={...options};checkpoints=checkpoints===null?null:structuredClone(checkpoints);
  return withWindowsPrivateHostSlot(input,options,(pin,source)=>
    withVerifiedWindowsHostCheckpoint(pin,source,verified=>
      withWindowsOfflineRecordSlot(source,options,false,async(history,historyRoot)=>{
        const {descriptor,manifest,launch,source:sourceDescriptor,published,engine,assertFresh,signal}=verified;
        const intent=await readWindowsHistoricalRecord(history,descriptor,pin);
        if(!intent||await history.readCheckpointRecord("intent",transitionLimit)||
          (checkpoints!==null&&!isDeepStrictEqual(normalizeCut(descriptor,checkpoints),intent.checkpoints)))windowsClosedAConflict();
        const dbPath=path.join(launch.managedRoot,".teamforge-coordinator","generations",pin.descriptorHash,"durable-sessions.sqlite");
        const {verifyClosedDurableSessionCut}=await import("../../server/src/durable-session-store.mjs");
        const check=async()=>{
          await assertFresh();
          if(!isDeepStrictEqual(await readWindowsHistoricalRecord(history,descriptor,pin),intent)||
             await history.readCheckpointRecord("intent",transitionLimit))windowsClosedAConflict();
          if(heldReview!==undefined){
            const cut=heldReview.cut;
            if(cut.projectId!==descriptor.projectId||cut.previousDescriptorHash!==pin.descriptorHash||
               cut.candidateDescriptorHash!==descriptor.descriptorHash||
               !isDeepStrictEqual(cut.checkpoints,intent.checkpoints))windowsClosedAConflict();
            await heldReview.authorize();
          }else{
            try{verifyClosedDurableSessionCut(dbPath,pin.descriptorHash,intent.checkpoints);}catch{windowsClosedAConflict();}
          }
          signal?.throwIfAborted();
        };
        await check(); // No receipt directory is created before exact closed A is verified.
        const name="closed-a",identity=await history[create?"ensureDirectory":"inspectDirectory"](name);
        const client=await openBundledWindowsPrivateStorage({runtimeRoot:options.runtimeRoot,manifestSha256:options.manifestSha256,
          privateRoot:path.join(historyRoot,name),expectedRoot:identity});
        let primary;
        try{return await use({pin,descriptor,manifest,launch,source:sourceDescriptor,published,intent,engine,client,check,signal});}
        catch(error){primary=error;throw error;}
        finally{try{await client.close();}catch(error){if(!primary)throw error;}}
      }),{committed}));
}

// Logical adapter test entry: it still validates the exact saved candidate
// and proof; only owner-private native directory mechanics are substituted.
export function persistWindowsOfflineTransitionInSlot(input,source,client,proof,checkpoints) {
  if(source.client===client)fail("invalid_checkpoint_directory","A distinct historical slot is required.");
  proof=structuredClone(proof);checkpoints=structuredClone(checkpoints);
  return withVerifiedWindowsHostCheckpoint(input,source,verified=>{
    const body=buildHistoricalIntent(input,verified.descriptor,proof,checkpoints,Date.now());
    return persistVerifiedWindowsHistoricalIntent(input,verified,client,body);
  });
}

function validateBundleOptions(bundleId,maxChunkBytes) {
  if(bundleId===undefined) fail("invalid_host_checkpoint_request","An explicit bundle UUID is required.");
  validateWindowsCheckpointSlotId(bundleId);
  if(!Number.isSafeInteger(maxChunkBytes)||maxChunkBytes<1||maxChunkBytes>1024**3)
    fail("invalid_host_checkpoint_request","Bounded private bundle budget is required.");
}

// Explicit local transport only; the signed envelope omits Host-private
// launch settings, paths, prior pin, keys and receipts. No network sharing.
export async function exportWindowsPrivateHostCheckpoint(input,{bundleId,maxChunkBytes,...sourceOptions}={}) {
  input={...input};
  validateBundleOptions(bundleId,maxChunkBytes);
  let observed;
  try {
    return await withWindowsPrivateHostSlot(input,sourceOptions,(pin,source)=>
      withVerifiedWindowsHostCheckpoint(pin,source,async verified=>{
        const dest=await openWindowsHostBundleSlot(pin,{runtimeRoot:sourceOptions.runtimeRoot,
          manifestSha256:sourceOptions.manifestSha256,bundleId,create:true});
        let primary;
        try {return observed=await exportVerifiedWindowsBundle(verified,dest.client,bundleId,maxChunkBytes);}
        catch(error){primary=error;throw error;}
        finally{try{await dest.client.close();}catch(error){if(!primary)throw error;}}
      }));
  }catch(error){if(observed)throw bundleOutcomeUnconfirmed(error,observed);throw error;}
}

export async function exportWindowsHostCheckpointInSlot(input,source,{client,bundleId,maxChunkBytes}) {
  validateBundleOptions(bundleId,maxChunkBytes);
  if(source.client===client) fail("invalid_checkpoint_directory","A distinct bundle destination is required.");
  let observed;
  try {
    return await withVerifiedWindowsHostCheckpoint(input,source,async verified=>
      observed=await exportVerifiedWindowsBundle(verified,client,bundleId,maxChunkBytes));
  }catch(error){if(observed)throw bundleOutcomeUnconfirmed(error,observed);throw error;}
}

// Sealed bytes can exist after a lost acknowledgement or a save at the
// rename boundary. Treat the bundle as a historical signed candidate only;
// no current readiness or publication authority is inferred from existence.
function bundleOutcomeUnconfirmed(error,{bundleId,manifestHash,descriptorHash}) {
  return Object.assign(new Error("Private bundle seal or final source review needs exact readback.",{cause:error}),{
    code:"checkpoint_bundle_commit_unconfirmed",recovery:Object.freeze({bundleId,expectedManifestHash:manifestHash,
      expectedDescriptorHash:descriptorHash})});
}

async function exportVerifiedWindowsBundle({descriptor,manifest,store,assertFresh,signal},client,bundleId,maxChunkBytes) {
  const chunks=assertPrivateTransitionMetadata(descriptor,manifest);
  const bytes=Buffer.from(JSON.stringify({descriptor,manifest}));
  const limit=2*SIGNED_PUBLICATION_METADATA_LIMIT_BYTES;
  if(bytes.length>limit)fail("invalid_checkpoint_record","Private bundle metadata exceeds its local limit.");
  const occupied=()=>fail("checkpoint_bundle_occupied","A different or unrecognized private bundle is present.");
  signal?.throwIfAborted();
  await client.acquirePrepareLease();
  const intent=await client.readCheckpointRecord("intent",limit);
  const sealed=await client.readCheckpointRecord("candidate",limit);
  if((intent&&!intent.equals(bytes))||(sealed&&(!intent||!sealed.equals(bytes))))occupied();
  await assertFresh();
  const target=createWindowsPrivateCheckpointStore(client);
  const requireExact=async(kind)=>{
    if(!(await client.readCheckpointRecord(kind,limit))?.equals(bytes))occupied();
  };
  if(!intent) {
    const stage=".prepare-intent-"+randomUUID()+".tmp";
    await client.writePrepareIntent(stage,bytes);
    if(!(await client.read(stage,limit)).equals(bytes))occupied();
    await assertFresh();
    await client.sealPrepareIntent(stage,bytes);
    await requireExact("intent");
  }
  if(!sealed){
    const writer=createWindowsPrivateCheckpointStore(client,{writeBudgetBytes:maxChunkBytes});
    for(const {hash,size} of chunks){
      signal?.throwIfAborted();
      await writer.put(await store.read(hash,size),hash);
    }
  }
  await verifyPrivateCheckpointContent(manifest,target,signal);
  await requireExact("intent");
  await assertFresh();
  const result={state:"private_candidate_exported",shared:false,commitPermitted:false,editorResumePermitted:false,
    bundleId,bundleFormat:"envelope-v1",revision:descriptor.baselineRevision,manifestHash:descriptor.manifestHash,descriptorHash:descriptor.descriptorHash};
  if(!sealed){
    const stage=".candidate-"+randomUUID()+".tmp";
    await client.writeStage(stage,bytes);
    if(!(await client.read(stage,limit)).equals(bytes))occupied();
    await assertFresh();
    try{
      await client.seal(stage,bytes);
      await requireExact("candidate");
      await assertFresh();
    }catch(error){throw bundleOutcomeUnconfirmed(error,result);}
  }else{
    await requireExact("candidate");
    await assertFresh();
  }
  return result;
}

// Keep private records and native client lifetime inside the verifier. The
// consumer never supplies an asserted descriptor or bypasses content review.
// Recheck the source and exact records after the consumer finishes as well.
async function withVerifiedWindowsHostCheckpoint(input,{client,expectedManifestHash,expectedDescriptorHash,signal},use,{committed=false}={}) {
  input={...input};
  const pin=validateWindowsBaselineInput(input);
  const {projectUuid,revision,manifestHash,descriptorHash}=pin;
  validateWindowsReviewDigests(expectedManifestHash,expectedDescriptorHash);
  signal?.throwIfAborted();
  const readPin=()=>committed?readPinnedCommitted(input,pin,{expectedManifestHash,expectedDescriptorHash}):readPinned(input,pin);
  const before=await readPin();
  const {launch}=before;
  const approved=await loadStoredPublication({managedRoot:launch.managedRoot,
    projectId:launch.settings.projectId,projectUuid,manifestHash,descriptorHash,requireApproved:!committed});
  if(!matches(approved.descriptor,pin)||approved.descriptor.ownerKeyId!==before.published.ownerKeyId||
      approved.descriptor.unityVersion!==before.source.descriptor.unityVersion) stale();
  const limit=2*SIGNED_PUBLICATION_METADATA_LIMIT_BYTES;
  const bad=()=>fail("invalid_checkpoint_record","Private checkpoint record is absent, invalid or changed.");
  const bytes=await client.readCheckpointRecord("candidate",limit);
  const intent=await client.readCheckpointRecord("intent",limit);
  if(!bytes||!intent||!bytes.equals(intent)) bad();
  let staged;
  try {staged=JSON.parse(bytes);} catch {bad();}
  if(!staged||!isDeepStrictEqual(Object.keys(staged).sort(),["descriptor","launchSettingsDigest","manifest","pin","schemaVersion"])||
      staged.schemaVersion!==1||!isDeepStrictEqual(staged.pin,pin)||
      staged.launchSettingsDigest!==input.launchSettingsDigest||
      staged.descriptor?.descriptorHash!==expectedDescriptorHash||
      staged.descriptor?.baselineRevision!==revision+1||staged.manifest?.baselineRevision!==revision+1||
      staged.descriptor?.unityVersion!==approved.descriptor.unityVersion||
      staged.descriptor?.ownerPublicKey!==approved.descriptor.ownerPublicKey||
      staged.descriptor?.publisherKeyId!==approved.descriptor.ownerKeyId) bad();
  validateDescriptor(staged.descriptor,{expectedProjectId:launch.settings.projectId,expectedProjectUuid:projectUuid,
    expectedManifestHash,trustedOwnerKeyId:approved.descriptor.ownerKeyId});
  validateManifest(staged.manifest,{expectedProjectUuid:projectUuid,expectedManifestHash});
  assertPublicationMetadataFits({descriptor:staged.descriptor,manifest:staged.manifest});
  const store=createWindowsPrivateCheckpointStore(client);
  await verifyPrivateCheckpointContent(staged.manifest,store,signal);
  const current=await buildManifest({projectRoot:launch.sourceProjectRoot,projectUuid,baselineRevision:revision+1,
    chunkSize:approved.manifest.chunkSize,store:{put(){}},checkPublicationBudget:true,signal,retainSourceCheck:true});
  const assertFresh=async()=>{
    const after=await readPin();
    if(!isDeepStrictEqual(after.published,before.published)||after.source.digest!==before.source.digest) stale();
    if(!(await client.readCheckpointRecord("intent",limit))?.equals(bytes)||
        !(await client.readCheckpointRecord("candidate",limit))?.equals(bytes)) bad();
    await current.assertSourceUnchanged(signal);
    signal?.throwIfAborted();
  };
  await assertFresh();
  const engine=new ProjectPeerEngine({managedRoot:launch.managedRoot});
  if(current.manifestHash!==expectedManifestHash) {
    const {addedCount,changedCount,deletedCount}=engine.summarizePublicationChanges(current.manifest,staged.manifest);
    fail("checkpoint_source_differs","Saved Project files differ from the private checkpoint.",
      {fileDelta:{added:addedCount,changed:changedCount,deleted:deletedCount}});
  }
  signal?.throwIfAborted();
  const result=await use({pin,descriptor:staged.descriptor,manifest:staged.manifest,approved,engine,launch,source:before.source,published:before.published,signal,store,assertFresh});
  await assertFresh();
  return result;
}

// Internal algorithm with an already verified, identity-bound storage client.
// The production wrapper owns that client's process lifetime. A test adapter
// does not establish native Windows storage evidence.
export async function prepareWindowsHostCheckpointInSlot(input,{client,maxChunkBytes,signal}) {
  const pin=validateWindowsPrepareInput(input,maxChunkBytes);
  const {projectUuid,revision,manifestHash}=pin;
  const {launchSettingsDigest}=input;
  signal?.throwIfAborted();
  await client.acquirePrepareLease();
  const before=await readPinned(input,pin);
  const {launch}=before;
  const approved=await loadStoredPublication({managedRoot:launch.managedRoot,
    projectId:launch.settings.projectId,projectUuid,manifestHash,requireApproved:true});
  if(!matches(approved.descriptor,pin)||approved.descriptor.ownerKeyId!==before.published.ownerKeyId||
      approved.descriptor.unityVersion!==before.source.descriptor.unityVersion) stale();
  const engine=new ProjectPeerEngine({managedRoot:launch.managedRoot});
  const owner=await loadIdentity(engine.ownerKeyPath(projectUuid));
  if(owner.keyId!==approved.descriptor.ownerKeyId||owner.publicKey!==approved.descriptor.ownerPublicKey) stale();

  const scan=store=>buildManifest({projectRoot:launch.sourceProjectRoot,projectUuid,
    baselineRevision:revision+1,chunkSize:approved.manifest.chunkSize,store,
    checkPublicationBudget:true,signal,retainSourceCheck:true});
  async function stillPinned(saved) {
    const after=await readPinned(input,pin);
    if(!isDeepStrictEqual(after.published,before.published)||after.source.digest!==before.source.digest) stale();
    await saved.assertSourceUnchanged(signal);
    signal?.throwIfAborted();
  }
  const proposed=await scan({put() {}});
  assertReviewedSource(input, proposed.manifestHash);
  if(isDeepStrictEqual(proposed.manifest.files,approved.manifest.files))
    fail("checkpoint_no_saved_changes","The approved baseline already contains these files.");
  const descriptor=createDescriptor({projectId:launch.settings.projectId,projectUuid,
    baselineRevision:revision+1,manifestHash:proposed.manifestHash,
    unityVersion:approved.descriptor.unityVersion,ownerIdentity:owner});
  assertPublicationMetadataFits({descriptor,manifest:proposed.manifest});
  const limit=2*SIGNED_PUBLICATION_METADATA_LIMIT_BYTES;
  const record=Buffer.from(JSON.stringify({schemaVersion:1,pin,launchSettingsDigest,descriptor,manifest:proposed.manifest}));
  if(record.length>limit) fail("invalid_checkpoint_record","The private checkpoint record exceeds its local limit.");
  await stillPinned(proposed);

  // An immutable intent pins the *entire* signed candidate before any chunk
  // write. Retries for a changed A, saved project, or owner cannot accumulate
  // unrelated chunks or adopt an unfamiliar candidate. No automatic cleanup.
  const intent=await client.readCheckpointRecord("intent",limit);
  const candidate=await client.readCheckpointRecord("candidate",limit);
  const occupied=()=>fail("checkpoint_slot_occupied","A different or unrecognized private checkpoint is present.");
  if((intent&&!intent.equals(record))||(candidate&&(!intent||!candidate.equals(record)))) occupied();
  const readStore=createWindowsPrivateCheckpointStore(client);
  const result=(state)=>({state,shared:false,revision:revision+1,
    manifestHash:proposed.manifestHash,descriptorHash:descriptor.descriptorHash});
  if(candidate) {
    await verifyPrivateCheckpointContent(proposed.manifest,readStore,signal);
    await stillPinned(proposed);
    if(!(await client.readCheckpointRecord("candidate",limit))?.equals(record)) occupied();
    return result("recovered_locally");
  }
  if(!intent) {
    const stage=".prepare-intent-"+randomUUID()+".tmp";
    await client.writePrepareIntent(stage,record);
    if(!(await client.read(stage,limit)).equals(record)) occupied();
    await stillPinned(proposed);
    await client.sealPrepareIntent(stage,record);
    if(!(await client.readCheckpointRecord("intent",limit))?.equals(record)) occupied();
  }
  const allowed=new Map();
  for(const file of proposed.manifest.files) for(const chunk of file.chunks) {
    if(allowed.has(chunk.hash)&&allowed.get(chunk.hash)!==chunk.size) occupied();
    allowed.set(chunk.hash,chunk.size);
  }
  const writes=createWindowsPrivateCheckpointStore(client,{writeBudgetBytes:maxChunkBytes});
  const built=await scan({put(data,hash) {
    if(allowed.get(hash)!==data.byteLength)
      fail("checkpoint_source_differs","Saved Project files differ from the private preparation intent.");
    return writes.put(data,hash);
  }});
  if(built.manifestHash!==proposed.manifestHash) stale();
  await verifyPrivateCheckpointContent(built.manifest,readStore,signal);
  await stillPinned(built);
  if(!(await client.readCheckpointRecord("intent",limit))?.equals(record)) occupied();
  const stage=".candidate-"+randomUUID()+".tmp";
  await client.writeStage(stage,record);
  if(!(await client.read(stage,limit)).equals(record)) occupied();
  await stillPinned(built);
  try {
    await client.seal(stage,record);
    if(!(await client.readCheckpointRecord("candidate",limit))?.equals(record)) occupied();
    await stillPinned(built);
  } catch(error) {
    throw Object.assign(new Error("Private candidate commit needs exact readback.",{cause:error}),{
      code:"checkpoint_commit_unconfirmed",recovery:Object.freeze({
        expectedManifestHash:proposed.manifestHash,expectedDescriptorHash:descriptor.descriptorHash})});
  }
  return result("prepared_locally");
}
