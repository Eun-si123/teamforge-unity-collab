import { mergePrefabOverrides } from "./recovery-prefab-overrides.mjs";
// Source-preserving three-way merge for canonical Unity serialized text.
// No YAML reserialization (large fileIDs and unknown properties stay exact).
// This is a recovery candidate, not UnityYAMLMerge or an import validator.
const header = /^--- !u!([0-9]+) &(-?[1-9][0-9]*)( stripped)?$/u;
const property = /^  ([A-Za-z_][A-Za-z0-9_]*):(?: |$)/u;
const structural = /^(?:serializedVersion|m_(?:Script|CorrespondingSourceObject|PrefabInstance|PrefabAsset|GameObject|Father|Children|Component|Roots|RootOrder|TransformParent|Modification|SourcePrefab))$/u;
const number = "-?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[eE][+-]?[0-9]+)?";
const flowNumber = new RegExp("^([A-Za-z_][A-Za-z0-9_]*): (" + number + ")$","u");

export const UNITY_TEXT_MERGE_BYTES = 32 * 1024 * 1024;
// Byte size alone does not bound allocations for millions of short lines
// or document objects. Exceeding these limits retains the original conflict.
export const UNITY_TEXT_MERGE_LINES = 1_000_000;
export const UNITY_TEXT_MERGE_DOCUMENTS = 100_000;
export const UNITY_TEXT_MERGE_LINE_LENGTH = 256 * 1024;
const parseBudget = Symbol("parse_budget");

function withinTextBudget(text,offset) {
  // Check line and document counts before allocating per-line strings.
  // This also bounds the largest regex inputs used later.
  let count = 2, documents = 0;
  for (let start = offset; start < text.length;) {
    const end = text.indexOf("\n",start);
    if (end < 0 || ++count > UNITY_TEXT_MERGE_LINES || end-start > UNITY_TEXT_MERGE_LINE_LENGTH)
      return false;
    if (text.startsWith("---",start) && ++documents > UNITY_TEXT_MERGE_DOCUMENTS)
      return false;
    start = end+1;
  }
  return true;
}

function parse(bytes) {
  if (!Buffer.isBuffer(bytes)) return null;
  if (bytes.length > UNITY_TEXT_MERGE_BYTES) return parseBudget;
  let text;
  try { text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes); }
  catch { return null; }
  const bom = text.startsWith("\uFEFF");
  if (bom) text = text.slice(1);
  const eol = text.includes("\r\n") ? "\r\n" : "\n";
  if (eol === "\r\n") text = text.replaceAll("\r\n", "\n");
  if (/[\u0000-\u0009\u000b-\u001f\u007f]/u.test(text) || !text.endsWith("\n")) return null;
  const prefix = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n";
  if (!text.startsWith(prefix)) return null;
  if (!withinTextBudget(text,prefix.length)) return parseBudget;
  const docs = [];
  const ids = new Set();
  let doc;
  for (let start = prefix.length; start < text.length;) {
    const end = text.indexOf("\n",start), line = text.slice(start,end);
    start = end+1;
    if (line.startsWith("---")) {
      const match = header.exec(line);
      if (!match || !representableFileId(match[2]) || ids.has(match[2])) return null;
      ids.add(match[2]);
      doc = { id: match[2], header: line, lines: [] };
      docs.push(doc);
    } else {
      if (!doc) return null;
      doc.lines.push(line);
    }
  }
  if (!docs.length || docs.some(d => !/^[A-Za-z_][A-Za-z0-9_]*:$/u.test(d.lines[0] ?? ""))) return null;
  for (const d of docs) d.text = d.lines.join("\n");
  return { docs, bom, eol };
}

// Split only canonical root mapping properties. Nested blocks, lists, object
// references, and multiline scalar payloads remain indivisible values.
// Native Camera YAML uses these legacy root keys with spaces. Recognize them
// only for a native spectator or a qualified Camera checkbox/lens pair, never
// for general Camera edits, reference changes, or structural recovery.
const cameraProperty = new RegExp("^  (near clip plane|far clip plane|field of view|orthographic size): ("+number+")$","u");
function fields(doc, nativeCamera = false) {
  const result = new Map();
  let key;
  for (const line of doc.lines.slice(1)) {
    const m = property.exec(line) ?? (nativeCamera && cameraProperty.exec(line));
    if (m && m[2] !== undefined && !finiteScalar(m[2],false)) return null;
    if (m) {
      key = m[1];
      if (result.has(key)) return null;
      const value = line.slice(m[0].length);
      // Reject ambiguous multiline quoted/flow values at the root.
      if ((value.startsWith('"') && !/^"(?:[^"\\]|\\.)*"$/u.test(value)) ||
          (value.startsWith("'") && !/^'(?:[^']|'')*'$/u.test(value)) ||
          (value.startsWith("{") && !value.endsWith("}")) ||
          (value.startsWith("[") && !value.endsWith("]"))) return null;
      result.set(key, [line]);
    } else {
      if (!key || (line !== "" && !line.startsWith("    ") && !line.startsWith("  - ") && line !== "  -")) return null;
      result.get(key).push(line);
    }
  }
  return new Map([...result].map(([key, lines]) => [key, lines.join("\n")]));
}

const choose = (base, local, host) => local === host ? local : local === base ? host : host === base ? local : null;
function numericFlow(value, key) {
  const prefix = "  " + key + ": {";
  if (!value.startsWith(prefix) || !value.endsWith("}") || value.includes("\n")) return null;
  const tokens = value.slice(prefix.length, -1).split(", ");
  const map = new Map();
  for (const token of tokens) {
    const match = flowNumber.exec(token);
    if (!match || map.has(match[1])) return null;
    map.set(match[1], match[2]);
  }
  // The supported serialized vector fields are Vector3, never a Vector2 or color.
  const keys = [...map.keys()].join(",");
  return keys === "x,y,z" ? map : null;
}
function mergeFlow(key, base, local, host) {
  const maps = [base, local, host].map(value => numericFlow(value, key));
  if (maps.some(m => !m)) return null;
  const merged = [];
  for (const k of maps[0].keys()) {
    const value = choose(...maps.map(m => m.get(k)));
    if (value === null) return null;
    merged.push(k + ": " + value);
  }
  const line = "  " + key + ": {" + merged.join(", ") + "}";
  // Let the existing output budget classify oversized lines before float validation.
  if (line.length > UNITY_TEXT_MERGE_LINE_LENGTH) return line;
  // Combining donors synthesizes a new Vector3; Unity stores each axis as a float.
  return maps.every(m => [...m.values()].every(raw => Number.isFinite(Math.fround(Number(raw))))) ? line : null;
}

