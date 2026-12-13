// Narrow inventory of modern text Prefab placements. NOT a YAML
// validator, decorative classification, or loaded-state attestation. Never infer
// a live absolute index from an instance ordinal or matching source GUID.
import { fail } from "./errors.mjs";

function requireShape(ok) {
  if (!ok) fail("wp6_prefab_shape", "Unsupported or inconsistent saved Prefab placement.");
}
function id(s) {
  requireShape(typeof s === "string" && /^-?[1-9]\d{0,18}$/u.test(s) &&
    BigInt(s) >= -(1n << 63n) && BigInt(s) < 1n << 63n);
  return s;
}
function parse(bytes) {
  requireShape(Buffer.isBuffer(bytes) && bytes.length > 0 && bytes.length <= 4 * 1024 * 1024);
  let text;
  try { text = new TextDecoder("utf-8", { fatal: true }).decode(bytes).replaceAll("\r\n", "\n"); }
  catch { requireShape(false); }
  requireShape(text.startsWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- ") &&
    !/[\0\t\r]/u.test(text) && text.split("\n").every(line => line.length <= 8192));
  const docs = new Map(), claims = new Map();
  const parts = text.split(/^--- /mu);
  requireShape(parts.length > 1 && parts.length <= 2049);
  for (const part of parts.slice(1)) {
    const match = /^!u!([1-9]\d{0,9}) &(-?[1-9]\d{0,18})( stripped)?\n(\w+):\n/u.exec(part);
    requireShape(match);
    const [, kind, fileId, stripped, name] = match;
    requireShape(!docs.has(id(fileId)) && (!stripped || kind === "4") &&
      (kind === "4") === (name === "Transform") && (kind === "1") === (name === "GameObject") &&
      (kind === "1001") === (name === "PrefabInstance") &&
      (kind === "1660057539") === (name === "SceneRoots"));
    const body = part.slice(match[0].length);
    requireShape(kind === "1001" || !body.includes("m_SourcePrefab"));
    docs.set(fileId, { kind, fileId, stripped, body });
    if (kind !== "1") continue;
    for (const [, ref] of body.matchAll(/^  - component: \{fileID: (-?\d+)\}$/gmu)) {
      requireShape(!claims.has(id(ref)));
      claims.set(ref, fileId);
    }
  }
  return { docs, claims };
}
function field(doc, key, format) {
  const hits = doc.body.split("\n").filter(line => line.trimStart().startsWith(key + ":"));
  requireShape(hits.length === 1);
  const m = format.exec(hits[0]);
  requireShape(m);
  return m[1];
}
function owner(model, transform) {
  const tr = model.docs.get(transform);
  requireShape(tr?.kind === "4" && !tr.stripped);
  const go = id(field(tr, "m_GameObject", /^  m_GameObject: \{fileID: (-?\d+)\}$/u));
  requireShape(model.docs.get(go)?.kind === "1" && model.claims.get(transform) === go);
  for (const doc of [tr, model.docs.get(go)]) {
    for (const key of ["m_PrefabInstance", "m_PrefabAsset", "m_CorrespondingSourceObject"]) {
      field(doc, key, /^  \w+: \{fileID: 0\}$/u);
    }
  }
  return go;
}
function father(doc) {
  return field(doc, "m_Father", /^  m_Father: \{fileID: (-?\d+)\}$/u);
}
function sourceRoot(model) {
  const roots = [];
  for (const doc of model.docs.values()) {
    requireShape(!doc.stripped && doc.kind !== "1001");
    if (doc.kind === "4" && father(doc) === "0") roots.push(doc.fileId);
  }
  requireShape(roots.length === 1);
  return { sourceTransform: roots[0], sourceOwner: owner(model, roots[0]) };
}

export function inspectSourceRoot(bytes) {
  return sourceRoot(parse(bytes));
}

