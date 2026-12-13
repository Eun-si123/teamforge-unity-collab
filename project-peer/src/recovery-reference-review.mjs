// Offline evidence over captured candidate bytes, never an AssetDatabase
// substitute. Imported subassets, packages and binary serialization require Unity.
import { createHash } from "node:crypto";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";

const header = /^--- !u![0-9]+ &(-?[1-9][0-9]{0,18})(?: stripped)?$/u;
const pointer = /^ +(?:- (?:[A-Za-z_][A-Za-z0-9_]*: )?|[A-Za-z_][A-Za-z0-9_]*: )\{fileID: (0|-?[1-9][0-9]{0,18})(?:, guid: ([0-9a-fA-F]{32}), type: ([0-9]+))?\}$/u;
const prefix = "%YAML 1.1";
const tag = "%TAG !u! tag:unity3d.com,2011:";
const maxBytes = 32 * 1024 * 1024;
export const REFERENCE_REVIEW_MAX_ENTRIES = 500_000;
const sampleLimit = 200;
const minId = -9223372036854775808n, maxId = 9223372036854775807n;
const validId = id => BigInt(id) >= minId && BigInt(id) <= maxId;
const nativeGuids = new Set(["0000000000000000e000000000000000","0000000000000000f000000000000000"]);

// FBX ModelImporter metadata has no Unity document header. Inspect only the
// canonical material-remap rows, not arbitrary .meta text or imported IDs.
const isModelMeta = path => /^Assets\/.+\.fbx\.meta$/iu.test(path);
const modelMetaMaxBytes = 128 * 1024;
const modelMetaReviewMaxBytes = 8 * 1024 * 1024;
const modelMaterialPointer = /^    second: \{fileID: (-?[1-9][0-9]{0,18}), guid: ([0-9a-fA-F]{32}), type: ([23])\}$/u;

