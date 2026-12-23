// Canonical Unity 6 PrefabInstance property overrides. Preserve original
// row text; no source Prefab mutation or arbitrary YAML reserialization.
const sourceRef = /^\{fileID: (-?[1-9][0-9]{0,18}), guid: ([0-9a-fA-F]{32}), type: 3\}$/u;
const objectRef = /^\{fileID: (0|-?[1-9][0-9]{0,18})(?:, guid: [0-9a-fA-F]{32}, type: [0-9]+)?\}$/u;
const pathPattern = /^[A-Za-z_][A-Za-z0-9_.\[\]]{0,511}$/u;
const number = /^-?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$/u;
const withinId = id => BigInt(id) >= -9223372036854775808n && BigInt(id) <= 9223372036854775807n;
const equal = (a,b) => a === b;
const choose = (b,l,h) => equal(l,h) ? l : equal(b,l) ? h : equal(b,h) ? l : undefined;

function readInstance(text, sources, localIds) {
  const lines = text.split("\n");
  // Modern v2/v3 structure, no structural override changes in this merge.
  if (lines[0] !== "PrefabInstance:" ||
      !/^  m_ObjectHideFlags: [0-9]+$/u.test(lines[1] ?? "") ||
      lines[2] !== "  serializedVersion: 2" ||
      lines[3] !== "  m_Modification:" || lines[4] !== "    serializedVersion: 3") return null;
  const parent = /^    m_TransformParent: \{fileID: (0|-?[1-9][0-9]{0,18})\}$/u.exec(lines[5] ?? "");
  if (!parent || (parent[1] !== "0" && !localIds.has(parent[1]))) return null;
  const last = /^  m_SourcePrefab: (\{.*\})$/u.exec(lines.at(-1) ?? "");
  const source = last && sourceRef.exec(last[1]);
  if (!source || source[1] !== "100100000") return null;
  const guid = source[2].toLowerCase(), schema = sources.get(guid);
  if (!schema) return null;
  let i = 6;
  const rows = new Map();
  if (lines[i] === "    m_Modifications: []") i++;
  else if (lines[i++] === "    m_Modifications:") {
    while (lines[i]?.startsWith("    - target: ")) {
      const target = sourceRef.exec(lines[i].slice("    - target: ".length));
      const prop = /^      propertyPath: (.+)$/u.exec(lines[i+1] ?? "");
      const value = /^      value:(?: (.*))?$/u.exec(lines[i+2] ?? "");
      const ref = /^      objectReference: (\{.*\})$/u.exec(lines[i+3] ?? "");
      const ptr = ref && objectRef.exec(ref[1]);
      if (!target || target[2].toLowerCase() !== guid || !withinId(target[1]) || !schema.has(target[1]) ||
          !prop || !pathPattern.test(prop[1]) || !value || !ptr || !withinId(ptr[1])) return null;
      if (!ref[1].includes(",") && ptr[1] !== "0" && !localIds.has(ptr[1])) return null;
      const raw = value[1] ?? "";
      if (ptr[1]!=="0" && raw!=="") return null;
      // Ambiguous multiline or collection scalar encodings aren't decoded.
      if (/^[|>{[]/u.test(raw) ||
          (raw.startsWith('"') && !/^"(?:[^"\\]|\\.)*"$/u.test(raw)) ||
          (raw.startsWith("'") && !/^'(?:[^']|'')*'$/u.test(raw))) return null;
      const key = target[1] + "\0" + prop[1];
      if (rows.has(key)) return null;
      rows.set(key,{target:target[1],property:prop[1],value:raw,reference:ref[1],
        raw:lines.slice(i,i+4).join("\n"),kind:schema.get(target[1]).kind});
      i+=4;
    }
    if (!rows.size) return null;
  } else return null;
  const tail = lines.slice(i);
  // Added/removed objects and component relationships require a separate
  // instance graph contract. Do not combine them with property edits.
  if (tail.length !== 5 || !["m_RemovedComponents","m_RemovedGameObjects","m_AddedGameObjects","m_AddedComponents"]
      .every((key,index)=>tail[index] === "    "+key+": []")) return null;
  return {head:lines.slice(0,6).join("\n"),tail:tail.join("\n"),rows};
}

const geometryTarget = row => row.kind === "BoxCollider" || row.kind === "SphereCollider" || row.kind === "CapsuleCollider";
function colliderGroup(row) {
  if(row.reference !== "{fileID: 0}" || row.value.length>64 || !number.test(row.value) ||
      !Number.isFinite(Math.fround(Number(row.value)))) return null;
  if(row.property==="m_Enabled") return /^[01]$/u.test(row.value) ? "colliderEnabled" : null;
  if(/^m_Center\.[xyz]$/u.test(row.property)) return "center";
  if(row.kind==="CapsuleCollider" && row.property==="m_Direction") return /^[012]$/u.test(row.value) ? "shape" : null;
  if(Number(row.value)>=0 && (row.kind==="BoxCollider" ? /^m_Size\.[xyz]$/u.test(row.property)
    : row.property==="m_Radius" || (row.kind==="CapsuleCollider" && row.property==="m_Height"))) return "shape";
  return null;
}

// A whole-value or unreadable component override makes independent axes on
// this exact placed target/vector ambiguous, even when that row is unchanged.
const transformVectorPath = /^(m_LocalPosition|m_LocalScale|m_LocalRotation|m_LocalEulerAnglesHint)(?:[.\[]|$)/u;
function transformVector(row) {
  if (row.kind!=="Transform") return undefined;
  const key=transformVectorPath.exec(row.property)?.[1];
  // Unity persists the quaternion and its Inspector Euler hint together.
  return key==="m_LocalRotation" || key==="m_LocalEulerAnglesHint" ? "rotation" : key;
}

function overrideGroup(row, stableTagManager) {
  if(geometryTarget(row)) return colliderGroup(row);
  if (row.kind === "Transform" && row.reference === "{fileID: 0}" && number.test(row.value) &&
      Number.isFinite(Math.fround(Number(row.value)))) {
    if (/^m_Local(?:Position|Scale)\.[xyz]$/u.test(row.property))
      return row.property;
    if (/^(?:m_LocalRotation\.[xyzw]|m_LocalEulerAnglesHint\.[xyz])$/u.test(row.property)) return "rotation";
  }
  if (row.kind === "GameObject" && row.reference === "{fileID: 0}") {
    // A whole Inspector field is atomic, including the Static bitmask.
    // Keep references, unknown Components and noncanonical encodings opaque.
    if (row.property === "m_StaticEditorFlags" && /^(?:0|[1-9][0-9]{0,9})$/u.test(row.value) &&
        Number(row.value) <= 0x7fffffff) return row.property;
    if (stableTagManager && row.property === "m_Layer" && /^(?:[0-9]|[12][0-9]|3[01])$/u.test(row.value))
      return row.property;
    if (stableTagManager && row.property === "m_TagString" && row.value.length <= 128 &&
        /^[\p{L}_][\p{L}\p{N}_ -]*$/u.test(row.value) && !row.value.endsWith(" ")) return row.property;
    if (row.property === "m_Name" || (row.property === "m_IsActive" && /^[01]$/u.test(row.value)))
      return row.property;
  }
  return null;
}

export function mergePrefabOverrides(base,local,host,sources,localIds,stableTagManager = false,
  tagLayerDonors = {local:stableTagManager,host:stableTagManager}) {

  const parsed = [base,local,host].map(text=>readInstance(text,sources,localIds));
  if (parsed.some(row=>!row)) return null;
  const [b,l,h] = parsed;
  // Do not interpret an axis override in isolation when another row on that
  // component could override the whole value, even if the other row is unchanged.
  const opaqueTargets=new Set();
  const opaqueVectors=new Set();
  for(const frame of parsed) for(const row of frame.rows.values()) {
    if(geometryTarget(row) && !colliderGroup(row)) opaqueTargets.add(row.target);
    const vector=transformVector(row);
    if(vector && !overrideGroup(row,stableTagManager)) opaqueVectors.add(row.target+"\0"+vector);
  }
  const group=row=>{
    const vector=transformVector(row);
    if(opaqueTargets.has(row.target) || (vector && opaqueVectors.has(row.target+"\0"+vector))) return null;
    return overrideGroup(row,stableTagManager);
  };
  if (l.head!==b.head || h.head!==b.head || l.tail!==b.tail || h.tail!==b.tail) return null;
  const keys = new Set([...b.rows.keys(),...l.rows.keys(),...h.rows.keys()]);
  const changed = new Map();
  const merged = new Map();
  for (const key of keys) {
    const entries = [b,l,h].map(r=>r.rows.get(key));
    const [before,left,right] = entries.map(r=>r?.raw ?? null);
    const picked = choose(before,left,right);
    if (picked === undefined) return null;
    if (picked!==null) merged.set(key,entries.find(r=>r?.raw===picked));
    if (left===before && right===before) continue;
    const row = entries.find(Boolean);
    // An existing numeric layer or tag override can change independently of
    // an edit on a different target. Its meaning (including a revert to the
    // source default) must still come from the candidate's project settings.
    if (picked!==before && row.kind==="GameObject" &&
        (row.property==="m_TagString" || row.property==="m_Layer") &&
        !(tagLayerDonors.local && picked===left) && !(tagLayerDonors.host && picked===right)) return null;
    const groups = entries.filter(Boolean).map(group);
    const kind = groups[0] && groups.every(g=>g===groups[0]) ? groups[0] : null;
    if (!changed.has(row.target)) changed.set(row.target,[]);
    changed.get(row.target).push({left:left!==before,right:right!==before,equal:left===right,group:kind});
  }
  // Unknown coupled properties and quaternion/Euler overrides are atomic
  // per target/group. Identical edits alone do not cause a conflict.
  for (const rows of changed.values()) {
    const left = rows.filter(r=>r.left&&!r.equal),right = rows.filter(r=>r.right&&!r.equal);
    // Treat a checkbox-only change (including Revert to source) independently
    // of the other donor's complete geometry; do not split a compound edit.
    if (left.length && right.length && [left,right].some(side=>
        side.length>1 && side.some(r=>r.group==="colliderEnabled"))) return null;
    if (left.length && right.length &&
        (left.some(r=>!r.group)||right.some(r=>!r.group)||
          left.some(r=>right.some(other=>other.group===r.group)))) return null;
  }
  const baseKeys = [...b.rows.keys()];
  // Existing override relative order is stable; new rows use Host order,
  // then Guest order. An unknown property addition may depend on list order;
  // two-sided distinct new unknown entries aren't synthesized.
  for (const side of [l,h]) {
    const actual=[...side.rows.keys()].filter(key=>b.rows.has(key));
    if (actual.join("\n")!==baseKeys.filter(key=>side.rows.has(key)).join("\n")) return null;
  }
  const newLeft=[...l.rows.keys()].filter(key=>!b.rows.has(key)&&!h.rows.has(key));
  const newRight=[...h.rows.keys()].filter(key=>!b.rows.has(key)&&!l.rows.has(key));
  if (newLeft.length&&newRight.length&&[...newLeft,...newRight].some(key=>!group(merged.get(key)))) return null;
  // Preserve exact one-sided order; for two-sided merges keep Host order
  // and append Guest-only rows. Do not move an unknown new Guest row
  // relative to Host rows when the other side also changed overrides.
  const signature = value => [...value.rows.values()].map(row=>row.raw).join("\n");
  const oneSidedLocal = signature(h)===signature(b);
  const oneSidedHost = signature(l)===signature(b);
  if (!oneSidedLocal && !oneSidedHost && newLeft.some(key=>!group(merged.get(key)))) return null;
  const order=[...new Set(oneSidedLocal?[...l.rows.keys()]:[...h.rows.keys(),...l.rows.keys()])].filter(key=>merged.has(key));
  // Do not move surviving Host rows. A Guest-only addition is appended.
  const body=order.length ? "    m_Modifications:\n"+order.map(key=>merged.get(key).raw).join("\n") : "    m_Modifications: []";
  return b.head+"\n"+body+"\n"+b.tail;
}
