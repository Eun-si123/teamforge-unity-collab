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
import { duplicateAssetGuids, inspectRecoveryAssetIdentities, isAssetMetadata } from "./recovery-asset-identity.mjs";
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

function draftFiles(baseManifest, localManifest, hostManifest, identityReview) {
  const base = byPath(baseManifest), local = byPath(localManifest), host = byPath(hostManifest);
  const localChanges = changedPaths(base, local);
  const hostChanges = changedPaths(base, host);
  const hostUnits = new Set(hostChanges.map(unit));
  const hostAncestors = new Set([...hostUnits].flatMap(ancestors));
  const overlapsHost = key => hostUnits.has(key) || hostAncestors.has(key) ||
    ancestors(key).some(parent => hostUnits.has(parent));

  // GUIDs connect renamed assets even when importer settings change.
  // Use verified .meta hashes as a fallback where the canonical GUID is
  // unknown. Connect overlapping alias groups transitively (a path can
  // change GUID across revisions), without quadratic rescanning.
  const aliases = new Map(), parents = new Map();
  const rootOf = key => {
    let root = key;
    while (parents.has(root) && parents.get(root) !== root) root = parents.get(root);
    while (parents.has(key) && parents.get(key) !== root) {
      const next = parents.get(key);
      parents.set(key, root);
      key = next;
    }
    return root;
  };
  function relate(alias, key) {
    if (!parents.has(key)) parents.set(key, key);
    if (!aliases.has(alias)) aliases.set(alias, key);
    else parents.set(rootOf(key), rootOf(aliases.get(alias)));
  }
  const { snapshots, byHash } = identityReview;
  for (const [name, manifest] of [["base", baseManifest], ["local", localManifest], ["host", hostManifest]]) {
    for (const file of manifest.files) {
      if (!isAssetMetadata(file) || file.size === 0) continue;
      const key = unit(file.path);
      relate("hash:" + file.fileHash, key);
      const guid = snapshots[name].identities.get(file.path) ?? byHash.get(file.fileHash)?.guid;
      if (guid) relate("guid:" + guid, key);
    }
  }
  const groups = new Map();
  for (const key of parents.keys()) {
    const root = rootOf(key);
    if (!groups.has(root)) groups.set(root, []);
    groups.get(root).push(key);
  }
  const relatedHostUnits = new Set();
  for (const related of groups.values()) {
    if (related.length > 1 && related.some(overlapsHost))
      for (const key of related) relatedHostUnits.add(key);
  }
  // A duplicate already present in the local snapshot must not be applied
  // as a new independent asset. Existing Host duplicates are reported,
  // not silently repaired or discarded.
  const duplicateUnits = new Set();
  for (const name of ["local", "host"]) {
    for (const duplicate of duplicateAssetGuids(snapshots[name].identities))
      for (const file of duplicate.paths) duplicateUnits.add(rootOf(unit(file)));
  }
  const conflictingUnits = new Set();
  for (const name of localChanges) {
    const key = unit(name);
    if (!bytesEqual(local.get(name), host.get(name)) &&
        (overlapsHost(key) || relatedHostUnits.has(key) ||
          ancestors(key).some(parent => relatedHostUnits.has(parent)) || duplicateUnits.has(rootOf(key)))) {
      conflictingUnits.add(key);
    }
  }
  const conflictRoots = new Set([...conflictingUnits].map(rootOf));
  for (const related of groups.values()) {
    if (conflictRoots.has(rootOf(related[0])))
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

// The same signed historical identity check is used by discovery and recovery.
export async function validateRetainedRecoveryRevision({ managed, current, previousRevision,
  previousManifestHash, previousDescriptorHash }) {
  if (!Number.isSafeInteger(previousRevision) || previousRevision < 1 || previousRevision >= current.baselineRevision ||
      !SHA256_PATTERN.test(previousManifestHash ?? "") || !SHA256_PATTERN.test(previousDescriptorHash ?? ""))
    fail("invalid_recovery_selection", "The retained revision must be older than the current signed revision.");
  const projectUuid = current.projectUuid;
  const storeRoot = managed.metadataRoot;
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

  return { oldPath, previous, digest };
}

export async function recoverDetachedSavedWork({ managedRoot, projectUuid, previousRevision,
  previousManifestHash, previousDescriptorHash, outputParent, signal, expectedTrust, expectedCurrentDescriptorHash }) {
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
  if (expectedTrust && (expectedTrust.projectUuid !== projectUuid ||
      expectedTrust.ownerKeyId !== current.descriptor.ownerKeyId ||
      expectedTrust.publisherKeyId !== current.descriptor.publisherKeyId))
    fail("recovery_trust_unavailable", "The signed current revision differs from the stored Guest trust.");
  if (expectedCurrentDescriptorHash !== undefined && current.descriptorHash !== expectedCurrentDescriptorHash)
    fail("recovery_current_changed", "The current signed revision changed since selection. Refresh the revision list.");
  rejectProjectIdentity(current.manifest.files);
  const { oldPath, previous, digest } = await validateRetainedRecoveryRevision({
    managed, current, previousRevision, previousManifestHash, previousDescriptorHash,
  });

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
    // Host bytes come only from the independently verified chunk cache;
    // local bytes come from the pinned capture. Equal hashes are equivalent.
    const captured = new Set(local.files.flatMap(file => file.chunks.map(chunk => chunk.hash)));
    const combinedStore = { read(hash, size) {
      return captured.has(hash) ? localStore.read(hash, size) : store.read(hash, size);
    } };
    const identityReview = await inspectRecoveryAssetIdentities({
      host: current.manifest, local, base: previous.manifest,
    }, combinedStore, signal);
    const plan = draftFiles(previous.manifest, local, current.manifest, identityReview);
    rejectProjectIdentity(plan.files);
    rejectProjectIdentity(plan.recovery);
    const candidateIdentities = new Map(), candidateUnidentified = [];
    for (const file of plan.files) {
      if (!isAssetMetadata(file)) continue;
      const identity = identityReview.byHash.get(file.fileHash);
      if (identity?.guid) candidateIdentities.set(file.path, identity.guid);
      else candidateUnidentified.push({ path: file.path, reason: identity?.reason ?? "metadata_bytes_unavailable" });
    }
    const guidReview = {
      checkedMetadata: candidateIdentities.size,
      unidentifiedMetadata: candidateUnidentified,
      duplicateGuids: duplicateAssetGuids(candidateIdentities),
      inputCoverage: Object.fromEntries(Object.entries(identityReview.snapshots).map(([name, snapshot]) => [name, {
        checkedMetadata: snapshot.identities.size, unidentifiedMetadata: snapshot.unidentified,
        duplicateGuids: duplicateAssetGuids(snapshot.identities),
      }])),
    };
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
      guidReview,
      // Canonical GUID coverage is partial evidence, not a semantic merge,
      // dependency/fileID validation, import, compile, launch or activation.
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
      applied: report.applied.length, alreadyEqual: report.alreadyEqual.length, conflicts: report.conflicts.length,
      guidReview: { checkedMetadata: guidReview.checkedMetadata,
        unidentifiedMetadata: guidReview.unidentifiedMetadata.length, duplicateGuids: guidReview.duplicateGuids.length } };
  } catch (error) {
    // Only remove our newly created staging directory; source and current
    // Active were read-only. A process crash may leave incomplete staging,
    // which is not ready unless recovery-review.json was written.
    try { await rm(output, { recursive: true, force: true }); }
    catch { fail("recovery_cleanup_failed", "Recovery failed and incomplete staging could not be removed. Original Projects remain unchanged."); }
    throw error;
  }
}
