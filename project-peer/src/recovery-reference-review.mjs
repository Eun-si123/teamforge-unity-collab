// Offline evidence over captured candidate bytes, never an AssetDatabase
// substitute. Imported subassets, packages and binary serialization require Unity.
import { createHash } from "node:crypto";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";

const header = /^--- !u![0-9]+ &(-?[1-9][0-9]{0,18})(?: stripped)?$/u;
const pointer = /^ +(?:- (?:[A-Za-z_][A-Za-z0-9_]*: )?|[A-Za-z_][A-Za-z0-9_]*: )\{fileID: (0|-?[1-9][0-9]{0,18})(?:, guid: ([0-9a-fA-F]{32}), type: ([0-9]+))?\}$/u;
const prefix = "%YAML 1.1";
const tag = "%TAG !u! tag:unity3d.com,2011:";
const maxBytes = 32 * 1024 * 1024;
const maxEntries = 500_000;
const sampleLimit = 200;
const minId = -9223372036854775808n, maxId = 9223372036854775807n;
const validId = id => BigInt(id) >= minId && BigInt(id) <= maxId;
const nativeGuids = new Set(["0000000000000000e000000000000000","0000000000000000f000000000000000"]);

async function readVerifiedContent(file, store, signal, first) {
  const buffer = Buffer.alloc(file.size);
  const hash = createHash("sha256");
  let offset = 0;
  for (const [i,chunk] of file.chunks.entries()) {
    throwIfDownloadCancelled(signal);
    const bytes = i === 0 && first ? first : await store.read(chunk.hash,chunk.size);
    bytes.copy(buffer,offset);
    offset += bytes.length;
    hash.update(bytes);
  }
  if (offset !== file.size || hash.digest("hex") !== file.fileHash)
    fail("file_verification_failed","Reference review input did not match its manifest.");
  return buffer;
}

