// Source-preserving three-way merge for canonical Unity serialized text.
// No YAML reserialization (large fileIDs and unknown properties stay exact).
// This is a recovery candidate, not UnityYAMLMerge or an import validator.
const header = /^--- !u!([0-9]+) &(-?[1-9][0-9]*)( stripped)?$/u;
const property = /^  ([A-Za-z_][A-Za-z0-9_]*):(?: |$)/u;
const structural = /^(?:serializedVersion|m_(?:Script|CorrespondingSourceObject|PrefabInstance|PrefabAsset|GameObject|Father|Children|Component|RootOrder|TransformParent|Modification|SourcePrefab))$/u;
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
    const value = choose(b,l,h) ?? mergeFlow(key,b,l,h);
    if (value === null) return null;
    merged.push(value);
  }
  return merged.join("\n");
}

export function mergeUnityText(baseBytes, localBytes, hostBytes) {
  const parsed = [baseBytes, localBytes, hostBytes].map(parse);
  if (parsed.some(p => !p)) return { state: "unsupported_text" };
  const [base, local, host] = parsed;
  // Object creation/deletion/reorder needs hierarchy and reference merge.
  // Do not invent an ordering or resurrect a deleted object.
  if ([local,host].some(p => p.docs.length !== base.docs.length ||
      p.docs.some((d,i) => d.header !== base.docs[i].header || d.lines[0] !== base.docs[i].lines[0])))
    return { state: "structural_conflict" };
  const output = ["%YAML 1.1", "%TAG !u! tag:unity3d.com,2011:"];
  for (let i = 0; i < base.docs.length; i++) {
    const text = mergeDocument(base.docs[i],local.docs[i],host.docs[i]);
    if (text === null) return { state: "property_conflict" };
    output.push(host.docs[i].header, text);
  }
  const bytes = Buffer.from((host.bom ? "\uFEFF" : "") + output.join("\n").replaceAll("\n",host.eol) + host.eol);
  return bytes.length <= UNITY_TEXT_MERGE_BYTES ? { state: "merged", bytes } : { state: "merge_budget" };
}
