// A local draft, never an Active revision or a signed publication.
import { lstat, mkdtemp, realpath, rename, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { ChunkStore } from "./content-store.mjs";
import { SHA256_PATTERN, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments, assertOrdinaryLocalPathSyntax, isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { ManagedProjectStore, materializeProjectFiles } from "./managed-project.mjs";
import { assertPortableSourceTree, buildManifest, validateManifest } from "./manifest.mjs";
import { readPublicationMetadata } from "./publication-metadata.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";

// Byte-level comparison, deliberately not a semantic Unity merge. Keep an
// asset and its metadata together; a changed folder .meta also overlaps its
// descendants. Case-only path differences are considered related.
const unit = value => value.replace(/\.meta$/iu, "").toLowerCase();
const bytesEqual = (a, b) => a?.fileHash === b?.fileHash;
const byPath = manifest => new Map(manifest.files.map(file => [file.path, file]));
const changedPaths = (base, next) => [...new Set([...base.keys(), ...next.keys()])]
  .filter(name => !bytesEqual(base.get(name), next.get(name))).sort();
function ancestors(value) {
  const result = [];
  for (let slash = value.lastIndexOf("/"); slash >= 0; slash = value.lastIndexOf("/")) {
    value = value.slice(0, slash);
    result.push(value);
  }
  return result;
}

function draftFiles(baseManifest, localManifest, hostManifest) {
  const base = byPath(baseManifest), local = byPath(localManifest), host = byPath(hostManifest);
  const localChanges = changedPaths(base, local);
  const hostChanges = changedPaths(base, host);
  const hostUnits = new Set(hostChanges.map(unit));
  const hostAncestors = new Set([...hostUnits].flatMap(ancestors));
  const overlapsHost = key => hostUnits.has(key) || hostAncestors.has(key) ||
    ancestors(key).some(parent => hostUnits.has(parent));

  // Unity commonly moves an asset and its .meta without changing the
  // metadata bytes. Treat those exact fingerprints as related paths, so
  // competing renames or a rename versus edit do not create a second copy.
  // This is conservative evidence, not a complete GUID/reference analysis.
  const aliases = new Map();
  for (const manifest of [baseManifest, localManifest, hostManifest]) {
    for (const file of manifest.files) {
      if (!file.path.startsWith("Assets/") || !file.path.endsWith(".meta") || file.size === 0) continue;
      if (!aliases.has(file.fileHash)) aliases.set(file.fileHash, new Set());
      aliases.get(file.fileHash).add(unit(file.path));
    }
  }
  const renamedHostUnits = new Set();
  for (const related of aliases.values()) {
    if (related.size > 1 && [...related].some(overlapsHost))
      for (const key of related) renamedHostUnits.add(key);
  }

  const conflictingUnits = new Set();
  for (const name of localChanges) {
    const key = unit(name);
    if (!bytesEqual(local.get(name), host.get(name)) &&
        (overlapsHost(key) || renamedHostUnits.has(key) ||
          ancestors(key).some(parent => renamedHostUnits.has(parent)))) {
      conflictingUnits.add(key);
    }
  }
  // The same asset and .meta may have multiple local changes. If either is
  // in conflict, leave the whole unit in the Host version. Also keep the
  // local folder metadata/descendants together if their unit is conflicted.
  for (const related of aliases.values()) {
    if (related.size > 1 && [...related].some(key => conflictingUnits.has(key)))
      for (const key of related) conflictingUnits.add(key);
  }
  const conflictAncestors = new Set([...conflictingUnits].flatMap(ancestors));
  const candidate = new Map(host);
  const recovery = new Map();
  const applied = [], alreadyEqual = [], conflicts = [];
  for (const name of localChanges) {
    const key = unit(name);
    if (bytesEqual(local.get(name), host.get(name))) {
      alreadyEqual.push(name);
      continue;
    }
    if (conflictingUnits.has(key) || conflictAncestors.has(key) ||
        ancestors(key).some(parent => conflictingUnits.has(parent))) {
      conflicts.push({ path: name, localDeleted: !local.has(name) });
      // Preserve the local asset/.meta pair even when only one changed.
      for (const companion of [name, name.endsWith(".meta") ? name.slice(0, -5) : name + ".meta"]) {
        if (local.has(companion)) recovery.set(companion, local.get(companion));
      }
      continue;
    }
    const file = local.get(name);
    if (file) candidate.set(name, file);
    else candidate.delete(name);
    applied.push({ path: name, localDeleted: !file });
  }
  const files = [...candidate.values()].sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
  assertPortableSourceTree(files);
  return { files, recovery: [...recovery.values()], applied, alreadyEqual, conflicts };
}

function rejectProjectIdentity(files) {
  // The detached draft must never carry a signed Active identity marker.
  if (files.some(file => /^projectsettings\/teamforgeproject\.json(?:\.lock)?$/iu.test(file.path))) {
    fail("recovery_identity_present", "A recovery candidate cannot contain a TeamForge Project identity marker.");
  }
}

export async function recoverDetachedSavedWork({ managedRoot, projectUuid, previousRevision,
  previousManifestHash, previousDescriptorHash, outputParent, signal }) {
  if (typeof projectUuid !== "string" || !UUID_PATTERN.test(projectUuid) || projectUuid !== projectUuid.toLowerCase() ||
      !Number.isSafeInteger(previousRevision) || previousRevision < 1 ||
      !SHA256_PATTERN.test(previousManifestHash ?? "") || !SHA256_PATTERN.test(previousDescriptorHash ?? "")) {
    fail("invalid_recovery_selection", "Select the exact retained signed revision before recovering saved work.");
  }
  if (typeof managedRoot !== "string" || !managedRoot.trim() ||
      typeof outputParent !== "string" || !outputParent.trim())
    fail("invalid_recovery_destination", "Managed root and recovery destination are required.");
  throwIfDownloadCancelled(signal);
  const root = path.resolve(managedRoot);
  const storeRoot = path.join(root, projectUuid, "metadata");
  await assertNoRedirectedDirectorySegments(root);
  for (const directory of [storeRoot, path.join(storeRoot, "manifests"), path.join(storeRoot, "descriptors"), path.join(storeRoot, "chunks")])
    await assertNoRedirectedDirectorySegments(directory);
  const store = new ChunkStore(path.join(storeRoot, "chunks"));
  const managed = new ManagedProjectStore({ managedRoot: root, projectUuid, chunkStore: store });
  const current = await managed.validatedCurrent();
  if (!current || previousRevision >= current.baselineRevision) {
    fail("invalid_recovery_selection", "Recovery requires a retained older revision and a newer verified Active.");
  }
  rejectProjectIdentity(current.manifest.files);
  const oldPath = path.join(managed.activeRoot, `${previousRevision}-${previousManifestHash.slice(0, 12)}`);
  await assertNoRedirectedDirectorySegments(oldPath);
  await assertNoRedirectedDirectorySegments(path.join(oldPath, "ProjectSettings"));
  const [priorManifest, priorDescriptor] = await Promise.all([
    readPublicationMetadata(path.join(storeRoot, "manifests", previousManifestHash + ".json"), SIGNED_PUBLICATION_METADATA_LIMIT_BYTES),
    readPublicationMetadata(path.join(storeRoot, "descriptors", previousDescriptorHash + ".json"), SIGNED_PUBLICATION_METADATA_LIMIT_BYTES),
  ]);
  const previous = { manifest: priorManifest.value, descriptor: priorDescriptor.value };
  validateManifest(previous.manifest, { expectedProjectUuid: projectUuid, expectedManifestHash: previousManifestHash });
  validateDescriptor(previous.descriptor, { expectedProjectId: current.descriptor.projectId, expectedProjectUuid: projectUuid,
    expectedManifestHash: previousManifestHash, trustedOwnerKeyId: current.descriptor.ownerKeyId });
  if (previous.descriptor.descriptorHash !== previousDescriptorHash ||
      previous.descriptor.baselineRevision !== previousRevision || previous.manifest.baselineRevision !== previousRevision) {
    fail("invalid_recovery_selection", "The retained signed revision does not share the current Project owner and identity.");
  }
  const { descriptor: oldIdentity, digest } = await readUnityProjectDescriptor(oldPath, {
    expectedProjectUuid: projectUuid, expectedUnityVersion: previous.descriptor.unityVersion, required: true,
  });
  if (oldIdentity.baselineRevision !== previousRevision ||
      oldIdentity.manifestHash !== previousManifestHash || oldIdentity.descriptorHash !== previousDescriptorHash) {
    fail("invalid_recovery_selection", "The retained Project folder does not match the selected signed revision.");
  }

  // Only a new child of an existing ordinary directory, outside the managed
  // tree. No user-selected existing folder is ever overwritten.
  const parent = path.resolve(outputParent);
  assertOrdinaryLocalPathSyntax(parent);
  await assertNoRedirectedDirectorySegments(parent);
  if (!(await lstat(parent)).isDirectory() ||
      isPathInsideOrEqual(await realpath(root), await realpath(parent))) {
    fail("invalid_recovery_destination", "Choose an existing directory outside the managed Project root.");
  }
  throwIfDownloadCancelled(signal);
  const output = await mkdtemp(path.join(parent, "TeamForge-Recovery-"));
  const localCache = path.join(output, "temporary-chunks");
  const localStore = new ChunkStore(localCache);
  try {
    // Capture actual saved bytes in private staging; do not write any
    // unpublished content into the managed cache or signed metadata.
    const { manifest: local } = await buildManifest({
      projectRoot: oldPath, projectUuid, baselineRevision: previousRevision,
      chunkSize: current.manifest.chunkSize, checkPublicationBudget: true,
      store: { put(bytes, hash) { throwIfDownloadCancelled(signal); return localStore.put(bytes, hash); } },
    });
    throwIfDownloadCancelled(signal);
    const oldAfter = await readUnityProjectDescriptor(oldPath, { expectedProjectUuid: projectUuid, required: true });
    if (oldAfter.digest !== digest) fail("recovery_source_changed", "The retained Project identity changed during capture.");
    const plan = draftFiles(previous.manifest, local, current.manifest);
    rejectProjectIdentity(plan.files);
    rejectProjectIdentity(plan.recovery);
    // Host bytes come only from the independently verified chunk cache;
    // local bytes come from the pinned capture. Equal hashes are equivalent.
    const captured = new Set(local.files.flatMap(file => file.chunks.map(chunk => chunk.hash)));
    const combinedStore = { read(hash, size) {
      return captured.has(hash) ? localStore.read(hash, size) : store.read(hash, size);
    } };
    await materializeProjectFiles(path.join(output, "candidate"), { files: plan.files }, combinedStore, signal);
    if (plan.recovery.length) {
      await materializeProjectFiles(path.join(output, "unmerged-local"), { files: plan.recovery }, localStore, signal);
    }
    throwIfDownloadCancelled(signal);
    const latest = await managed.validatedCurrent();
    if (!latest || latest.manifestHash !== current.manifestHash || latest.descriptorHash !== current.descriptorHash ||
        latest.baselineRevision !== current.baselineRevision) {
      fail("recovery_current_changed", "The current signed revision changed during recovery. Start again.");
    }
    const report = {
      schemaVersion: 1, state: "unvalidated_recovery_candidate", projectUuid,
      previousRevision, previousManifestHash, previousDescriptorHash,
      currentRevision: current.baselineRevision, currentManifestHash: current.manifestHash,
      currentDescriptorHash: current.descriptorHash,
      applied: plan.applied, alreadyEqual: plan.alreadyEqual, conflicts: plan.conflicts,
      // No semantic merge, GUID/dependency validation, import, compile,
      // automatic launch, activation or publication is implied.
      requiresUnityReview: true,
      // Current Active may contain edits too. The draft uses its signed
      // manifest, not its mutable saved files; both original folders remain.
      currentLocalEditsIncluded: false,
    };
    await rm(localCache, { recursive: true, force: true });
    throwIfDownloadCancelled(signal);
    const reportTemp = path.join(output, "recovery-review.pending.json");
    await writeFile(reportTemp, JSON.stringify(report, null, 2) + "\n",
      { flag: "wx", mode: 0o600, flush: true });
    throwIfDownloadCancelled(signal);
    await rename(reportTemp, path.join(output, "recovery-review.json"));
    return { state: report.state, output, currentRevision: report.currentRevision,
      applied: report.applied.length, alreadyEqual: report.alreadyEqual.length, conflicts: report.conflicts.length };
  } catch (error) {
    // Only remove our newly created staging directory; source and current
    // Active were read-only. A process crash may leave incomplete staging,
    // which is not ready unless recovery-review.json was written.
    try { await rm(output, { recursive: true, force: true }); }
    catch { fail("recovery_cleanup_failed", "Recovery failed and incomplete staging could not be removed. Original Projects remain unchanged."); }
    throw error;
  }
}
