import path from "node:path";
import { mkdir, writeFile } from "node:fs/promises";
import { isDeepStrictEqual } from "node:util";
import { ChunkStore } from "./content-store.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { fail } from "./errors.mjs";
import {
  assertNoRedirectedDirectorySegments, assertOrdinaryLocalPathSyntax,
  canonicalizeThroughExistingDirectory, isPathInsideOrEqual,
} from "./filesystem-safety.mjs";
import { inspectGuestDestination } from "./guest-destination.mjs";
import { inspectGuestStateRoot } from "./guest-state.mjs";
import { compareGuestTrustPin, readGuestTrustPin } from "./guest-trust.mjs";
import { requireSha256 } from "./hash.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { uniqueManifestChunks, validateManifest } from "./manifest.mjs";
import { syncMetadataDirectory } from "./persistent-metadata.mjs";
import { assertPublicationMetadataFits } from "./publication-metadata.mjs";
import { assertNoPendingHostRecovery, withPublishedPointerLock } from "./published-pointer-lock.mjs";
import { SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { auditSignedCandidateContents, fitsOfflineCandidateBudget } from "./signed-candidate-content-audit.mjs";
import { readStoredMetadataJson, STORED_DESCRIPTOR_MAX_BYTES } from "./stored-metadata-reader.mjs";
import { loadStoredPublication, readPublishedBaseline } from "./stored-publication.mjs";

const DESCRIPTOR_FIELDS = ["descriptorSchemaVersion", "projectId", "projectUuid", "baselineRevision",
  "manifestHash", "unityVersion", "teamForgePackageVersion", "realtimeProtocolVersion", "transferProtocolVersion",
  "manifestSchemaVersion", "ownerKeyId", "ownerPublicKey", "publisherKeyId", "publisherPublicKey",
  "publisherAuthorization", "baselineSignature", "descriptorHash"];
const MANIFEST_FIELDS = ["manifestSchemaVersion", "projectUuid", "baselineRevision", "chunkSize",
  "totalFiles", "totalBytes", "totalChunks", "files", "manifestHash"];
const FILE_FIELDS = ["path", "size", "fileHash", "chunks", "kind", "executable", "script"];
const CHUNK_FIELDS = ["hash", "size", "offset"];
const exactKeys = (value, keys) => Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));

function assertBundleMetadata(descriptor, manifest) {
  validateDescriptor(descriptor);
  validateManifest(manifest, { expectedProjectUuid: descriptor.projectUuid, expectedManifestHash: descriptor.manifestHash });
  if (!exactKeys(descriptor, DESCRIPTOR_FIELDS) || !exactKeys(manifest, MANIFEST_FIELDS) ||
      manifest.projectUuid !== descriptor.projectUuid || manifest.manifestHash !== descriptor.manifestHash ||
      manifest.baselineRevision !== descriptor.baselineRevision || manifest.files.some(file =>
        !exactKeys(file, FILE_FIELDS) || file.chunks.some(chunk => !exactKeys(chunk, CHUNK_FIELDS)))) {
    fail("offline_candidate_metadata_invalid", "Offline export requires canonical signed publication metadata.");
  }
  assertPublicationMetadataFits({ descriptor, manifest });
  if (!fitsOfflineCandidateBudget(manifest)) {
    fail("offline_candidate_resource_limit", "The candidate exceeds the offline recovery audit budget.");
  }
}

function assertNextCandidate(previous, candidate, candidateDescriptorHash) {
  if (candidate.descriptorHash !== candidateDescriptorHash || candidate.projectId !== previous.projectId ||
      candidate.projectUuid !== previous.projectUuid || candidate.ownerKeyId !== previous.ownerKeyId ||
      candidate.publisherKeyId !== previous.publisherKeyId || candidate.baselineRevision !== previous.baselineRevision + 1) {
    fail("offline_candidate_conflict", "Candidate must match the reviewed next Baseline and established Publisher.");
  }
}

