// Source-preserving three-way merge for canonical Unity serialized text.
// No YAML reserialization (large fileIDs and unknown properties stay exact).
// This is a recovery candidate, not UnityYAMLMerge or an import validator.
const header = /^--- !u!([0-9]+) &(-?[1-9][0-9]*)( stripped)?$/u;
const property = /^  ([A-Za-z_][A-Za-z0-9_]*):(?: |$)/u;
const structural = /^(?:serializedVersion|m_(?:Script|CorrespondingSourceObject|PrefabInstance|PrefabAsset|GameObject|Father|Children|Component|Roots|RootOrder|TransformParent|Modification|SourcePrefab))$/u;
const number = "-?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[eE][+-]?[0-9]+)?";
const flowNumber = new RegExp("^([A-Za-z_][A-Za-z0-9_]*): (" + number + ")$","u");

export const UNITY_TEXT_MERGE_BYTES = 32 * 1024 * 1024;

function parse(bytes) {
  if (!Buffer.isBuffer(bytes) || bytes.length > UNITY_TEXT_MERGE_BYTES) return null;
  let text;
  try { text = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes); }
  catch { return null; }
  const bom = text.startsWith("\uFEFF");
  if (bom) text = text.slice(1);
  const eol = text.includes("\r\n") ? "\r\n" : "\n";
  if (eol === "\r\n") text = text.replaceAll("\r\n", "\n");
  if (/[\u0000-\u0009\u000b-\u001f\u007f]/u.test(text) || !text.endsWith("\n")) return null;
  const lines = text.split("\n");
  if (lines[0] !== "%YAML 1.1" || lines[1] !== "%TAG !u! tag:unity3d.com,2011:") return null;
  lines.pop();
  const docs = [];
  const ids = new Set();
  let doc;
  for (let i = 2; i < lines.length; i++) {
    const line = lines[i];
    if (line.startsWith("---")) {
      const match = header.exec(line);
      if (!match || ids.has(match[2])) return null;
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
function fields(doc) {
  const result = new Map();
  let key;
  for (const line of doc.lines.slice(1)) {
    const m = property.exec(line);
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
  // Never merge numeric object reference fields or unknown flow maps.
  const keys = [...map.keys()].join(",");
  return ["x,y", "x,y,z", "r,g,b,a"].includes(keys) ? map : null;
}
function mergeFlow(key, base, local, host) {
  const maps = [base, local, host].map(value => numericFlow(value, key));
  if (maps.some(m => !m) || maps.some(m => [...m.keys()].join(",") !== [...maps[0].keys()].join(","))) return null;
  const merged = [];
  for (const k of maps[0].keys()) {
    const value = choose(...maps.map(m => m.get(k)));
    if (value === null) return null;
    merged.push(k + ": " + value);
  }
  return "  " + key + ": {" + merged.join(", ") + "}";
}

function mergeDocument(base, local, host) {
  // Equal documents require no combination. For changed documents, inspect
  // structural bindings even when only one side edited that object; those
  // edits could conflict with another object's changes elsewhere in the file.
  if (local.text === host.text) return local.text;
  const maps = [base, local, host].map(fields);
  if (maps.some(m => !m)) return null;
  const keys = [...maps[0].keys()];
  if (maps.some(m => [...m.keys()].join("\0") !== keys.join("\0"))) return null;
  const merged = [base.lines[0]];
  for (const key of keys) {
    const [b,l,h] = maps.map(m => m.get(key));
    // A different component binding, hierarchy or schema is not a
    // property-independent merge even when other keys don't overlap.
    if (structural.test(key) && l !== h) return null;
    const independentAxes = /^--- !u!4 &-?[1-9][0-9]*$/u.test(base.header) &&
      base.lines[0] === "Transform:" && ["m_LocalPosition", "m_LocalScale"].includes(key);
    const value = choose(b,l,h) ?? (independentAxes ? mergeFlow(key,b,l,h) : null);
    if (value === null) return null;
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
  const value = fields.get(key);
  const match = value && /^  [A-Za-z_][A-Za-z0-9_]*: \{fileID: (0|-?[1-9][0-9]*)\}$/u.exec(value);
  return match?.[1] ?? null;
}

function referenceList(fields, key) {
  const value = fields.get(key);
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

function graph(docs) {
  const nodes = new Map();
  for (const doc of docs) {
    // Stripped Prefab documents and instance modifications have a distinct
    // ownership model. They require native Unity-aware structural validation.
    if (doc.header.endsWith(" stripped") || classId(doc) === "1001") return null;
    const values = fields(doc);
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
      const match = /^ +(?:- (?:[A-Za-z_][A-Za-z0-9_]*: )?|[A-Za-z_][A-Za-z0-9_]*: )\{fileID: (0|-?[1-9][0-9]*)\}$/u.exec(line);
      if (match && match[1] !== "0" && !nodes.has(match[1])) return null;
      // Do not silently ignore an unknown reference encoding (including
      // inline sequences). External canonical PPtrs are not local IDs.
      if (!match && /\bfileID\s*:/u.test(line) &&
          !/^ +(?:- (?:[A-Za-z_][A-Za-z0-9_]*: )?|[A-Za-z_][A-Za-z0-9_]*: )\{fileID: (?:0|-?[1-9][0-9]*), guid: [0-9a-fA-F]{32}, type: [0-9]+\}$/u.test(line))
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

function structuralListKey(doc, key) {
  return (isGameObject(doc) && key === "m_Component") ||
    (isTransform(doc) && key === "m_Children") || (isSceneRoots(doc) && key === "m_Roots");
}

function mergeStructuralSide(base, structure, edit) {
  const baseIds = base.docs.map(objectId), structureIds = structure.docs.map(objectId);
  const b = graph(base.docs), s = graph(structure.docs), e = graph(edit.docs);
  if (!b || !s || !e || !sameOrder(baseIds, edit.docs.map(objectId))) return null;
  if (!sameOrder(baseIds.filter(id => s.has(id)), structureIds.filter(id => b.has(id)))) return null;
  const added = new Set(structureIds.filter(id => !b.has(id)));
  const deleted = new Set(baseIds.filter(id => !s.has(id)));
  if (!added.size && !deleted.size) return null;
  // Membership changes are limited to ordinary GameObjects and their
  // attached components. No scene settings, reparent/reorder, or instance
  // graph rewrite is implied.
  for (const [ids, nodes] of [[added,s],[deleted,b]]) {
    for (const id of ids) {
      const {doc, values} = nodes.get(id);
      if (!isGameObject(doc) && !reference(values, "m_GameObject")) return null;
      for (const key of ["m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset"])
        if (values.has(key) && reference(values, key) !== "0") return null;
    }
  }
  for (const id of baseIds) {
    if (!sameIdentity(b.get(id).doc, e.get(id).doc)) return null;
    if (deleted.has(id) && !sameDocument(b.get(id).doc,e.get(id).doc)) return null;
  }
  const result = [];
  for (const id of structureIds) {
    const node = s.get(id);
    if (added.has(id)) { result.push(node.doc); continue; }
    const original = b.get(id), other = e.get(id);
    if (!sameIdentity(original.doc,node.doc)) return null;
    const keys = [...original.values.keys()];
    if (!sameOrder(keys,[...node.values.keys()]) || !sameOrder(keys,[...other.values.keys()])) return null;
    let membershipChange = false;
    for (const key of keys) {
      const before = original.values.get(key), next = node.values.get(key), edited = other.values.get(key);
      // The property-edit side must not introduce its own hierarchy or
      // ownership change, even if a different object was added/deleted.
      if (structural.test(key) && edited !== before) return null;
      if (before === next || !structural.test(key)) continue;
      if (!structuralListKey(original.doc,key)) return null;
      const beforeRefs = referenceList(original.values,key), afterRefs = referenceList(node.values,key);
      if (!beforeRefs || !afterRefs ||
          !sameOrder(beforeRefs.filter(ref => !deleted.has(ref)), afterRefs.filter(ref => !added.has(ref)))) return null;
      membershipChange = true;
    }
    // Keep the structural change atomic on the affected document, rather
    // than combining edits to a parent/component list with other edits.
    if (membershipChange) {
      if (!sameDocument(original.doc,other.doc)) return null;
      result.push(node.doc);
      continue;
    }
    const text = mergeDocument(original.doc,other.doc,node.doc);
    if (text === null) return null;
    result.push({...node.doc, text, lines: text.split("\n")});
  }
  return graph(result) ? result : null;
}

export function mergeUnityText(baseBytes, localBytes, hostBytes) {
  const parsed = [baseBytes, localBytes, hostBytes].map(parse);
  if (parsed.some(p => !p)) return { state: "unsupported_text" };
  const [base, local, host] = parsed;
  const matches = other => other.docs.length === base.docs.length &&
    other.docs.every((d,i) => sameIdentity(d,base.docs[i]));
  let docs;
  const structuralChange = !matches(local) || !matches(host);
  if (structuralChange) {
    // Preserve the exact order of the structural side. If both sides
    // changed membership, leave the originals for native/explicit merge.
    docs = matches(local) ? mergeStructuralSide(base,host,local) :
      matches(host) ? mergeStructuralSide(base,local,host) : null;
    if (!docs) return { state: "structural_conflict" };
  } else {
    docs = [];
    for (let i = 0; i < base.docs.length; i++) {
      const text = mergeDocument(base.docs[i],local.docs[i],host.docs[i]);
      if (text === null) return { state: "property_conflict" };
      docs.push({...host.docs[i], text});
    }
  }
  const output = ["%YAML 1.1", "%TAG !u! tag:unity3d.com,2011:"];
  for (const doc of docs) output.push(doc.header, doc.text);
  const bytes = Buffer.from((host.bom ? "\uFEFF" : "") + output.join("\n").replaceAll("\n",host.eol) + host.eol);
  return bytes.length <= UNITY_TEXT_MERGE_BYTES ? { state: "merged", bytes, kind: structuralChange ? "object_membership" : "properties" } : { state: "merge_budget" };
}
