import { randomUUID } from "node:crypto";
import { isIP } from "node:net";
import { isDeepStrictEqual } from "node:util";
import { constants as fsConstants } from "node:fs";
import {
  link,
  lstat,
  mkdir,
  open,
  readFile,
  readdir,
  rename,
  rm,
  writeFile,
} from "node:fs/promises";
import path from "node:path";
import { loadStoredPublication, readPublishedBaseline } from "./stored-publication.mjs";
import {
  assertPublicationMetadataFits, readPublicationMetadata, writePublicationMetadata,
} from "./publication-metadata.mjs";
import { ChunkStore } from "./content-store.mjs";
import { buildManifest, uniqueManifestChunks, validateManifest } from "./manifest.mjs";
import {
  createDescriptor,
  createOwnerProof,
  validateDescriptor,
} from "./descriptor.mjs";
import {
  generateIdentity,
  loadIdentity,
  saveIdentity,
} from "./identity.mjs";
import { createInvite, loadInvite, saveInvite, validateInvite } from "./invite.mjs";
import { createBootstrapInvite } from "./bootstrap-invite.mjs";
import { DirectTransferServer, createTransferToken } from "./direct-transfer-server.mjs";
import { DirectTransferClient } from "./direct-transfer-client.mjs";
import { SwarmDownloader } from "./swarm-downloader.mjs";
import {
  PROJECT_TRANSFER_SOURCE_CONTRACT,
  assertProjectTransferSource,
  transferSourceErrorInfo,
} from "./transfer-source.mjs";
import { prepareMatchingCopyCache, validateMatchingCopySource } from "./matching-copy-preview.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { CoordinatorClient } from "./coordinator-client.mjs";
import { SEED_AUDIT_INTERVAL_MS, SeedAvailability } from "./seed-availability.mjs";
import { DOWNLOAD_STATES, MAXIMUM_CHUNK_SIZE, PRODUCT_VERSION, UUID_PATTERN } from "./constants.mjs";
import {
  assertUnityProjectDescriptorUnchanged,
  readUnityProjectDescriptor,
  writeUnityProjectDescriptor, replaceWindowsReviewedUnityProjectDescriptor,
} from "./unity-project-descriptor.mjs";
import { replaceBundledWindowsReviewedPointer } from "./windows-private-storage-bundle.mjs";
import { fail, TeamForgePeerError, throwIfDownloadCancelled } from "./errors.mjs";
import { requireSha256 } from "./hash.mjs";
import { withProcessBoundLock } from "./process-bound-lock.mjs";
import { withProjectIdentityLock } from "./project-identity-lock.mjs";
import { classifyUnityProjectVersion, parseUnityProjectVersionMarker } from "./unity-version-policy.mjs";
import {
  LEGACY_CONNECTION_DEFAULTS,
  LEGACY_TRANSFER_DEFAULTS,
} from "./policy-profile.mjs";
import { listedEntryKind } from "./path-policy.mjs";

async function exists(filePath) {
  try {
    await open(filePath, "r").then((handle) => handle.close());
    return true;
  } catch (error) {
    if (error.code === "ENOENT" || error.code === "EISDIR") {
      return error.code === "EISDIR";
    }
    throw error;
  }
}

async function directoryEntries(directory) {
  return readdir(directory).catch((error) => {
    if (error.code === "ENOENT") return [];
    throw error;
  });
}

export function endpointWithAdvertisedHost(boundEndpoint, advertisedHost) {
  if (advertisedHost === undefined) return boundEndpoint;
  if (typeof advertisedHost !== "string" || advertisedHost.trim() !== advertisedHost ||
      advertisedHost.length === 0 || advertisedHost.length > 253 ||
      /[\u0000-\u001f\u007f]/u.test(advertisedHost)) {
    fail("invalid_peer_endpoint", "Advertised direct-transfer host is invalid.");
  }
  const authority = isIP(advertisedHost) === 6 ? `[${advertisedHost}]` : advertisedHost;
  let hostUrl;
  let endpoint;
  try {
    hostUrl = new URL(`http://${authority}/`);
    endpoint = new URL(boundEndpoint);
  } catch {
    fail("invalid_peer_endpoint", "Advertised direct-transfer host is invalid.");
  }
  if (hostUrl.username || hostUrl.password || hostUrl.port || hostUrl.pathname !== "/" ||
      hostUrl.search || hostUrl.hash || hostUrl.hostname === "0.0.0.0" ||
      hostUrl.hostname === "[::]") {
    fail("invalid_peer_endpoint", "Advertised direct-transfer host must be a reachable host, not a bind wildcard.");
  }
  endpoint.hostname = hostUrl.hostname;
  return endpoint.toString();
}

async function startAdvertisedTransferServer(server, { advertisedEndpoint, advertisedHost }) {
  if (advertisedEndpoint !== undefined && advertisedHost !== undefined) {
    fail("invalid_peer_endpoint", "Choose either a complete advertised endpoint or an advertised host, not both.");
  }
  const bound = await server.start();
  try {
    return advertisedEndpoint ?? endpointWithAdvertisedHost(bound.endpoint, advertisedHost);
  } catch (error) {
    // A bind is owned even when preparing the advertised endpoint fails.
    await server.stop();
    throw error;
  }
}

async function writeJsonAtomic(destination, value) {
  await mkdir(path.dirname(destination), { recursive: true });
  const temporary = `${destination}.${randomUUID()}.tmp`;
  try {
    await writeFile(temporary, `${JSON.stringify(value, null, 2)}\n`, { flag: "wx", mode: 0o600, flush: true });
    await rename(temporary, destination);
  } catch (error) {
    await rm(temporary, { force: true }).catch(() => {});
    throw error;
  }
}

const MAXIMUM_UNITY_VERSION_BYTES = 65_536;
// A Guest may wait once per Seed attempt for the next validated live registry
// change, and a bounded number of attempts may follow such a change.
const LIVE_SEED_WAIT_DEFAULT_MILLISECONDS = 2_000;
const LIVE_SEED_WAIT_MAXIMUM_MILLISECONDS = 60_000;
const LIVE_SEED_ATTEMPT_ROUNDS = 3;

async function readUnityVersion(projectRoot) {
  const destination = path.join(path.resolve(projectRoot), "ProjectSettings", "ProjectVersion.txt");
  let initial;
  try {
    initial = await lstat(destination, { bigint: true });
  } catch (error) {
    if (error.code === "ENOENT") {
      fail("unity_project_version_missing", "Could not read ProjectVersion.txt.");
    }
    fail("invalid_unity_version_file", "Could not safely inspect ProjectVersion.txt.");
  }
  if (!initial.isFile() || initial.isSymbolicLink() ||
      initial.size === 0n || initial.size > BigInt(MAXIMUM_UNITY_VERSION_BYTES)) {
    fail("invalid_unity_version_file", "ProjectVersion.txt must be a bounded regular file, not a link.");
  }

  let handle;
  try {
    // A regular file can be replaced by a FIFO after lstat. Nonblocking open
    // lets the handle-type check reject it without waiting for a pipe writer.
    const nonblocking = process.platform === "win32" ? 0 : (fsConstants.O_NONBLOCK ?? 0);
    handle = await open(destination, fsConstants.O_RDONLY | (fsConstants.O_NOFOLLOW ?? 0) | nonblocking);
  } catch {
    fail("invalid_unity_version_file", "Could not safely open ProjectVersion.txt.");
  }
  let source;
  try {
    const opened = await handle.stat({ bigint: true });
    if (!opened.isFile() || opened.dev !== initial.dev || opened.ino !== initial.ino ||
        opened.size !== initial.size || opened.mtimeNs !== initial.mtimeNs ||
        opened.ctimeNs !== initial.ctimeNs) {
      fail("invalid_unity_version_file", "ProjectVersion.txt changed before it could be read.");
    }
    // Read at most one byte beyond the verified size: a growing file must not
    // cause an unbounded allocation even if replaced during this operation.
    const bytes = Buffer.alloc(Number(initial.size) + 1);
    let total = 0;
    while (total < bytes.length) {
      const { bytesRead } = await handle.read(bytes, total, bytes.length - total, total);
      if (bytesRead === 0) break;
      total += bytesRead;
    }
    const after = await handle.stat({ bigint: true });
    const pathAfter = await lstat(destination, { bigint: true });
    if (BigInt(total) !== initial.size || after.size !== initial.size ||
        !pathAfter.isFile() || pathAfter.isSymbolicLink() ||
        after.dev !== opened.dev || after.ino !== opened.ino ||
        pathAfter.dev !== opened.dev || pathAfter.ino !== opened.ino ||
        after.mtimeNs !== opened.mtimeNs || after.ctimeNs !== opened.ctimeNs ||
        pathAfter.mtimeNs !== opened.mtimeNs || pathAfter.ctimeNs !== opened.ctimeNs) {
      fail("invalid_unity_version_file", "ProjectVersion.txt changed while it was being read.");
    }
    source = bytes.subarray(0, total).toString("utf8");
  } catch (error) {
    if (error instanceof TeamForgePeerError) throw error;
    fail("invalid_unity_version_file", "Could not safely read ProjectVersion.txt.");
  } finally {
    await handle.close();
  }
  const version = parseUnityProjectVersionMarker(source);
  if (!classifyUnityProjectVersion(version)) {
    fail("unsupported_unity_version", "ProjectVersion.txt must contain one m_EditorVersion field with a stable Unity 6000.3 or experimental 6000.6 Editor version.");
  }
  return version;
}

