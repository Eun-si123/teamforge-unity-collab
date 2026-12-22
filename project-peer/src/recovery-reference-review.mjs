// Offline evidence over captured candidate bytes, never an AssetDatabase
// substitute. Imported subassets, packages and binary serialization require Unity.
import { reviewAssemblyCycles } from "./recovery-assembly-cycles.mjs";
import { createHash } from "node:crypto";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";

const header = /^--- !u![0-9]+ &(-?[1-9][0-9]{0,18})(?: stripped)?$/u;
const pointer = /^ +(?:- (?:[A-Za-z_][A-Za-z0-9_]*: )?|[A-Za-z_][A-Za-z0-9_]*: )\{fileID: (0|-?[1-9][0-9]{0,18})(?:, guid: ([0-9a-fA-F]{32}), type: ([0-9]+))?\}$/u;
// Package settings can be keyed by qualified names, not serialized C# fields.
// Only admit direct plain keys of EditorBuildSettings.m_configObjects.
const configObjectKey = /^    (?=[^:]{1,255}: )([A-Za-z_][A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+)+): (?=\{fileID: )/u;
const prefix = "%YAML 1.1";
const tag = "%TAG !u! tag:unity3d.com,2011:";
const maxBytes = 32 * 1024 * 1024;
const maxEntries = 500_000;
const sampleLimit = 200;
const minId = -9223372036854775808n, maxId = 9223372036854775807n;
const validId = id => BigInt(id) >= minId && BigInt(id) <= maxId;
const nativeGuids = new Set(["0000000000000000e000000000000000","0000000000000000f000000000000000"]);

// ModelImporter metadata has no Unity document header. Inspect only the
// canonical material-remap rows, not arbitrary .meta text or imported IDs.
// Preserve legacy FBX review and identify other model formats only from the
// exact verified candidate sidecar bytes, not its extension or an older revision.
const isModelMeta = (file, identitiesByHash) => /\.fbx\.meta$/iu.test(file.path) ||
  (file.path.endsWith(".meta") && identitiesByHash?.get(file.fileHash)?.modelImporter === true);
const modelMetaMaxBytes = 256 * 1024;
const modelMaterialPointer = /^    second: \{fileID: (-?[1-9][0-9]{0,18}), guid: ([0-9a-fA-F]{32}), type: ([23])\}$/u;

function scanModelMaterialRemaps(text, remaining) {
  const lines = text.split("\n");
  if (lines[0] !== "fileFormatVersion: 2" || !/^guid: [0-9a-fA-F]{32}$/u.test(lines[1] ?? "") ||
      lines[2] !== "ModelImporter:" || lines.slice(3).some(line => /^ModelImporter:/u.test(line)) ||
      /[\u0000-\u0009\u000b-\u001f\u007f]/u.test(text))
    return {state:"unsupported_text"};
  let begin = -1;
  const end = lines.findIndex((line, index) => index > 2 && /^[^ ]/u.test(line));
  const importerEnd = end < 0 ? lines.length : end;
  for (let i=3;i<importerEnd;i++) {
    if (!/^  externalObjects:/u.test(lines[i])) continue;
    if (begin !== -1) return {state:"unsupported_text"};
    begin = i;
  }
  const ids = new Set(), refs = [];
  if (begin === -1 || lines[begin] === "  externalObjects: {}") return {state:"scanned",ids,refs};
  if (lines[begin] !== "  externalObjects:") return {state:"unsupported_text"};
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
  return {state:partial||row?"partial":"scanned",ids,refs};
}

// Parse only Unity's top-level assembly dependency list. Unity also emits
// GUID-looking strings in other properties; they are not dependencies. A
// lexical pass over valid bounded JSON retains line numbers and detects
// duplicate top-level keys (which JSON.parse alone would silently collapse).
function scanAssemblyDefinition(text, remaining) {
  let assembly;
  try { assembly = JSON.parse(text); } catch { return {state:"unsupported_text"}; }
  if (!assembly || Array.isArray(assembly) || typeof assembly.name !== "string" ||
      !assembly.name.trim() || (Object.hasOwn(assembly,"references") &&
      (!Array.isArray(assembly.references) || !assembly.references.every(x=>typeof x==="string"))))
    return {state:"unsupported_text"};
  const keys=new Set(), refs=[], colon=/[ \t\r\n]*:/uy;
  let depth=0, line=1, key=null, inRefs=false, partial=false;
  const tokens=/"(?:[^"\\]|\\.)*"|[{}\[\]\n]/gu;
  for (const {0:value,index} of text.matchAll(tokens)) {
    if (value==="\n") { line++; continue; }
    if (value==="{" || value==="[") {
      if (depth===1) inRefs=key==="references" && value==="[";
      depth++; continue;
    }
    if (value==="}" || value==="]") {
      depth--; if (depth===1) inRefs=false; continue;
    }
    colon.lastIndex=index+value.length;
    if (depth===1 && colon.test(text)) {
      key=JSON.parse(value);
      if (keys.has(key)) return {state:"unsupported_text"};
      keys.add(key);
    } else if (depth===2 && inRefs) {
      const m=/^GUID:([0-9a-fA-F]{32})$/u.exec(JSON.parse(value));
      if (!m) { partial=true; continue; }
      refs.push({objectId:null,line,kind:"assemblyDefinitionReference",guid:m[1].toLowerCase()});
      if (refs.length>remaining) return {state:"index_budget"};
    }
  }
  // Name is independent of the file name and GUID. Keep only bounded,
  // unambiguous display text; malformed/duplicate top-level keys already
  // returned above. An unsupported dependency doesn't invalidate the name.
  const name=assembly.name;
  const assemblyName=name.length<=255 && name.trim()===name && !/[\p{Cc}\p{Cf}\u2028\u2029]/u.test(name) ? name : null;
  return {state:partial?"partial":"scanned",hasSerializedAnchors:false,ids:new Set(),refs,assemblyName};
}