async function scan(file, store, signal, remaining) {
  if (!file.chunks.length) return { state: "outside_format" };
  throwIfDownloadCancelled(signal);
  const first = await store.read(file.chunks[0].hash,file.chunks[0].size);
  const start = first.subarray(0,128).toString("utf8").replace(/^\uFEFF/u,"");
  if (!start.startsWith(prefix)) return {state:"outside_format"};
  if (file.size > maxBytes) return {state:"file_budget"};
  const buffer = await readVerifiedContent(file,store,signal,first);
  let text;
  try { text = new TextDecoder("utf-8",{fatal:true}).decode(buffer); }
  catch { return {state:"unsupported_text"}; }
  const normalized = text.replaceAll("\r\n","\n");
  if (!normalized.startsWith(prefix+"\n"+tag+"\n") ||
      /[\u0000-\u0009\u000b-\u001f\u007f]/u.test(normalized))
    return {state:"unsupported_text"};
  const ids = new Set(), refs = [];
  let objectId = null, partial = false;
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
    if (line.startsWith("---")) {
      const m = header.exec(line);
      if (!m || !validId(m[1]) || ids.has(m[1])) return {state:"unsupported_text"};
      objectId = m[1];
      ids.add(objectId);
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
  if (!ids.size) return {state:"unsupported_text"};
  return {state:partial?"partial":"scanned",ids,refs};
}

// This is one advisory-only subset of .meta, not a general importer parser.
const maxModelMetaBytes = 128 * 1024;
const maxModelMetaReviewBytes = 8 * 1024 * 1024;
async function scanModelMaterialRemaps(file, expectedGuid, store, signal, remaining) {
  const bytes = await readVerifiedContent(file,store,signal);
  let text;
  try { text = new TextDecoder("utf-8",{fatal:true}).decode(bytes).replaceAll("\r\n","\n"); }
  catch { return null; }
  if (/[\u0000-\u0009\u000b-\u001f\u007f]/u.test(text) ||
      /:\s*[|>][0-9+-]*(?:\s*#.*)?$/mu.test(text)) return null;
  const lines = text.split("\n");
  if (lines[0] !== "fileFormatVersion: 2" ||
      lines[1]?.toLowerCase() !== "guid: "+expectedGuid || lines[2] !== "ModelImporter:") return null;
  const start = lines.indexOf("  externalObjects:",3);
  if (start < 0 || lines.lastIndexOf("  externalObjects:") !== start ||
      lines.slice(3,start).some(line=>line && !line.startsWith(" "))) return null;
  const refs = [];
  for (let i=start+1;i<lines.length && lines[i].startsWith("  - ");i+=5) {
    throwIfDownloadCancelled(signal);
    if (lines[i] !== "  - first:" || lines[i+1] !== "      type: UnityEngine:Material" ||
        !/^      assembly: UnityEngine(?:\.CoreModule)?$/u.test(lines[i+2] ?? "") ||
        !/^      name: [^"'|>#:][^|>#:]*$/u.test(lines[i+3] ?? "")) return null;
    const match = pointer.exec(lines[i+4] ?? "");
    if (!lines[i+4]?.startsWith("    second: ") || !match?.[2] || match[3] !== "2" ||
        match[1] === "0" || !validId(match[1])) return null;
    refs.push({objectId:null,line:i+5,fileId:match[1],guid:match[2].toLowerCase(),type:match[3]});
    if (refs.length>remaining) return {state:"index_budget"};
    // A canonical Material entry ends at the next entry or importer field.
    const next = lines[i+5];
    if (next && !/^  (?:- first:$|[A-Za-z_][A-Za-z0-9_]*:)/u.test(next)) return null;
  }
  return refs.length ? {state:"partial",ids:new Set(),refs} : null;
}

export async function reviewRecoveryReferences({files, candidateIdentities, inputSnapshots, store, signal}) {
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
  let entries = 0, modelMetaReviewedBytes = 0;
  for (const file of files) {
    throwIfDownloadCancelled(signal);
    if (!/^(Assets|Packages|ProjectSettings)\//u.test(file.path)) continue;
    let result;
    if (file.path.endsWith(".meta")) {
      const guid = candidateIdentities.get(file.path);
      if (!guid || !/^Assets\/.+\.fbx\.meta$/iu.test(file.path) || !file.chunks.length) {
        coverage.metadata_excluded++; continue;
      }
      if (file.size > maxModelMetaBytes || modelMetaReviewedBytes+file.size > maxModelMetaReviewBytes) {
        result = {state:"file_budget"};
      } else {
        modelMetaReviewedBytes += file.size;
        result = await scanModelMaterialRemaps(file,guid,store,signal,maxEntries-entries);
        if (!result) {coverage.metadata_excluded++; continue;}
      }
    } else {
      result = await scan(file,store,signal,maxEntries-entries);
    }
    coverage[result.state]++;
    if (result.ids) {
      entries += result.ids.size+result.refs.length;
      scans.set(file.path,result);
    }
    if (!["scanned","outside_format"].includes(result.state) && coverageSamples.length < sampleLimit)
      coverageSamples.push({path:file.path,state:result.state});
  }
  const counts = { localAnchorPresent:0, externalAnchorPresent:0, knownGuidNotIndexed:0,
    unknownGuid:0, duplicateGuid:0, targetPayloadUnverified:0, targetFileIdUnverified:0,
    localAnchorAbsent:0, externalAnchorAbsent:0, builtinOrNonAsset:0 };
  const issueSamples = [], unverifiedSamples = [];
  const issueStatuses = new Set(["knownGuidNotIndexed","duplicateGuid","localAnchorAbsent","externalAnchorAbsent"]);
  for (const [source,result] of scans) {
    throwIfDownloadCancelled(signal);
    for (const ref of result.refs) {
      let status, target;
      if (ref.guid === null) {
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
          else if (!scans.has(target)) status = "targetFileIdUnverified";
          else if (scans.get(target).ids.has(ref.fileId)) status = "externalAnchorPresent";
          // Imported artifact IDs (including Prefab main asset IDs) may
          // not be serialized source anchors. Only type 2 directly reads
          // the source asset; don't label an imported ID as missing.
          else status = ref.type === "2" ? "externalAnchorAbsent" : "targetFileIdUnverified";
        }
      }
      counts[status]++;
      if (!["localAnchorPresent","externalAnchorPresent","builtinOrNonAsset"].includes(status)) {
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
    omittedIssueSamples:potentialIssues-issueSamples.length,
    omittedUnverifiedSamples:unverified-counts.builtinOrNonAsset-unverifiedSamples.length,
    coverageSamples,omittedCoverageSamples:coverage.partial+coverage.unsupported_text+coverage.file_budget+coverage.index_budget-coverageSamples.length,
    requiresUnityReview:true};
}