// Offline Inspector rescue: a whole center from one side, the complete shape
// dimensions from the other, or an enabled toggle versus intact geometry.
// Never splice individual Collider axes, resize
// operations that also moved center, material/trigger edits, or custom fields.
const radiusLine = new RegExp("^  m_Radius: ("+number+")$","u");
function plainPrefabBindings(values) {
  return ["m_CorrespondingSourceObject","m_PrefabInstance","m_PrefabAsset"].every(key=>reference(values,key)==="0");
}
function colliderExtentKey(doc) {
  if (classId(doc)==="65" && doc.lines[0]==="BoxCollider:") return "m_Size";
  if (classId(doc)==="135" && doc.lines[0]==="SphereCollider:") return "m_Radius";
  return null;
}
// Capsule source assets use v2 (Box/Sphere use v3). This is intentionally
// shared by direct component and placed Prefab geometry validation.
function validCapsuleGeometry(doc,values) {
  return classId(doc)==="136" && doc.lines[0]==="CapsuleCollider:" &&
    values.get("serializedVersion")==="  serializedVersion: 2" &&
    validColliderGeometry(values,"m_Radius") &&
    validDimension(values.get("m_Height"),heightLine) &&
    /^  m_Direction: [012]$/u.test(values.get("m_Direction")??"");
}
function independentColliderFields(doc, maps) {
  const extent=colliderExtentKey(doc);
  const [base,local,host]=maps;
  const changes=side=>[...base.keys()].filter(k=>side.get(k)!==base.get(k));
  const left=changes(local),right=changes(host);
  if (!maps.every(values => extent
      ? values.get("serializedVersion")==="  serializedVersion: 3" && validColliderGeometry(values,extent)
      : validCapsuleGeometry(doc,values))) return false;
  const shapeKeys=extent?[extent]:["m_Radius","m_Height","m_Direction"];
  const only=(keys,key)=>keys.length===1 && keys[0]===key;
  const shape=keys=>keys.length>0 && keys.every(k=>shapeKeys.includes(k));
  // A component's enabled flag is a separate checkbox. Preserve the other
  // donor's complete geometry, even if Edit Collider moved AND resized it.
  // Never partially splice either donor's multi-field operation.
  const geometry=keys=>keys.length>0 && keys.every(k=>k==="m_Center" || shapeKeys.includes(k));
  if ((only(left,"m_Enabled") && geometry(right)) || (only(right,"m_Enabled") && geometry(left)))
    return maps.every(values=>/^  m_Enabled: [01]$/u.test(values.get("m_Enabled")??""));
  return (only(left,"m_Center") && shape(right)) || (only(right,"m_Center") && shape(left));
}
const heightLine = new RegExp("^  m_Height: ("+number+")$","u");
const finiteScalar=(raw,dimensions)=>raw!==undefined && raw.length<=64 &&
  Number.isFinite(Math.fround(Number(raw))) && (!dimensions || Number(raw)>=0);
const validDimension=(line,pattern)=>finiteScalar(pattern.exec(line??"")?.[1],true);
function validColliderGeometry(values,extent) {
  return ["m_Center",extent].every(key=>{
    const field=values.get(key)??"";
    if(key==="m_Radius") return validDimension(field,radiusLine);
    const vector=numericFlow(field,key);
    return vector!==null && [...vector.values()].every(v=>finiteScalar(v,key===extent));
  });
}

const isLight = doc => classId(doc)==="108" && doc.lines[0]==="Light:";
const intensityLine = new RegExp("^  m_Intensity: ("+number+")$","u");
const lightRangeLine = new RegExp("^  m_Range: ("+number+")$","u");
function independentPointLightFields(maps) {
  // An enabled checkbox and a point light's intensity or range are separately authored.
  // Do not combine a type/unit conversion, another field, a compound Inspector
  // edit, or nonfinite serialized floats. All other bytes come from both donors.
  if (!maps.every(v => v.get("m_Type")==="  m_Type: 2" &&
      /^  serializedVersion: [1-9][0-9]*$/u.test(v.get("serializedVersion")??"") &&
      /^  m_Enabled: [01]$/u.test(v.get("m_Enabled")??"") &&
      validDimension(v.get("m_Intensity"),intensityLine))) return false;
  const [base,local,host]=maps;
  const changed=side=>[...base.keys()].filter(k=>side.get(k)!==base.get(k));
  const left=changed(local),right=changed(host);
  if (left.length!==1 || right.length!==1) return false;
  const scalar=left[0]==="m_Enabled"?right[0]:right[0]==="m_Enabled"?left[0]:null;
  return scalar==="m_Intensity" || (scalar==="m_Range" &&
    maps.every(v=>validDimension(v.get("m_Range"),lightRangeLine)));
}

