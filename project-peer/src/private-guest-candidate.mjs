import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { ChunkStore } from "./content-store.mjs";
import { DOWNLOAD_STATES, MAXIMUM_PRIVATE_RECORD_BYTES, SHA256_PATTERN, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { fail } from "./errors.mjs";
import { hasExactOwnKeys } from "./exact-keys.mjs";
import { assertNoRedirectedDirectorySegments, isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { inspectGuestDestination } from "./guest-destination.mjs";
import { inspectGuestStateRoot } from "./guest-state.mjs";
import { compareGuestTrustPin, readGuestTrustPin } from "./guest-trust.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { verifyOrphanActive } from "./orphan-active.mjs";
import { readPublicationMetadata } from "./publication-metadata.mjs";

// Shared with the Windows native private transport writer.
import { assertPrivateTransitionMetadata } from "./private-transition-metadata.mjs";
export { assertPrivateTransitionMetadata } from "./private-transition-metadata.mjs";

// Internal read-only context and exact saved-stage audit shared by Linux candidate staging
// and packaged Windows readiness. No operation in this module activates or publishes.
export function privateGuestContext(request) {
  if (process.platform !== "linux")
    fail("checkpoint_platform_unverified", "Private candidate staging is verified only on Linux.");
  return buildPrivateGuestContext(request);
}

async function buildPrivateGuestContext({ managedRoot, stateRoot, bundleRoot, projectId: expectedProjectId,
  projectUuid: expectedProjectUuid, stageId, previousDescriptorHash, candidateDescriptorHash, candidateManifestHash, signal, forbiddenRoots = [], bundleFormat="split" }) {
  if (![previousDescriptorHash, candidateDescriptorHash, candidateManifestHash]
    .every(value => typeof value === "string" && SHA256_PATTERN.test(value)))
    fail("invalid_checkpoint_record", "Exact previous and candidate digests are required.");
  signal?.throwIfAborted();
  const fromBundle = bundleRoot !== undefined;
  if(!["split","envelope-v1"].includes(bundleFormat)||(!fromBundle&&bundleFormat!=="split"))
    fail("invalid_checkpoint_record","An explicit supported private bundle format is required.");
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
    let descriptor,manifest;
    if(fromBundle&&bundleFormat==="envelope-v1"){
      const {value:envelope}=await readPublicationMetadata(path.join(metadataRoot,"candidate.json"),MAXIMUM_PRIVATE_RECORD_BYTES);
      if(!hasExactOwnKeys(envelope,["descriptor","manifest"]))
        fail("invalid_checkpoint_record","Only canonical signed envelope fields can be transferred.");
      ({descriptor,manifest}=envelope);
    }else{
      ({value:descriptor}=await readPublicationMetadata(path.join(metadataRoot,"descriptor.json"),SIGNED_PUBLICATION_METADATA_LIMIT_BYTES));
      ({value:manifest}=await readPublicationMetadata(path.join(metadataRoot,"manifest.json"),SIGNED_PUBLICATION_METADATA_LIMIT_BYTES));
    }
    assertPrivateTransitionMetadata(descriptor, manifest);
    if (descriptor.descriptorHash !== candidateDescriptorHash || descriptor.manifestHash !== candidateManifestHash ||
        (expectedProjectId!==undefined && descriptor.projectId!==expectedProjectId) ||
        (expectedProjectUuid!==undefined && descriptor.projectUuid!==expectedProjectUuid))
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
export async function auditStage(context, stageId) {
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
  const snapshot = {...request, forbiddenRoots:[...(request.forbiddenRoots ?? [])], bundleRoot:undefined,bundleFormat:"split"};
  return auditStage(await privateGuestContext(snapshot),snapshot.stageId);
}

// Internal packaged Windows audit of an ordinary, already materialized Guest
// stage. This deliberately cannot import a bundle or start activation, and
// does not change the Linux-only private stage or public Bridge entrypoints.
// The trusted Launcher/runtime manifest pin remains a prerequisite; checking
// the helper layout and Node path here is not an attestation of loaded JS or
// a rehash of the running executable. This is point-in-time local evidence.
export async function inspectWindowsPrivateGuestCandidate(request, { runtimeRoot, manifestSha256 } = {}) {
  if (process.platform !== "win32" || process.arch !== "x64" || request?.bundleRoot !== undefined)
    fail("checkpoint_platform_unverified", "Windows readiness can only audit an existing inactive Guest stage.");
  const snapshot = {...request, forbiddenRoots:[...(request.forbiddenRoots ?? [])], bundleRoot:undefined,bundleFormat:"split"};
  const { resolveBundledWindowsPrivateStorage } = await import("./windows-private-storage-bundle.mjs");
  const runtime = await resolveBundledWindowsPrivateStorage(runtimeRoot, manifestSha256);
  if (path.resolve(process.execPath).toLowerCase() !== runtime.node.toLowerCase())
    fail("private_storage_runtime_unverified", "Packaged Windows private storage could not be verified.");
  return auditStage(await buildPrivateGuestContext(snapshot),snapshot.stageId);
}