async function ordinaryPath(value) {
  assertOrdinaryLocalPathSyntax(value);
  await assertNoRedirectedDirectorySegments(value);
  return canonicalizeThroughExistingDirectory(value);
}

function assertSeparate(candidate, roots) {
  if (roots.some(root => isPathInsideOrEqual(root, candidate) || isPathInsideOrEqual(candidate, root))) {
    fail("offline_candidate_path_conflict", "Use a separate folder for the offline candidate bundle.");
  }
}

async function copyCandidateChunks(manifest, source, target, signal) {
  for (const { hash, size } of uniqueManifestChunks(manifest)) {
    signal?.throwIfAborted();
    if (await target.has(hash, size, true)) continue;
    const bytes = await source.read(hash, size);
    signal?.throwIfAborted();
    await target.put(bytes, hash);
  }
}

function result(status, previousDescriptorHash, descriptor, detail = {}) {
  return { status, projectId: descriptor.projectId, projectUuid: descriptor.projectUuid, previousDescriptorHash,
    candidateDescriptorHash: descriptor.descriptorHash, candidateManifestHash: descriptor.manifestHash,
    candidateBaselineRevision: descriptor.baselineRevision, ...detail, editorResumePermitted: false };
}

// The bundle contains only explicit signed publication metadata and chunks.
// It is delivered out of band and does not make a draft eligible for Seed.
export async function exportOfflineTransitionCandidate({ managedRoot, bundleRoot, projectId, projectUuid,
  previousDescriptorHash, candidateDescriptorHash, candidateManifestHash, signal, forbiddenRoots = [] }) {
  requireSha256(previousDescriptorHash, "previous descriptor hash");
  requireSha256(candidateDescriptorHash, "candidate descriptor hash");
  requireSha256(candidateManifestHash, "candidate manifest hash");
  if (typeof projectUuid !== "string" || !UUID_PATTERN.test(projectUuid) || projectUuid !== projectUuid.toLowerCase()) {
    fail("invalid_project_uuid", "A canonical Project UUID is required.");
  }
  const host = await ordinaryPath(managedRoot);
  const output = await ordinaryPath(bundleRoot);
  assertSeparate(output, [host, ...await Promise.all(forbiddenRoots.map(ordinaryPath))]);
  const metadata = path.join(host, projectUuid, "metadata");
  await assertNoRedirectedDirectorySegments(path.join(metadata, "chunks"));
  const published = await readPublishedBaseline({ managedRoot: host, projectUuid });
  if (published?.descriptorHash !== previousDescriptorHash) {
    fail("offline_candidate_conflict", "The Host approved Baseline differs from the reviewed previous Baseline.");
  }

  return withPublishedPointerLock(metadata, async () => {
    const checkHost = async () => {
      await assertNoPendingHostRecovery(metadata);
      if (!isDeepStrictEqual(published, await readPublishedBaseline({ managedRoot: host, projectUuid }))) {
        fail("offline_candidate_conflict", "The Host approved Baseline changed during export.");
      }
      signal?.throwIfAborted();
    };
    await checkHost();
    const previous = await loadStoredPublication({ managedRoot: host, projectId, projectUuid,
      manifestHash: published.manifestHash, descriptorHash: previousDescriptorHash, requireApproved: true });
    const candidate = await loadStoredPublication({ managedRoot: host, projectId, projectUuid,
      manifestHash: candidateManifestHash, descriptorHash: candidateDescriptorHash });
    const { descriptor, manifest, store } = candidate;
    assertNextCandidate(previous.descriptor, descriptor, candidateDescriptorHash);
    assertBundleMetadata(descriptor, manifest);
    if ((await auditSignedCandidateContents(candidate, { signal })).status !== "verified") {
      fail("offline_candidate_metadata_invalid", "The complete signed candidate could not be verified.");
    }
    await checkHost();
    await assertNoRedirectedDirectorySegments(output);
    await mkdir(output);
    const chunks = path.join(output, "chunks");
    await mkdir(chunks);
    await copyCandidateChunks(manifest, store, new ChunkStore(chunks), signal);
    await checkHost();
    await assertNoRedirectedDirectorySegments(output);
    await writeFile(path.join(output, "manifest.json"), `${JSON.stringify(manifest, null, 2)}\n`, { flag: "wx", flush: true });
    signal?.throwIfAborted();
    // Write the descriptor last, so an interrupted copy cannot resemble a
    // complete bundle. Import still verifies all metadata and required bytes.
    await writeFile(path.join(output, "descriptor.json"), `${JSON.stringify(descriptor, null, 2)}\n`, { flag: "wx", flush: true });
    await syncMetadataDirectory(output);
    return result("offline_candidate_exported", previousDescriptorHash, descriptor);
  });
}