const isCamera=doc=>classId(doc)==="20" && doc.lines[0]==="Camera:";
const orthoSizeLine=new RegExp("^  orthographic size: ("+number+")$","u");
const nearClipLine=new RegExp("^  near clip plane: ("+number+")$","u");
const farClipLine=new RegExp("^  far clip plane: ("+number+")$","u");
function positiveCameraClipInterval(values) {
  const scalar=(key,pattern)=>{
    const raw=pattern.exec(values.get(key)??"")?.[1];
    return finiteScalar(raw,true)?Math.fround(Number(raw)):NaN;
  };
  const near=scalar("near clip plane",nearClipLine),far=scalar("far clip plane",farClipLine);
  return near>0 && near<far;
}
function cameraEditMaps(base,local,host) {
  const docs=[base,local,host];
  if (!docs.every(isCamera) || local.text===host.text) return null;
  const maps=docs.map(d=>fields(d,true));
  if(!maps.every(v=>v && v.get("serializedVersion")==="  serializedVersion: 2" &&
      /^  orthographic: [01]$/u.test(v.get("orthographic")??"") && /^  m_Enabled: [01]$/u.test(v.get("m_Enabled")??"") &&
      validDimension(v.get("orthographic size"),orthoSizeLine) &&
      Math.fround(Number(orthoSizeLine.exec(v.get("orthographic size"))[1]))>0)) return null;
  const keys=[...maps[0].keys()];
  if(!maps.every(v=>[...v.keys()].join("\0")===keys.join("\0"))) return null;
  const sides=maps.slice(1).map(v=>keys.filter(k=>v.get(k)!==maps[0].get(k)));
  // One side toggled this Camera while the other edited another document.
  // The three ownership graphs must still agree; do not generally admit
  // changes to projection settings, scripts, or one-sided Camera documents.
  if (sides.some(a=>a.length===0)) {
    const changes=sides.flat();
    return changes.length===1 && changes[0]==="m_Enabled" && maps.every(positiveCameraClipInterval) ? maps : null;
  }
  if (!sides.every(a=>a.length===1)) return null;
  const pair=sides.flat().sort().join(",");
  if (pair==="field of view,m_Enabled" || pair==="field of view,near clip plane" || pair==="far clip plane,field of view") {
    // Native ordinary nonphysical perspective only: never compose a lens-mode conversion.
    return maps.every(v=>{
      const raw=cameraProperty.exec(v.get("field of view")??"")?.[2];
      const angle=finiteScalar(raw,true)?Math.fround(Number(raw)):NaN;
      return v.get("orthographic")==="  orthographic: 0" && v.get("m_projectionMatrixMode")==="  m_projectionMatrixMode: 1" &&
        positiveCameraClipInterval(v) && angle>0 && angle<180;
    }) ? maps : null;
  }
  if (!maps.every(v=>v.get("orthographic")==="  orthographic: 1")) return null;
  // Never synthesize a clip interval out of different near and far donors.
  if ((pair==="m_Enabled,near clip plane" || pair==="far clip plane,m_Enabled") &&
      maps.every(positiveCameraClipInterval)) return maps;
  return pair==="m_Enabled,orthographic size" ? maps : null;
}

function mergeDocument(base, local, host, ordinaryComponent) {
  // Equal documents require no combination. For changed documents, inspect
  // structural bindings even when only one side edited that object; those
  // edits could conflict with another object's changes elsewhere in the file.
  if (local.text === host.text) return local.text;
  const cameraMaps=cameraEditMaps(base,local,host);
  if (cameraMaps && (local.text===base.text || host.text===base.text)) {
    if (!ordinaryComponent?.(base.id)) return null;
    return local.text===base.text ? host.text : local.text;
  }
  const maps = cameraMaps ?? [base, local, host].map(d=>fields(d));
  if (maps.some(m => !m)) return null;
  const keys = [...maps[0].keys()];
  if (maps.some(m => [...m.keys()].join("\0") !== keys.join("\0"))) return null;
  // Unknown component schemas can couple even separate scalar fields.
  // Preserve a one-sided whole-document change; do not compose two
  // different edits without a known schema.
  // RectTransform anchors, offsets and sizes form one layout. Two independent
  // document edits must not silently produce a layout neither side created.
  if (!isGameObject(base) && !(classId(base) === "4" && isTransform(base)) &&
      local.text !== base.text && host.text !== base.text) {
    const independent = cameraMaps || (isLight(base) ? independentPointLightFields(maps) : independentColliderFields(base,maps));
    if (!independent || !ordinaryComponent?.(base.id))
      return null;
  }
  const merged = [base.lines[0]];
  let rotationSource;
  for (const key of keys) {
    const [b,l,h] = maps.map(m => m.get(key));
    // A different component binding, hierarchy or schema is not a
    // property-independent merge even when other keys don't overlap.
    if (structural.test(key) && l !== h) return null;
    const independentAxes = /^--- !u!4 &-?[1-9][0-9]*$/u.test(base.header) &&
      base.lines[0] === "Transform:" && ["m_LocalPosition", "m_LocalScale"].includes(key);
    const value = choose(b,l,h) ?? (independentAxes ? mergeFlow(key,b,l,h) : null);
    if (value === null) return null;
    // Keep the stored quaternion and Inspector Euler hint together. A shared
    // value is neutral; divergent fields must come from the same input.
    if (l !== h && (key === "m_LocalRotation" || key === "m_LocalEulerAnglesHint") && isTransform(base)) {
      const side = value === l ? local : host;
      if (rotationSource && rotationSource !== side) return null;
      rotationSource = side;
    }
    merged.push(value);
  }
  return merged.join("\n");
}

const sameOrder = (a, b) => a.length === b.length && a.every((value, index) => value === b[index]);
const objectId = doc => doc.id;
const classId = doc => header.exec(doc.header)[1];
const isGameObject = doc => classId(doc) === "1" && doc.lines[0] === "GameObject:";
const isTransform = doc => (classId(doc) === "4" && doc.lines[0] === "Transform:") ||
  (classId(doc) === "224" && doc.lines[0] === "RectTransform:");
const isSceneRoots = doc => classId(doc) === "1660057539" && doc.lines[0] === "SceneRoots:";
const sameDocument = (a,b) => a.header === b.header && a.text === b.text;
const sameIdentity = (a,b) => a.header === b.header && a.lines[0] === b.lines[0];

function reference(fields, key) {
  const value = fields?.get(key);
  const match = value && /^  [A-Za-z_][A-Za-z0-9_]*: \{fileID: (0|-?[1-9][0-9]*)\}$/u.exec(value);
  return match?.[1] ?? null;
}

function referenceList(fields, key) {
  const value = fields?.get(key);
  if (value === "  " + key + ": []") return [];
  if (!value) return null;
  const [first, ...lines] = value.split("\n");
  if (first !== "  " + key + ":" || !lines.length) return null;
  const refs = [];
  for (const line of lines) {
    const match = (key === "m_Component" ? /^  - component: \{fileID: (-?[1-9][0-9]*)\}$/u :
      /^  - \{fileID: (-?[1-9][0-9]*)\}$/u).exec(line);
    if (!match) return null;
    refs.push(match[1]);
  }
  return new Set(refs).size === refs.length ? refs : null;
}