export class ProjectPeerEngine {
  constructor({ managedRoot }) {
    if (typeof managedRoot !== "string" || managedRoot.trim().length === 0) {
      fail("invalid_managed_root", "Managed project root is required.");
    }
    this.managedRoot = path.resolve(managedRoot);
  }

  projectRoot(projectUuid) {
    if (!UUID_PATTERN.test(projectUuid ?? "")) {
      fail("invalid_project_uuid", "Project UUID is invalid.");
    }
    return path.join(this.managedRoot, projectUuid.toLowerCase());
  }

  metadataRoot(projectUuid) {
    return path.join(this.projectRoot(projectUuid), "metadata");
  }

  publishedPointerPath(projectUuid) {
    return path.join(this.metadataRoot(projectUuid), "published.json");
  }

  async publishedBaseline(projectUuid) {
    return readPublishedBaseline({managedRoot:this.managedRoot,projectUuid});
  }

  #withPublishedLock(projectUuid, work) {
    const lockPath = path.join(this.metadataRoot(projectUuid), "published.lock");
    return withProcessBoundLock(lockPath, work, {
      busyCode: "published_pointer_busy", busyMessage: "Another approved Baseline pointer update is in progress.",
    });
  }

  async #markPublished(publication, { allowForwardJump = false, descriptorSource, approve, syncPrivateParents = false, windowsRuntime } = {}) {
    const nativeWindows=syncPrivateParents&&process.platform==="win32";
    if((nativeWindows&&!windowsRuntime)||(!nativeWindows&&windowsRuntime!==undefined))
      fail("private_successor_unavailable","The correct private publication platform must be verified.");
    const { project, descriptor } = publication;
    validateDescriptor(descriptor, { expectedProjectId: project.projectId, expectedProjectUuid: project.projectUuid });
    // Released by the OS if this process dies, so a killed publication does
    // not block every later repair or publish (#660).
    return await this.#withPublishedLock(project.projectUuid, async () => {
      const pointerPath=this.publishedPointerPath(project.projectUuid);
      const previousNative=nativeWindows?await readPublicationMetadata(pointerPath,65_536,{includeDigest:true}):null;
      if(nativeWindows&&(previousNative.malformed||previousNative.information.nlink!==1n))
        fail("private_successor_conflict","Reviewed Windows pointer is not a bounded ordinary record.");
      const existing = await this.publishedBaseline(project.projectUuid);
      const alreadyApproved = existing?.descriptorHash === descriptor.descriptorHash &&
          existing.manifestHash === descriptor.manifestHash &&
          existing.baselineRevision === descriptor.baselineRevision;
      if (existing && !alreadyApproved && (descriptor.baselineRevision <= existing.baselineRevision ||
          (!allowForwardJump && descriptor.baselineRevision !== existing.baselineRevision + 1))) {
        fail("published_pointer_conflict", "Refusing a downgrade or gap in the approved Baseline pointer.");
      }
      if (!existing && !allowForwardJump && descriptor.baselineRevision !== 1) {
        fail("published_pointer_gap", "The first locally approved Baseline pointer must be revision 1.");
      }
      if (descriptorSource) await assertUnityProjectDescriptorUnchanged(descriptorSource);
      if(nativeWindows&&(!existing||
          !isDeepStrictEqual(previousNative.value,existing)))fail("private_successor_conflict","Reviewed Windows pointer changed.");
      // The local eligibility checks and Coordinator approval are serialized
      // with repair. A failed local commit after approval can be retried using
      // the exact descriptor hash acknowledged by the Coordinator.
      if(!nativeWindows)await approve?.();
      const pointer = alreadyApproved ? existing : {
        schemaVersion: 1,
        projectUuid: project.projectUuid,
        baselineRevision: descriptor.baselineRevision,
        manifestHash: descriptor.manifestHash,
        descriptorHash: descriptor.descriptorHash,
        ownerKeyId: descriptor.ownerKeyId,
        approvedAtUnixMs: Date.now(),
      };
      if(nativeWindows){
        if(!descriptorSource)fail("private_successor_unavailable","The reviewed Windows source is required.");
        // The bounded pointer and source check their native ACL/identity and
        // staging eligibility before the decision. Keep both existing CAS
        // locks through publication. A failure after the pointer is a partial
        // committed decision, never permission to roll it back.
        const data=Buffer.from(`${JSON.stringify(pointer,null,2)}\n`,"utf8");
        const request={...windowsRuntime,managedRoot:this.managedRoot,projectUuid:project.projectUuid,oldSha256:previousNative.digest,data};
        // Forward-only repair still has to re-establish native trust in
        // the already-approved B pointer, without replacing its bytes.
        await replaceBundledWindowsReviewedPointer({...request,validateOnly:true});
        await replaceWindowsReviewedUnityProjectDescriptor({...descriptorSource,baselineDescriptor:descriptor,windowsRuntime,
          beforeReplace:async()=>{
            await approve?.();
            const fresh=await readPublicationMetadata(pointerPath,65_536,{includeDigest:true});
            if(fresh.malformed||fresh.digest!==previousNative.digest||fresh.information.nlink!==1n||
               !isDeepStrictEqual(fresh.value,existing))fail("private_successor_conflict","Reviewed Windows pointer changed during authorization.");
            if(!alreadyApproved)await replaceBundledWindowsReviewedPointer(request);
            const confirmed=await readPublicationMetadata(pointerPath,65_536);
            if(confirmed.malformed||confirmed.information.nlink!==1n||!isDeepStrictEqual(confirmed.value,pointer))
              fail("private_successor_conflict","Reviewed Windows pointer was not verified.");
          }});
        return pointer;
      }
      if (!alreadyApproved) await writeJsonAtomic(pointerPath, pointer);
      const syncParent=async destination=>{
        const handle=await open(path.dirname(destination),fsConstants.O_RDONLY|fsConstants.O_DIRECTORY|fsConstants.O_NOFOLLOW);
        try{await handle.sync();}finally{await handle.close();}
      };
      if(syncPrivateParents)await syncParent(pointerPath);
      if (descriptorSource) {
        const written=await writeUnityProjectDescriptor({...descriptorSource,baselineDescriptor:descriptor});
        if(syncPrivateParents)await syncParent(written.destination);
      }
      return pointer;
    });
  }

  // Internal, owner-local cutover only. The live fenced child supplies
  // a revalidation callback under the ordinary published pointer lock.
  // It does not synthesize a new descriptor or jump revisions.
  async approvePrivateSuccessorPublication({publication,previous,descriptorSource,authorize,windowsRuntime}){
    if(typeof authorize!=="function" || !previous || !descriptorSource ||
       publication.descriptor.projectUuid!==previous.projectUuid ||
       publication.descriptor.baselineRevision!==previous.baselineRevision+1 ||
       publication.descriptor.ownerKeyId!==previous.ownerKeyId)
      fail("private_successor_conflict","The exact reviewed predecessor and successor are required.");
    return this.#markPublished(publication,{descriptorSource,syncPrivateParents:true,windowsRuntime,approve:async()=>{
      const actual=await this.publishedBaseline(previous.projectUuid);
      if(actual?.descriptorHash!==previous.descriptorHash || actual.manifestHash!==previous.manifestHash ||
         actual.baselineRevision!==previous.baselineRevision || actual.ownerKeyId!==previous.ownerKeyId)
        fail("private_successor_conflict","The approved predecessor changed during the private cutover.");
      await authorize();
    }});
  }

  // Forward-only repair of an already-selected B. The caller validates the
  // historical signed close, exact source and empty DB while holding stores.
  async reconcilePrivateSuccessorPublication({publication,descriptorSource,authorize,windowsRuntime}){
    if(typeof authorize!=="function"||!descriptorSource)
      fail("private_successor_conflict","An already approved exact reviewed successor is required.");
    const descriptor=publication.descriptor;
    return this.#markPublished(publication,{descriptorSource,syncPrivateParents:true,windowsRuntime,approve:async()=>{
      const actual=await this.publishedBaseline(descriptor.projectUuid);
      if(actual?.descriptorHash!==descriptor.descriptorHash||actual.manifestHash!==descriptor.manifestHash||
         actual.baselineRevision!==descriptor.baselineRevision||actual.ownerKeyId!==descriptor.ownerKeyId)
        fail("private_successor_conflict","Recovery refuses to select a new or different Baseline.");
      await authorize();
    }});
  }

  async findProject(projectId, { projectUuid } = {}) {
    if (projectUuid !== undefined && (typeof projectUuid !== "string" || !UUID_PATTERN.test(projectUuid))) {
      fail("invalid_project_uuid", "Project UUID is invalid.");
    }
    const requestedId = projectId.trim();
    const pinnedUuid = projectUuid?.toLowerCase();
    await mkdir(this.managedRoot, { recursive: true });
    let found = null;
    let unidentifiedRecord = null;
    for (const entry of await readdir(this.managedRoot, { withFileTypes: true })) {
      if (!UUID_PATTERN.test(entry.name) || !(await listedEntryKind(this.managedRoot, entry)).isDirectory()) {
        continue;
      }
      const record = await readPublicationMetadata(path.join(this.managedRoot, entry.name, "metadata", "project.json"))
        .catch((error) => {
          if (error.code === "ENOENT") return null;
          // Without opening an oversized regular record, treat its identity
          // as unknown. Keep non-regular files and racing reads fail-closed.
          if (error instanceof TeamForgePeerError && error.code === "metadata_hash_collision" &&
              error.details?.oversizedRegularFile === true) return { value: undefined };
          throw error;
        });
      if (!record) continue;
      const metadata = record.value;
      const id = typeof metadata?.projectId === "string" && metadata.projectId.length <= 128
        ? metadata.projectId.trim() : "";
      const hasStoredIdentity = metadata?.schemaVersion === 1 && metadata.projectUuid === entry.name &&
        entry.name === entry.name.toLowerCase() && id.length > 0;
      if (!hasStoredIdentity || metadata.productVersion !== PRODUCT_VERSION || !Number.isSafeInteger(metadata.createdAtUnixMs)) {
        const issue = new TeamForgePeerError("invalid_project_metadata",
          `Managed Project metadata for ${entry.name} is damaged or unsupported. Restore it from a verified backup.`,
          { projectUuid: entry.name });
        // A damaged target, or another record claiming the requested ID,
        // still blocks both name lookup and explicitly pinned lookup.
        if (entry.name.toLowerCase() === pinnedUuid || id === requestedId) throw issue;
        if (!hasStoredIdentity) unidentifiedRecord ??= issue;
        continue;
      }
      if (id === requestedId) {
        if (found) fail("project_uuid_conflict", "Multiple stored Project UUIDs have the same Project ID.");
        found = metadata;
      }
    }
    if (found && pinnedUuid && found.projectUuid !== pinnedUuid) {
      fail("project_uuid_conflict", "Stored Project UUID conflicts with the requested identity.");
    }
    // When an unreadable record may hide the same ID, only reopen a known
    // exact identity. A name-only lookup or registration stays fail-closed.
    if (unidentifiedRecord && !(found && pinnedUuid)) throw unidentifiedRecord;
    return found;
  }

  async ensureProject({ projectId, projectUuid = undefined }) {
    if (typeof projectId !== "string" || projectId.trim().length === 0 || projectId.length > 128 ||
        /[\u0000-\u001f\u007f]/u.test(projectId)) {
      fail("invalid_project_id", "Project ID is invalid.");
    }
    // Serialize lookup and creation across processes, including UUID collisions
    // between different IDs. Windows v2 keeps live ownership in an OS object;
    // legacy or unsupported ownership remains fail-closed.
    return await withProjectIdentityLock(this.managedRoot, async () =>
      await this.#ensureProjectIdentity({ projectId, projectUuid }));
  }

  async #ensureProjectIdentity({ projectId, projectUuid }) {
    const existing = await this.findProject(projectId, { projectUuid });
    if (existing) return existing;
    const identity = (projectUuid ?? randomUUID()).toLowerCase();
    if (!UUID_PATTERN.test(identity)) {
      fail("invalid_project_uuid", "Project UUID is invalid.");
    }
    const metadata = {
      schemaVersion: 1,
      productVersion: PRODUCT_VERSION,
      projectId: projectId.trim(),
      projectUuid: identity,
      createdAtUnixMs: Date.now(),
    };
    const destination = path.join(this.metadataRoot(identity), "project.json");
    await mkdir(path.dirname(destination), { recursive: true });
    const temporary = `${destination}.${randomUUID()}.tmp`;
    try {
      await writeFile(temporary, `${JSON.stringify(metadata, null, 2)}\n`, { flag: "wx", mode: 0o600 });
      // Publish complete bytes without replacing an established identity.
      await link(temporary, destination);
    } finally {
      await rm(temporary, { force: true });
    }
    return metadata;
  }

  ownerKeyPath(projectUuid) {
    return path.join(this.metadataRoot(projectUuid), "private", "owner-key.json");
  }

  async #ownerEvidence(projectUuid, sourceDescriptor = null) {
    const metadataRoot = this.metadataRoot(projectUuid);
    const evidence = new Set();
    let expectedOwnerKeyId = "";
    const acceptOwner = (ownerKeyId, source) => {
      if (expectedOwnerKeyId && ownerKeyId !== expectedOwnerKeyId) {
        fail("owner_key_conflict", "Stored Project evidence disagrees about the Owner key.");
      }
      expectedOwnerKeyId = ownerKeyId;
      evidence.add(source);
    };
    if (sourceDescriptor?.baselineRevision > 0) {
      evidence.add("published_source_descriptor");
    }
    const invitePath = path.join(metadataRoot, "invite.json");
    if (await exists(invitePath)) {
      const invite = await loadInvite(invitePath);
      if (invite.projectUuid !== projectUuid) fail("project_uuid_conflict", "Stored invite belongs to another Project UUID.");
      acceptOwner(invite.ownerKeyId, "signed_invite");
    }
    const descriptorDirectory = path.join(metadataRoot, "descriptors");
    const managed = new ManagedProjectStore({ managedRoot: this.managedRoot, projectUuid,
      chunkStore: new ChunkStore(path.join(metadataRoot, "chunks")) });
    const published = await this.publishedBaseline(projectUuid);
    const active = await managed.current();
    if (active) evidence.add("active_baseline_pointer");
    const exactPointers = [published, active].filter(Boolean);
    if (exactPointers.length === 0 && sourceDescriptor?.baselineRevision > 0) exactPointers.push(sourceDescriptor);
    for (const pointer of exactPointers) {
      const hash = requireSha256(pointer.descriptorHash, "descriptorHash");
      const stored = await readPublicationMetadata(path.join(descriptorDirectory, `${hash}.json`)).catch((error) => {
        if (error.code === "ENOENT" && pointer === sourceDescriptor) return null;
        throw error;
      });
      if (stored === null) continue;
      const descriptor = validateDescriptor(stored.value, { expectedProjectUuid: projectUuid,
        expectedManifestHash: pointer.manifestHash, trustedOwnerKeyId: pointer.ownerKeyId });
      if (descriptor.descriptorHash !== hash || descriptor.baselineRevision !== pointer.baselineRevision) {
        fail("owner_metadata_mismatch", "Stored Owner evidence disagrees with the selected Baseline pointer.");
      }
      acceptOwner(descriptor.ownerKeyId, "signed_baseline_descriptor");
    }
    if (!expectedOwnerKeyId && exactPointers.length === 0) {
      for (const name of await directoryEntries(descriptorDirectory)) {
        if (!/^[0-9a-f]{64}\.json$/u.test(name)) continue;
        const result = await readPublicationMetadata(path.join(descriptorDirectory, name));
        if (result.malformed) {
          evidence.add("unverified_baseline_metadata");
          continue;
        }
        const descriptor = validateDescriptor(result.value, { expectedProjectUuid: projectUuid });
        if (name !== `${descriptor.descriptorHash}.json`) {
          fail("owner_metadata_mismatch", "Stored Owner evidence does not match its content-addressed name.");
        }
        acceptOwner(descriptor.ownerKeyId, "signed_baseline_descriptor");
      }
      if ((await directoryEntries(path.join(metadataRoot, "manifests"))).some((name) => /^[0-9a-f]{64}\.json(?:\.|$)/u.test(name))) {
        evidence.add("draft_manifest_metadata");
      }
    }
    if ((await directoryEntries(managed.activeRoot)).length > 0) evidence.add("active_baseline");
    return { evidence: [...evidence], expectedOwnerKeyId };
  }

  async ensureOwnerIdentity(projectUuid, label = "TeamForge Project Owner", {
    sourceDescriptor = null,
    expectedOwnerKeyId = "",
    identityPath = undefined,
  } = {}) {
    const keyPath = this.ownerKeyPath(projectUuid);
    const evidence = await this.#ownerEvidence(projectUuid, sourceDescriptor);
    const anchoredKeyId = expectedOwnerKeyId || evidence.expectedOwnerKeyId;
    if (expectedOwnerKeyId && evidence.expectedOwnerKeyId &&
        expectedOwnerKeyId !== evidence.expectedOwnerKeyId) {
      fail("owner_key_conflict", "Coordinator and local evidence disagree about the Owner key.");
    }
    if (await exists(keyPath)) {
      const identity = await loadIdentity(keyPath);
      if (anchoredKeyId && identity.keyId !== anchoredKeyId) {
        fail("owner_key_conflict", "Managed Owner key conflicts with trusted Project evidence.");
      }
      return identity;
    }
    if (identityPath) {
      const restored = await loadIdentity(identityPath);
      if (!anchoredKeyId || restored.keyId !== anchoredKeyId) {
        fail(
          "owner_key_restore_unverified",
          "The supplied Owner-key backup cannot be matched to an existing trusted Owner fingerprint.",
        );
      }
      await saveIdentity(keyPath, restored);
      return restored;
    }
    if (evidence.evidence.length > 0 || anchoredKeyId) {
      throw new TeamForgePeerError(
        "owner_key_missing",
        "The existing Project Owner key is missing. Restore a verified backup before publishing; a new Owner key was not generated.",
        { keyPath, evidence: evidence.evidence, expectedOwnerKeyId: anchoredKeyId },
      );
    }
    const identity = generateIdentity(label);
    await saveIdentity(keyPath, identity);
    return identity;
  }

  async resolveSourceProject({
    projectRoot,
    projectId,
    expectedProjectUuid = undefined,
    projectDescriptorPath = undefined,
    requireDescriptor = false,
  }) {
    const root = path.resolve(projectRoot);
    const unityVersion = await readUnityVersion(root);
    const sourceDescriptorState = await readUnityProjectDescriptor(root, {
      explicitPath: projectDescriptorPath,
      expectedProjectUuid,
      expectedUnityVersion: unityVersion,
      required: requireDescriptor,
    });
    const pinnedUuid = sourceDescriptorState.descriptor?.projectUuid ?? expectedProjectUuid;
    const project = await this.ensureProject({ projectId, projectUuid: pinnedUuid });
    if (sourceDescriptorState.descriptor && sourceDescriptorState.descriptor.projectUuid !== project.projectUuid) {
      fail("project_uuid_conflict", "Source Unity Project and managed Project UUIDs differ.");
    }
    return { project, projectRoot: root, unityVersion, sourceDescriptorState };
  }

  async validatePublishBase({ projectId, source, coordinatorBaseline }) {
    if (!source?.project || source.project.projectId !== projectId) {
      fail("invalid_publish_source", "Resolved source Project is required before Publish validation.");
    }
    const local = source.sourceDescriptorState?.descriptor ?? null;
    if (!coordinatorBaseline) {
      const published = await this.publishedBaseline(source.project.projectUuid);
      if ((local && local.baselineRevision > 0) || published) {
        fail(
          "coordinator_registry_empty",
          "This source already has a published Baseline but the Coordinator registry is empty. Seed the signed existing Baseline to rebuild the registry before publishing changes.",
        );
      }
      return { previousPublication: null };
    }
    if (!local || local.baselineRevision === 0 ||
        local.projectUuid !== coordinatorBaseline.projectUuid ||
        local.baselineRevision !== coordinatorBaseline.baselineRevision ||
        local.manifestHash !== coordinatorBaseline.manifestHash ||
        local.descriptorHash !== coordinatorBaseline.descriptorHash) {
      fail(
        "owner_sync_required",
        "Source Project descriptor is not the exact current Coordinator Baseline. Sync first, or use repair-source-descriptor when matching approved signed metadata is already local.",
      );
    }
    let previousPublication;
    try {
      previousPublication = await this.loadPublication({
        projectId,
        projectUuid: source.project.projectUuid,
        manifestHash: coordinatorBaseline.manifestHash,
        requireApproved: true,
      });
    } catch (error) {
      throw new TeamForgePeerError(
        "owner_metadata_missing",
        "The exact previous approved Manifest/Descriptor is unavailable locally. Restore metadata, sync, or run descriptor repair before publishing.",
        { causeCode: error.code ?? "metadata_unavailable" },
      );
    }
    if (previousPublication.descriptor.descriptorHash !== coordinatorBaseline.descriptorHash ||
        previousPublication.descriptor.baselineRevision !== coordinatorBaseline.baselineRevision ||
        previousPublication.descriptor.ownerKeyId !== coordinatorBaseline.ownerKeyId) {
      fail(
        "owner_metadata_mismatch",
        "Local previous Baseline metadata conflicts with the Coordinator trust anchor.",
      );
    }
    return { previousPublication };
  }

  summarizePublicationChanges(currentManifest, previousManifest = null, embeddedPackages = []) {
    validateManifest(currentManifest);
    if (previousManifest) {
      validateManifest(previousManifest, { expectedProjectUuid: currentManifest.projectUuid });
    }
    const before = new Map((previousManifest?.files ?? []).map((file) => [file.path, file]));
    const after = new Map(currentManifest.files.map((file) => [file.path, file]));
    const added = [];
    const changed = [];
    const deleted = [];
    for (const [filePath, file] of after) {
      const old = before.get(filePath);
      if (!old) {
        added.push(filePath);
      } else if (old.fileHash !== file.fileHash || old.executable !== file.executable ||
          old.kind !== file.kind || old.script !== file.script) {
        changed.push(filePath);
      }
    }
    for (const filePath of before.keys()) {
      if (!after.has(filePath)) {
        deleted.push(filePath);
      }
    }
    return {
      firstPublish: previousManifest === null,
      addedCount: added.length,
      changedCount: changed.length,
      deletedCount: deleted.length,
      unchangedCount: currentManifest.totalFiles - added.length - changed.length,
      totalFiles: currentManifest.totalFiles,
      totalBytes: currentManifest.totalBytes,
      totalChunks: currentManifest.totalChunks,
      embeddedPackages: embeddedPackages.map((embedded) => ({ ...embedded })),
      added,
      changed,
      deleted,
    };
  }

  async repairSourceDescriptor({ projectId, source, coordinatorBaseline,
    readCoordinatorBaseline = () => coordinatorBaseline }) {
    if (!coordinatorBaseline || coordinatorBaseline.projectUuid !== source?.project?.projectUuid) {
      fail("descriptor_repair_unavailable", "Coordinator has no matching approved Baseline to repair from.");
    }
    let approved;
    try {
      approved = await this.loadPublication({
        projectId,
        manifestHash: coordinatorBaseline.manifestHash,
        descriptorHash: coordinatorBaseline.descriptorHash,
        requireApproved: false,
      });
    } catch (error) {
      throw new TeamForgePeerError(
        "descriptor_repair_unavailable",
        "Matching signed Baseline metadata is not available locally for descriptor repair.",
        { causeCode: error.code ?? "metadata_unavailable" },
      );
    }
    const descriptor = approved.descriptor;
    const matchesApproval = (baseline) => baseline?.descriptorHash === descriptor.descriptorHash &&
      baseline.manifestHash === descriptor.manifestHash && baseline.baselineRevision === descriptor.baselineRevision &&
      baseline.ownerKeyId === descriptor.ownerKeyId && baseline.projectUuid === descriptor.projectUuid;
    if (!matchesApproval(coordinatorBaseline)) {
      fail("descriptor_repair_mismatch", "Local signed metadata does not exactly match the Coordinator Baseline.");
    }
    const local = source.sourceDescriptorState.descriptor;
    if (local && (local.baselineRevision > descriptor.baselineRevision ||
        (local.baselineRevision === descriptor.baselineRevision &&
          (local.manifestHash !== descriptor.manifestHash || local.descriptorHash !== descriptor.descriptorHash)))) {
      fail("descriptor_repair_mismatch", "Repair cannot replace a newer or conflicting source descriptor.");
    }
    const descriptorSource = {
      projectRoot: source.projectRoot,
      explicitPath: source.sourceDescriptorState.destination,
      expectedDigest: source.sourceDescriptorState.digest,
    };
    await this.#markPublished(approved, {
      allowForwardJump: true,
      descriptorSource,
      approve: () => {
        if (!matchesApproval(readCoordinatorBaseline())) {
          fail("descriptor_repair_mismatch", "Coordinator approval changed during source descriptor repair.");
        }
      },
    });
    return {
      repaired: true,
      projectId,
      baselineRevision: descriptor.baselineRevision,
      destination: descriptorSource.explicitPath,
    };
  }

  async initOwner({ outputPath, label = "TeamForge Project Owner" }) {
    const identity = generateIdentity(label);
    await saveIdentity(outputPath, identity);
    return { keyId: identity.keyId, outputPath: path.resolve(outputPath) };
  }

  async backupOwnerKey({ projectId, outputPath }) {
    const project = await this.findProject(projectId);
    if (!project) {
      fail("project_not_initialized", `Managed Project '${projectId}' is not initialized.`);
    }
    const identity = await loadIdentity(this.ownerKeyPath(project.projectUuid));
    await saveIdentity(outputPath, identity);
    return { keyId: identity.keyId, outputPath: path.resolve(outputPath) };
  }

  async importInvite({ invitePath }) {
    const invite = await loadInvite(invitePath);
    return this.importInviteValue({ invite });
  }

  async importInviteValue({ invite }) {
    validateInvite(invite);
    const project = await this.ensureProject({ projectId: invite.projectId, projectUuid: invite.projectUuid });
    const destination = path.join(this.metadataRoot(project.projectUuid), "invite.json");
    if (await exists(destination)) {
      // Reuse the invite loader so malformed stored JSON never leaks file bytes.
      const existing = await loadInvite(destination);
      if (existing.projectUuid !== invite.projectUuid || existing.projectId !== invite.projectId) {
        fail("invite_conflict", "Stored invite Project identity conflicts with the new signed invite.");
      }
      if (existing.ownerKeyId !== invite.ownerKeyId) {
        fail("untrusted_owner", "Stored invite Owner identity conflicts with the new signed invite.");
      }
      if (JSON.stringify(existing) !== JSON.stringify(invite)) {
        // Session/endpoint fields are intentionally refreshable, but only after
        // both signed invites bind the same immutable Project and Owner.
        await writeJsonAtomic(destination, invite);
      }
    } else {
      await saveInvite(destination, invite);
    }
    return { project, invite, destination };
  }

  async storedInvite(projectUuid) {
    const destination = path.join(this.metadataRoot(projectUuid), "invite.json");
    return (await exists(destination)) ? loadInvite(destination) : null;
  }

  async createInvite({ projectId, projectUuid = undefined, serverAddress, realtimePath = "ws", sessionId, outputPath }) {
    const project = await this.findProject(projectId, { projectUuid });
    if (!project) {
      fail("project_not_initialized", "Publish the project once before creating an invite.");
    }
    const ownerIdentity = await this.ensureOwnerIdentity(project.projectUuid);
    const invite = createInvite({
      serverAddress,
      realtimePath,
      projectId: project.projectId,
      projectUuid: project.projectUuid,
      sessionId,
      ownerIdentity,
    });
    await saveInvite(outputPath, invite);
    return { invite, outputPath: path.resolve(outputPath) };
  }

  async createBootstrapInvite({ projectId, projectUuid = undefined, projectInvite, sessionJoinCode }) {
    const project = await this.findProject(projectId, { projectUuid });
    if (!project || project.projectUuid !== projectInvite?.projectUuid) {
      fail("project_not_initialized", "Bootstrap invite Project identity is unavailable.");
    }
    const ownerIdentity = await this.ensureOwnerIdentity(project.projectUuid);
    return createBootstrapInvite({ projectInvite, sessionJoinCode, ownerIdentity });
  }

  async preparePublication({
    projectRoot,
    projectId,
    projectUuid = undefined,
    baselineRevision,
    publisherKeyPath = undefined,
    ownerKeyPath = undefined,
    projectDescriptorPath = undefined,
    requireSourceDescriptor = false,
    expectedOwnerKeyId = "",
    chunkSize = undefined,
    retainSourceCheck = false,
  }) {
    const source = await this.resolveSourceProject({
      projectRoot,
      projectId,
      expectedProjectUuid: projectUuid,
      projectDescriptorPath,
      requireDescriptor: requireSourceDescriptor,
    });
    const { project } = source;
    const ownerIdentity = await this.ensureOwnerIdentity(project.projectUuid, "TeamForge Project Owner", {
      sourceDescriptor: source.sourceDescriptorState.descriptor,
      expectedOwnerKeyId,
      identityPath: ownerKeyPath,
    });
    const publisherIdentity = publisherKeyPath ? await loadIdentity(publisherKeyPath) : ownerIdentity;
    const metadataRoot = this.metadataRoot(project.projectUuid);
    const store = new ChunkStore(path.join(metadataRoot, "chunks"));
    const unityVersion = source.unityVersion;
    const { manifest, manifestHash, embeddedPackages, omitted, assertSourceUnchanged } = await buildManifest({
      projectRoot,
      projectUuid: project.projectUuid,
      baselineRevision,
      ...(chunkSize === undefined ? {} : { chunkSize }),
      store,
      checkPublicationBudget: true,
      retainSourceCheck,
    });
    const descriptor = createDescriptor({
      projectId: project.projectId,
      projectUuid: project.projectUuid,
      baselineRevision,
      manifestHash,
      unityVersion,
      ownerIdentity,
      publisherIdentity,
    });
    const requiresCompactGuest = assertPublicationMetadataFits({ manifest, descriptor });
    const repairDraft = (repair) => this.#withPublishedLock(project.projectUuid, () => {
      const managed = new ManagedProjectStore({ managedRoot: this.managedRoot, projectUuid: project.projectUuid, chunkStore: store });
      return withProcessBoundLock(managed.activationLockPath, async () => {
        const published = await this.publishedBaseline(project.projectUuid);
        const active = await managed.current();
        const sourceDescriptor = source.sourceDescriptorState.descriptor;
        if ([published, active, sourceDescriptor].some((pointer) => pointer?.baselineRevision >= baselineRevision)) {
          fail("metadata_hash_collision", "Existing metadata may belong to an approved Baseline and was preserved.");
        }
        await assertUnityProjectDescriptorUnchanged({ projectRoot: source.projectRoot,
          explicitPath: source.sourceDescriptorState.destination, expectedDigest: source.sourceDescriptorState.digest });
        await repair();
      }, { busyCode: "activation_busy", busyMessage: "Another Project activation is already in progress." });
    });
    await writePublicationMetadata(path.join(metadataRoot, "manifests", `${manifestHash}.json`), manifest, { repairDraft, isManifest: true });
    await writePublicationMetadata(path.join(metadataRoot, "descriptors", `${descriptor.descriptorHash}.json`), descriptor, { repairDraft });
    return {
      project,
      ownerIdentity,
      publisherIdentity,
      manifest,
      requiresCompactGuest,
      embeddedPackages,
      omitted,
      descriptor,
      store,
      sourceProjectRoot: source.projectRoot,
      sourceDescriptorState: source.sourceDescriptorState,
      ...(retainSourceCheck ? { assertSourceUnchanged } : {}),
    };
  }

  async loadPublication({
    projectId, projectUuid = undefined, manifestHash = undefined, descriptorHash = undefined, requireApproved = false,
  }) {
    if (manifestHash !== undefined) requireSha256(manifestHash, "manifestHash");
    const project = await this.findProject(projectId, { projectUuid });
    if (!project) fail("project_not_initialized", `Managed Project '${projectId}' is not initialized.`);
    return loadStoredPublication({managedRoot:this.managedRoot,
      projectId:project.projectId,projectUuid:project.projectUuid,manifestHash,descriptorHash,requireApproved});
  }

  async startSeed({
    publication,
    host = LEGACY_TRANSFER_DEFAULTS.host,
    port = LEGACY_TRANSFER_DEFAULTS.port,
    advertisedEndpoint = undefined,
    advertisedHost = undefined,
    transferToken = createTransferToken(),
    coordinatorOptions = undefined,
    sessionId = undefined,
    publish = false,
    maxBytesPerSecond = LEGACY_TRANSFER_DEFAULTS.maxBytesPerSecond,
  }) {
    const { project, manifest, descriptor, store } = publication;
    assertPublicationMetadataFits({ manifest, descriptor });
    const effectiveSessionId = sessionId ?? coordinatorOptions?.sessionId;
    const transferServer = new DirectTransferServer({
      host, port, sessionId: effectiveSessionId,
      projectUuid: project.projectUuid, manifest, descriptor, store, transferToken, maxBytesPerSecond,
      authorizedRateLimitPerSecond: LEGACY_TRANSFER_DEFAULTS.authorizedRateLimitPerSecond,
      verifiedHashes: () => lastVerified?.verifiedHashes(),
    });
    // Unlike `availability`, it is still known while the Coordinator is away.
    let lastVerified = null;
    const endpoint = await startAdvertisedTransferServer(transferServer, { advertisedEndpoint, advertisedHost });
    let coordinator = null;
    let stopped = false;
    let connecting = false;
    let reconnectTimer = null;
    let reconnectPromise = null;
    let availability = null;
    let auditTimer = null;
    const reconnectState = { attempts: 0, lastError: "", nextDelayMilliseconds: 0 };
    const chunks = uniqueManifestChunks(manifest);
    const connectAndAnnounce = async (publishBaseline) => {
      connecting = true;
      const client = new CoordinatorClient({
        ...coordinatorOptions,
        projectId: project.projectId,
      });
      coordinator = client;
      client.once("close", () => {
        if (coordinator !== client) return;
        coordinator = null;
        availability = null;
        clearTimeout(auditTimer);
        auditTimer = null;
        if (!stopped && !connecting) scheduleReconnect();
      });
      try {
        await client.connect();
        const isCurrent = () => !stopped && coordinator === client;
        const verified = new SeedAvailability(chunks, store);
        await verified.refresh(isCurrent, { full: true });
        if (!isCurrent()) fail("coordinator_closed", "Coordinator closed during Seed verification.");
        if (publishBaseline) {
          if (verified.snapshot().availableChunkCount !== chunks.length) {
            fail("baseline_unavailable", "The signed Baseline is incomplete locally and cannot be published.");
          }
          const descriptorSource = publication.sourceProjectRoot && publication.sourceDescriptorState ? {
            projectRoot: publication.sourceProjectRoot,
            explicitPath: publication.sourceDescriptorState.destination,
            expectedDigest: publication.sourceDescriptorState.digest,
          } : undefined;
          await this.#markPublished(publication, {
            descriptorSource, approve: () => client.publishBaseline(descriptor),
          });
        }
        const ownerIdentity = publication.ownerIdentity ??
          await loadIdentity(this.ownerKeyPath(project.projectUuid)).catch(() => null);
        const ownerProofSignature = ownerIdentity?.keyId === descriptor.ownerKeyId
          ? createOwnerProof(ownerIdentity, {
              projectId: project.projectId,
              projectUuid: project.projectUuid,
              connectionId: client.connectionId,
              baselineRevision: descriptor.baselineRevision,
              manifestHash: descriptor.manifestHash,
              endpoint,
              transferToken,
            })
          : "";
        const announceAvailability = async () => {
          const counts = verified.snapshot();
          const completeBaseline = counts.availableChunkCount === counts.totalChunkCount;
          await client.announce({
            descriptor, ...counts, completeBaseline, endpoint, transferToken, ownerProofSignature,
          });
        };
        await announceAvailability();
        if (!isCurrent()) fail("coordinator_closed", "Coordinator closed during Seed registration.");
        availability = verified;
        lastVerified = verified;
        const scheduleAudit = () => {
          if (!isCurrent() || chunks.length === 0) return;
          auditTimer = setTimeout(async () => {
            auditTimer = null;
            try {
              const previousCount = verified.snapshot().availableChunkCount;
              await verified.refresh(isCurrent);
              if (!isCurrent()) return;
              if (verified.snapshot().availableChunkCount !== previousCount) await announceAvailability();
              scheduleAudit();
            } catch {
              // An unconfirmed update must not leave the old complete peer
              // advertised. Retire this connection and verify on reconnect.
              if (isCurrent()) client.close();
            }
          }, SEED_AUDIT_INTERVAL_MS);
          auditTimer.unref?.();
        };
        scheduleAudit();
        reconnectState.attempts = 0;
        reconnectState.lastError = "";
        reconnectState.nextDelayMilliseconds = 0;
      } catch (error) {
        if (coordinator === client) coordinator = null;
        client.close();
        throw error;
      } finally {
        connecting = false;
      }
    };
    const scheduleReconnect = () => {
      if (stopped || !coordinatorOptions || reconnectTimer || reconnectPromise) {
        return;
      }
      const delay = Math.min(
        LEGACY_CONNECTION_DEFAULTS.reconnectMaximumMilliseconds,
        LEGACY_CONNECTION_DEFAULTS.reconnectBaseMilliseconds *
          (2 ** Math.min(LEGACY_CONNECTION_DEFAULTS.reconnectExponentLimit, reconnectState.attempts)),
      );
      reconnectState.nextDelayMilliseconds = delay;
      reconnectTimer = setTimeout(() => {
        reconnectTimer = null;
        if (stopped) return;
        reconnectPromise = connectAndAnnounce(false)
          .catch((error) => {
            reconnectState.attempts += 1;
            reconnectState.lastError = `${error.code ?? "coordinator_error"}: ${error.message}`;
          })
          .finally(() => {
            reconnectPromise = null;
            if (!stopped && !coordinator) scheduleReconnect();
          });
      }, delay);
      reconnectTimer.unref?.();
    };
    try {
      if (coordinatorOptions) {
        await connectAndAnnounce(publish);
      }
      return {
        endpoint,
        transferToken,
        get coordinator() { return coordinator; },
        get coordinatorReady() { return Boolean(coordinator) && !connecting; },
        get seedAvailability() { return availability?.snapshot(); },
        reconnectState,
        transferServer,
        async stop() {
          stopped = true;
          if (reconnectTimer) {
            clearTimeout(reconnectTimer);
            reconnectTimer = null;
          }
          coordinator?.close();
          await reconnectPromise?.catch(() => {});
          await transferServer.stop();
        },
      };
    } catch (error) {
      stopped = true;
      if (reconnectTimer) clearTimeout(reconnectTimer);
      coordinator?.close();
      await transferServer.stop();
      throw error;
    }
  }

  async syncFromSnapshot({
    projectId,
    snapshot,
    trustApproval,
    reviewProjectUpdate = undefined,
    verifyReviewedSavedWork = undefined,
    selectedMatchingCopy = undefined,
    requireLaunchableProject = false,
    host = LEGACY_TRANSFER_DEFAULTS.host,
    port = LEGACY_TRANSFER_DEFAULTS.port,
    advertisedEndpoint = undefined,
    advertisedHost = undefined,
    coordinator = undefined,
    sessionId = undefined,
    maxConcurrency = LEGACY_TRANSFER_DEFAULTS.maxConcurrency,
    peerSelectionMode = "balanced",
    chunkOrder = "manifest",
    concurrencyMode = "fixed", endgameMode = "off",
    retryRounds = LEGACY_TRANSFER_DEFAULTS.retryRounds,
    retryBaseMilliseconds = LEGACY_TRANSFER_DEFAULTS.retryBaseMilliseconds,
    retryMaximumMilliseconds = LEGACY_TRANSFER_DEFAULTS.retryMaximumMilliseconds,
    maxBytesPerSecond = LEGACY_TRANSFER_DEFAULTS.maxBytesPerSecond,
    seedRegistryWaitMilliseconds = LIVE_SEED_WAIT_DEFAULT_MILLISECONDS,
    onProgress = () => {},
    onDiagnostic = () => {},
    onActivationCommitStart = undefined,
    onActivationProgress = undefined,
    signal = undefined,
  }) {
    throwIfDownloadCancelled(signal);
    if (!Number.isInteger(seedRegistryWaitMilliseconds) || seedRegistryWaitMilliseconds < 0 ||
        seedRegistryWaitMilliseconds > LIVE_SEED_WAIT_MAXIMUM_MILLISECONDS) {
      fail("invalid_download_limits", "Seed registry wait limit is invalid.");
    }
    if (!snapshot?.baseline || !Array.isArray(snapshot.peers)) {
      throw new TeamForgePeerError("baseline_unavailable", "Coordinator has no published baseline or direct peer.");
    }
    const reuse = selectedMatchingCopy !== undefined;
    const selectedCopyRoot = reuse
      ? await validateMatchingCopySource(selectedMatchingCopy, this.managedRoot)
      : undefined;
    throwIfDownloadCancelled(signal);
    if (reuse && !coordinator?.snapshot) {
      fail("matching_copy_live_required", "Local copy reuse requires a live Host Baseline.");
    }
    const baseline = snapshot.baseline;
    const effectiveSessionId = sessionId ?? coordinator?.sessionId;
    const projectUuid = baseline.projectUuid ?? snapshot.projectUuid;
    let selectedInvite;
    if (reuse) {
      // These directories can receive writes before scanning or activation.
      const projectRoot = this.projectRoot(projectUuid);
      const metadata = this.metadataRoot(projectUuid);
      await validateMatchingCopySource(selectedCopyRoot, projectRoot, metadata,
        ...["manifests", "descriptors", "chunks"].map(name => path.join(metadata, name)),
        ...["active", "staging"].map(name => path.join(projectRoot, name)));
      selectedInvite = await this.storedInvite(projectUuid);
      if (!selectedInvite || selectedInvite.projectId !== projectId ||
          selectedInvite.projectUuid !== projectUuid || selectedInvite.sessionId !== effectiveSessionId ||
          coordinator.sessionId !== effectiveSessionId) {
        fail("matching_copy_invite_required", "Local copy reuse requires the verified signed invite for this live Project session.");
      }
    }
    const project = await this.ensureProject({ projectId, projectUuid });
    const invite = await this.storedInvite(project.projectUuid);
    if (reuse && (!invite || invite.ownerKeyId !== selectedInvite.ownerKeyId ||
        invite.sessionId !== selectedInvite.sessionId || invite.projectUuid !== selectedInvite.projectUuid ||
        invite.projectId !== selectedInvite.projectId)) {
      fail("matching_copy_invite_required", "The verified signed Project invite changed during local copy preparation.");
    }
    if (invite && invite.ownerKeyId !== baseline.ownerKeyId) {
      fail("untrusted_owner", "Coordinator baseline conflicts with the signed invite Owner key.");
    }
    const matchesSelectedBaseline = (candidate, fallbackUuid) => candidate &&
      (candidate.projectUuid ?? fallbackUuid) === project.projectUuid &&
      candidate.baselineRevision === baseline.baselineRevision && candidate.manifestHash === baseline.manifestHash &&
      candidate.descriptorHash === baseline.descriptorHash && candidate.ownerKeyId === baseline.ownerKeyId &&
      candidate.publisherKeyId === baseline.publisherKeyId;
    const assertCoordinatorView = latest => {
      // Losing the registry still blocks activation, but it does not prove a
      // different revision was published. Offer a network retry, not a review.
      if (coordinator && latest == null) {
        fail("coordinator_closed", "Coordinator disconnected before the selected Baseline could be confirmed.");
      }
    };
    const assertSelectedBaseline = latest => {
      assertCoordinatorView(latest);
      if (!matchesSelectedBaseline(latest?.baseline, latest?.projectUuid)) {
        fail("project_update_stale", "The Host Baseline changed after the Guest selected it.");
      }
    };
    const availableSeeds = () => {
      const latest = coordinator ? coordinator.snapshot : snapshot;
      assertSelectedBaseline(latest);
      // Older snapshots may omit per-Peer descriptor hashes. Discovery still
      // has to verify a signed descriptor matching the selected Baseline.
      return latest.peers
        .filter((peer) => peer?.projectUuid === project.projectUuid &&
          (!coordinator || peer.connectionId !== coordinator.connectionId) &&
          peer.baselineRevision === baseline.baselineRevision && peer.manifestHash === baseline.manifestHash &&
          (peer.descriptorHash === undefined || peer.descriptorHash === baseline.descriptorHash) &&
          peer.seedRank < 99 && peer.endpoint && peer.transferToken)
        .sort((left, right) => left.seedRank - right.seedRank ||
          String(left.connectionId).localeCompare(String(right.connectionId)));
    };
    // A Seed can fail or leave just before its replacement is announced on the
    // Guest's existing connection. Waiting once for the next validated registry
    // change keeps a bounded race from looking like an exhausted publication.
    const seedViewChanged = (previous, latest) => latest.some((peer) => {
      const old = previous.get(peer.connectionId);
      return !old || old.endpoint !== peer.endpoint || old.transferToken !== peer.transferToken ||
        peer.availableChunkCount > old.availableChunkCount || (peer.completeBaseline && !old.completeBaseline);
    });
    // Compare the registry view now with the Seeds already offered. A lost
    // registry is not evidence of a new Baseline; a changed Baseline cannot be
    // resolved by retrying the selected one.
    const currentSeedView = (previous) => {
      if (coordinator && coordinator.snapshot == null) return { closed: true };
      try {
        return { changed: seedViewChanged(previous, availableSeeds()) };
      } catch (error) {
        return error?.code === "project_update_stale" ? { error } : { changed: false };
      }
    };
    let registryWaitDiagnosed = false;
    const awaitLiveSeedChange = (previous, timeoutMilliseconds) => new Promise((resolve) => {
      // A static snapshot, or a Coordinator view without an event stream, has
      // nothing to wait for. Its current view can still show a replacement
      // registered while the failed attempt ran; retry only for that change.
      if (!coordinator || timeoutMilliseconds <= 0 ||
          typeof coordinator.on !== "function" || typeof coordinator.off !== "function") {
        const view = currentSeedView(previous);
        resolve(view.error ? { error: view.error } : { changed: view.changed === true });
        return;
      }
      const liveRegistryEvents = [
        "snapshot", "project_peer_joined", "project_peer_updated", "project_peer_left",
        "project_baseline_changed",
      ];
      let settled = false;
      let timer = null;
      const finish = (outcome) => {
        if (settled) return;
        settled = true;
        if (timer) clearTimeout(timer);
        for (const name of liveRegistryEvents) coordinator.off(name, inspect);
        coordinator.off("close", closed);
        signal?.removeEventListener("abort", cancelled);
        resolve(outcome);
      };
      const cancelled = () => finish({ cancelled: true });
      // Losing the live registry says nothing about the selected Baseline, so
      // the attempt reports its own failure instead of a stale Revision.
      const closed = () => finish({ changed: false });
      const inspect = () => {
        // A close event may already have cleared the snapshot before we
        // subscribed.
        const view = currentSeedView(previous);
        if (view.closed) closed();
        else if (view.error) finish({ error: view.error });
        else if (view.changed) finish({ changed: true });
      };
      if (signal?.aborted) {
        resolve({ cancelled: true });
        return;
      }
      for (const name of liveRegistryEvents) coordinator.on(name, inspect);
      coordinator.on("close", closed);
      signal?.addEventListener("abort", cancelled, { once: true });
      timer = setTimeout(() => finish({ changed: false }), timeoutMilliseconds);
      timer.unref?.();
      // A replacement may already be in the live snapshot by the time the
      // previous source fails. Register first, then check the current view
      // so we miss neither the earlier event nor any subsequent change.
      inspect();
      if (settled) return;
      if (!registryWaitDiagnosed) {
        registryWaitDiagnosed = true;
        try {
          Promise.resolve(onDiagnostic({
            operation: "seed_registry_wait",
            errorKind: "awaiting_live_seed",
            retryInMilliseconds: timeoutMilliseconds,
          })).catch(() => {});
        } catch { /* Diagnostics must not interrupt live transfers. */ }
      }
    });
    const withLiveSeedRetry = async (operation, { allowCachedOnly = false } = {}) => {
      // Seeds already offered to this operation. A later round runs only after
      // the exact publication shows a source or coverage the Guest did not
      // have, so a departed Seed never returns and no round repeats unchanged.
      const offered = new Map();
      for (let round = 0; ; round += 1) {
        const seeds = availableSeeds();
        for (const peer of seeds) offered.set(peer.connectionId, peer);
        let failure;
        if (seeds.length > 0 || allowCachedOnly) {
          try {
            return await operation(seeds);
          } catch (error) {
            if (!coordinator || (error?.code !== "direct_transfer_unavailable" &&
                !(allowCachedOnly && seeds.length === 0 && error?.code === "baseline_unavailable"))) throw error;
            throwIfDownloadCancelled(signal);
            failure = error;
          }
        } else {
          failure = new TeamForgePeerError(
            "baseline_unavailable", "Published baseline has no direct Project Peer.",
          );
        }
        // At most two follow-up rounds, even if the registry keeps changing.
        if (round >= LIVE_SEED_ATTEMPT_ROUNDS - 1) throw failure;
        // The downloader reuses its verified cache and obtains fresh
        // inventories for each round, so only the source set is new here.
        const waited = await awaitLiveSeedChange(offered, seedRegistryWaitMilliseconds);
        if (waited.error) throw waited.error;
        if (waited.cancelled) throwIfDownloadCancelled(signal);
        if (!waited.changed) throw failure;
      }
    };
    const metadataRoot = this.metadataRoot(project.projectUuid);
    const store = new ChunkStore(path.join(metadataRoot, "chunks"));
    const downloader = new SwarmDownloader({
      store,
      maxConcurrency,
      peerSelectionMode,
      chunkOrder,
      concurrencyMode, endgameMode,
      retryRounds,
      retryBaseMilliseconds,
      retryMaximumMilliseconds,
      onProgress,
      onDiagnostic,
    });
    const managed = new ManagedProjectStore({
      managedRoot: this.managedRoot,
      projectUuid: project.projectUuid,
      chunkStore: store,
    });
    // An already activated, exact signed revision does not need another Seed
    // solely to fetch the same metadata. A live matching Coordinator and its
    // signed invite are still required; a disconnected Coordinator or Session
    // that does not match the invite never gains this route. The downloader verifies every cached chunk.
    let cachedCurrent;
    if (!reuse && coordinator && invite && coordinator.sessionId === effectiveSessionId &&
        invite.sessionId === effectiveSessionId && invite.projectId === projectId &&
        invite.projectUuid === project.projectUuid && availableSeeds().length === 0) {
      const current = await managed.validatedCurrent();
      throwIfDownloadCancelled(signal);
      assertSelectedBaseline(coordinator.snapshot);
      if (current && matchesSelectedBaseline(current.descriptor)) {
        validateDescriptor(current.descriptor, {
          expectedProjectUuid: project.projectUuid, expectedManifestHash: baseline.manifestHash,
          trustedOwnerKeyId: invite.ownerKeyId,
        });
        cachedCurrent = current;
      }
    }
    const discovered = cachedCurrent ?? await withLiveSeedRetry(seeds => downloader.discover({
      seeds,
      projectId,
      projectUuid: project.projectUuid,
      manifestHash: baseline.manifestHash,
      sessionId: effectiveSessionId,
      trustedOwnerKeyId: invite?.ownerKeyId,
      signal,
    }));
    const { descriptor, manifest } = discovered;
    throwIfDownloadCancelled(signal);
    if (!matchesSelectedBaseline(descriptor)) {
      fail("project_update_stale", "The direct Seed does not match the exact Coordinator Baseline.");
    }
    assertPublicationMetadataFits({ manifest, descriptor });
    // The first receive and retries have the same publication boundary as
    // reviewed updates. A disconnected Coordinator has no current snapshot.
    const verifyActivationPublication = () => assertSelectedBaseline(coordinator ? coordinator.snapshot : snapshot);
    const verifyCachedReentry = cachedCurrent ? async () => {
      throwIfDownloadCancelled(signal);
      verifyActivationPublication();
      const latest = await managed.current();
      if (!latest || ["projectUuid", "baselineRevision", "manifestHash", "descriptorHash", "publisherKeyId",
        "activePath", "activeRelativePath", "activatedAtUnixMs"].some(key => latest[key] !== cachedCurrent[key])) {
        fail("project_update_stale", "The verified local Project changed before it could be reopened.");
      }
      throwIfDownloadCancelled(signal);
      verifyActivationPublication();
    } : undefined;
    let expectedCurrent = cachedCurrent;
    let verifyReviewedBaseline;
    if (reviewProjectUpdate || reuse) {
      expectedCurrent = cachedCurrent ?? await managed.validatedCurrent();
      throwIfDownloadCancelled(signal);
      if (expectedCurrent && !matchesSelectedBaseline(expectedCurrent.descriptor)) {
        if (expectedCurrent.descriptor.projectId !== projectId ||
            expectedCurrent.descriptor.ownerKeyId !== descriptor.ownerKeyId ||
            descriptor.baselineRevision <= expectedCurrent.baselineRevision) {
          fail("project_update_stale", "The approved Baseline is not newer than the verified current Project.");
        }
        if (!reviewProjectUpdate) {
          fail("matching_copy_review_required", "Review the Project update before reusing a local copy.");
        }
        if (!(await reviewProjectUpdate({ current: expectedCurrent, descriptor, manifest }))) {
          fail("project_update_declined", "The Guest declined the Project update.");
        }
        throwIfDownloadCancelled(signal);
        verifyReviewedBaseline = async () => {
          const latest = coordinator ? await coordinator.connect() : snapshot;
          throwIfDownloadCancelled(signal);
          assertSelectedBaseline(latest);
        };
        await verifyReviewedBaseline();
      }
    }
    let matchingCopy;
    if (reuse) {
      matchingCopy = await prepareMatchingCopyCache({
        selectedProjectRoot: selectedCopyRoot, managedRoot: this.managedRoot, cache: store,
        trustedOwnerKeyId: invite.ownerKeyId, expectedBaseline: descriptor, descriptor, manifest,
        // Read at most the selected signed Baseline's total size, not a fixed
        // project-size ceiling. The donor buffer is still bounded; larger
        // matching content is streamed to the verified cache in a second pass.
        maximumScanBytes: manifest.totalBytes,
        maximumBufferedBytes: Math.min(manifest.totalBytes, 2 * MAXIMUM_CHUNK_SIZE),
        streamRemaining: true,
        isSelectedBaselineCurrent: () => {
          verifyActivationPublication();
          return true;
        },
        signal,
      });
      throwIfDownloadCancelled(signal);
      verifyActivationPublication();
    }
    await writePublicationMetadata(path.join(metadataRoot, "manifests", `${manifest.manifestHash}.json`), manifest, { isManifest: true });
    await writePublicationMetadata(path.join(metadataRoot, "descriptors", `${descriptor.descriptorHash}.json`), descriptor);
    await this.#markPublished({ project, descriptor, manifest, store }, { allowForwardJump: true });

    const transferToken = createTransferToken();
    const partialServer = new DirectTransferServer({
      host, port, sessionId: effectiveSessionId,
      projectUuid: project.projectUuid, manifest, descriptor, store, transferToken, maxBytesPerSecond,
      authorizedRateLimitPerSecond: LEGACY_TRANSFER_DEFAULTS.authorizedRateLimitPerSecond,
      verifiedHashes: () => availability?.verifiedHashes(),
    });
    const chunks = uniqueManifestChunks(manifest);
    const availability = coordinator && new SeedAvailability(chunks, store);
    const endpoint = await startAdvertisedTransferServer(partialServer, { advertisedEndpoint, advertisedHost });
    let auditTimer;
    let partialUpdatesStopped = false;
    let lastAnnouncedCount = 0;
    const canUpdatePartialSeed = () => Boolean(availability) && !partialUpdatesStopped && !signal?.aborted &&
      matchesSelectedBaseline(coordinator.snapshot?.baseline, coordinator.snapshot?.projectUuid);
    const stopPartialUpdates = () => {
      partialUpdatesStopped = true;
      clearTimeout(auditTimer);
    };
    const schedulePartialAudit = delay => {
      if (!canUpdatePartialSeed() || chunks.length === 0) return;
      auditTimer = setTimeout(async () => {
        try {
          // Reconcile cached, removed or corrupted chunks in bounded batches.
          // The worker hot path only records its verified write.
          await availability.refresh(canUpdatePartialSeed);
          const counts = availability.snapshot();
          if (!canUpdatePartialSeed() || counts.availableChunkCount === lastAnnouncedCount) return;
          // The Coordinator sends synchronously on its current socket. On
          // completion no older partial update can follow the final announce.
          await coordinator.announce({ ...counts, descriptor, endpoint, transferToken, completeBaseline: false });
          lastAnnouncedCount = counts.availableChunkCount;
        } catch {
          if (!canUpdatePartialSeed()) return;
          // A lost acknowledgement may have followed a successful update.
          // Publish the currently verified count again, even if it decreased.
          lastAnnouncedCount = null;
          try {
            Promise.resolve(onDiagnostic({ operation: "partial_seed_announce", errorKind: "partial_seed_announce_failed" }))
              .catch(() => {});
          } catch { /* Diagnostics must not interrupt live transfers. */ }
        } finally {
          schedulePartialAudit(SEED_AUDIT_INTERVAL_MS);
        }
      }, delay);
      auditTimer.unref?.();
    };
    downloader.onPartialSeed = ({ hash }) => availability?.recordVerifiedWrite(hash);

    try {
      schedulePartialAudit(0);
      const download = await withLiveSeedRetry(seeds => downloader.download({
        manifest, seeds, sessionId: effectiveSessionId, signal, allowCachedOnly: Boolean(cachedCurrent),
      }), { allowCachedOnly: Boolean(cachedCurrent) });
      stopPartialUpdates();
      throwIfDownloadCancelled(signal);
      if (coordinator) {
        // A successful HTTP transfer does not imply the live registry survived.
        if (cachedCurrent) assertSelectedBaseline(coordinator.snapshot);
        else assertCoordinatorView(coordinator.snapshot);
        await coordinator.announce({
          descriptor,
          completeBaseline: true,
          availableChunkCount: chunks.length,
          totalChunkCount: chunks.length,
          endpoint,
          transferToken,
          ownerProofSignature: "",
        });
      }
      const activation = await managed.activate({
        descriptor,
        manifest,
        trustApproval: verifyReviewedBaseline ? async (summary) => {
          await verifyReviewedBaseline();
          return typeof trustApproval === "function" && trustApproval(summary);
        } : trustApproval,
        expectedCurrent,
        requireLaunchableProject,
        verifyReviewedSavedWork: verifyReviewedBaseline ? verifyReviewedSavedWork : undefined,
        verifyActivationPublication,
        onActivationCommitStart,
        onActivationProgress,
        signal,
        sourcePeers: download.peers.filter((peer) => peer.successes > 0).map((peer) => peer.id),
      });
      if (verifyCachedReentry) await verifyCachedReentry();
      return {
        project, descriptor, manifest, download, activation, partialServer, endpoint, transferToken,
        ...(verifyCachedReentry ? { verifyCachedReentry } : {}),
        ...(reuse ? { matchingCopy } : {}),
      };
    } catch (error) {
      stopPartialUpdates();
      const existingStagingPath = error instanceof TeamForgePeerError
        ? error.details?.stagingPath
        : "";
      const stagingPath = existingStagingPath || await managed.retainFailure({
        state: error.code === "baseline_unavailable"
          ? DOWNLOAD_STATES.BaselineUnavailable
          : ["direct_transfer_unavailable", "chunk_unavailable"].includes(error.code)
            ? DOWNLOAD_STATES.DirectTransferUnavailable
            : DOWNLOAD_STATES.Rejected,
        descriptor,
        details: { code: error.code ?? "sync_failed", message: error.message },
      }).catch(() => "");
      if (error instanceof TeamForgePeerError && stagingPath) {
        error.details = { ...(error.details ?? {}), stagingPath };
      }
      await partialServer.stop();
      throw error;
    }
  }

  async status({ projectId, projectUuid, verbose = false }) {
    const project = await this.findProject(projectId, { projectUuid });
    if (!project) {
      return { initialized: false, projectId };
    }
    const metadataRoot = this.metadataRoot(project.projectUuid);
    const chunkStore = new ChunkStore(path.join(metadataRoot, "chunks"));
    const managed = new ManagedProjectStore({
      managedRoot: this.managedRoot,
      projectUuid: project.projectUuid,
      chunkStore,
    });
    const current = await managed.current();
    const published = await this.publishedBaseline(project.projectUuid);
    const result = {
      initialized: true,
      projectId: project.projectId,
      active: Boolean(current),
      activePath: current?.activePath ?? "",
      baselineRevision: current?.baselineRevision ?? published?.baselineRevision ?? null,
    };
    if (verbose) {
      result.projectUuid = project.projectUuid;
      result.manifestHash = current?.manifestHash ?? published?.manifestHash ?? "";
      result.publisherKeyId = current?.publisherKeyId ?? "";
      result.metadataRoot = metadataRoot;
    }
    return result;
  }
}

export const PROJECT_PEER_STABLE_BACKEND = Object.freeze({
  id: "project-peer",
  protocolVersion: 1,
  engine: ProjectPeerEngine,
  transferSourceContract: PROJECT_TRANSFER_SOURCE_CONTRACT,
  transferSourceAdapters: Object.freeze([DirectTransferClient]),
});

export {
  ChunkStore,
  CoordinatorClient,
  DirectTransferClient,
  DirectTransferServer,
  PROJECT_TRANSFER_SOURCE_CONTRACT,
  ManagedProjectStore,
  SwarmDownloader,
  buildManifest,
  createDescriptor,
  createInvite,
  generateIdentity,
  loadIdentity,
  saveIdentity,
  assertProjectTransferSource,
  transferSourceErrorInfo,
  validateDescriptor,
  validateInvite,
  validateManifest,
  readUnityProjectDescriptor,
  writeUnityProjectDescriptor,
};