// A first-placement source probe is deliberately narrower than existing
// placement inventory. No child, nested instance or extra Component document.
// This checks serialized identities only, not the semantics of every field.
export function inspectSingleTransformSource(bytes) {
  const model = parse(bytes);
  requireShape(model.docs.size === 2 && model.claims.size === 1);
  const { sourceTransform, sourceOwner } = sourceRoot(model);
  const go = model.docs.get(sourceOwner), tr = model.docs.get(sourceTransform);
  field(tr, "m_Children", /^  m_Children: \[\]$/u);
  field(go, "m_Component", /^  m_Component:$/u);
  // Admit only flat fields apart from the single Transform claim. Checking
  // just the next line would miss continued lists following a blank line.
  for (const doc of [go, tr]) {
    const keys = new Set();
    const lines = doc.body.split("\n");
    for (let i = 0; i < lines.length; i++) {
      if (!lines[i]) continue;
      const match = /^  (\w+):(?: .*)?$/u.exec(lines[i]);
      requireShape(match && !keys.has(match[1]));
      keys.add(match[1]);
      if (match[1] === "m_Component") {
        requireShape(doc === go && lines[++i] === "  - component: {fileID: " + sourceTransform + "}");
      }
    }
  }
  return { sourceTransform, sourceOwner };
}

// In modern SceneRoots a root Prefab is placed by the instance itself,
// not by a stripped Transform. Ordinary roots still use Transform IDs.
function directRootOrder(model, instances, children) {
  const expected = new Set(), owners = new Set();
  let registry;
  for (const doc of model.docs.values()) {
    requireShape(doc.kind !== "224" && (doc.kind === "1001" || !doc.body.includes("m_RootOrder")));
    if (doc.kind === "1660057539") {
      requireShape(!registry);
      registry = doc;
    } else if (doc.kind === "4" && !doc.stripped) {
      const go = owner(model, doc.fileId);
      requireShape(!owners.has(go));
      owners.add(go);
      const parent = father(doc);
      if (parent === "0") expected.add(doc.fileId);
      else requireShape(id(parent) !== doc.fileId && children.get(doc.fileId)?.parent === parent);
    } else if (instances.get(doc.fileId)?.parent === "0") {
      expected.add(doc.fileId);
    }
  }
  requireShape(registry && expected.size <= 512);
  const lines = registry.body.replace(/\n$/u, "").split("\n");
  requireShape(lines[0] === "  m_ObjectHideFlags: 0" && lines[1] === "  m_Roots:");
  const order = new Map();
  for (const line of lines.slice(2)) {
    const m = /^  - \{fileID: (-?\d+)\}$/u.exec(line);
    requireShape(m && expected.delete(m[1]) && !children.has(m[1]));
    order.set(m[1], order.size);
  }
  requireShape(expected.size === 0);
  return order;
}

// Some Unity 6 files retain a root order override alongside SceneRoots.
// Never derive order from it. Accept only a single, redundant direct-root
// hint and carry its exact target into the signed source Transform check.
function directOrderHint(doc, guid, slot) {
  if (!doc.body.includes("m_RootOrder")) return {};
  requireShape(doc.body.indexOf("m_RootOrder") === doc.body.lastIndexOf("m_RootOrder"));
  field(doc, "m_Modification", /^  m_Modification:$/u);
  field(doc, "m_Modifications", /^    m_Modifications:$/u);
  const header = "  m_Modification:\n    serializedVersion: 3\n" +
    "    m_TransformParent: {fileID: 0}\n    m_Modifications:\n";
  const list = doc.body.split(header)[1]?.split(/^  (?:  )?\w+:/mu, 1)[0];
  const entry = list?.split(/^    - /mu).slice(1).find(row => row.includes("m_RootOrder"));
  const target = /^target: \{fileID: (-?\d+), guid: ([0-9a-f]{32}),(?: |\n        )type: 3\}\n/u.exec(entry);
  requireShape(target && target[2] === guid && entry.slice(target[0].length) ===
    "      propertyPath: m_RootOrder\n      value: " + slot + "\n      objectReference: {fileID: 0}\n");
  return { sourceTransform: id(target[1]) };
}