function graph(docs, nativeCameras) {
  const nodes = new Map();
  for (const doc of docs) {
    // Stripped Prefab documents and instance modifications have a distinct
    // ownership model. They require native Unity-aware structural validation.
    if (doc.header.endsWith(" stripped") || classId(doc) === "1001") return null;
    const values = fields(doc,nativeCameras?.has(doc.id));
    if (!values) return null;
    nodes.set(doc.id, { doc, values });
  }
  const owners = new Map(), parents = new Map(), children = new Map(), roots = [];
  let sceneRoots = null;
  for (const [id, node] of nodes) {
    const { doc, values } = node;
    // Recognized local PPtrs must resolve. External guid/type PPtrs use a
    // different form and cannot be checked against the file's own IDs.
    for (const line of doc.lines.slice(1)) {
      const match = localPointer.exec(line);
      if (match && match[2] !== "0" && !nodes.has(match[2])) return null;
      // Do not silently ignore an unknown reference encoding (including
      // inline sequences). External canonical PPtrs are not local IDs.
      if (!match && /\bfileID\s*:/u.test(line) &&
          !externalPointer.test(line))
        return null;
    }
    if (isGameObject(doc)) {
      const components = referenceList(values, "m_Component");
      if (!components || components.filter(ref => nodes.has(ref) && isTransform(nodes.get(ref).doc)).length !== 1) return null;
      for (const ref of components) {
        if (!nodes.has(ref) || owners.has(ref) || reference(nodes.get(ref).values, "m_GameObject") !== id) return null;
        owners.set(ref, id);
      }
    }
    if (isTransform(doc)) {
      const father = reference(values, "m_Father"), kids = referenceList(values, "m_Children");
      if (father === null || !kids || (father !== "0" && (!nodes.has(father) || !isTransform(nodes.get(father).doc)))) return null;
      parents.set(id, father);
      children.set(id, kids);
      if (father === "0") roots.push(id);
    }
    if (isSceneRoots(doc)) {
      if (sceneRoots !== null) return null;
      sceneRoots = referenceList(values, "m_Roots");
      if (!sceneRoots) return null;
    }
  }
  for (const [id, {values}] of nodes) {
    if (values.has("m_GameObject") && reference(values, "m_GameObject") !== owners.get(id)) return null;
  }
  const childOwners = new Map();
  for (const [parent, kids] of children) {
    for (const child of kids) {
      if (parents.get(child) !== parent || childOwners.has(child)) return null;
      childOwners.set(child, parent);
    }
  }
  for (const [id, father] of parents) {
    if (!owners.has(id) || (father !== "0" && childOwners.get(id) !== father)) return null;
  }
  // Iterative cycle check, linear in the number of transforms.
  const verified = new Set(["0"]);
  for (const id of parents.keys()) {
    const seen = new Set();
    let next = id;
    while (!verified.has(next)) {
      if (seen.has(next) || !parents.has(next)) return null;
      seen.add(next);
      next = parents.get(next);
    }
    for (const visited of seen) verified.add(visited);
  }
  if (sceneRoots !== null && (sceneRoots.length !== roots.length ||
      sceneRoots.some(id => parents.get(id) !== "0"))) return null;
  return nodes;
}

// Unity fileIDs are signed 64-bit values. Never pass them through Number.
const maxFileId = 9223372036854775807n;
const minFileId = -9223372036854775808n;
function representableFileId(id) {
  // Header syntax already excludes zero/leading zeroes. Avoid expensive
  // large integer construction and keep legal signed endpoints exact.
  if (id.length < 19) return true;
  if (id.length > 20) return false;
  const numeric = BigInt(id);
  return numeric >= minFileId && numeric <= maxFileId;
}
const localPointer = /^( +(?:- (?:[A-Za-z_][A-Za-z0-9_]*: )?|[A-Za-z_][A-Za-z0-9_]*: )\{fileID: )(0|-?[1-9][0-9]*)(\})$/u;
const externalPointer = /^ +(?:- (?:[A-Za-z_][A-Za-z0-9_]*: )?|[A-Za-z_][A-Za-z0-9_]*: )\{fileID: (0|-?[1-9][0-9]*), guid: ([0-9a-fA-F]{32}), type: [0-9]+\}$/u;