// Reuse the verified cache, but leave the current pointer and local trust in
// place. The existing exact rebind path retains sole control of selection.
export async function stageOfflineTransitionCandidate({ managedRoot, stateRoot, bundleRoot,
  previousDescriptorHash, candidateDescriptorHash, signal, forbiddenRoots = [] }) {
  requireSha256(previousDescriptorHash, "previous descriptor hash");
  requireSha256(candidateDescriptorHash, "candidate descriptor hash");
  signal?.throwIfAborted();
  const bundle = await ordinaryPath(bundleRoot);
  const descriptor = await readStoredMetadataJson(path.join(bundle, "descriptor.json"), STORED_DESCRIPTOR_MAX_BYTES);
  const manifest = await readStoredMetadataJson(path.join(bundle, "manifest.json"), SIGNED_PUBLICATION_METADATA_LIMIT_BYTES);
  assertBundleMetadata(descriptor, manifest);
  const { projectId, projectUuid } = descriptor;
  const observe = async () => {
    const destination = await inspectGuestDestination({ destinationRoot: managedRoot,
      expectedProject: { projectId, projectUuid }, forbiddenRoots });
    if (!destination.projects.some(project => project.projectId === projectId && project.projectUuid === projectUuid)) {
      fail("offline_candidate_conflict", "The requested Project is not registered in this Guest root.");
    }
    const state = await inspectGuestStateRoot({ stateRoot, destinationRoot: destination.destination, forbiddenRoots });
    if (!state.managed) fail("offline_candidate_conflict", "Established Guest state is required.");
    assertSeparate(bundle, [destination.destination, state.launcherRoot]);
    const metadata = path.join(destination.destination, projectUuid, "metadata");
    await assertNoPendingHostRecovery(metadata);
    const chunkRoot = path.join(metadata, "chunks");
    await assertNoRedirectedDirectorySegments(chunkRoot);
    const chunks = new ChunkStore(chunkRoot);
    const managed = new ManagedProjectStore({ managedRoot: destination.destination, projectUuid, chunkStore: chunks });
    const current = await managed.validatedCurrent();
    const trust = await readGuestTrustPin(state.guestRoot, projectUuid);
    if (!current || current.descriptorHash !== previousDescriptorHash ||
        compareGuestTrustPin(trust, current.descriptor) !== "match" || compareGuestTrustPin(trust, descriptor) !== "match") {
      fail("offline_candidate_conflict", "Guest Active or saved Publisher trust differs from the review.");
    }
    assertNextCandidate(current.descriptor, descriptor, candidateDescriptorHash);
    return { current, trust, managed, chunks, rootMarker: destination.marker, stateMarker: state.marker };
  };
  const before = await observe();
  const comparable = ({ managed, chunks, ...observation }) => observation;
  await assertNoRedirectedDirectorySegments(path.join(bundle, "chunks"));
  await copyCandidateChunks(manifest, new ChunkStore(path.join(bundle, "chunks")), before.chunks, signal);
  const retained = await before.managed.retainOfflineCandidate({ descriptor, manifest,
    expectedCurrent: before.current, signal, verifyBeforeRetain: async () => {
      if (!isDeepStrictEqual(comparable(before), comparable(await observe()))) {
        fail("offline_candidate_conflict", "Guest selection or trust changed while staging the candidate.");
      }
    } });
  return result("offline_candidate_retained", previousDescriptorHash, descriptor, retained);
}