export function inspectPrefabSlots(bytes) {
  const model = parse(bytes);
  const instances = new Map(), aliases = new Map(), children = new Map();
  for (const doc of model.docs.values()) {
    if (doc.kind === "1001") {
      const guid = field(doc, "m_SourcePrefab", /^  m_SourcePrefab: \{fileID: 100100000, guid: ([a-f0-9]{32}), type: 3\}$/u);
      const parent = field(doc, "m_TransformParent", /^    m_TransformParent: \{fileID: (-?\d+)\}$/u);
      if (parent !== "0") {
        id(parent);
        // Legacy hints can conflict with m_Children; do not infer precedence.
        requireShape(!doc.body.includes("m_RootOrder"));
      }
      requireShape(guid !== "0".repeat(32) && instances.size < 512);
      instances.set(doc.fileId, { parent, guid });
    } else if (doc.stripped) {
      const alias = /^  m_CorrespondingSourceObject: \{fileID: (-?\d+), guid: ([0-9a-f]{32}),(?: |\n    )type: 3\}\n  m_PrefabInstance: \{fileID: (-?\d+)\}\n  m_PrefabAsset: \{fileID: 0\}\n?$/u.exec(doc.body);
      requireShape(alias && !aliases.has(id(alias[3])));
      aliases.set(alias[3], { alias: doc.fileId, guid: alias[2], sourceTransform: id(alias[1]) });
    } else if (doc.kind === "4") {
      field(doc, "m_Children", /^  m_Children:(?: \[\])?$/u);
      const lines = doc.body.split("\n");
      const i = lines.indexOf("  m_Children:");
      if (i < 0) continue;
      let slot = 0;
      for (const line of lines.slice(i + 1)) {
        if (/^  \w+:/u.test(line)) break;
        if (!line.trim()) continue;
        const m = /^  - \{fileID: (-?\d+)\}$/u.exec(line);
        requireShape(m && !children.has(id(m[1])) && children.size < 2048);
        children.set(m[1], { parent: doc.fileId, slot: slot++ });
      }
      requireShape(slot > 0);
    }
  }
  const direct = [...instances.values()].filter(x => x.parent === "0").length;
  requireShape(instances.size > 0 && aliases.size === instances.size - direct);
  const roots = direct ? directRootOrder(model, instances, children) : new Map();
  const counts = new Map();
  for (const { parent, slot } of children.values()) counts.set(parent, slot + 1);
  const parents = new Map(), occupied = new Set(), slots = [], ordinarySlots = [];
  for (const [instance, { parent, guid }] of instances) {
    if (parent === "0") {
      const slot = roots.get(instance);
      slots.push({ instance, guid, parent, parentOwner: null, alias: null, slot,
        ...directOrderHint(model.docs.get(instance), guid, slot) });
      continue;
    }
    const alias = aliases.get(instance);
    requireShape(alias?.guid === guid && children.get(alias.alias)?.parent === parent);
    requireShape(counts.get(parent) <= 512);
    if (!parents.has(parent)) parents.set(parent, owner(model, parent));
    occupied.add(alias.alias);
    slots.push({ instance, ...alias, parent, parentOwner: parents.get(parent), slot: children.get(alias.alias).slot });
  }
  // With only parented Prefabs, directRootOrder never ran. A saved child
  // can name this parent even when its m_Children list omits the child.
  // That would shift every later absolute slot, including Prefab placements.
  if (!direct) {
    for (const doc of model.docs.values()) {
      if (doc.stripped || (doc.kind !== "4" && doc.kind !== "224")) continue;
      const parent = father(doc);
      if (parents.has(parent)) requireShape(children.get(doc.fileId)?.parent === parent);
    }
  }
  // A child may also parent another group, but its owner must be unique to that Transform.
  const owners = new Map(Array.from(parents, ([tr, go]) => [go, tr]));
  requireShape(owners.size === parents.size);
  // Ordinary siblings also take absolute positions. Never silently skip one
  // whose reverse parent or ordinary GameObject ownership does not agree.
  for (const [ordinaryTransform, { parent, slot }] of children) {
    if (!parents.has(parent) || occupied.has(ordinaryTransform)) continue;
    const ordinaryOwner = owner(model, ordinaryTransform);
    requireShape(ordinaryTransform !== parent && father(model.docs.get(ordinaryTransform)) === parent);
    requireShape(!owners.has(ordinaryOwner) || owners.get(ordinaryOwner) === ordinaryTransform);
    owners.set(ordinaryOwner, ordinaryTransform);
    ordinarySlots.push({ parent, parentOwner: parents.get(parent), slot, ordinaryTransform, ordinaryOwner });
  }
  for (const [ordinaryTransform, slot] of roots) {
    if (instances.has(ordinaryTransform)) continue;
    ordinarySlots.push({ parent: "0", parentOwner: null, slot, ordinaryTransform,
      ordinaryOwner: owner(model, ordinaryTransform) });
  }
  return { slots, ordinarySlots };
}
