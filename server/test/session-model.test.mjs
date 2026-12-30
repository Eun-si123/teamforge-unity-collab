import assert from "node:assert/strict";
import test from "node:test";
import { DEFAULTS } from "../src/config.mjs";
import { HELLO_CAPABILITIES } from "../src/hello-negotiation.mjs";
import { hierarchySnapshotAdmissionByteLength, hierarchySnapshotMessage, snapshotAdmissionByteLength } from "../src/hierarchy-model.mjs";
import { captureRealtimeCheckpoint, createSessionAuthority, makeSessionKey, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";
import { shiftedRows } from "../test-support/shifted-rows.mjs";

// Three Editors make random edits, some of them late, and leave, return and
// find the Coordinator restarted (#1143). After every step an Editor that only
// applied what it was sent has what a new one is given, and the Session can be
// saved and opened again. A failure names its seed and step.
const key = row => JSON.stringify([row.sceneId, row.objectId]);
// How a Prefab part was first built is of no use to an Editor that has it.
const built = ({ prefabChildScale: _scale, prefabChildActive: _active, ...row }) => row;
const sorted = rows => [...rows].sort((left, right) => key(left) < key(right) ? -1 : 1);

function generator(seed) {
  let value = seed;
  return limit => {
    value = (Math.imul(value, 1664525) + 1013904223) >>> 0;
    return Math.floor((value / 2 ** 32) * limit);
  };
}

function run(seed) {
  const next = generator(seed), pick = list => list[next(list.length)], chance = percent => next(100) < percent;
  const config = { ...DEFAULTS, maxHierarchyTombstones: pick([4, 9_999]), maxHierarchyDepth: pick([5, 256]), maxHierarchyObjects: pick([20, 60]),
    ...(chance(50) ? { maxHierarchySnapshotBytes: 8_000 + next(20_000), maxHierarchyAssembledBytes: undefined } : {}) };
  const sessionKey = makeSessionKey("project", "session");
  let count = 0, now = 1_000, authority = createSessionAuthority(config);
  const replica = { rows: new Map(), locks: new Map(), revision: -1 };
  const editors = ["a", "b", "observer"].map(userId => ({ userId }));

  function deliver(effects) {
    const observer = editors.at(-1).connectionId;
    for (const effect of effects) {
      const message = effect.message;
      if (!message || !(effect.connectionId === observer || effect.connectionIds?.includes(observer))) continue;
      if (message.type === "hierarchy_snapshot") replica.rows = new Map(message.objects.map(row => [key(row), row]));
      if (message.type === "transform_snapshot") replica.locks = new Map(message.locks.map(lock => [key(lock), lock]));
      if (message.type.endsWith("_snapshot")) replica.revision = message.serverRevision ?? replica.revision;
      if (message.type === "lock_state_changed") replica.locks.set(key(message.lockState), message.lockState);
      if (message.type === "lock_released") replica.locks.delete(key(message));
      if (!["hierarchy_applied", "transform_applied"].includes(message.type)) continue;
      assert.equal(message.serverRevision, ++replica.revision, "no revision is skipped or repeated");
      const shifted = shiftedRows(replica.rows.values(), message);
      for (const objectId of message.deletedObjectIds ?? []) replica.rows.delete(key({ ...message, objectId }));
      for (const row of [...shifted, ...message.changedObjects ?? []]) replica.rows.set(key(row), row);
      const moved = message.type === "transform_applied" && replica.rows.get(key(message));
      if (!moved) continue;
      const { localPosition, localRotation, localScale, hasRectLayout, rectLayout } = message;
      const { hasRectLayout: _had, rectLayout: _was, ...row } = moved;
      replica.rows.set(key(row), { ...row, localPosition, localRotation, localScale, ...(hasRectLayout ? { hasRectLayout, rectLayout } : {}) });
    }
  }
  function join(editor) {
    // Older Editors, which are refused more, are in some of the Sessions.
    const isWhole = seed % 3 !== 0 || editor.userId === "observer";
    Object.assign(editor, Object.fromEntries(HELLO_CAPABILITIES.map(name => [name, isWhole || name === "supportsHierarchySync" || next(100) < 93])), { connectionId: `${editor.userId}-${++count}`,
      userName: editor.userId, userColor: "#336699", projectId: "project", sessionId: "session", sessionKey });
    deliver(authority.dispatch({ type: "register_presence", connection: editor, requestId: "hello", nowUnixMs: now }).effects);
  }
  const vector = () => ({ x: next(99) / 4, y: next(9), z: -next(9) });
  const pose = () => ({ localPosition: vector(), localRotation: { x: 0, y: next(9) / 9, z: 0, w: 1 }, localScale: vector() });
  const layout = () => ({ hasRectLayout: true, rectLayout: { anchoredPosition: vector(), anchorMin: { x: 0, y: 0 }, anchorMax: { x: 1, y: 1 },
    pivot: { x: 0, y: 0 }, sizeDelta: { x: next(99), y: 1 } } });
  const newId = () => `tf:${(++count).toString(16).padStart(32, "0")}`;
  const component = () => {
    const amount = next(3), whole = chance(50) || amount === 0;
    return Array.from({ length: whole ? Math.max(amount, 1) : 1 }, (_, index) => ({ type: "Game.Sign, Assembly-CSharp", index, count: amount, ...(whole ? { whole } : {}),
      values: amount === 0 ? [] : [{ path: "m_Text", kind: "text", value: "가".repeat(next(99)) }] }));
  };
  const part = (objectId, parentObjectId, siblingIndex) => ({ objectId, name: "Part", parentObjectId, siblingIndex, activeState: "inactive", ...pose() });

  editors.forEach(join);
  for (let step = 0; step < 120; step += 1) {
    now += next(3_000);
    const session = authority.sessions.get(sessionKey), editor = editors[next(2)], rows = [...session.hierarchyObjects.values()], target = pick(rows);
    const send = (type, fields) => deliver(authority.dispatch({ type, connection: editor, nowUnixMs: now,
      message: { requestId: `request-${++count}`, userId: editor.userId, sceneId, objectId: target?.objectId, ...fields } }).effects);
    const edit = (kind, fields) => send("hierarchy_operation", { kind, operationId: `operation-${++count}`,
      baseRevision: Math.max(0, session.revision - (chance(80) ? 0 : next(4))), ...fields });
    // One of two Scenes.
    const sceneId = target?.sceneId ?? "scene";
    const parentObjectId = chance(50) ? pick(rows)?.objectId ?? "" : "", place = { parentObjectId, siblingIndex: next(4), ...pose() };
    const [first, second, root] = [newId(), newId(), newId()];
    const move = () => { send("lock_request"); send("transform_update", { operationId: `operation-${++count}`, baseRevision: session.revision, ...pose(), ...(chance(40) ? layout() : {}) }); };
    if (step < 2) send("hierarchy_seed", { sceneId: ["scene", "another"][step], baseRevision: session.revision, objects: ["Floor", "Lamp"].map((name, siblingIndex) => ({ objectId: name + step, name, parentObjectId: "", siblingIndex, ...pose() })) });
    else if (chance(5)) join(pick(editors));
    else if (chance(3)) {
      authority = createSessionAuthority(config);
      authority.sessions.set(sessionKey, restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), config));
      editors.forEach(join);
    } else if (!target || chance(25)) edit("create_object", { ...(chance(20) ? { sceneId: "another" } : {}), objectId: root, name: "New", ...place, ...(chance(50) ? {} : { prefabAssetGuid: "1".repeat(32),
      prefabSourceOrderHash: "a6".repeat(32), prefabParts: [part(first, root, 0), part(second, first, 0)], prefabChildScaleIds: [first], prefabChildActiveIds: [second] }) });
    else pick([move, move, move, () => edit("delete_object", target.prefabPart ? { prefabOverrides: true } : {}), () => edit("reparent_object", place),
      () => edit("reorder_sibling", { siblingIndex: next(5) }), () => edit("rename_object", { name: "이름".repeat(1 + next(9)) }),
      () => edit("set_active_state", { activeState: pick(["active", "inactive"]) }),
      () => edit("set_object_settings", { tag: pick(["Untagged", "Player"]), layer: next(32), staticFlags: next(9) }), () => edit("set_materials", { hasMaterials: true, materials: [""] }), () => edit("set_component_edits", { hasComponentEdits: true, componentEdits: component() })])();

    const live = authority.sessions.get(sessionKey), snapshot = hierarchySnapshotMessage(live), at = `seed ${seed}, step ${step}`;
    assert.deepEqual(sorted(replica.rows.values()).map(built), sorted(snapshot.objects).map(built), at);
    assert.deepEqual(sorted(replica.locks.values()), sorted(live.locks.values()), at);
    assert.equal(replica.revision, live.revision, at);
    assert.equal(hierarchySnapshotAdmissionByteLength(live), snapshotAdmissionByteLength(snapshot), at);
    const saved = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(live)));
    assert.deepEqual(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(restoreRealtimeCheckpoint(saved, config)))), saved, at);
  }
  return authority.sessions.get(sessionKey).revision;
}

test("Editors that apply random edits in order end with the saved Session's state (#1143)", () => {
  let edits = 0;
  for (let seed = 1; seed <= 12; seed += 1) edits += run(seed);
  assert.ok(edits > 400, `${edits} edits were accepted`);
});