function remapSceneCollisions(base, local, host, sceneGuid) {
  const baseIds = new Set(base.docs.map(objectId));
  const hostDocs = new Map(host.docs.map(doc => [doc.id,doc]));
  const collisions = local.docs.filter(doc => !baseIds.has(doc.id) && hostDocs.has(doc.id));
  if (!collisions.length) return {local, remappedFileIds: []};
  if (typeof sceneGuid !== "string" || !/^[0-9a-f]{32}$/u.test(sceneGuid) ||
      ![base,local,host].every(side => side.docs.some(isSceneRoots) && graph(side.docs))) return null;
  // Without provenance the same newly allocated object could be a shared
  // creation, not two independent ones. Only propose a split if at least
  // one colliding document differs; the caller preserves the original
  // Guest file and reports the mapping as requiring human/Unity review.
  if (collisions.every(doc => sameDocument(doc,hostDocs.get(doc.id)))) return null;
  const used = new Set([...base.docs,...local.docs,...host.docs].map(objectId));
  // All three input document tables passed the signed fileID check in parse().
  let next = maxFileId - 1n;
  const mapping = new Map();
  for (const doc of collisions) {
    // Only ordinary owned objects/components may be reassigned.
    const values = fields(doc);
    if (!isGameObject(doc) && !reference(values,"m_GameObject")) return null;
    while (used.has(next.toString())) next--;
    const id = next.toString();
    mapping.set(doc.id,id);
    used.add(id);
    next--;
  }
  const docs = [];
  for (const doc of local.docs) {
    let changedReference = false;
    const lines = [];
    for (const line of doc.lines) {
      const match = localPointer.exec(line);
      if (match && mapping.has(match[2])) {
        changedReference = true;
        lines.push(match[1] + mapping.get(match[2]) + match[3]);
        continue;
      }
      const external = externalPointer.exec(line);
      if (external && mapping.has(external[1]) && external[2].toLowerCase() === sceneGuid) return null;
      lines.push(line);
    }
    // Never rewrite a PPtr-shaped line that might instead be the contents
    // of a multiline scalar. The ordinary graph check is not a YAML AST.
    if (changedReference && doc.lines.some(line => {
      if (/:\s*[|>][0-9+-]*(?:\s*#.*)?$/u.test(line) ||
          /^\s*-\s*[|>][0-9+-]*(?:\s*#.*)?$/u.test(line)) return true;
      const quote = /(?:^ *- |: )(["'].*)$/u.exec(line);
      return quote && !(/^"(?:[^"\\]|\\.)*"$/u.test(quote[1]) || /^'(?:[^']|'')*'$/u.test(quote[1]));
    })) return null;
    const id = mapping.get(doc.id) ?? doc.id;
    docs.push({...doc,id,header:doc.header.replace(/&-?[1-9][0-9]*(?= |$)/u,"&"+id),
      lines,text:lines.join("\n")});
  }
  if (!graph(docs)) return null;
  return {local:{...local,docs},remappedFileIds:[...mapping].map(([previous,replacement]) => ({previous,replacement}))};
}

function structuralListKey(doc, key) {
  return (isGameObject(doc) && key === "m_Component") ||
    (isTransform(doc) && key === "m_Children") || (isSceneRoots(doc) && key === "m_Roots");
}

// Preserve surviving base order. New IDs are placed before the next
// surviving base ID (or at the end); simultaneous insertions in the same
// gap use Host order followed by Guest order. No reorder is inferred.
function mergeMembershipOrder(base, local, host, retained) {
  const baseSet = new Set(base);
  const survivors = base.filter(id => retained.has(id));
  const survivingSet = new Set(survivors);
  const buckets = new Map();
  for (const side of [host,local]) {
    const projected = side.filter(id => baseSet.has(id) && survivingSet.has(id));
    if (!sameOrder(projected,survivors)) return null;
    let gap = 0;
    for (const id of side) {
      if (survivingSet.has(id)) { gap++; continue; }
      if (baseSet.has(id) || !retained.has(id)) continue;
      if (!buckets.has(gap)) buckets.set(gap,[]);
      buckets.get(gap).push(id);
    }
  }
  const result = [];
  for (let i = 0; i <= survivors.length; i++) {
    for (const id of buckets.get(i) ?? []) result.push(id);
    if (i < survivors.length) result.push(survivors[i]);
  }
  return result.length === retained.size && new Set(result).size === result.length ? result : null;
}

// Hierarchy order is an explicit user edit. Keep a one-sided reorder or
// an identical reorder. For concurrent insertions, require unambiguous
// anchors in the chosen surviving order; do not invent a conflicting order.
function mergeHierarchyOrder(base, local, host, retained) {
  const survivors = base.filter(id => retained.has(id));
  const stable = new Set(survivors);
  const projections = [local,host].map(side => side.filter(id => stable.has(id)));
  const [left,right] = projections;
  if (left.length !== survivors.length || right.length !== survivors.length) return null;
  const order = sameOrder(left,right) ? left : sameOrder(left,survivors) ? right :
    sameOrder(right,survivors) ? left : null;
  if (!order) return null;
  const indexes = new Map(order.map((id,i) => [id,i]));
  const bySide = [];
  for (const side of [host,local]) {
    const buckets = new Map();
    let previous = null;
    const filtered = side.filter(id => retained.has(id));
    const runs = [];
    let pending = [];
    for (const id of filtered) {
      if (!stable.has(id)) { pending.push(id); continue; }
      if (pending.length) runs.push({previous,next:id,ids:pending});
      previous = id;
      pending = [];
    }
    if (pending.length) runs.push({previous,next:null,ids:pending});
    for (const run of runs) {
      const gap = run.previous === null ? 0 : indexes.get(run.previous)+1;
      const end = run.next === null ? order.length : indexes.get(run.next);
      if (gap !== end) return null;
      buckets.set(gap,run.ids);
    }
    bySide.push(buckets);
  }
  const result = [];
  const seen = new Set();
  for (let i=0;i<=order.length;i++) {
    const h = bySide[0].get(i) ?? [], l = bySide[1].get(i) ?? [];
    const hostIds = new Set(h);
    // The same reparented member may occur in both lists. If its ordering
    // is disputed, do not resolve by arbitrarily dropping one occurrence.
    const common = l.some(id => hostIds.has(id));
    if (common && !sameOrder(h,l)) return null;
    for (const id of common ? h : [...h,...l]) {
      if (seen.has(id)) return null;
      seen.add(id);
      result.push(id);
    }
    if (i<order.length) { seen.add(order[i]); result.push(order[i]); }
  }
  return result.length === retained.size && seen.size === retained.size ? result : null;
}

function renderReferences(key, refs) {
  if (!refs.length) return "  " + key + ": []";
  return "  " + key + ":\n" + refs.map(id => key === "m_Component" ?
    "  - component: {fileID: " + id + "}" : "  - {fileID: " + id + "}").join("\n");
}

function mergeStructural(base, local, host) {
  const b = graph(base.docs), l = graph(local.docs), h = graph(host.docs);
  if (!b || !l || !h) return null;
  const baseIds = base.docs.map(objectId), localIds = local.docs.map(objectId), hostIds = host.docs.map(objectId);
  const added = new Set(), deleted = new Set(), retained = new Set();
  for (const [id, original] of b) {
    const left = l.get(id), right = h.get(id);
    if ((left && !sameIdentity(original.doc,left.doc)) || (right && !sameIdentity(original.doc,right.doc))) return null;
    if (!left || !right) {
      // Delete versus edit is a conflict, including changed references.
      const other = left ?? right;
      if (other && !sameDocument(original.doc,other.doc)) return null;
      deleted.add(id);
    } else retained.add(id);
  }
  for (const side of [l,h]) {
    for (const id of side.keys()) {
      if (b.has(id)) continue;
      // The same newly allocated ID could be two different objects, even
      // when their bytes happen to match. Do not collapse them.
      if (added.has(id)) return null;
      added.add(id);
      retained.add(id);
    }
  }
  for (const [ids,nodes] of [[added,null],[deleted,b]]) {
    for (const id of ids) {
      const {doc,values} = (nodes ?? (l.has(id) ? l : h)).get(id);
      if (!isGameObject(doc) && !reference(values,"m_GameObject")) return null;
      for (const key of ["m_CorrespondingSourceObject","m_PrefabInstance","m_PrefabAsset"])
        if (values.has(key) && reference(values,key) !== "0") return null;
    }
  }
  const mergedParents = new Map();
  for (const id of retained) {
    const node = l.get(id) ?? h.get(id);
    if (!isTransform(node.doc)) continue;
    const parent = added.has(id) ? reference(node.values,"m_Father") :
      choose(...[b,l,h].map(nodes => reference(nodes.get(id).values,"m_Father")));
    if (parent === null || (parent !== "0" && !retained.has(parent))) return null;
    mergedParents.set(id,parent);
  }
  // Prefabs without SceneRoots have a single root. Legacy multi-root
  // Scenes without an explicit root list need a separate ordering contract.
  if (![...b.values()].some(node => isSceneRoots(node.doc)) &&
      [b,l,h].some(nodes => [...nodes.values()].filter(node => isTransform(node.doc) &&
        reference(node.values,"m_Father") === "0").length !== 1)) return null;
  const order = mergeHierarchyOrder(baseIds,localIds,hostIds,retained);
  if (!order) return null;
  const result = [];
  for (const id of order) {
    if (added.has(id)) { result.push((l.get(id) ?? h.get(id)).doc); continue; }
    const original = b.get(id), left = l.get(id), right = h.get(id);
    const keys = [...original.values.keys()];
    if (!sameOrder(keys,[...left.values.keys()]) || !sameOrder(keys,[...right.values.keys()])) return null;
    const replacements = new Map();
    const fatherChanged = isTransform(original.doc) &&
      (original.values.get("m_Father") !== left.values.get("m_Father") ||
       original.values.get("m_Father") !== right.values.get("m_Father"));
    for (const key of keys) {
      const before = original.values.get(key), lv = left.values.get(key), hv = right.values.get(key);
      if (!structural.test(key) || (before === lv && before === hv)) continue;
      if (key === "m_Father" && fatherChanged) continue;
      if (!structuralListKey(original.doc,key)) return null;
      const refs = [original,left,right].map(node => referenceList(node.values,key));
      if (refs.some(value => !value)) return null;
      const [br,lr,hr] = refs;
      const baseRefs = new Set(br);
      let merged;
      if (key === "m_Component") {
        // Do not infer component transfer or concurrent addition order on
        // one owner: Unity component constraints extend beyond fileIDs.
        for (const [side,nodes] of [[lr,l],[hr,h]]) {
          const sideSet = new Set(side);
          if (!sameOrder(br.filter(ref => sideSet.has(ref)),side.filter(ref => baseRefs.has(ref))) ||
              br.some(ref => !sideSet.has(ref) && nodes.has(ref)) ||
              side.some(ref => !baseRefs.has(ref) && b.has(ref))) return null;
        }
        // The added one can also need the one the other side removed.
        const adds = side => side.some(ref => !baseRefs.has(ref));
        const changes = side => adds(side) || br.some(ref => !side.includes(ref));
        if ((adds(lr) && changes(hr)) || (adds(hr) && changes(lr))) return null;
        merged = mergeMembershipOrder(br,lr,hr,new Set([...lr,...hr].filter(ref => retained.has(ref))));
      } else {
        const parent = key === "m_Roots" ? "0" : id;
        const members = new Set([...lr,...hr].filter(ref => mergedParents.get(ref) === parent));
        merged = mergeHierarchyOrder(br,lr,hr,members);
      }
      if (!merged) return null;
      replacements.set(key,renderReferences(key,merged));
    }
    if (replacements.size || fatherChanged) {
      const ordinary = keys.filter(key => !replacements.has(key));
      const blocks = [original,left,right].map(node => ordinary.map(key => node.values.get(key)).join("\n"));
      const [before,lv,hv] = blocks;
      const chosen = choose(before,lv,hv);
      if (chosen === null) return null;
      // Parent and local pose belong together. Preserve the whole change
      // from its side; a concurrent edit to that same transform conflicts.
      // Also avoid mixing a changed child/component list with a divergent
      // edit to that document on the other side.
      const listChanged = node => [...replacements.keys()].some(key =>
        node.values.get(key) !== original.values.get(key));
      if ((listChanged(left) && hv !== before && hv !== lv) ||
          (listChanged(right) && lv !== before && lv !== hv)) return null;
      const source = chosen === hv ? right : left;
      if (fatherChanged && reference(source.values,"m_Father") !== mergedParents.get(id)) return null;
      const text = [original.doc.lines[0],...keys.map(key => replacements.get(key) ?? source.values.get(key))].join("\n");
      result.push({...right.doc,text,lines:text.split("\n")});
    } else {
      const text = mergeDocument(original.doc,left.doc,right.doc);
      if (text === null) return null;
      result.push({...right.doc,text,lines:text.split("\n")});
    }
  }
  if (![...b.values()].some(node => isSceneRoots(node.doc)) &&
      [...mergedParents.values()].filter(parent => parent === "0").length !== 1) return null;
  const merged = graph(result);
  if (!merged) return null;
  // A new or reparented child's local pose is relative to its entire
  // destination chain. Do not combine it with a different ancestor pose
  // from the other side. Child lists do not define a parent's pose.
  // The graph is acyclic; check each ancestor at most once per side.
  for (const side of [l,h]) {
    const checked = new Set(["0"]);
    for (const [id,parent] of mergedParents) {
      const node = side.get(id);
      if (!node || reference(node.values,"m_Father") !== parent ||
          (b.has(id) && reference(b.get(id).values,"m_Father") === parent)) continue;
      let ancestor = parent;
      while (!checked.has(ancestor)) {
        const saved = side.get(ancestor), combined = merged.get(ancestor);
        if (!saved || !combined || saved.values.size !== combined.values.size) return null;
        for (const [key,value] of saved.values)
          if (key !== "m_Children" && combined.values.get(key) !== value) return null;
        checked.add(ancestor);
        ancestor = mergedParents.get(ancestor);
      }
    }
  }
  return result;
}

// The direct source must be an ordinary, validated, non-instance graph.
export function indexPlainPrefabSource(bytes) {
  const parsed = parse(bytes);
  if (!parsed || parsed === parseBudget) return null;
  const nodes = graph(parsed.docs);
  if (!nodes) return null;
  if (parsed.docs.some(isSceneRoots) || [...nodes.values()].filter(({doc,values})=>isTransform(doc) &&
      reference(values,"m_Father")==="0").length!==1) return null;
  function sourceKind(doc) {
    if(isGameObject(doc)) return "GameObject";
    if(classId(doc)==="4" && isTransform(doc)) return "Transform";
    const extent=colliderExtentKey(doc), values=nodes.get(doc.id).values;
    if(!plainPrefabBindings(values)) return "opaque";
    const geometry=extent
      ? values.get("serializedVersion")==="  serializedVersion: 3" && validColliderGeometry(values,extent)
      : validCapsuleGeometry(doc,values);
    if(!geometry || !/^  m_Enabled: [01]$/u.test(values.get("m_Enabled")??"")) return "opaque";
    const owner=nodes.get(reference(values,"m_GameObject"));
    return owner && isGameObject(owner.doc) && plainPrefabBindings(owner.values) ? doc.lines[0].slice(0,-1) : "opaque";
  }
  return new Map(parsed.docs.map(doc=>[doc.id,{
    kind:sourceKind(doc),
    classId:classId(doc), type:doc.lines[0],
    rootTransform:isTransform(doc)&&reference(nodes.get(doc.id).values,"m_Father")==="0",
  }]));
}

// Without a base, no previously agreed object state can justify copying a
// project-specific tag/layer. Only recognize a plain default object graph;
// opaque components can carry their own project-relative layer masks.
export function isSettingsIndependentNewScene(bytes) {
  const parsed=parse(bytes);
  if (!parsed || parsed===parseBudget || parsed.docs.some(doc=>
      !isGameObject(doc) && !isTransform(doc) && !isSceneRoots(doc))) return false;
  const nodes=graph(parsed.docs);
  return !!nodes && [...nodes.values()].every(({doc,values})=>!isGameObject(doc) ||
    (values.get("m_TagString")==="  m_TagString: Untagged" && values.get("m_Layer")==="  m_Layer: 0"));
}

// A recovered ordinary GameObject's edited Tag or Layer keeps its meaning
// only when the candidate preserves the settings of a side supplying it.
// A new object has no previous values to compare, but still has one donor.
function hasUnmatchedTagLayer(docs, base, local, host, donors) {
  if (donors.local && donors.host) return false;
  const before = new Map(base.docs.map(doc=>[doc.id,doc]));
  const left = new Map(local.docs.map(doc=>[doc.id,doc]));
  const right = new Map(host.docs.map(doc=>[doc.id,doc]));
  const keys = ["m_TagString","m_Layer"];
  return docs.some(doc => {
    const old = before.get(doc.id);
    if (!isGameObject(doc) || doc.text===old?.text) return false;
    if (!old) {
      // mergeStructural copies new documents intact after any ID remap.
      // Only the canonical defaults are independent of project settings.
      if ((donors.local && left.has(doc.id)) || (donors.host && right.has(doc.id))) return false;
      const added = fields(doc);
      return !added || (added.has("m_TagString") && added.get("m_TagString") !== "  m_TagString: Untagged") ||
        (added.has("m_Layer") && added.get("m_Layer") !== "  m_Layer: 0");
    }
    const prior = fields(old), next = fields({...doc,lines:doc.text.split("\n")});
    if (!prior || !next) return true;
    const lv = donors.local ? fields(left.get(doc.id) ?? {lines:[]}) : null;
    const hv = donors.host ? fields(right.get(doc.id) ?? {lines:[]}) : null;
    return keys.some(key => {
      const value = next.get(key);
      return value !== prior.get(key) &&
        (!lv || value !== lv.get(key)) && (!hv || value !== hv.get(key));
    });
  });
}

export function mergeUnityText(baseBytes, localBytes, hostBytes, {
  sceneGuid, prefabSources = new Map(), stableTagManager = false,
  tagLayerDonors = { local:stableTagManager, host:stableTagManager },
} = {}) {
  const parsed = [];
  for (const bytes of [baseBytes,localBytes,hostBytes]) {
    const value = parse(bytes);
    if (value === parseBudget) return {state:"merge_budget"};
    if (!value) return {state:"unsupported_text"};
    parsed.push(value);
  }
  const [base, originalLocal, host] = parsed;
  const remapped = remapSceneCollisions(base,originalLocal,host,sceneGuid);
  if (!remapped) return { state: "structural_conflict" };
  const {local,remappedFileIds} = remapped;
  const matches = other => other.docs.length === base.docs.length &&
    other.docs.every((d,i) => sameIdentity(d,base.docs[i]));
  let docs, prefabOverrideMerged = false;
  const membershipChange = !matches(local) || !matches(host);
  const hierarchyFields = doc => {
    const keys = isTransform(doc) ? ["m_Father","m_Children","m_RootOrder"] : isSceneRoots(doc) ? ["m_Roots"] : [];
    if (!keys.length) return "";
    const values = fields(doc);
    return values ? keys.map(key => values.get(key)).join("\0") : doc.text;
  };
  const structuralChange = membershipChange || base.docs.some((doc,i) => {
    const left=local.docs[i],right=host.docs[i];
    if (doc.text===left.text && doc.text===right.text) return false;
    const original=hierarchyFields(doc);
    return (doc.text!==left.text && hierarchyFields(left)!==original) ||
      (doc.text!==right.text && hierarchyFields(right)!==original);
  });

  if (structuralChange) {
    docs = mergeStructural(base,local,host);
    if (!docs) return { state: "structural_conflict" };
  } else {
    docs = [];
    const localIds = new Set(base.docs.map(objectId));
    const localDocs = new Map(base.docs.map(doc=>[doc.id,doc]));
    // Lazily index unchanged stripped bindings once for this merge. Keep
    // the global rejection of changed or malformed owners even if the
    // offending placeholder belongs to a different instance.
    // Lazy, at most one ownership pass per input, only when two Inspector edits
    // qualify. graph() verifies reciprocal, unique owner/Transform bindings;
    // structural/stripped/Prefab cases stay on their existing conflict paths.
    let componentIds;
    function ordinaryComponent(id) {
      if (!componentIds) {
        const cameras = new Set();
        for (const [i,doc] of base.docs.entries()) {
          if (isCamera(doc) && ((doc.text===local.docs[i].text && doc.text===host.docs[i].text) ||
              cameraEditMaps(doc,local.docs[i],host.docs[i]))) cameras.add(doc.id);
        }
        for (const input of [base,local,host]) {
          const nodes=graph(input.docs,cameras);
          const current=new Set();
          const scene=input.docs.some(isSceneRoots);
          if (nodes) for(const [candidate,{doc,values}] of nodes) {
            if (componentIds && !componentIds.has(candidate)) continue;
            if (!(scene && cameras.has(candidate)) && !isLight(doc) && !colliderExtentKey(doc) && !validCapsuleGeometry(doc,values)) continue;
            const owner=nodes.get(reference(values,"m_GameObject"));
            if(!owner || !isGameObject(owner.doc)) continue;
            if(plainPrefabBindings(values) && plainPrefabBindings(owner.values)) current.add(candidate);
          }
          componentIds=current;
          if (!componentIds.size) break;
        }
      }
      return componentIds.has(id);
    }
    let bindings;
    function indexBindings() {
      const indexed=new Map();
      for (let j=0;j<base.docs.length;j++) {
        const doc=base.docs[j];
        if (!doc.header.endsWith(" stripped")) continue;
        if (doc.text!==local.docs[j].text||doc.text!==host.docs[j].text) return null;
        const values=fields(doc);
        if (!values) return null;
        const instance=reference(values,"m_PrefabInstance"),owner=localDocs.get(instance);
        if (!owner || classId(owner)!=="1001" || owner.lines[0]!=="PrefabInstance:") return null;
        if (!indexed.has(instance)) indexed.set(instance,[]);
        indexed.get(instance).push({doc,values});
      }
      return indexed;
    }
    for (let i = 0; i < base.docs.length; i++) {
      const b=base.docs[i], l=local.docs[i], h=host.docs[i];
      let text;
      if (classId(b)==="1001" && b.lines[0]==="PrefabInstance:" &&
          (b.text!==l.text || b.text!==h.text) && l.text!==h.text) {
        // A stripped placeholder links a source object to its instance.
        // Keep the bindings unchanged and validate those belonging to this
        // direct, verified source. Nested source GUIDs need Editor resolution.
        const baseFields = fields(b);
        const source = baseFields?.get("m_SourcePrefab")?.match(
          /^  m_SourcePrefab: \{fileID: 100100000, guid: ([0-9a-fA-F]{32}), type: 3\}$/u);
        const guid = source?.[1].toLowerCase();
        const schema = prefabSources.get(guid);
        const parent = baseFields?.get("m_Modification")?.match(
          /^    m_TransformParent: \{fileID: (0|-?[1-9][0-9]*)\}$/mu)?.[1];
        // A direct placement can refer to an ordinary Transform. A stripped
        // parent belongs to another instance graph and is not validated here.
        if (!parent || (parent!=="0" && (!localDocs.has(parent) ||
            !isTransform(localDocs.get(parent)) || localDocs.get(parent).header.endsWith(" stripped"))))
          return {state:"prefab_override_conflict"};
        const boundSourceIds = new Set();
        let rootPlaceholder = null;
        if (bindings===undefined) bindings=indexBindings();
        if (!schema || !bindings) return {state:"prefab_override_conflict"};
        for (const {doc,values} of bindings.get(b.id)??[]) {
          const corresponding=values.get("m_CorrespondingSourceObject")?.match(
            /^  m_CorrespondingSourceObject: \{fileID: (-?[1-9][0-9]*), guid: ([0-9a-fA-F]{32}), type: 3\}$/u);
          const sourceObject=corresponding && schema.get(corresponding[1]);
          if (!sourceObject || corresponding[2].toLowerCase()!==guid ||
              sourceObject.classId!==classId(doc) || sourceObject.type!==doc.lines[0] ||
              boundSourceIds.has(corresponding[1]) || reference(values,"m_PrefabAsset")!=="0")
            return {state:"prefab_override_conflict"};
          boundSourceIds.add(corresponding[1]);
          if (sourceObject.rootTransform) rootPlaceholder=doc.id;
        }
        if (parent!=="0") {
          // Parent/child reciprocity and an acyclic ordinary ancestor chain
          // are needed to establish the direct placement. Stripped ancestors
          // are nested placement, not within this contract.
          if (!rootPlaceholder || !referenceList(fields(localDocs.get(parent)),"m_Children")?.includes(rootPlaceholder))
            return {state:"prefab_override_conflict"};
          const visited=new Set();
          let ancestor=parent;
          while (ancestor!=="0") {
            const doc=localDocs.get(ancestor);
            if (!doc || !isTransform(doc) || doc.header.endsWith(" stripped") || visited.has(ancestor))
              return {state:"prefab_override_conflict"};
            visited.add(ancestor);
            const next=reference(fields(doc),"m_Father");
            if (next===null || (next!=="0" &&
                !referenceList(fields(localDocs.get(next) ?? {lines:[]}),"m_Children")?.includes(ancestor)))
              return {state:"prefab_override_conflict"};
            ancestor=next;
          }
        }
        text=mergePrefabOverrides(b.text,l.text,h.text,prefabSources,localIds,stableTagManager,tagLayerDonors);
        if (text===null) return {state:"prefab_override_conflict"};
        prefabOverrideMerged=true;
      } else text=mergeDocument(b,l,h,ordinaryComponent);
      if (text === null) return { state: "property_conflict" };
      docs.push({...host.docs[i], text});
    }
  }
  if (hasUnmatchedTagLayer(docs,base,local,host,tagLayerDonors)) return {state:"property_conflict"};
  const output = ["%YAML 1.1", "%TAG !u! tag:unity3d.com,2011:"];
  for (const doc of docs) output.push(doc.header, doc.text);
  const normalized = output.join("\n")+"\n";
  if (!withinTextBudget(normalized,output[0].length+output[1].length+2)) return {state:"merge_budget"};
  const bytes = Buffer.from((host.bom ? "\uFEFF" : "") + normalized.replaceAll("\n",host.eol));
  return bytes.length <= UNITY_TEXT_MERGE_BYTES ? { state: "merged", bytes, kind: membershipChange ? "object_membership" : structuralChange ? "hierarchy" : prefabOverrideMerged ? "prefab_overrides" : "properties",
    ...(remappedFileIds.length ? {remappedFileIds} : {}) } : { state: "merge_budget" };
}
