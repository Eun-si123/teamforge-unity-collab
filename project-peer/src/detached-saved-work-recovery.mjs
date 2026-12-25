// A local draft, never an Active revision or a signed publication.
import { lstat, mkdtemp, realpath, rename, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { sha256 } from "./hash.mjs";
import { indexPlainPrefabSource, isSettingsIndependentNewScene, mergeUnityText, UNITY_TEXT_MERGE_BYTES } from "./recovery-unity-text-merge.mjs";
import { ChunkStore } from "./content-store.mjs";
import { SHA256_PATTERN, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments, assertOrdinaryLocalPathSyntax, isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { ManagedProjectStore, materializeProjectFiles } from "./managed-project.mjs";
import { assertPortableSourceTree, buildManifest, validateManifest } from "./manifest.mjs";
import { readPublicationMetadata } from "./publication-metadata.mjs";
import { duplicateAssetGuids, inspectRecoveryAssetIdentities, isAssetMetadata } from "./recovery-asset-identity.mjs";
import { inspectPrefabDependencyConflicts } from "./recovery-prefab-dependencies.mjs";
import { createRecoveryMaterializationReader } from "./recovery-materialization-reader.mjs";
import { applyRecoverySceneChoices } from "./recovery-scene-choices.mjs";
import { createRecoveryReviewGuide } from "./recovery-review-guide.mjs";
import { reviewRecoveryReferences } from "./recovery-reference-review.mjs";
import { assertUnityProjectDescriptorUnchanged, readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";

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

function draftFiles(baseManifest, localManifest, hostManifest, identityReview, dependencyReview, signal) {
  const dependencyConflicts = dependencyReview.blocked;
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
  const conflictingUnits = new Set(dependencyConflicts.keys());
  for (const name of localChanges) {
    const key = unit(name);
    if (!bytesEqual(local.get(name), host.get(name)) &&
        (overlapsHost(key) || relatedHostUnits.has(key) ||
          ancestors(key).some(parent => relatedHostUnits.has(parent)) || duplicateUnits.has(rootOf(key)))) {
      conflictingUnits.add(key);
    }
  }
  // Resolve the interaction between path/GUID/folder conflicts and Prefab
  // dependencies before building a candidate. The original overlap rules
  // distinguish explicit conflicting units from affected ancestors; do not
  // turn an affected ancestor into an explicit subtree conflict.
  const changedUnits = new Set();
  if (conflictingUnits.size) {
    for (const name of localChanges) {
      const key=unit(name);
      if (dependencyReview.isDivergentSourceUnit(key) && !bytesEqual(local.get(name),host.get(name)))
        changedUnits.add(key);
    }
  }
  const changedDescendants = new Map();
  for (const key of changedUnits)
    for (const parent of ancestors(key)) {
      if (!changedDescendants.has(parent)) changedDescendants.set(parent,[]);
      changedDescendants.get(parent).push(key);
    }
  const explicitQueue = [...conflictingUnits], expandedRoots = new Set();
  const effective = new Set(), scannedSubtrees = new Set();
  const addExplicit = key => {
    if (conflictingUnits.has(key)) return;
    conflictingUnits.add(key);
    explicitQueue.push(key);
  };
  function affect(key, newlyAffected) {
    if (!changedUnits.has(key)||effective.has(key)) return;
    effective.add(key);
    newlyAffected.push(key);
  }
  for (let cursor=0;cursor<explicitQueue.length;) {
    throwIfDownloadCancelled(signal);
    const newlyAffected=[];
    // Drain aliases before asking the dependency graph for more conflicts.
    while (cursor<explicitQueue.length) {
      if (cursor%1024===0) throwIfDownloadCancelled(signal);
      const key=explicitQueue[cursor++], root=rootOf(key);
      if (!expandedRoots.has(root)) {
        expandedRoots.add(root);
        for (const related of groups.get(root)??[]) addExplicit(related);
      }
      affect(key,newlyAffected);
      const parents=ancestors(key);
      for (const parent of parents) affect(parent,newlyAffected);
      if (!parents.some(parent=>scannedSubtrees.has(parent))) {
        scannedSubtrees.add(key);
        for (const child of changedDescendants.get(key)??[]) affect(child,newlyAffected);
      }
    }
    // The retained Guest source may differ even when its own path did not
    // overlap a Host edit (e.g. a parent folder metadata conflict). Feed
    // every newly affected unit to the already-indexed dependency graph.
    for (const key of dependencyReview.propagateWithheld(newlyAffected)) addExplicit(key);
  }
  const dependencyRoots = new Set([...dependencyConflicts.keys()].map(rootOf));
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
      conflicts.push({ path: name, localDeleted: !local.has(name),
        ...(dependencyRoots.has(rootOf(key)) ? {reason:"prefab_dependency_conflict"} : {}) });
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
  // Only attempt content merging for an unchanged, uniquely identified asset
  // at the same path. Renames, metadata edits and related path conflicts
  // remain grouped; a successful scalar merge must not split that group.
  const mergeCandidates = conflicts.filter(({ path: name }) => {
    const key = unit(name), meta = name + ".meta";
    const b = base.get(name), l = local.get(name), h = host.get(name);
    const metadata = base.get(meta);
    return /^Assets\/.*\.(?:unity|prefab)$/iu.test(name) && b && l && h && metadata &&
      bytesEqual(metadata, local.get(meta)) && bytesEqual(metadata, host.get(meta)) &&
      snapshots.base.identities.has(meta) && !duplicateUnits.has(rootOf(key)) && !dependencyRoots.has(rootOf(key)) &&
      (groups.get(rootOf(key))?.length ?? 0) === 1 && !conflictAncestors.has(key) &&
      !ancestors(key).some(parent => conflictingUnits.has(parent) || hostUnits.has(parent)) &&
      !hostAncestors.has(key) &&
      !bytesEqual(b,h) && !bytesEqual(b,l);
  }).map(({path: name}) => ({ name, base: base.get(name), local: local.get(name), host: host.get(name),
    ...(name.toLowerCase().endsWith(".unity") ? { sceneGuid: snapshots.base.identities.get(name + ".meta") } : {}) }));
  const files = [...candidate.values()].sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
  assertPortableSourceTree(files);
  // A source used to classify instance overrides must be uniquely identified
  // and unchanged in all three snapshots AND the proposed output. A source
  // which is itself a merge candidate cannot provide this evidence.
  const stablePrefabSources = new Map();
  const indexed = Object.fromEntries(Object.entries(snapshots).map(([name,snapshot])=>{
    const map=new Map();
    for(const [meta,guid] of snapshot.identities) {
      if (!map.has(guid)) map.set(guid,[]);
      map.get(guid).push(meta);
    }
    return [name,map];
  }));
  for(const [guid,metas] of indexed.base) {
    if(metas.length!==1 || !/\.prefab\.meta$/iu.test(metas[0])) continue;
    const meta=metas[0], name=meta.slice(0,-5), file=base.get(name);
    if(!file || ![indexed.local,indexed.host].every(map=>map.get(guid)?.length===1&&map.get(guid)[0]===meta) ||
        ![local,host,candidate].every(map=>bytesEqual(file,map.get(name))&&bytesEqual(base.get(meta),map.get(meta)))) continue;
    stablePrefabSources.set(guid,file);
  }
  // Tag and Layer overrides are project-relative. Only classify them as
  // independent fields when all snapshots share the same settings file.
  const settings = base.get("ProjectSettings/TagManager.asset");
  const stableTagManager = settings?.size > 0 &&
    [local,host,candidate].every(map => bytesEqual(settings,map.get(settings.path)));
  const candidateSettings = candidate.get("ProjectSettings/TagManager.asset");
  const sameCandidateSettings = map => Boolean(candidateSettings?.size > 0 &&
    bytesEqual(candidateSettings,map.get(candidateSettings.path)));
  const tagLayerDonors = { local:sameCandidateSettings(local), host:sameCandidateSettings(host) };
  // A changed Host TagManager can reinterpret a Guest-only edit even if
  // Host never touched the Scene itself. Screen existing same-identity
  // Scenes before accepting the exact Guest bytes. Neither missing settings
  // on both sides nor a Guest-supplied candidate changes that mapping.
  const settingsScreens = [];
  if (!bytesEqual(candidateSettings,local.get("ProjectSettings/TagManager.asset"))) {
    const appliedPaths=new Set(applied.map(row=>row.path));
    for (const {path:name} of applied) {
      if (!/^Assets\/.*\.unity$/iu.test(name)) continue;
      const b=base.get(name),l=local.get(name),h=host.get(name),meta=name+".meta",m=base.get(meta);
      // Also recognize an ordinary same-folder rename from unique, unchanged
      // GUID metadata. The added and removed pairs form one atomic operation.
      if (!b && !h && l && !base.has(meta) && !host.has(meta)) {
        const guid=snapshots.local.identities.get(meta);
        const prior=indexed.base.get(guid), retained=indexed.host.get(guid);
        if (guid && !prior && !retained && indexed.local.get(guid)?.length===1 &&
            appliedPaths.has(meta) && (groups.get(rootOf(unit(name)))?.length===1)) {
          settingsScreens.push({name,local:l,meta:local.get(meta),settingsScreen:true,newScene:true});
        }
        if (guid && prior?.length===1 && retained?.length===1 && retained[0]===prior[0] &&
            indexed.local.get(guid)?.length===1 && indexed.local.get(guid)[0]===meta) {
          const oldMeta=prior[0],old=oldMeta.slice(0,-5),before=base.get(old),signed=host.get(old);
          if (/\.unity$/iu.test(old) && unit(old)!==unit(name) && path.posix.dirname(old)===path.posix.dirname(name) &&
              (groups.get(rootOf(unit(name)))?.length===2) && before && signed && !bytesEqual(before,l) &&
              bytesEqual(before,signed) && bytesEqual(base.get(oldMeta),host.get(oldMeta)) &&
              bytesEqual(base.get(oldMeta),local.get(meta)) && !local.has(old) && !local.has(oldMeta) &&
              [old,oldMeta,meta].every(p=>appliedPaths.has(p))) {
            settingsScreens.push({name,base:before,local:l,host:signed,meta:local.get(meta),sceneGuid:guid,
              settingsScreen:true,rename:{old,oldMeta,retainedMeta:host.get(oldMeta)}});
          }
        }
        continue;
      }
      if (!b || !l || !h || !bytesEqual(b,h) || !m || !bytesEqual(m,local.get(meta)) ||
          !bytesEqual(m,host.get(meta)) || !snapshots.base.identities.has(meta)) continue;
      settingsScreens.push({name,base:b,local:l,host:h,meta:m,settingsScreen:true});
    }
  }
  return { files, recovery: [...recovery.values()], applied, alreadyEqual, conflicts, mergeCandidates, settingsScreens, stablePrefabSources,
    stableTagManager, tagLayerDonors,
    reviewRoot:rootOf,reviewAliases:root=>groups.get(root) };
}

async function readMergeInput(file, store, signal) {
  if (file.size > UNITY_TEXT_MERGE_BYTES) return null;
  const bytes = Buffer.alloc(file.size);
  let offset = 0;
  for (const chunk of file.chunks) {
    throwIfDownloadCancelled(signal);
    const part = await store.read(chunk.hash, chunk.size);
    part.copy(bytes, offset);
    offset += part.length;
  }
  if (offset !== file.size || sha256(bytes) !== file.fileHash)
    fail("file_verification_failed", "A semantic recovery input did not match its manifest.");
  return bytes;
}

// A best-effort incoming-reference screen, not a full Unity dependency
// resolver. Search the captured Guest snapshot (not mutable disk) for
// literal scene GUIDs, including binary and UTF-16 representations. The
// Host IDs do not change. Stream across chunk boundaries with cancellation.
async function hasOtherSceneGuidReference(manifest, scenePath, guid, store, signal) {
  const raw = Buffer.from(guid,"hex");
  const rawReverse = Buffer.from(raw).reverse();
  const utf16le = Buffer.from(guid,"utf16le").toString("latin1");
  const utf16be = Buffer.from(guid,"utf16le").swap16().toString("latin1");
  const visited = new Set();
  for (const file of manifest.files) {
    if (file.path === scenePath || file.path === scenePath + ".meta" || visited.has(file.fileHash)) continue;
    visited.add(file.fileHash);
    let carry = Buffer.alloc(0);
    for (const chunk of file.chunks) {
      throwIfDownloadCancelled(signal);
      const bytes = await store.read(chunk.hash,chunk.size);
      const joined = Buffer.concat([carry,bytes]);
      const text = joined.toString("latin1").toLowerCase();
      if (text.includes(guid) || text.includes(utf16le) || text.includes(utf16be) ||
          joined.includes(raw) || joined.includes(rawReverse)) return true;
      carry = joined.subarray(Math.max(0,joined.length-63));
    }
  }
  return false;
}

async function mergeSavedUnityFiles(plan, store, localStore, captured, chunkSize, signal, localManifest) {
  const merged = [], unresolved = [];
  const replacements = new Map(), recovered = new Set();
  const prefabCache = new Map();
  const withheld = new Set();
  function decline(entry,reason) {
    unresolved.push({path:entry.name,reason});
    if (!entry.settingsScreen) return;
    if (entry.newScene) {
      for (const name of [entry.name,entry.meta.path]) {
        withheld.add(name);
        replacements.set(name,null);
        plan.conflicts.push({path:name,localDeleted:false,reason});
      }
    } else if (entry.rename) {
      const {old,oldMeta,retainedMeta}=entry.rename;
      replacements.set(old,entry.host);
      replacements.set(oldMeta,retainedMeta);
      replacements.set(entry.name,null);
      replacements.set(entry.meta.path,null);
      for (const [name,deleted] of [[old,true],[oldMeta,true],[entry.name,false],[entry.meta.path,false]]) {
        withheld.add(name);
        plan.conflicts.push({path:name,localDeleted:deleted,reason});
      }
    } else {
      withheld.add(entry.name);
      replacements.set(entry.name,entry.host);
      plan.conflicts.push({path:entry.name,localDeleted:false,reason});
    }
    plan.recovery.push(entry.local,entry.meta);
  }
  for (const entry of [...plan.mergeCandidates,...plan.settingsScreens]) {
    throwIfDownloadCancelled(signal);
    let inputs;
    try {
      inputs = [];
      if (entry.newScene) {
        const bytes=await readMergeInput(entry.local,store,signal);
        if (!isSettingsIndependentNewScene(bytes)) decline(entry,"settings_review_required");
        continue;
      }
      for (const file of [entry.base, entry.local, entry.host]) inputs.push(await readMergeInput(file, store, signal));
    }
    catch (error) {
      // Old chunks can be pruned. Do not mistake absent base bytes for a
      // successful merge; other paths can still be recovered.
      if (error.code !== "chunk_unavailable" && error.code !== "invalid_stored_chunk") throw error;
      decline(entry,"merge_input_unavailable");
      continue;
    }
    const prefabSources = new Map();
    let sourceEntries=0;
    if (inputs.every(Boolean)) {
      const guids = new Set();
      for (const bytes of inputs) {
        for (const match of bytes.toString("utf8").matchAll(/^  m_SourcePrefab: \{fileID: 100100000, guid: ([0-9a-fA-F]{32}), type: 3\}\r?$/gmu))
          guids.add(match[1].toLowerCase());
      }
      for (const guid of guids) {
        throwIfDownloadCancelled(signal);
        const file = plan.stablePrefabSources.get(guid);
        if (!file) continue;
        if (!prefabCache.has(guid)) {
          // Cache bounded source schemas, not full Prefab bytes.
          let schema=null;
          try {
            const bytes=await readMergeInput(file,store,signal);
            if(bytes) schema=indexPlainPrefabSource(bytes);
          } catch(error) {
            if(error.code!=="chunk_unavailable"&&error.code!=="invalid_stored_chunk") throw error;
          }
          if(prefabCache.size<128 && (!schema||schema.size<=4096)) prefabCache.set(guid,schema);
          if(schema && sourceEntries+schema.size<=100000) {
            sourceEntries+=schema.size;
            prefabSources.set(guid,schema);
          }
        } else {
          const schema=prefabCache.get(guid);
          if(schema && sourceEntries+schema.size<=100000) {
            sourceEntries+=schema.size;
            prefabSources.set(guid,schema);
          }
        }
      }
    }
    const result = inputs.some(b => b === null) ? { state: "merge_budget" } :
      mergeUnityText(...inputs, { sceneGuid: entry.sceneGuid, prefabSources, stableTagManager: plan.stableTagManager,
        tagLayerDonors: plan.tagLayerDonors });
    if (result.state !== "merged") {
      decline(entry,result.state);
      continue;
    }
    // This is a dependency check, never a synthesized one-sided rewrite.
    // Do not claim a semantic merge or change the Guest serialization.
    if (entry.settingsScreen) {
      if (!result.bytes.equals(inputs[1])) decline(entry,"settings_review_required");
      continue;
    }
    if (result.remappedFileIds?.length &&
        await hasOtherSceneGuidReference(localManifest,entry.name,entry.sceneGuid,store,signal)) {
      unresolved.push({path:entry.name,reason:"external_scene_reference"});
      continue;
    }
    const chunks = [];
    for (let offset = 0; offset < result.bytes.length; offset += chunkSize) {
      throwIfDownloadCancelled(signal);
      const bytes = result.bytes.subarray(offset, offset + chunkSize);
      const hash = await localStore.put(bytes);
      captured.add(hash);
      chunks.push({ hash, size: bytes.length, offset });
    }
    replacements.set(entry.name, { ...entry.host, size: result.bytes.length, fileHash: sha256(result.bytes), chunks });
    // A collision split is a proposal, not proof that the two creations
    // were intended as distinct objects. Retain its exact Guest review copy.
    if (!result.remappedFileIds?.length) {
      recovered.add(entry.name);
      recovered.add(entry.name + ".meta");
    }
    merged.push({ path: entry.name, method: "unity_text_three_way", kind: result.kind, requiresUnityReview: true,
      ...(result.remappedFileIds?.length ? {remappedFileIds:result.remappedFileIds,localReviewCopy:true,
        identityIntentUnverified:true,externalReferenceScreen:"literal_scene_guid_in_captured_guest_files"} : {}) });
  }
  if (replacements.size) {
    const final=new Map(plan.files.map(file=>[file.path,file]));
    for (const [name,file] of replacements) {
      if (file) final.set(name,file);
      else final.delete(name);
    }
    plan.files=[...final.values()].sort((a,b)=>a.path<b.path?-1:a.path>b.path?1:0);
    assertPortableSourceTree(plan.files);
  }
  plan.conflicts = plan.conflicts.filter(row => !replacements.has(row.path) || withheld.has(row.path));
  if (withheld.size) plan.applied = plan.applied.filter(row => !withheld.has(row.path));
  plan.recovery = plan.recovery.filter(file => !recovered.has(file.path));
  return { merged, unresolved };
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
  previousManifestHash, previousDescriptorHash, outputParent, signal, expectedTrust, expectedCurrentDescriptorHash,
  takeGuestTokens = [], onCommitStart }) {
  if (typeof projectUuid !== "string" || !UUID_PATTERN.test(projectUuid) || projectUuid !== projectUuid.toLowerCase() ||
      !Number.isSafeInteger(previousRevision) || previousRevision < 1 ||
      !SHA256_PATTERN.test(previousManifestHash ?? "") || !SHA256_PATTERN.test(previousDescriptorHash ?? "")) {
    fail("invalid_recovery_selection", "Select the exact retained signed revision before recovering saved work.");
  }
  if (typeof managedRoot !== "string" || !managedRoot.trim() ||
      typeof outputParent !== "string" || !outputParent.trim())
    fail("invalid_recovery_destination", "Managed root and recovery destination are required.");
  if (!Array.isArray(takeGuestTokens) || takeGuestTokens.length > 64 ||
      takeGuestTokens.some(token=>typeof token!=="string"||!SHA256_PATTERN.test(token)) ||
      new Set(takeGuestTokens).size!==takeGuestTokens.length)
    fail("invalid_recovery_choice", "Supply at most 64 distinct recovery selection tokens.");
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
    // Hash actual saved bytes regardless of reuse. Only borrow content
    // already addressed by the current signed manifest and verified in
    // the managed store. Never put unpublished content into that store.
    const signedHashes = new Set();
    for (const file of current.manifest.files)
      for (const chunk of file.chunks) signedHashes.add(chunk.hash);
    const captured = new Set(), borrowed = new Set();
    const captureStorage = { stagedChunks:0, stagedBytes:0, reusedSignedChunks:0,
      reusedSignedBytes:0, duplicateChunks:0, duplicateBytes:0 };
    const { manifest: local, assertSourceUnchanged } = await buildManifest({
      projectRoot: oldPath, projectUuid, baselineRevision: previousRevision,
      chunkSize: current.manifest.chunkSize, checkPublicationBudget: true, signal, retainSourceCheck: true,
      store: { async put(bytes, hash) {
        throwIfDownloadCancelled(signal);
        if (captured.has(hash) || borrowed.has(hash)) {
          captureStorage.duplicateChunks++;
          captureStorage.duplicateBytes+=bytes.length;
          return hash;
        }
        if (signedHashes.has(hash) && await store.has(hash,bytes.length,true)) {
          throwIfDownloadCancelled(signal);
          borrowed.add(hash);
          captureStorage.reusedSignedChunks++;
          captureStorage.reusedSignedBytes+=bytes.length;
        } else {
          throwIfDownloadCancelled(signal);
          await localStore.put(bytes,hash);
          captured.add(hash);
          captureStorage.stagedChunks++;
          captureStorage.stagedBytes+=bytes.length;
        }
        return hash;
      } },
    });
    throwIfDownloadCancelled(signal);
    const oldAfter = await readUnityProjectDescriptor(oldPath, { expectedProjectUuid: projectUuid, required: true });
    if (oldAfter.digest !== digest) fail("recovery_source_changed", "The retained Project identity changed during capture.");
    // All reads still verify the addressed bytes. If a borrowed chunk
    // disappears later, fail rather than reread a mutable Unity project.
    const combinedStore = { read(hash, size) {
      return captured.has(hash) ? localStore.read(hash, size) : store.read(hash, size);
    } };
    const identityReview = await inspectRecoveryAssetIdentities({
      host: current.manifest, local, base: previous.manifest,
    }, combinedStore, signal);
    const dependencyReview = await inspectPrefabDependencyConflicts({
      base:previous.manifest,local,host:current.manifest,snapshots:identityReview.snapshots,
      readFile:file=>readMergeInput(file,combinedStore,signal),signal,
    });
    const plan = draftFiles(previous.manifest, local, current.manifest, identityReview, dependencyReview, signal);
    const semanticReview = await mergeSavedUnityFiles(plan, combinedStore, localStore, captured, current.manifest.chunkSize, signal, local);
    // Explicit whole-Scene choices use fresh evidence, not paths or files
    // from a mutable previous report/draft. Eligible means the original
    // same-path merge contract held; a choice does not prove Unity validity.
    const selectionReview = applyRecoverySceneChoices(plan, semanticReview, {
      previousDescriptorHash, currentDescriptorHash:current.descriptorHash,
      localManifestHash:local.manifestHash, takeGuestTokens, signal,
    });
    rejectProjectIdentity(plan.files);
    rejectProjectIdentity(plan.recovery);
    rejectProjectIdentity(selectionReview.replacedHost);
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
    const referenceReview = await reviewRecoveryReferences({files:plan.files,candidateIdentities,
      inputSnapshots:identityReview.snapshots,identitiesByHash:identityReview.byHash,store:combinedStore,signal});
    const materializationReader = createRecoveryMaterializationReader(combinedStore,
      [...plan.files,...plan.recovery,...selectionReview.replacedHost],signal);
    try {
      await materializeProjectFiles(path.join(output, "candidate"), { files: plan.files }, materializationReader, signal);
      if (plan.recovery.length) {
        await materializeProjectFiles(path.join(output, "unmerged-local"), { files: plan.recovery }, materializationReader, signal);
      }
      if (selectionReview.replacedHost.length)
        await materializeProjectFiles(path.join(output,"replaced-host"),{files:selectionReview.replacedHost},materializationReader,signal);
    } finally {
      materializationReader.clear();
    }
    throwIfDownloadCancelled(signal);
    const report = {
      schemaVersion: 1, state: "unvalidated_recovery_candidate", projectUuid,
      previousRevision, previousManifestHash, previousDescriptorHash,
      currentRevision: current.baselineRevision, currentManifestHash: current.manifestHash,
      currentDescriptorHash: current.descriptorHash,
      applied: plan.applied, alreadyEqual: plan.alreadyEqual, conflicts: plan.conflicts,
      guidReview, semanticReview, referenceReview, prefabDependencyReview:dependencyReview.report, captureStorage,
      materializationReads:materializationReader.metrics,
      sceneChoiceReview:selectionReview.report,
      // GUID coverage, text merge and offline reference findings are partial
      // evidence, not complete dependency resolution, import, compile or activation.
      requiresUnityReview: true,
      // Current Active may contain edits too. The draft uses its signed
      // manifest, not its mutable saved files; both original folders remain.
      currentLocalEditsIncluded: false,
    };
    await rm(localCache, { recursive: true, force: true });
    throwIfDownloadCancelled(signal);
    const guide = createRecoveryReviewGuide(report,plan,signal);
    await writeFile(path.join(output,"recovery-review.txt"),guide.text,{flag:"wx",mode:0o600,flush:true});
    report.reviewGuide = {file:"recovery-review.txt",groups:guide.groups,shownGroups:guide.shownGroups,truncated:guide.truncated};
    throwIfDownloadCancelled(signal);
    const reportTemp = path.join(output, "recovery-review.pending.json");
    await writeFile(reportTemp, JSON.stringify(report, null, 2) + "\n",
      { flag: "wx", mode: 0o600, flush: true });
    throwIfDownloadCancelled(signal);
    const latest = await managed.validatedCurrent();
    if (!latest || latest.manifestHash !== current.manifestHash || latest.descriptorHash !== current.descriptorHash ||
        latest.baselineRevision !== current.baselineRevision) {
      fail("recovery_current_changed", "The current signed revision changed during recovery. Start again.");
    }
    // The Guest may save while analysis and materialization use the captured
    // bytes. Recheck the file set/identities without rehashing or silently
    // applying an old choice to a new save. The descriptor is not transferred.
    try {
      await assertSourceUnchanged(signal);
      await assertUnityProjectDescriptorUnchanged({ projectRoot: oldPath, expectedDigest: digest });
    } catch (error) {
      if (error?.code !== "source_changed" && error?.code !== "unity_descriptor_changed") throw error;
      fail("recovery_source_changed", "The retained saved work changed during recovery. Review a fresh draft.");
    }
    // The Active tree was verified above. Do not let the source rescan
    // conceal replacement of the exact pointer checked by that verification.
    const pointer = await managed.current();
    if (!pointer || pointer.baselineRevision !== latest.baselineRevision ||
        pointer.manifestHash !== latest.manifestHash || pointer.descriptorHash !== latest.descriptorHash ||
        pointer.publisherKeyId !== latest.publisherKeyId || pointer.activeRelativePath !== latest.activeRelativePath ||
        pointer.activatedAtUnixMs !== latest.activatedAtUnixMs) {
      fail("recovery_current_changed", "The current signed revision changed during recovery. Start again.");
    }
    throwIfDownloadCancelled(signal);
    // The final rename commits a complete report; aborting after it starts
    // cannot reliably prevent publication. The bridge now refuses late cancel.
    onCommitStart?.();
    await rename(reportTemp, path.join(output, "recovery-review.json"));
    return { state: report.state, output, currentRevision: report.currentRevision,
      applied: report.applied.length, alreadyEqual: report.alreadyEqual.length, conflicts: report.conflicts.length,
      reviewGuideAvailable: true,
      selectedGuestScenes:selectionReview.report.selected.length,
      semanticMerged: semanticReview.merged.length,
      remappedScenes: semanticReview.merged.filter(row => row.remappedFileIds?.length).length,
      referenceReview: {scanned:referenceReview.coverage.scanned,partial:referenceReview.coverage.partial,
        outsideFormat:referenceReview.coverage.outside_format,metadataExcluded:referenceReview.coverage.metadata_excluded,
        skipped:referenceReview.coverage.unsupported_text+referenceReview.coverage.file_budget+referenceReview.coverage.index_budget,
        potentialIssues:referenceReview.potentialIssues,unverified:referenceReview.unverified},
      guidReview: { checkedMetadata: guidReview.checkedMetadata,
        unidentifiedMetadata: guidReview.unidentifiedMetadata.length, duplicateGuids: guidReview.duplicateGuids.length } };
  } catch (error) {
    // Only remove our newly created staging directory; source and current
    // Active were read-only. A process crash may leave incomplete staging,
    // which is not ready unless recovery-review.json was written.
    try { await rm(output, { recursive: true, force: true }); }
    catch { fail("recovery_cleanup_failed", "Recovery failed and incomplete staging could not be removed. Original Projects remain unchanged."); }
    if (signal?.aborted && error === signal.reason) throwIfDownloadCancelled(signal);
    throw error;
  }
}
