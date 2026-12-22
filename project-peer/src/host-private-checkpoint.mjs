import { constants } from "node:fs";
import { randomUUID } from "node:crypto";
import { lstat, mkdir, open, opendir, rename, rm, rmdir, unlink } from "node:fs/promises";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { ChunkStore } from "./content-store.mjs";
import { SHA256_PATTERN, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { createDescriptor, validateDescriptor } from "./descriptor.mjs";
import { fail } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { loadIdentity } from "./identity.mjs";
import { summarizeCheckpointReview } from "./host-checkpoint-preview.mjs";
import { createPrivateReadinessRound, verifyPrivateReadinessSet } from "./private-readiness-proof.mjs";
import { assertPrivateTransitionMetadata } from "./private-transition-metadata.mjs";
import { loadLaunchSettings } from "./launch-settings.mjs";
import { buildManifest, validateManifest } from "./manifest.mjs";
import { verifyPrivateCheckpointContent } from "./private-checkpoint-content.mjs";
import { replacePrivateCheckpointRecord } from "./private-checkpoint-record.mjs";
import { ProjectPeerEngine } from "./project-peer.mjs";
import { withProcessBoundLock } from "./process-bound-lock.mjs";
import { assertPublicationMetadataFits } from "./publication-metadata.mjs";
import { loadStoredPublication, readPublishedBaseline } from "./stored-publication.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";
import { openWindowsHostCheckpointSlot, openWindowsHostBundleSlot, validateWindowsCheckpointSlotId } from "./windows-private-checkpoint-slot.mjs";
import { createWindowsPrivateCheckpointStore } from "./windows-private-checkpoint-store.mjs";

const sameDirectory = (a, b) => a.isDirectory() && b.isDirectory() && a.dev === b.dev && a.ino === b.ino;

const matches = (value, pin) => value?.projectUuid === pin.projectUuid &&
  value.baselineRevision === pin.revision && value.manifestHash === pin.manifestHash &&
  value.descriptorHash === pin.descriptorHash;
function stale() { fail("host_checkpoint_stale", "The pinned Host baseline changed."); }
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
function requireLinuxPrivateStorage() {
  if (process.platform !== "linux") {
    fail("checkpoint_platform_unverified", "Private checkpoint storage is currently verified only on Linux.");
  }
}
async function inspectPrivateRoot(directory, launch) {
  const root = await assertNoRedirectedDirectorySegments(directory);
  const hostRoots = await Promise.all([launch.managedRoot, launch.sourceProjectRoot]
    .map(p => assertNoRedirectedDirectorySegments(p)));
  const info = await lstat(root);
  if (!info.isDirectory() || info.uid !== process.getuid() || (info.mode & 0o077) !== 0 ||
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
  const uid = BigInt(process.getuid());
  const owned = info => info.uid === uid && info.dev === identity.dev;
  function safeFile(info, expected) {
    return info.isFile() && owned(info) && (info.mode & 0o077n) === 0n &&
      info.nlink === 1n && (!expected || (info.ino === expected.ino && info.dev === expected.dev));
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
    if (!info.isDirectory() || !owned(info) || (info.mode & 0o077n) !== 0n) refuse();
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
    const regularOwner = entry => entry?.isFile() && entry.uid === BigInt(process.getuid()) &&
      (entry.mode & 0o077n) === 0n && entry.nlink === 1n && entry.size === BigInt(bytes.length);
    if (!regularOwner(marker)) uncertain();
    const handle = await open(markerPath, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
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
      if (!current || !sameDirectory(chunks, current) || current.uid !== BigInt(process.getuid()) ||
          (current.mode & 0o077n) !== 0n || await entryOrMissing(path.join(root, "candidate.json")))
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
    const store = new ChunkStore(chunkRoot);
    let written = 0;
    let committing = false;
    let recovery;
    try {
      await assertPrivateDirectories();
      const scan = store => buildManifest({ projectRoot: launch.sourceProjectRoot, projectUuid,
        baselineRevision: revision + 1, chunkSize: approved.manifest.chunkSize, store,
        checkPublicationBudget: true, signal, retainSourceCheck: true });
      const candidate = await scan({ async put(bytes, hash) {
        written += bytes.length;
        if (written > maxChunkBytes) fail("checkpoint_storage_budget", "Private checkpoint exceeds the local chunk budget.");
        // ChunkStore's general-use bucket creation uses the process umask.
        // Give private staging buckets an explicit restrictive mode instead.
        await mkdir(path.dirname(store.pathForHash(hash)), { recursive: true, mode: 0o700 });
        await store.put(bytes, hash);
      } });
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

async function readCandidate(input, { directory, expectedManifestHash, expectedDescriptorHash, signal }, mode) {
  requireLinuxPrivateStorage();
  const recover = mode === "recover";
  const checkCurrent = mode === "check-current";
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
  const before = await readPinned(input, pin);
  const { launch } = before;
  const { root, info } = await inspectPrivateRoot(directory, launch);
  const approved = await loadStoredPublication({ managedRoot: launch.managedRoot,
    projectId: launch.settings.projectId, projectUuid, manifestHash, requireApproved: true });
  if (!matches(approved.descriptor, pin) || approved.descriptor.ownerKeyId !== before.published.ownerKeyId ||
      approved.descriptor.unityVersion !== before.source.descriptor.unityVersion) stale();

  const filePath = path.join(root, "candidate.json");
  const chunkPath = await assertNoRedirectedDirectorySegments(path.join(root, "chunks"));
  const chunks = await lstat(chunkPath);
  if (!chunks.isDirectory() || chunks.uid !== process.getuid() || (chunks.mode & 0o077) !== 0)
    fail("invalid_checkpoint_directory", "Unsafe private checkpoint chunk directory.");
  const sameFile = (a, b) => a.isFile() && b.isFile() && a.dev === b.dev && a.ino === b.ino &&
    a.size === b.size && a.uid === b.uid && a.mode === b.mode;
  const bad = () => fail("invalid_checkpoint_record", "Private checkpoint record is invalid or changed.");
  const limit = 2 * SIGNED_PUBLICATION_METADATA_LIMIT_BYTES;
  const initial = await lstat(filePath);
  if (!initial.isFile() || initial.uid !== process.getuid() || (initial.mode & 0o077) !== 0 ||
      initial.size < 1 || initial.size > limit) bad();
  const handle = await open(filePath, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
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
    const store = new ChunkStore(chunkPath);
    await verifyPrivateCheckpointContent(staged.manifest, store, signal);
    const current = checkCurrent
      ? await buildManifest({ projectRoot: launch.sourceProjectRoot, projectUuid,
        baselineRevision: revision + 1, chunkSize: approved.manifest.chunkSize,
        store: { put() {} }, checkPublicationBudget: true, signal, retainSourceCheck: true })
      : null;
    const after = await readPinned(input, pin);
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
    return { state: checkCurrent ? "source_matches_candidate" : recover ? "recovered_locally" : "prepared_locally",
      shared: false, revision: revision + 1,
      manifestHash: verifiedManifestHash, descriptorHash: staged.descriptor.descriptorHash };
  } finally { await handle.close(); }
}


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
    return await use(input,{client:slot.client,expectedManifestHash,expectedDescriptorHash,signal});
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
async function withVerifiedWindowsHostCheckpoint(input,{client,expectedManifestHash,expectedDescriptorHash,signal},use) {
  input={...input};
  const pin=validateWindowsBaselineInput(input);
  const {projectUuid,revision,manifestHash,descriptorHash}=pin;
  validateWindowsReviewDigests(expectedManifestHash,expectedDescriptorHash);
  signal?.throwIfAborted();
  const before=await readPinned(input,pin);
  const {launch}=before;
  const approved=await loadStoredPublication({managedRoot:launch.managedRoot,
    projectId:launch.settings.projectId,projectUuid,manifestHash,descriptorHash,requireApproved:true});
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
    const after=await readPinned(input,pin);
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
  const result=await use({pin,descriptor:staged.descriptor,manifest:staged.manifest,approved,engine,signal,store,assertFresh});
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
