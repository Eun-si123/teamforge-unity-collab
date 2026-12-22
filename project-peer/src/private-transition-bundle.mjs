import { lstat } from "node:fs/promises";
import { requireLinuxPrivateStorage } from "./private-storage-policy.mjs";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { ChunkStore } from "./content-store.mjs";
import { DOWNLOAD_STATES, SHA256_PATTERN, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { fail } from "./errors.mjs";
import { hasExactOwnKeys } from "./exact-keys.mjs";
import { assertNoRedirectedDirectorySegments, isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { inspectGuestDestination } from "./guest-destination.mjs";
import { inspectGuestStateRoot } from "./guest-state.mjs";
import { compareGuestTrustPin, readGuestTrustPin } from "./guest-trust.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { verifyOrphanActive } from "./orphan-active.mjs";
import { uniqueManifestChunks, validateManifest } from "./manifest.mjs";
import { assertPublicationMetadataFits, readPublicationMetadata } from "./publication-metadata.mjs";

export function assertPrivateTransitionMetadata(descriptor, manifest) {
  if (!hasExactOwnKeys(descriptor, ["descriptorSchemaVersion","projectId","projectUuid","baselineRevision",
      "manifestHash","unityVersion","teamForgePackageVersion","realtimeProtocolVersion","transferProtocolVersion",
      "manifestSchemaVersion","ownerKeyId","ownerPublicKey","publisherKeyId","publisherPublicKey",
      "publisherAuthorization","baselineSignature","descriptorHash"]) ||
      !hasExactOwnKeys(manifest, ["manifestSchemaVersion","projectUuid","baselineRevision","chunkSize","totalFiles",
        "totalBytes","totalChunks","files","manifestHash"])) {
    fail("invalid_checkpoint_record", "Only canonical signed publication fields can be transferred.");
  }
  validateDescriptor(descriptor);
  validateManifest(manifest, { expectedProjectUuid: descriptor.projectUuid, expectedManifestHash: descriptor.manifestHash });
  if (descriptor.baselineRevision !== manifest.baselineRevision ||
      manifest.files.some(file => !hasExactOwnKeys(file, ["path","size","fileHash","chunks","kind","executable","script"]) ||
        file.chunks.some(chunk => !hasExactOwnKeys(chunk, ["hash","size","offset"])))) {
    fail("invalid_checkpoint_record", "Only canonical signed publication fields can be transferred.");
  }
  assertPublicationMetadataFits({ descriptor, manifest });
  const chunks = uniqueManifestChunks(manifest);
  // Bound both disk transfer and expanded materialization, including
  // repeated file references to the same chunks.
  if (chunks.length > 65_536 || manifest.totalBytes > 1024 ** 3)
    fail("checkpoint_storage_budget", "Candidate exceeds the bounded local bundle size.");
  return chunks;
}

// Development-only stage; it never grants permission to activate or launch.
// Reuse the ordinary receiver's full verified materialization with a callback
// that always refuses activation, even for the established Publisher.
async function privateGuestContext({ managedRoot, stateRoot, bundleRoot, projectId: expectedProjectId,
  projectUuid: expectedProjectUuid, stageId, previousDescriptorHash, candidateDescriptorHash, candidateManifestHash, signal, forbiddenRoots = [] }) {
  requireLinuxPrivateStorage("Private candidate staging is verified only on Linux.");
  if (![previousDescriptorHash, candidateDescriptorHash, candidateManifestHash]
    .every(value => typeof value === "string" && SHA256_PATTERN.test(value)))
    fail("invalid_checkpoint_record", "Exact previous and candidate digests are required.");
  signal?.throwIfAborted();
  const fromBundle = bundleRoot !== undefined;
  let metadataRoot;
  if (fromBundle) {
    metadataRoot = await assertNoRedirectedDirectorySegments(bundleRoot);
  } else {
    if (typeof expectedProjectId !== "string" || typeof expectedProjectUuid !== "string" ||
        !UUID_PATTERN.test(expectedProjectUuid) || expectedProjectUuid !== expectedProjectUuid.toLowerCase() ||
        typeof stageId !== "string" || !UUID_PATTERN.test(stageId) || stageId !== stageId.toLowerCase())
      fail("invalid_checkpoint_record", "Exact Project and staging identities are required.");
    const destination = await inspectGuestDestination({ destinationRoot: managedRoot, forbiddenRoots,
      expectedProject: { projectId:expectedProjectId, projectUuid:expectedProjectUuid } });
    if (!destination.managed || !destination.projects.some(project =>
        project.projectId === expectedProjectId && project.projectUuid === expectedProjectUuid))
      fail("checkpoint_guest_conflict", "The Guest has no established Project identity.");
    metadataRoot = await assertNoRedirectedDirectorySegments(path.join(destination.destination,expectedProjectUuid,"staging",stageId));
  }
  const read = async () => {
    await assertNoRedirectedDirectorySegments(metadataRoot);
    const { value: descriptor } = await readPublicationMetadata(path.join(metadataRoot, "descriptor.json"), SIGNED_PUBLICATION_METADATA_LIMIT_BYTES);
    const { value: manifest } = await readPublicationMetadata(path.join(metadataRoot, "manifest.json"), SIGNED_PUBLICATION_METADATA_LIMIT_BYTES);
    assertPrivateTransitionMetadata(descriptor, manifest);
    if (descriptor.descriptorHash !== candidateDescriptorHash || descriptor.manifestHash !== candidateManifestHash ||
        (!fromBundle && (descriptor.projectId !== expectedProjectId || descriptor.projectUuid !== expectedProjectUuid)))
      fail("invalid_checkpoint_record", "Candidate does not match the reviewed digests.");
    return { descriptor, manifest };
  };
  const { descriptor, manifest } = await read();
  const { projectId, projectUuid } = descriptor;
  const chunkPath = await assertNoRedirectedDirectorySegments(fromBundle ? path.join(metadataRoot,"chunks")
    : path.join(path.resolve(managedRoot),projectUuid,"metadata","chunks"));
  // The inactive audit needs no transport chunks: validatedCurrent uses
  // signed Active metadata and file checks. The store is not used to activate.
  const store = new ChunkStore(chunkPath);
  const observe = async () => {
    const destination = await inspectGuestDestination({ destinationRoot: managedRoot, forbiddenRoots,
      expectedProject: { projectId, projectUuid } });
    if (!destination.managed || !destination.projects.some(project => project.projectUuid === projectUuid && project.projectId === projectId))
      fail("checkpoint_guest_conflict", "The Guest has no established Project identity.");
    const state = await inspectGuestStateRoot({ stateRoot, destinationRoot: destination.destination, forbiddenRoots });
    if (!state.managed || (fromBundle && [destination.destination, state.launcherRoot, ...forbiddenRoots]
      .some(other => isPathInsideOrEqual(other, metadataRoot) || isPathInsideOrEqual(metadataRoot, other))))
      fail("checkpoint_guest_conflict", "Bundle must be separate from the established Guest folders.");
    const managed = new ManagedProjectStore({ managedRoot: destination.destination, projectUuid, chunkStore: store });
    for (const candidate of [managed.metadataRoot, managed.stagingRoot, managed.activeRoot])
      await assertNoRedirectedDirectorySegments(candidate);
    const current = await managed.validatedCurrent();
    const trust = await readGuestTrustPin(state.guestRoot, projectUuid);
    if (!current || current.descriptorHash !== previousDescriptorHash ||
        current.descriptor.projectId !== projectId || current.baselineRevision + 1 !== descriptor.baselineRevision ||
        compareGuestTrustPin(trust, current.descriptor) !== "match" ||
        compareGuestTrustPin(trust, descriptor) !== "match")
      fail("checkpoint_guest_conflict", "Guest Active or Publisher trust differs from the reviewed transition.");
    return { managed, current, trust, rootMarker: destination.marker, stateMarker: state.marker };
  };
  const before = await observe();
  const comparable = ({ managed, ...value }) => value;
  const verify = async () => {
    signal?.throwIfAborted();
    if (!isDeepStrictEqual(comparable(before), comparable(await observe())) ||
        !isDeepStrictEqual({ descriptor, manifest }, await read()))
      fail("checkpoint_guest_conflict", "Guest Active, trust or candidate changed while staging.");
  };
  return { descriptor, manifest, before, verify, signal, previousDescriptorHash };
}

// Recheck the exact inactive materialization, even if a prior stage operation
// reported success. This is point-in-time local evidence only; it does not
// attest an enrolled participant identity, stopped writers or Host freshness.
async function auditStage(context, stageId) {
  const { descriptor, manifest, before, verify, signal, previousDescriptorHash } = context;
  if (typeof stageId !== "string" || !UUID_PATTERN.test(stageId) || stageId !== stageId.toLowerCase())
    fail("invalid_checkpoint_record", "A canonical staging ID is required.");
  const stagedRoot = path.join(before.managed.stagingRoot, stageId);
  await assertNoRedirectedDirectorySegments(stagedRoot);
  const readStage = async () => {
    await assertNoRedirectedDirectorySegments(stagedRoot);
    const { value: status } = await readPublicationMetadata(path.join(stagedRoot,"status.json"));
    if (status?.state !== DOWNLOAD_STATES.AwaitingTrust || status.downloadId !== stageId ||
        status.projectUuid !== descriptor.projectUuid || status.baselineRevision !== descriptor.baselineRevision ||
        status.manifestHash !== descriptor.manifestHash || status.ownerKeyId !== descriptor.ownerKeyId ||
        status.publisherKeyId !== descriptor.publisherKeyId)
      fail("checkpoint_guest_conflict", "The staged copy does not identify the expected inactive revision.");
    const { value: stagedDescriptor } = await readPublicationMetadata(path.join(stagedRoot,"descriptor.json"),SIGNED_PUBLICATION_METADATA_LIMIT_BYTES);
    const { value: stagedManifest } = await readPublicationMetadata(path.join(stagedRoot,"manifest.json"),SIGNED_PUBLICATION_METADATA_LIMIT_BYTES);
    if (!isDeepStrictEqual(stagedDescriptor,descriptor) || !isDeepStrictEqual(stagedManifest,manifest))
      fail("invalid_checkpoint_record", "The staged metadata differs from the reviewed candidate.");
    return status;
  };
  const status = await readStage();
  // Reuse the verifier of an exact, untouched materialization. Derive
  // the expected empty Asset folders from the retained signed meta files,
  // rather than requiring the transport bundle to remain available.
  const witness = await verifyOrphanActive({ activePath: path.join(stagedRoot,"project"),
    descriptor, manifest, signal, deriveRestoredAssetFolders:true });
  await verify();
  if (!isDeepStrictEqual(status,await readStage()))
    fail("checkpoint_guest_conflict", "The staged record changed during verification.");
  await witness.checkUnchanged(signal);
  return { state:"private_candidate_matches", stageId, previousDescriptorHash,
    revision:descriptor.baselineRevision, manifestHash:descriptor.manifestHash, descriptorHash:descriptor.descriptorHash,
    ownerKeyId:descriptor.ownerKeyId, publisherKeyId:descriptor.publisherKeyId,
    savedCandidateMatches:true, editorResumePermitted:false, commitPermitted:false };
}

export async function inspectPrivateGuestCandidate(request) {
  const snapshot = {...request, forbiddenRoots:[...(request.forbiddenRoots ?? [])], bundleRoot:undefined};
  return auditStage(await privateGuestContext(snapshot),snapshot.stageId);
}

export async function stagePrivateGuestCandidate(request) {
  if (typeof request.bundleRoot !== "string") fail("invalid_checkpoint_record", "A candidate transport bundle is required.");
  const context = await privateGuestContext(request);
  const { descriptor, manifest, before, verify, signal } = context;
  // Do not let the ordinary recovery path adopt an orphan Active B: this
  // operation is only for a new inactive copy, not an activation retry.
  const candidateActive = path.join(before.managed.activeRoot, `${descriptor.baselineRevision}-${manifest.manifestHash.slice(0,12)}`);
  if (await lstat(candidateActive).then(() => true, error => {
    if (error.code === "ENOENT") return false;
    throw error;
  })) fail("checkpoint_guest_conflict", "Candidate already has an Active path; use the exact recovery flow.");
  const staged = await before.managed.activate({ descriptor, manifest, expectedCurrent: before.current,
    requireLaunchableProject: true, signal, trustApproval: async () => {
      await verify();
      return false;
    } });
  if (staged.state !== DOWNLOAD_STATES.AwaitingTrust || staged.approved !== false)
    fail("checkpoint_guest_conflict", "Candidate was not retained inactive.");
  const stagedProject = path.join(staged.stagingPath,"project");
  await assertNoRedirectedDirectorySegments(stagedProject);
  if (!(await lstat(stagedProject)).isDirectory())
    fail("checkpoint_guest_conflict", "No independent staged Project was materialized.");
  const audited = await auditStage(context,path.basename(staged.stagingPath));
  return { state: "private_candidate_staged", editorResumePermitted: false, shared: false, stageId:audited.stageId,
    revision: descriptor.baselineRevision, manifestHash: descriptor.manifestHash, descriptorHash: descriptor.descriptorHash,
    stagingPath: staged.stagingPath };
}