// A serialized Unity PPtr may wrap after either comma in the flow map.
// Accept only one immediately following, more-indented continuation, and
// apply exactly the single-line grammar to the reconstructed mapping. Keep
// the physical source row and leave unrelated YAML syntax unverified.
function matchPointer(line, text, next) {
  const whole = pointer.exec(line);
  if (whole || !line.endsWith(",") || next >= text.length) return whole;
  const newline = text.indexOf("\n",next);
  const end = newline < 0 ? text.length : newline;
  if (end-next > 256*1024) return null;
  const continuation = text.slice(next,end);
  const indent = continuation.search(/[^ ]/u);
  if (indent <= line.search(/[^ ]/u)) return null;
  return pointer.exec(line+" "+continuation.slice(indent));
}

async function scan(file, store, signal, remaining, modelMeta) {
  if (!file.chunks.length) return { state: "outside_format" };
  const asmref = /\.asmref$/iu.test(file.path);
  const asmdef = /\.asmdef$/iu.test(file.path);
  if ((modelMeta || asmref || asmdef) && file.size > modelMetaMaxBytes) return {state:"file_budget"};
  throwIfDownloadCancelled(signal);
  const first = await store.read(file.chunks[0].hash,file.chunks[0].size);
  const start = first.subarray(0,128).toString("utf8").replace(/^\uFEFF/u,"");
  if (!modelMeta && !asmref && !asmdef && !start.startsWith(prefix)) return {state:"outside_format"};
  if (file.size > maxBytes) return {state:"file_budget"};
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
  catch { return {state:"unsupported_text"}; }
  const normalized = text.replaceAll("\r\n","\n");
  // Unity's GUID-mode Assembly Definition Reference is a single-field JSON
  // asset. Do not infer assembly names or accept duplicate/unknown fields.
  if (asmdef) return scanAssemblyDefinition(normalized,remaining);
  if (asmref) {
    const m = /^[\t \n\r]*\{[\t \n\r]*"reference"[\t \n\r]*:[\t \n\r]*"GUID:([a-fA-F0-9]{32})"[\t \n\r]*\}[\t \n\r]*$/u.exec(normalized);
    if (!m) return {state:"unsupported_text"};
    if (remaining < 1) return {state:"index_budget"};
    const line = normalized.slice(0,normalized.indexOf('"GUID:')).split("\n").length;
    return {state:"scanned",hasSerializedAnchors:false,ids:new Set(),refs:[{objectId:null,line,
      kind:"assemblyDefinitionReference",guid:m[1].toLowerCase()}]};
  }
  if (modelMeta) return scanModelMaterialRemaps(normalized,remaining);
  if (!normalized.startsWith(prefix+"\n"+tag+"\n") ||
      /[\u0000-\u0009\u000b-\u001f\u007f]/u.test(normalized))
    return {state:"unsupported_text"};
  const ids = new Set(), refs = [];
  let objectId = null, partial = false;
  // EditorBuildSettings uses GUID-only Scene rows, not fileID pointers.
  // Scope this to the canonical class, root and list in the exact settings file.
  const buildSettings = file.path === "ProjectSettings/EditorBuildSettings.asset";
  let buildState = null, enabled = false, declaredPath = null;
  // Avoid interpreting quoted or block scalar contents as references. The
  // scanner deliberately declines a file with an ambiguous multiline value.
  let startOffset = prefix.length+tag.length+2;
  for (let i=2;startOffset<normalized.length;i++) {
    const newline = normalized.indexOf("\n",startOffset);
    const end = newline<0 ? normalized.length : newline;
    if (end-startOffset > 256*1024) return {state:"file_budget"};
    const line = normalized.slice(startOffset,end);
    startOffset = end+1;
    if (/:\s*[|>][0-9+-]*(?:\s*#.*)?$/u.test(line) ||
        /^\s*-\s*[|>][0-9+-]*(?:\s*#.*)?$/u.test(line))
      return {state:"unsupported_text"};
    const quote = /(?:^ *- |: )(["'].*)$/u.exec(line);
    if (quote && !(/^"(?:[^"\\]|\\.)*"$/u.test(quote[1]) || /^'(?:[^']|'')*'$/u.test(quote[1])))
      return {state:"unsupported_text"};
    if (buildSettings) {
      if (buildState === "config" && /^ {0,2}[^ #]/u.test(line)) buildState = "fields";
      if (buildState === "path" || buildState === "guid") {
        if (buildState === "path" && line.startsWith("    path: ")) {
          // Compare only an unambiguous plain relative Scene path. Quoted or
          // escaped YAML still receives its ordinary GUID check, not a guessed path.
          const value=line.slice("    path: ".length);
          declaredPath=/^(?:Assets|Packages)\/[^\r\n]*\.unity$/u.test(value) &&
            !/(?:^|[ \t])#|:[ \t]|\\/u.test(value) ? value : null;
          buildState = "guid";
        }
        else {
          const guid = buildState === "guid" && /^    guid: ([0-9a-fA-F]{32})$/u.exec(line);
          if (!guid) partial = true;
          else if (enabled) refs.push({objectId,line:i+1,kind:"enabledBuildScene",guid:guid[1].toLowerCase(),...(declaredPath?{declaredPath}:{})});
          buildState = "rows";
        }
      }
      if (line.startsWith("---")) buildState = /^--- !u!1045 &[1-9][0-9]*$/u.test(line) ? "root" : null;
      else if (buildState === "root") buildState = line === "EditorBuildSettings:" ? "fields" : null;
      else if ((buildState === "fields" || buildState === "rows") && line === "  m_configObjects:") buildState = "config";
      else if (buildState === "fields" && line === "  m_Scenes:") buildState = "rows";
      else if (buildState === "rows" && /^  - enabled: [01]$/u.test(line)) {
        enabled = line.endsWith("1"); declaredPath = null;
        buildState = "path";
      } else if (buildState === "rows" && /^  [a-zA-Z_]/u.test(line)) buildState = "fields";
    }
    if (line.startsWith("---")) {
      const m = header.exec(line);
      if (!m || !validId(m[1]) || ids.has(m[1])) return {state:"unsupported_text"};
      objectId = m[1];
      ids.add(objectId);
    } else if (/\bfileID\s*:/u.test(line)) {
      const key = buildState === "config" ? configObjectKey.exec(line) : null;
      const m = matchPointer(key ? "    setting: "+line.slice(key[0].length) : line,normalized,startOffset);
      if (!m || !objectId || !validId(m[1])) { partial = true; continue; }
      if (m[1] !== "0") refs.push({objectId,line:i+1,fileId:m[1],guid:m[2]?.toLowerCase() ?? null,type:m[3] ?? null,
        ...(key?{kind:"buildConfigObject",configKey:key[1]}:{})});
    }
    if (ids.size+refs.length > remaining) return {state:"index_budget"};
  }
  if (buildState === "path" || buildState === "guid") partial = true;
  if (!ids.size) return {state:"unsupported_text"};
  return {state:partial?"partial":"scanned",ids,refs};
}

const projectAssemblyPath = p => p.startsWith("Assets/") && !/^Assets\/StreamingAssets\//iu.test(p) &&
  !p.split("/").some(part=>part.startsWith(".") || part.endsWith("~") || part.toLowerCase()==="cvs");

export async function reviewRecoveryReferences({files, candidateIdentities, inputSnapshots, identitiesByHash, store, signal}) {
  const paths = new Set(files.map(file => file.path));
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
  let entries = 0;
  for (const file of files) {
    throwIfDownloadCancelled(signal);
    if (!/^(Assets|Packages|ProjectSettings)\//u.test(file.path)) continue;
    const modelMeta = isModelMeta(file,identitiesByHash);
    if (/\.meta$/iu.test(file.path) && !modelMeta) {coverage.metadata_excluded++; continue;}
    const result = await scan(file,store,signal,maxEntries-entries,modelMeta);
    coverage[result.state]++;
    if (result.ids) {
      entries += result.ids.size+result.refs.length;
      scans.set(file.path,result);
    }
    if (!["scanned","outside_format"].includes(result.state) && coverageSamples.length < sampleLimit)
      coverageSamples.push({path:file.path,state:result.state});
  }
  // Report only exact, project-local candidate declarations. Do not try to
  // resolve package activation, platform/define constraints or compiler output.
  const byName=new Map();
  for (const [filePath,result] of scans) {
    if (!result.assemblyName || !projectAssemblyPath(filePath)) continue;
    const name=result.assemblyName;
    const group=byName.get(name) ?? {name,definitionCount:0,paths:[]};
    group.definitionCount++;
    if (group.paths.length<5) group.paths.push(filePath);
    byName.set(name,group);
  }
  let duplicateNames=0;
  const nameSamples=[];
  for (const group of byName.values()) {
    if(group.definitionCount<2) continue;
    duplicateNames++;
    if(nameSamples.length<sampleLimit) nameSamples.push(group);
  }
  const counts = { localAnchorPresent:0, externalAnchorPresent:0, buildSceneGuidPresent:0, assemblyGuidPresent:0, knownGuidNotIndexed:0,
    unknownGuid:0, duplicateGuid:0, targetPayloadUnverified:0, targetFileIdUnverified:0,
    localAnchorAbsent:0, externalAnchorAbsent:0, builtinOrNonAsset:0 };
  const issueSamples = [], unverifiedSamples = [], buildScenePathSamples = [];
  let buildScenePathMismatch = 0;
  const issueStatuses = new Set(["knownGuidNotIndexed","duplicateGuid","localAnchorAbsent","externalAnchorAbsent"]);
  for (const [source,result] of scans) {
    throwIfDownloadCancelled(signal);
    for (const ref of result.refs) {
      let status, target;
      if (ref.guid === null) {
        status = result.ids.has(ref.fileId) ? "localAnchorPresent" : "localAnchorAbsent";
      } else if (ref.kind !== "assemblyDefinitionReference" && (nativeGuids.has(ref.guid) || /^0{32}$/u.test(ref.guid) || ref.type === "0")) {
        status = "builtinOrNonAsset";
      } else {
        const targets = guidPaths.get(ref.guid);
        if (!targets) status = historical.has(ref.guid) ? "knownGuidNotIndexed" : "unknownGuid";
        else if (targets.length !== 1) status = "duplicateGuid";
        else {
          target = targets[0];
          if (!paths.has(target)) status = "targetPayloadUnverified";
          else if (ref.kind === "assemblyDefinitionReference") status = /\.asmdef$/iu.test(target) ? "assemblyGuidPresent" : "targetPayloadUnverified";
          else if (ref.kind === "enabledBuildScene") {
            status = target.endsWith(".unity") ? "buildSceneGuidPresent" : "targetPayloadUnverified";
            // The GUID still resolves: a serialized path can be stale after
            // an asset move. Report it separately as an advisory, not a
            // missing-reference issue or a claim that Unity cannot build.
            if(status==="buildSceneGuidPresent" && ref.declaredPath && target!==ref.declaredPath){
              buildScenePathMismatch++;
              if(buildScenePathSamples.length<sampleLimit){
                const oldMeta=ref.declaredPath+".meta";
                const occupant=candidateIdentities.get(oldMeta);
                const occupiedByDifferentGuid=paths.has(ref.declaredPath) && paths.has(oldMeta) &&
                  /^[0-9a-f]{32}$/u.test(occupant??"") && !/^0{32}$/u.test(occupant) &&
                  occupant!==ref.guid && guidPaths.get(occupant)?.length===1;
                buildScenePathSamples.push({source,...ref,status:"buildScenePathMismatch",target,
                  ...(occupiedByDifferentGuid?{declaredPathOccupiedByDifferentGuid:true}:{})});
              }
            }
          }
          else if (!scans.has(target) || scans.get(target).hasSerializedAnchors === false) status = "targetFileIdUnverified";
          else if (scans.get(target).ids.has(ref.fileId)) status = "externalAnchorPresent";
          // Imported artifact IDs (including Prefab main asset IDs) may
          // not be serialized source anchors. Only type 2 directly reads
          // the source asset; don't label an imported ID as missing.
          else status = ref.type === "2" ? "externalAnchorAbsent" : "targetFileIdUnverified";
        }
      }
      counts[status]++;
      if (!["localAnchorPresent","externalAnchorPresent","buildSceneGuidPresent","assemblyGuidPresent","builtinOrNonAsset"].includes(status)) {
        const samples = issueStatuses.has(status) ? issueSamples : unverifiedSamples;
        if (samples.length < sampleLimit) samples.push({source,...ref,status,...(target?{target}:{}),
          ...(status==="knownGuidNotIndexed"?{priorPaths:[...historical.get(ref.guid)].slice(0,5)}:{})});
      }
    }
  }
  const potentialIssues = counts.knownGuidNotIndexed+counts.duplicateGuid+counts.localAnchorAbsent+counts.externalAnchorAbsent;
  const unverified = counts.unknownGuid+counts.targetPayloadUnverified+counts.targetFileIdUnverified+counts.builtinOrNonAsset;
  return {state:"offline_text_review",coverage,counts,potentialIssues,unverified,
    issueSamples,unverifiedSamples,
    assemblyCycleReview:reviewAssemblyCycles(scans,candidateIdentities,guidPaths,projectAssemblyPath,sampleLimit),
    assemblyNameReview:{duplicateNames,samples:nameSamples,omittedSamples:duplicateNames-nameSamples.length},
    buildScenePathReview:{mismatchCount:buildScenePathMismatch,samples:buildScenePathSamples,
      omittedSamples:buildScenePathMismatch-buildScenePathSamples.length},
    omittedIssueSamples:potentialIssues-issueSamples.length,
    omittedUnverifiedSamples:unverified-counts.builtinOrNonAsset-unverifiedSamples.length,
    coverageSamples,omittedCoverageSamples:coverage.partial+coverage.unsupported_text+coverage.file_budget+coverage.index_budget-coverageSamples.length,
    requiresUnityReview:true};
}