function scanModelMaterialRemaps(text, remaining, modelGuid) {
  const lines = text.split("\n");
  if (lines[0] !== "fileFormatVersion: 2" || lines[1]?.toLowerCase() !== "guid: "+modelGuid ||
      lines[2] !== "ModelImporter:" || lines.slice(3).some(line => /^ModelImporter:/u.test(line)) ||
      /:\s*[|>][0-9+-]*(?:\s*#.*)?$/mu.test(text) ||
      /[\u0000-\u0009\u000b-\u001f\u007f]/u.test(text))
    return {state:"metadata_excluded"};
  let begin = -1;
  const end = lines.findIndex((line, index) => index > 2 && /^[^ ]/u.test(line));
  const importerEnd = end < 0 ? lines.length : end;
  for (let i=3;i<importerEnd;i++) {
    if (!/^  externalObjects:/u.test(lines[i])) continue;
    if (begin !== -1) return {state:"metadata_excluded"};
    begin = i;
  }
  const ids = new Set(), refs = [];
  if (begin === -1 || lines[begin] === "  externalObjects: {}") return {state:"metadata_excluded"};
  if (lines[begin] !== "  externalObjects:") return {state:"metadata_excluded"};
  let row = null, partial = false;
  for (let i=begin+1;i<importerEnd;i++) {
    const line = lines[i];
    if (/^  [A-Za-z]/u.test(line) || line === "") break;
    if (line === "  - first:") {
      if (row) partial = true;
      row = {material:false,named:false,seenType:false,invalid:false};
    } else if (row && line.startsWith("      type: ")) {
      if (row.seenType) row.invalid = true;
      row.seenType = true;
      row.material = line === "      type: UnityEngine:Material";
    } else if (row && /^      name: [^|>].*$/u.test(line)) {
      if (row.named) row.invalid = true;
      row.named = true;
    } else if (row && line.startsWith("    second: ")) {
      const m = modelMaterialPointer.exec(line);
      if (row.invalid || !row.seenType || !row.named) partial = true;
      else if (row.material) {
        if (line !== "    second: {fileID: 0}") {
          if (!m || !validId(m[1])) partial = true;
          else refs.push({objectId:null,line:i+1,kind:"modelMaterialRemap",fileId:m[1],guid:m[2].toLowerCase(),type:m[3]});
        }
      }
      row = null;
      if (refs.length > remaining) return {state:"index_budget"};
    } else if (row && !/^      assembly: [^|>].*$/u.test(line)) row.invalid = true;
  }
  return partial||row||!refs.length ? {state:"metadata_excluded"} : {state:"partial",ids,refs};
}

async function verifiedReferenceText(file, store, signal, first) {
  const buffer = Buffer.alloc(file.size);
  const hash = createHash("sha256");
  let offset = 0;
  for (const [i,chunk] of file.chunks.entries()) {
    throwIfDownloadCancelled(signal);
    const bytes = i === 0 ? first : await store.read(chunk.hash,chunk.size);
    bytes.copy(buffer,offset);
    offset += bytes.length;
    hash.update(bytes);
  }
  if (offset !== file.size || hash.digest("hex") !== file.fileHash)
    fail("file_verification_failed","Reference review input did not match its manifest.");
  let text;
  try { text = new TextDecoder("utf-8",{fatal:true}).decode(buffer); }
  catch { return null; }
  return text.replaceAll("\r\n","\n");
}

const tagManagerPath = "ProjectSettings/TagManager.asset";
async function readProjectTagManager(file, store, signal) {
  if (!file || !file.chunks.length || file.size > 64*1024) return null;
  throwIfDownloadCancelled(signal);
  const bytes = await store.read(file.chunks[0].hash,file.chunks[0].size);
  const text = await verifiedReferenceText(file,store,signal,bytes);
  if (!text?.startsWith(prefix+"\n"+tag+"\n--- !u!78 &1\nTagManager:\n")) return null;
  const lines=text.split("\n");
  if (lines.slice(4).some(line=>line.startsWith("---"))) return null;
  return lines;
}

function projectLayers(lines) {
  const at=lines.indexOf("  layers:");
  if (at<0 || lines.lastIndexOf("  layers:")!==at) return null;
  const rows=lines.slice(at+1,at+33);
  if (rows.length!==32 || !rows.every(row=>/^  -(?: [\p{L}\p{N}\p{M} _.-]*)?$/u.test(row)) ||
      /^  -/u.test(lines[at+33]??"")) return null;
  return rows.map(row=>row.slice(3).trim());
}

// Review only canonical plain user-tag names; quoted or otherwise ambiguous
// Settings are not evidence that a tag is absent.
const isPlainUnityTag = value => /^[\p{L}\p{N}_](?:[\p{L}\p{N}\p{M}_. -]{0,126}[\p{L}\p{N}\p{M}_.-])?$/u.test(value);
function projectTags(lines) {
  // Refuse quoted keys, merge aliases and other ambiguous root keys, even
  // when a second tags section appears after the canonical sibling.
  if (lines.slice(5).some(line=>/^  \S/u.test(line) && !/^  (?:[A-Za-z_][A-Za-z_0-9]*:|-(?:\s|$))/u.test(line))) return null;
  const headers=lines.map((line,i)=>line.startsWith("  tags:") ? i : -1).filter(i=>i>=0);
  if (headers.length!==1) return null;
  const at=headers[0];
  if (lines[at]==="  tags: []")
    return /^  [A-Za-z_]/u.test(lines[at+1]??"") ? new Set() : null;
  if (lines[at]!=="  tags:") return null;
  const tags=new Set();
  let i=at+1;
  for (;lines[i]?.startsWith("  - ");i++) {
    const name=lines[i].slice(4);
    if (!isPlainUnityTag(name)||tags.has(name) || tags.size>=1000) return null;
    tags.add(name);
  }
  return tags.size && /^  [A-Za-z_]/u.test(lines[i]??"") ? tags : null;
}

async function scan(file, store, signal, remaining, layerChanges = null, modelGuid = null, attribution = null, removedTags = null, resolveScenePath = null) {
  if (!file.chunks.length) return { state: "outside_format" };
  const modelMeta = isModelMeta(file.path);
  if (modelMeta && file.size > modelMetaMaxBytes) return {state:"file_budget"};
  throwIfDownloadCancelled(signal);
  const first = await store.read(file.chunks[0].hash,file.chunks[0].size);
  const start = first.subarray(0,128).toString("utf8").replace(/^\uFEFF/u,"");
  if (!modelMeta && !start.startsWith(prefix)) return {state:"outside_format"};
  if (file.size > maxBytes) return {state:"file_budget"};
  const normalized = await verifiedReferenceText(file,store,signal,first);
  if (normalized === null) return {state:"unsupported_text"};
  if (modelMeta) return scanModelMaterialRemaps(normalized,remaining,modelGuid);
  if (!normalized.startsWith(prefix+"\n"+tag+"\n") ||
      /[\u0000-\u0009\u000b-\u001f\u007f]/u.test(normalized))
    return {state:"unsupported_text"};
  const ids = new Set(), refs = [];
  let objectId = null, partial = false, gameObject = false, gameObjectRoot = false;
  // EditorBuildSettings uses GUID-only Scene rows, not fileID pointers.
  // Scope this to the canonical class, root and list in the exact settings file.
  const buildSettings = file.path === "ProjectSettings/EditorBuildSettings.asset";
  let buildState = null, enabled = false, scenePath;
  const buildKeys = buildSettings ? new Set() : null;
  let buildDocuments = 0, completedBuildRow = false;
  // Avoid interpreting quoted or block scalar contents as references. The
  // scanner deliberately declines a file with an ambiguous multiline value.
  let startOffset = prefix.length+tag.length+2;
  for (let i=2;startOffset<normalized.length;i++) {
    const newline = normalized.indexOf("\n",startOffset);
    const end = newline<0 ? normalized.length : newline;
    if (end-startOffset > 256*1024) return {state:"file_budget"};
    const line = normalized.slice(startOffset,end);
    startOffset = end+1;
    // YAML trivia does not end a completed BuildSettings row. Ignore it
    // before considering scalar syntax or duplicate row properties.
    if (buildSettings && (!line.trim() || line.trimStart().startsWith("#"))) continue;

    if (/:\s*[|>][0-9+-]*(?:\s*#.*)?$/u.test(line) ||
        /^\s*-\s*[|>][0-9+-]*(?:\s*#.*)?$/u.test(line))
      return {state:"unsupported_text"};
    const quote = /(?:^ *- |: )(["'].*)$/u.exec(line);
    if (quote && !(/^"(?:[^"\\]|\\.)*"$/u.test(quote[1]) || /^'(?:[^']|'')*'$/u.test(quote[1])))
      return {state:"unsupported_text"};
    if (buildSettings) {
      if (line.startsWith("---") && ++buildDocuments !== 1) return {state:"unsupported_text"};
      if (/^\S/u.test(line) && !line.startsWith("---") &&
          (buildState!=="root" || line!=="EditorBuildSettings:")) return {state:"unsupported_text"};
      // Path evidence must not select between competing document/root keys
      // or between repeated row properties. Report that input as unsupported.
      if (/^  \S/u.test(line) && !line.startsWith("  - ")) {
        const key = /^  ([A-Za-z_][A-Za-z_0-9]*):(?: |$)/u.exec(line)?.[1];
        if (!key || buildKeys.has(key)) return {state:"unsupported_text"};
        buildKeys.add(key);
        if (key==="m_Scenes" && line!=="  m_Scenes:" && line!=="  m_Scenes: []")
          return {state:"unsupported_text"};
      }
      if (completedBuildRow && /^    \S/u.test(line)) return {state:"unsupported_text"};
      completedBuildRow = false;
      if (buildState === "path" || buildState === "guid") {
        if (buildState === "path" && line.startsWith("    path: ")) {
          // Compare only literal project paths; never interpret a YAML escape or open a file from the row.
          const value = line.slice("    path: ".length);
          scenePath = /^(Assets|Packages)\//u.test(value) && value.endsWith(".unity") &&
            !value.includes(" #") && !value.includes(": ") && resolveScenePath(value) ? value : undefined;
          buildState = "guid";
        } else {
          const guid = buildState === "guid" && /^    guid: ([0-9a-fA-F]{32})$/u.exec(line);
          if (!guid) partial = true;
          else {
            completedBuildRow = true;
            if (enabled) refs.push({objectId,line:i+1,kind:"enabledBuildScene",scenePath,guid:guid[1].toLowerCase()});
          }
          buildState = "rows";
        }
      }
      if (line.startsWith("---")) buildState = /^--- !u!1045 &[1-9][0-9]*$/u.test(line) ? "root" : null;
      else if (buildState === "root") buildState = line === "EditorBuildSettings:" ? "fields" : null;
      else if (buildState === "fields" && line === "  m_Scenes:") buildState = "rows";
      else if (buildState === "rows" && /^  - enabled: [01]$/u.test(line)) {
        enabled = line.endsWith("1");
        buildState = "path";
      } else if (buildState === "rows" && /^  [a-zA-Z_]/u.test(line)) buildState = "fields";
    }
    if (line.startsWith("---")) {
      const m = header.exec(line);
      if (!m || !validId(m[1]) || ids.has(m[1])) return {state:"unsupported_text"};
      objectId = m[1];
      ids.add(objectId);
      gameObject = !!(layerChanges?.size || removedTags?.size) && /^--- !u!1 /u.test(line) && !line.endsWith(" stripped");
      gameObjectRoot = false;
    } else if (gameObject && line === "GameObject:") {
      gameObjectRoot = true;
    } else if (gameObjectRoot && /^  m_Layer: (?:[0-9]|[12][0-9]|3[01])$/u.test(line)) {
      const layerIndex=Number(line.slice(11));
      const change=layerChanges?.get(layerIndex);
      if (change && (!attribution || attribution.guestLayers.get(BigInt(objectId))===layerIndex))
        refs.push({objectId,line:i+1,kind:"gameObjectLayer",layerIndex,...change});
    } else if (gameObjectRoot && line.startsWith("  m_TagString: ")) {
      const guestTag=line.slice(15);
      if (removedTags?.has(guestTag) && (!attribution || attribution.guestTags.get(BigInt(objectId))===guestTag))
        refs.push({objectId,line:i+1,kind:"gameObjectGuestTag",guestTag});
    } else if (/\bfileID\s*:/u.test(line)) {
      const lineNumber = i+1;
      let m = pointer.exec(line);
      // Unity wraps canonical asset pointers before the type field. Accept
      // only that bounded continuation and reapply the complete pointer shape.
      if (!m && objectId && line.endsWith(",") && startOffset<normalized.length) {
        const followingNewline = normalized.indexOf("\n",startOffset);
        const followingEnd = followingNewline<0 ? normalized.length : followingNewline;
        if (followingEnd-startOffset<=64) {
          const next = normalized.slice(startOffset,followingEnd);
          const indent = /^ +/u.exec(line)?.[0];
          const tail = /^( +)(type: [0-9]{1,3}\})$/u.exec(next);
          if (indent && tail?.[1] === indent+"  ") {
            const wrapped = pointer.exec(line+" "+tail[2]);
            if (wrapped?.[2]) {
              m = wrapped;
              startOffset = followingEnd+1;
              i++;
            }
          }
        }
      }
      if (!m || !objectId || !validId(m[1])) { partial = true; continue; }
      if (m[1] !== "0") refs.push({objectId,line:lineNumber,fileId:m[1],guid:m[2]?.toLowerCase() ?? null,type:m[3] ?? null});
    }
    if (ids.size+refs.length > remaining) return {state:"index_budget"};
  }
  if (buildState === "path" || buildState === "guid") partial = true;
  if (buildSettings && (!buildKeys.has("m_Scenes") || buildDocuments!==1)) return {state:"unsupported_text"};
  if (!ids.size) return {state:"unsupported_text"};
  return {state:partial?"partial":"scanned",ids,refs};
}

export async function reviewRecoveryReferences({files, candidateIdentities, inputSnapshots, store, signal, localFiles, hostFiles, mergedAssignments}) {
  let layerChanges, removedTags, localByPath, hostByPath;
  let tagDefinitionCoverage="not_applicable";
  const localSettings=localFiles?.find(file=>file.path===tagManagerPath);
  const candidateSettings=localFiles && files.find(file=>file.path===tagManagerPath);
  if (hostFiles && localFiles && Boolean(localSettings)!==Boolean(candidateSettings))
    tagDefinitionCoverage="unverified_settings";
  if (hostFiles && candidateSettings && localSettings && candidateSettings.fileHash!==localSettings.fileHash) {
    tagDefinitionCoverage="unverified_settings";
    const guest=await readProjectTagManager(localSettings,store,signal);
    const candidate=guest && await readProjectTagManager(candidateSettings,store,signal);
    if (candidate) {
      const guestLayers=projectLayers(guest), candidateLayers=projectLayers(candidate);
      const guestTags=projectTags(guest), candidateTags=projectTags(candidate);
      if (guestLayers && candidateLayers) {
        layerChanges=new Map();
        for (let i=8;i<32;i++)
          if (guestLayers[i]!==candidateLayers[i])
            layerChanges.set(i,{guestLayer:guestLayers[i],candidateLayer:candidateLayers[i]});
      }
      if (guestTags && candidateTags) {
        tagDefinitionCoverage="canonical_settings_compared";
        removedTags=new Set([...guestTags].filter(name=>!candidateTags.has(name)));
      }
      if (layerChanges?.size || removedTags?.size) {
        localByPath=new Map(localFiles.map(file=>[file.path,file.fileHash]));
        hostByPath=new Map(hostFiles.map(file=>[file.path,file.fileHash]));
      }
    }
  }
  const paths = new Set(files.map(file => file.path));
  // Use the same folding as the Windows-compatible manifest, but only match
  // uniquely indexed Scene payloads, never a path read from BuildSettings.
  const foldedScenes = new Map();
  if (paths.has("ProjectSettings/EditorBuildSettings.asset")) {
    for (const path of paths) {
      if (!/^(Assets|Packages)\/.+\.unity$/u.test(path)) continue;
      const key = path.toLowerCase();
      foldedScenes.set(key,foldedScenes.has(key) ? null : path);
    }
  }
  const resolveScenePath = path => paths.has(path) ? path : foldedScenes.get(path.toLowerCase());
  const guidPaths = new Map(), historical = new Map();
  for (const [meta,guid] of candidateIdentities) {
    if (!guidPaths.has(guid)) guidPaths.set(guid,[]);
    guidPaths.get(guid).push(meta.slice(0,-5));
  }
  for (const snapshot of Object.values(inputSnapshots))
    for (const [meta,guid] of snapshot.identities) {
      if (!historical.has(guid)) historical.set(guid,new Set());
      historical.get(guid).add(meta.slice(0,-5));
    }
  const scans = new Map(), coverage = {
    scanned:0,partial:0,outside_format:0,unsupported_text:0,file_budget:0,index_budget:0,metadata_excluded:0,
  };
  const coverageSamples = [];
  let entries = 0, modelMetaReviewedBytes = 0;
  for (const file of files) {
    throwIfDownloadCancelled(signal);
    if (!/^(Assets|Packages|ProjectSettings)\//u.test(file.path)) continue;
    const modelMeta=isModelMeta(file.path);
    const modelGuid=modelMeta ? candidateIdentities.get(file.path) : null;
    if (/\.meta$/iu.test(file.path) && (!modelMeta || !modelGuid || !file.chunks.length)) {
      coverage.metadata_excluded++; continue;
    }
    // Exact Guest copies retain their whole-file review. In synthesized
    // files review only the Guest assignments proved in the merge.
    const guestSelected=localByPath && /\.(?:unity|prefab)$/iu.test(file.path) &&
      localByPath.get(file.path)===file.fileHash && hostByPath.get(file.path)!==file.fileHash;
    const attribution=!guestSelected && localByPath && mergedAssignments?.get(file);
    let result;
    if (attribution === null) {
      // Provenance exceeded the review budget; never report a clean scan.
      result={state:"index_budget"};
    } else if (modelMeta && (file.size>modelMetaMaxBytes || modelMetaReviewedBytes+file.size>modelMetaReviewMaxBytes)) {
      result={state:"file_budget"};
    } else {
      if (modelMeta) modelMetaReviewedBytes += file.size;
      result=await scan(file,store,signal,REFERENCE_REVIEW_MAX_ENTRIES-entries,
        (guestSelected || attribution) ? layerChanges : null,modelGuid,attribution,
        (guestSelected || attribution) ? removedTags : null,resolveScenePath);
    }
    coverage[result.state]++;
    if (result.ids) {
      entries += result.ids.size+result.refs.length;
      scans.set(file.path,result);
    }
    if (!["scanned","outside_format","metadata_excluded"].includes(result.state) && coverageSamples.length < sampleLimit)
      coverageSamples.push({path:file.path,state:result.state});
  }
  const counts = { localAnchorPresent:0, externalAnchorPresent:0, buildSceneGuidPresent:0, buildScenePathReused:0, knownGuidNotIndexed:0,
    unknownGuid:0, duplicateGuid:0, targetPayloadUnverified:0, targetFileIdUnverified:0,
    localAnchorAbsent:0, externalAnchorAbsent:0, builtinOrNonAsset:0, gameObjectLayerChanged:0, gameObjectGuestTagMissing:0 };
  const issueSamples = [], unverifiedSamples = [];
  const issueStatuses = new Set(["buildScenePathReused","knownGuidNotIndexed","duplicateGuid","localAnchorAbsent","externalAnchorAbsent","gameObjectLayerChanged","gameObjectGuestTagMissing"]);
  for (const [source,result] of scans) {
    throwIfDownloadCancelled(signal);
    for (const ref of result.refs) {
      let status, target, caseInsensitiveOccupant;
      if (ref.kind === "gameObjectLayer") status = "gameObjectLayerChanged";
      else if (ref.kind === "gameObjectGuestTag") status = "gameObjectGuestTagMissing";
      else if (ref.guid === null) {
        status = result.ids.has(ref.fileId) ? "localAnchorPresent" : "localAnchorAbsent";
      } else if (nativeGuids.has(ref.guid) || /^0{32}$/u.test(ref.guid) || ref.type === "0") {
        status = "builtinOrNonAsset";
      } else {
        const targets = guidPaths.get(ref.guid);
        if (!targets) status = historical.has(ref.guid) ? "knownGuidNotIndexed" : "unknownGuid";
        else if (targets.length !== 1) status = "duplicateGuid";
        else {
          target = targets[0];
          if (!paths.has(target)) status = "targetPayloadUnverified";
          else if (ref.kind === "enabledBuildScene") {
            // Moving a Scene is fine. Flag only two distinct, indexed Scene payloads.
            const occupantPath = ref.scenePath && resolveScenePath(ref.scenePath);
            const occupant = occupantPath && candidateIdentities.get(occupantPath+".meta");
            if (!target.endsWith(".unity")) status = "targetPayloadUnverified";
            else if (occupant && occupant !== ref.guid) {
              status = "buildScenePathReused";
              if (occupantPath !== ref.scenePath) caseInsensitiveOccupant = occupantPath;
            } else status = "buildSceneGuidPresent";
          } else if (!scans.has(target)) status = "targetFileIdUnverified";
          else if (scans.get(target).ids.has(ref.fileId)) status = "externalAnchorPresent";
          // Imported artifact IDs (including Prefab main asset IDs) may
          // not be serialized source anchors. Only type 2 directly reads
          // the source asset; don't label an imported ID as missing.
          else status = ref.type === "2" ? "externalAnchorAbsent" : "targetFileIdUnverified";
        }
      }
      counts[status]++;
      if (!["localAnchorPresent","externalAnchorPresent","buildSceneGuidPresent","builtinOrNonAsset"].includes(status)) {
        const samples = issueStatuses.has(status) ? issueSamples : unverifiedSamples;
        if (samples.length < sampleLimit) samples.push({source,...ref,status,...(target?{target}:{}),
          ...(caseInsensitiveOccupant?{caseInsensitiveOccupant}:{}),
          ...(status==="knownGuidNotIndexed"?{priorPaths:[...historical.get(ref.guid)].slice(0,5)}:{})});
      }
    }
  }
  const potentialIssues = counts.buildScenePathReused+counts.knownGuidNotIndexed+counts.duplicateGuid+counts.localAnchorAbsent+counts.externalAnchorAbsent+counts.gameObjectLayerChanged+counts.gameObjectGuestTagMissing;
  const unverified = counts.unknownGuid+counts.targetPayloadUnverified+counts.targetFileIdUnverified+counts.builtinOrNonAsset;
  return {state:"offline_text_review",coverage,counts,potentialIssues,unverified,tagDefinitionCoverage,
    issueSamples,unverifiedSamples,
    omittedIssueSamples:potentialIssues-issueSamples.length,
    omittedUnverifiedSamples:unverified-counts.builtinOrNonAsset-unverifiedSamples.length,
    coverageSamples,omittedCoverageSamples:coverage.partial+coverage.unsupported_text+coverage.file_budget+coverage.index_budget-coverageSamples.length,
    requiresUnityReview:true};
}
