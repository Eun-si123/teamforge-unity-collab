import assert from "node:assert/strict";
import test from "node:test";
import { mkdtemp, rm } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { openDurableSessionStore } from "../src/durable-session-store.mjs";
import { DEFAULTS } from "../src/config.mjs";
import { hierarchySnapshotAdmissionByteLength, hierarchySnapshotMessage, requiresHierarchyObjectSettings, snapshotAdmissionByteLength,
  validateHierarchyOperation } from "../src/hierarchy-model.mjs";
import {
  captureRealtimeCheckpoint,
  createSessionAuthority,
  makeSessionKey,
  restoreRealtimeCheckpoint,
} from "../src/session-authority.mjs";

// A Prefab instance placed during the Session reaches every Editor as one
// create that names the asset and lists the objects Unity builds for it, in
// the asset's order (#1143, #600).
const config = Object.freeze({ ...DEFAULTS });
const guid = "0123456789abcdef0123456789abcdef";
const id = (digit) => `tf:${digit.repeat(32)}`;
const rootId = id("a");
const key = (objectId) => JSON.stringify(["scene", objectId]);

function connection(overrides = {}) {
  const value = {
    connectionId: "connection-a", supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsRectTransformLayout: true, supportsPrefabInstanceCreate: true, supportsHierarchyActiveState: true,
    supportsHierarchyObjectSettings: true, userId: "editor-a", userName: "Editor A",
    userColor: "#336699", projectId: "project-a", sessionId: "session-a", ...overrides,
  };
  value.sessionKey = makeSessionKey(value.projectId, value.sessionId);
  return value;
}

const pose = () => ({
  localPosition: { x: 1, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
});
const part = (objectId, parentObjectId, siblingIndex, name, extra = {}) =>
  ({ objectId, name, parentObjectId, siblingIndex, ...pose(), ...extra });
// Root > Body > Wheel, and Root > Light.
const parts = () => [
  part(id("b"), rootId, 0, "Body"),
  part(id("c"), id("b"), 0, "Wheel", { activeState: "inactive" }),
  part(id("d"), rootId, 1, "Light", { tag: "Untagged", layer: 4, staticFlags: 0 }),
];

function setup(editor = connection()) {
  const authority = createSessionAuthority(config);
  authority.dispatch({ type: "register_presence", connection: editor, requestId: "hello", nowUnixMs: 1_000 });
  const session = authority.sessions.get(editor.sessionKey);
  authority.dispatch({ type: "hierarchy_seed", connection: editor, nowUnixMs: 2_000,
    message: { requestId: "seed", userId: editor.userId, sceneId: "scene", baseRevision: 0, objects: [] } });
  const operation = (operationId, kind, fields, sender = editor) => authority.dispatch({
    type: "hierarchy_operation", connection: sender, nowUnixMs: 3_000,
    message: { requestId: operationId, operationId, userId: sender.userId, sceneId: "scene",
      baseRevision: session.revision, kind, ...fields },
  });
  const place = (operationId = "place", fields = {}, sender = editor) => operation(operationId, "create_object", {
    objectId: rootId, name: "Car", parentObjectId: "", siblingIndex: 0, ...pose(),
    prefabAssetGuid: guid, prefabParts: parts(), ...fields }, sender);
  return { authority, session, operation, place };
}

test("a placed Prefab instance commits its root and every part in one revision (#1143)", () => {
  const { session, place } = setup();
  const applied = place().effects.at(-1).message;
  assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, session.revision, "one revision for the whole instance");
  const byId = new Map(applied.changedObjects.map((row) => [row.objectId, row]));
  assert.equal(byId.get(rootId).prefabAssetGuid, guid);
  assert.deepEqual([id("b"), id("c"), id("d")].map((objectId) => byId.get(objectId).prefabPart), [true, true, true]);
  assert.equal(byId.get(id("c")).parentObjectId, id("b"));
  assert.equal(byId.get(id("d")).siblingIndex, 1);
  assert.equal(byId.get(id("c")).activeState, "inactive");
  assert.equal(byId.get(id("d")).layer, 4);
  assert.equal(session.hierarchyObjects.size, 4);

  const snapshot = hierarchySnapshotMessage(session);
  assert.equal(snapshot.objects.find((row) => row.objectId === rootId).prefabAssetGuid, guid);
  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), config);
  assert.equal(restored.hierarchyObjects.get(key(id("b"))).prefabPart, true);
  assert.equal(restored.hierarchyObjects.get(key(rootId)).prefabAssetGuid, guid);

  const broken = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  broken.hierarchy.objects.find((row) => row.objectId === rootId).prefabAssetGuid = "not-a-guid";
  assert.throws(() => restoreRealtimeCheckpoint(broken, config), /invalid object record/);
});

test("a disabled Prefab root keeps descendant activeSelf after checkpoint, and never commits beside a legacy Editor", () => {
  const editor = connection({ supportsHierarchyActiveState: true });
  const fields = { activeState: "inactive", prefabParts: [
    part(id("b"), rootId, 0, "Still active", { activeState: "active" }),
    part(id("c"), rootId, 1, "Already inactive", { activeState: "inactive" }),
  ] };
  const { place, session } = setup(editor);
  const accepted = place("disable", fields).effects.at(-1).message;
  assert.equal(accepted.type, "hierarchy_applied");
  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), config);
  assert.equal(restored.hierarchyObjects.get(key(rootId)).activeState, "inactive");
  assert.equal(restored.hierarchyObjects.get(key(id("b"))).activeState, "active");
  assert.equal(restored.hierarchyObjects.get(key(id("c"))).activeState, "inactive");

  const blocked = setup(editor);
  const legacy = connection({ connectionId: "legacy", userId: "legacy", supportsHierarchyActiveState: false });
  blocked.authority.dispatch({ type: "register_presence", connection: legacy, requestId: "legacy", nowUnixMs: 2_100 });
  const revision = blocked.session.revision;
  // Isolate the root: no inactive child can be the reason for refusal.
  const onlyRootInactive = { ...fields, prefabParts: [fields.prefabParts[0]] };
  assert.equal(blocked.place("disable", onlyRootInactive).effects[0].message.reason, "hierarchy_active_state_peer_unsupported");
  assert.equal(blocked.session.revision, revision);
  assert.equal(blocked.session.hierarchyObjects.size, 0);
});

test("Prefab part flags use the same sender, present-peer and stored-state capability gates as the root", () => {
  for (const [capability, fields, denial, conflict] of [
    ["supportsHierarchyActiveState", {activeState:"inactive"}, "hierarchy_active_state_not_negotiated", "hierarchy_active_state_peer_unsupported"],
    ["supportsHierarchyObjectSettings", {tag:"Player",layer:3,staticFlags:0}, "hierarchy_object_settings_not_negotiated", "hierarchy_object_settings_peer_unsupported"],
  ]) {
    const payload={prefabParts:[part(id("b"),rootId,0,"Child",fields)]};
    const bare=connection({[capability]:false});
    const refusedSender=setup(bare);
    const missing=refusedSender.place("no-cap",payload).effects[0].message;
    assert.equal(missing.code,denial,JSON.stringify(missing));
    assert.equal(refusedSender.session.revision,0);
    const mixed=setup();
    mixed.authority.dispatch({type:"register_presence",connection:connection({connectionId:"legacy",userId:"legacy",[capability]:false}),requestId:"legacy",nowUnixMs:2001});
    const denied=mixed.place("no-peer",payload).effects[0].message;
    assert.equal(denied.reason,conflict,JSON.stringify(denied));
    assert.equal(mixed.session.revision,0);
    assert.equal(mixed.session.hierarchyObjects.size,0);
    assert.equal(mixed.session.operations.size,0);
    const modern=setup();
    const accepted=modern.place("modern",payload).effects.at(-1).message;
    assert.equal(accepted.type,"hierarchy_applied",JSON.stringify(accepted));
    const check=rows=>{
      const child=rows.find(row=>row.objectId===id("b"));
      const root=rows.find(row=>row.objectId===rootId);
      assert.equal(root.activeState,undefined);
      assert.equal(root.objectSettingsChanged,undefined);
      for(const [k,v] of Object.entries(fields)) assert.equal(child[k],v);
      assert.equal(child.objectSettingsChanged,capability==="supportsHierarchyObjectSettings"?true:undefined);
    };
    check(accepted.changedObjects);
    const stored=JSON.parse(JSON.stringify(captureRealtimeCheckpoint(modern.session)));
    check(hierarchySnapshotMessage(restoreRealtimeCheckpoint(stored,config)).objects);
    if(capability==="supportsHierarchyObjectSettings") {
      // Older writers retained the child's actual values but lacked the marker.
      delete stored.hierarchy.objects.find(row=>row.objectId===id("b")).objectSettingsChanged;
      const old=restoreRealtimeCheckpoint(stored,config);
      const child=old.hierarchyObjects.get(key(id("b")));
      assert.equal(child.objectSettingsChanged,undefined);
      assert.equal(requiresHierarchyObjectSettings(child),true);
      assert.equal(requiresHierarchyObjectSettings(old.hierarchyObjects.get(key(rootId))),false);
      assert.equal(requiresHierarchyObjectSettings({...child,tag:"Untagged",layer:0,staticFlags:0}),false);
    }
  }
});

test("a Prefab placement must list its parts in the asset's exact order (#1143)", () => {
  const base = {
    requestId: "r", operationId: "o", userId: "u", sceneId: "scene", objectId: rootId, baseRevision: 0,
    kind: "create_object", name: "Car", parentObjectId: "", siblingIndex: 0, ...pose(), prefabAssetGuid: guid,
  };
  const invalid = (fields) => validateHierarchyOperation({ ...base, ...fields }, config);
  assert.equal(invalid({ prefabParts: parts() }), null);
  assert.equal(invalid({ prefabParts: [] }), null, "a Prefab with no children has no parts");
  assert.match(invalid({ prefabAssetGuid: "0123456789ABCDEF0123456789ABCDEF" }), /32 lowercase/);
  assert.match(invalid({ prefabAssetGuid: "", prefabParts: parts() }), /requires prefabAssetGuid/);
  assert.match(invalid({ kind: "rename_object", name: "N" }), /create_object only/);
  assert.match(invalid({ primitiveTemplate: "cube-v1" }), /cannot also be a primitive/);
  const skipped = parts();
  skipped[2].siblingIndex = 2;
  assert.match(invalid({ prefabParts: skipped }), /follow the earlier parts/);
  const orphan = parts();
  orphan[1].parentObjectId = id("e");
  assert.match(invalid({ prefabParts: orphan }), /instance root or an earlier part/);
  const reused = parts();
  reused[0].objectId = rootId;
  assert.match(invalid({ prefabParts: reused }), /new logical objectId/);
  assert.match(invalid({ prefabParts: [{ ...parts()[0], primitiveTemplate: "cube-v1" }] }), /not a Prefab part field/);
  assert.match(invalid({ prefabParts: [{ ...parts()[0], localRotation: { x: 0, y: 0, z: 0, w: 0 } }] }), /quaternion/);
});

test("only Editors that can place a Prefab instance may share one (#1143)", () => {
  const legacy = connection({ connectionId: "legacy", userId: "legacy", supportsPrefabInstanceCreate: false });
  const { authority, session, place } = setup();
  const notNegotiated = setup(legacy).place("legacy-place", {}, legacy);
  assert.equal(notNegotiated.effects[0].message.code, "prefab_instance_create_not_negotiated");

  authority.dispatch({ type: "register_presence", connection: legacy, requestId: "legacy-hello", nowUnixMs: 1_500 });
  const blocked = place("blocked");
  assert.equal(blocked.effects[0].message.type, "hierarchy_conflict");
  assert.equal(blocked.effects[0].message.reason, "hierarchy_prefab_instance_peer_unsupported");
  assert.equal(session.hierarchyObjects.size, 0);
});

test("a retry must name the same asset and parts (#1143)", () => {
  const { place } = setup();
  assert.equal(place().effects.at(-1).message.type, "hierarchy_applied");
  const changed = parts();
  changed[0].name = "Chassis";
  const conflict = place("place", { requestId: "again", prefabParts: changed });
  assert.equal(conflict.effects[0].message.code, "operation_id_conflict");
});

test("the inside of a placed instance follows its asset; the instance itself moves and deletes whole (#1143)", () => {
  const { session, operation, place } = setup();
  place();
  const otherId = id("f");
  operation("other", "create_object", { objectId: otherId, name: "Other", parentObjectId: "", siblingIndex: 1, ...pose() });
  const reason = (result) => result.effects.at(-1).message.reason;
  assert.equal(reason(operation("delete-part", "delete_object", { objectId: id("c") })), "prefab_instance_structure");
  assert.equal(reason(operation("move-part", "reparent_object", {
    objectId: id("b"), parentObjectId: "", siblingIndex: 0, ...pose() })), "prefab_instance_structure");
  assert.equal(reason(operation("reorder-part", "reorder_sibling", { objectId: id("d"), siblingIndex: 0 })),
    "prefab_instance_structure");
  assert.equal(reason(operation("add-inside", "create_object", {
    objectId: id("9"), name: "Added", parentObjectId: id("b"), siblingIndex: 1, ...pose() })), "prefab_instance_structure");
  assert.equal(reason(operation("move-inside", "reparent_object", {
    objectId: otherId, parentObjectId: rootId, siblingIndex: 2, ...pose() })), "prefab_instance_structure");

  const renamed = operation("rename-part", "rename_object", { objectId: id("d"), name: "Headlight" }).effects.at(-1).message;
  assert.equal(renamed.type, "hierarchy_applied", "a name is an ordinary override");
  const moved = operation("move-root", "reparent_object", {
    objectId: rootId, parentObjectId: otherId, siblingIndex: 0, ...pose() }).effects.at(-1).message;
  assert.equal(moved.type, "hierarchy_applied", JSON.stringify(moved));
  const deleted = operation("delete-root", "delete_object", { objectId: rootId }).effects.at(-1).message;
  assert.equal(deleted.type, "hierarchy_applied");
  assert.deepEqual(deleted.deletedObjectIds.toSorted(), [rootId, id("b"), id("c"), id("d")].toSorted());
  assert.equal(session.hierarchyObjects.size, 1);
});

test("ordered Prefab sources survive retries, snapshots and checkpoint restore (#1143)", () => {
  const prefabSourceOrderHash = "a6".repeat(32);
  const { session, place } = setup(connection({ supportsPrefabSourceOrder: true }));
  const first = place("place", { prefabSourceOrderHash, baseRevision: 0 }).effects.at(-1).message;
  assert.equal(first.type, "hierarchy_applied", JSON.stringify(first));
  const check = rows => {
    assert.equal(rows.find(row => row.objectId === rootId).prefabSourceOrderHash, prefabSourceOrderHash);
    assert.equal(rows.filter(row => Object.hasOwn(row, "prefabSourceOrderHash")).length, 1);
  };
  check(first.changedObjects);
  check(place("place", { prefabSourceOrderHash, baseRevision: 0 }).effects.at(-1).message.changedObjects);
  const conflict = place("place", { prefabSourceOrderHash: "bb".repeat(32), baseRevision: 0 });
  assert.equal(conflict.effects[0].message.code, "operation_id_conflict");
  check(hierarchySnapshotMessage(session).objects);
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  check(hierarchySnapshotMessage(restoreRealtimeCheckpoint(stored, config)).objects);
  stored.hierarchy.objects.find(row => row.prefabPart).prefabSourceOrderHash = prefabSourceOrderHash;
  assert.throws(() => restoreRealtimeCheckpoint(stored, config), /invalid object record/);
});

test("nondefault Prefab root settings preserve explicit zero and upgrade marker through replay and checkpoint", () => {
  const editor = connection({supportsHierarchyObjectSettings: true, supportsPrefabSourceOrder: true});
  const {session, place} = setup(editor);
  const fields = {
    baseRevision: 0, prefabSourceOrderHash: "a6".repeat(32),
    tag: "Player", layer: 0, staticFlags: 8,
    prefabParts: [part(id("b"), rootId, 0, "Child", {tag: "Untagged", layer: 0, staticFlags: 0})],
  };
  const inspect = rows => {
    const root = rows.find(row => row.objectId === rootId);
    const child = rows.find(row => row.objectId === id("b"));
    assert.deepEqual([root.tag, root.layer, root.staticFlags, root.objectSettingsChanged], ["Player", 0, 8, true]);
    assert.equal(root.prefabAssetGuid, guid);
    assert.equal(root.prefabSourceOrderHash, fields.prefabSourceOrderHash);
    assert.deepEqual([child.tag, child.layer, child.staticFlags, child.objectSettingsChanged], ["Untagged", 0, 0, undefined]);
    assert.equal(child.parentObjectId, rootId);
  };
  const f = place("configured", fields).effects.at(-1).message;
  assert.equal(f.type, "hierarchy_applied", JSON.stringify(f));
  inspect(f.changedObjects);
  inspect(place("configured", fields).effects.at(-1).message.changedObjects);
  assert.equal(place("configured", {...fields, layer: 2}).effects[0].message.code, "operation_id_conflict");
  inspect(hierarchySnapshotMessage(session).objects);
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  inspect(hierarchySnapshotMessage(restoreRealtimeCheckpoint(stored, config)).objects);
  stored.hierarchy.objects.find(row => row.objectId === rootId).objectSettingsChanged = false;
  assert.throws(() => restoreRealtimeCheckpoint(stored, config), /invalid object record/);
});

test("only negotiated placements with children carry an ordered source hash (#1143)", () => {
  const modern = setup(connection({ supportsPrefabSourceOrder: true }));
  const legacy = setup();
  const field = { prefabSourceOrderHash: "ab".repeat(32) };
  assert.equal(modern.place().effects[0].message.code, "prefab_source_order_mismatch");
  assert.equal(legacy.place("extra", field).effects[0].message.code, "prefab_source_order_mismatch");
  for (const fields of [
    ...[null, 1, "", "AB".repeat(32), "a".repeat(65)].map(prefabSourceOrderHash => ({ prefabSourceOrderHash })),
    { ...field, prefabParts: [] }, { ...field, prefabParts: [], prefabAssetGuid: "" },
  ]) assert.equal(modern.place("invalid", fields).effects[0].message.code, "invalid_hierarchy_operation");
  assert.equal(modern.session.hierarchyObjects.size, 0);
  assert.equal(legacy.session.hierarchyObjects.size, 0);
  assert.equal(modern.place("single", { prefabParts: [] }).effects.at(-1).message.type, "hierarchy_applied");
  assert.equal(legacy.place().effects.at(-1).message.type, "hierarchy_applied");
});

test("negotiated Prefab child scales survive exact replay and versioned checkpoint", () => {
  const editor = connection({ supportsPrefabSourceOrder: true, supportsPrefabChildScale: true });
  const {authority, session, place, operation} = setup(editor);
  const changed = parts();
  changed[0].localScale = { x: 2, y: 0.5, z: 1.5 };
  changed[0].name = "Scaled Body";
  const fields = {baseRevision: 0, prefabSourceOrderHash: "a6".repeat(32),
    prefabParts: changed, prefabChildScaleIds: [id("b")]};
  const legacy = connection({connectionId:"legacy", userId:"legacy", supportsPrefabSourceOrder:true});
  authority.dispatch({type:"register_presence",connection:legacy,requestId:"old",nowUnixMs:2001});
  const denied = place("scale", fields).effects.at(-1).message;
  assert.equal(denied.reason, "hierarchy_prefab_child_scale_peer_unsupported");
  assert.equal(session.revision, 0);
  assert.equal(session.hierarchyObjects.size, 0);
  // A second isolated session proves the supported path without relying on a synthetic disconnect.
  const modern = setup(editor);
  const first = modern.place("scale", fields).effects.at(-1).message;
  assert.equal(first.type, "hierarchy_applied");
  const check = rows => {
    assert.equal(rows.find(row => row.objectId === rootId).prefabSourceOrderHash, fields.prefabSourceOrderHash);
    const marked = rows.filter(row=>row.prefabChildScale === true);
    assert.deepEqual(marked.map(row=>row.objectId), [id("b")]);
    assert.deepEqual(marked[0].localScale, changed[0].localScale);
    assert.equal(marked[0].name, "Scaled Body");
  };
  check(first.changedObjects);
  check(modern.place("scale",fields).effects.at(-1).message.changedObjects);
  assert.equal(modern.place("scale",{...fields,prefabChildScaleIds:[id("c")]}).effects[0].message.code,"operation_id_conflict");
  const checkpoint = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(modern.session)));
  assert.equal(checkpoint.version, 2);
  const restored = restoreRealtimeCheckpoint(checkpoint,config);
  check(hierarchySnapshotMessage(restored).objects);
  assert.throws(()=>restoreRealtimeCheckpoint({...checkpoint,version:1},config), /checkpoint format/);
  const corrupt = structuredClone(checkpoint);
  delete corrupt.hierarchy.objects.find(row=>row.objectId===rootId).prefabSourceOrderHash;
  assert.throws(()=>restoreRealtimeCheckpoint(corrupt,config), /Prefab child scale/);
  const wrongRevision=structuredClone(checkpoint);
  wrongRevision.hierarchy.objects.find(row=>row.objectId===id("b")).createdRevision=0;
  assert.throws(()=>restoreRealtimeCheckpoint(wrongRevision,config),/Prefab child scale/);
  const wrongRoot=structuredClone(checkpoint);
  wrongRoot.hierarchy.objects.find(row=>row.objectId===id("b")).parentObjectId="";
  assert.throws(()=>restoreRealtimeCheckpoint(wrongRoot,config),/Prefab child scale|sibling ordering/);
  const duplicate=structuredClone(checkpoint);
  duplicate.hierarchy.objects.push(structuredClone(duplicate.hierarchy.objects.find(row=>row.objectId===id("b"))));
  assert.throws(()=>restoreRealtimeCheckpoint(duplicate,config),/duplicate object identity/);
  const malformed=structuredClone(checkpoint);
  malformed.hierarchy.objects.find(row=>row.objectId===rootId).prefabChildScale=true;
  assert.throws(()=>restoreRealtimeCheckpoint(malformed,config),/invalid object record/);
  const deleted=modern.operation("delete","delete_object",{objectId:rootId}).effects.at(-1).message;
  assert.equal(deleted.type,"hierarchy_applied");
  assert.equal(captureRealtimeCheckpoint(modern.session).version,2, "Do not let old Coordinator reopen historical operation receipts");
});

test("invalid or unnegotiated Prefab child scale requests never mutate authority", () => {
  const editor = connection({supportsPrefabSourceOrder:true,supportsPrefabChildScale:true});
  const modern = setup(editor);
  const witness = {prefabSourceOrderHash:"a6".repeat(32)};
  for (const payload of [
    {prefabChildScaleIds:[id("b")]}, {...witness,prefabChildScaleIds:[]},
    {...witness,prefabChildScaleIds:[rootId]}, {...witness,prefabChildScaleIds:[id("f")]},
    {...witness,prefabChildScaleIds:[id("b"),id("b")]},
    {...witness,prefabChildScaleIds:[id("d"),id("b")]},
    {...witness,prefabChildScaleIds:"invalid"},
    {...witness,prefabChildScaleIds:[id("b")],prefabParts:[part(id("b"),rootId,0,"UI",{
      hasRectLayout:true,rectLayout:{anchoredPosition:{x:0,y:0,z:0},anchorMin:{x:0,y:0},anchorMax:{x:1,y:1},pivot:{x:0.5,y:0.5},sizeDelta:{x:0,y:0}}
    })]},
  ]) assert.equal(modern.place("invalid",payload).effects[0].message.code,"invalid_hierarchy_operation");
  assert.equal(modern.session.hierarchyObjects.size,0);
  const legacy=setup(connection({supportsPrefabSourceOrder:true}));
  assert.equal(legacy.place("unsupported",{...witness,prefabChildScaleIds:[id("b")]}).effects[0].message.code,"prefab_child_scale_not_negotiated");
  assert.equal(legacy.session.hierarchyObjects.size,0);
  const ordinary=legacy.place("ordinary",witness).effects.at(-1).message;
  assert.equal(ordinary.type,"hierarchy_applied");
  assert.equal(captureRealtimeCheckpoint(legacy.session).version,1);
});

test("real SQLite retains the Prefab child scale format fence after the last marked part is deleted", async t => {
  const root = await mkdtemp(path.join(os.tmpdir(),"teamforge-prefab-scale-"));
  t.after(()=>rm(root,{recursive:true,force:true}));
  const filePath=path.join(root,"scope.sqlite");
  const scope={projectId:"project-a",sessionId:"session-a",projectUuid:"11111111-1111-4111-8111-111111111111"};
  const epoch="22222222-2222-4222-8222-222222222222";
  const {session,place,operation}=setup(connection({supportsPrefabSourceOrder:true,supportsPrefabChildScale:true}));
  const accepted=place("scale",{prefabSourceOrderHash:"a6".repeat(32),prefabChildScaleIds:[id("b")]}).effects.at(-1).message;
  assert.equal(accepted.type,"hierarchy_applied");
  const durableOperation = operationId => {
    const entry=session.operations.get(operationId);
    return {operationId,userId:"editor-a",fingerprint:entry.fingerprint,result:entry.applied};
  };
  let db=openDurableSessionStore({filePath});
  try {
    db.commit({scope,epoch,baseRevision:0,revision:session.revision,checkpoint:{realtime:captureRealtimeCheckpoint(session)},operation:durableOperation("scale")});
  } finally {db.close();}
  db=openDurableSessionStore({filePath});
  try {
    const stored=db.load(scope).checkpoint.realtime;
    assert.equal(stored.version,2);
    const restored=restoreRealtimeCheckpoint(stored,config);
    assert.equal(restored.prefabChildScaleUsed,true);
    assert.equal(restored.hierarchyObjects.get(key(id("b"))).prefabChildScale,true);
    assert.equal(restored.hierarchyObjects.get(key(id("c"))).activeState,"inactive");
    assert.equal(restored.hierarchyObjects.get(key(id("d"))).objectSettingsChanged,true);
    const deleted=operation("remove","delete_object",{objectId:rootId}).effects.at(-1).message;
    assert.equal(deleted.type,"hierarchy_applied");
    db.commit({scope,epoch,baseRevision:accepted.serverRevision,revision:session.revision,checkpoint:{realtime:captureRealtimeCheckpoint(session)},operation:durableOperation("remove")});
  } finally {db.close();}
  db=openDurableSessionStore({filePath});
  try {
    const stored=db.load(scope).checkpoint.realtime;
    assert.equal(stored.version,2);
    const restored=restoreRealtimeCheckpoint(stored,config);
    assert.equal(restored.prefabChildScaleUsed,true);
    assert.equal(restored.hierarchyObjects.size,0);
    assert.equal(captureRealtimeCheckpoint(restored).version,2);
  } finally {db.close();}
});

test("one witnessed child activeSelf override has its own sticky checkpoint and can be edited later", () => {
  const editor=connection({supportsPrefabSourceOrder:true,supportsPrefabChildScale:true,supportsPrefabChildActive:true});
  const changed=parts();changed[0].activeState="active";
  const fields={baseRevision:0,prefabSourceOrderHash:"a6".repeat(32),prefabParts:changed,prefabChildActiveIds:[id("b")]};
  const absent=setup(connection({supportsPrefabSourceOrder:true,supportsPrefabChildScale:true}));
  assert.equal(absent.place("active",fields).effects[0].message.code,"prefab_child_active_not_negotiated");
  for(const bad of [
    {...fields,prefabChildActiveIds:[]},{...fields,prefabChildActiveIds:[rootId]},
    {...fields,prefabChildActiveIds:[id("b"),id("c")]},{...fields,prefabChildActiveIds:[id("f")]},
    {...fields,prefabChildActiveIds:"invalid"},{...fields,prefabSourceOrderHash:undefined},
    {...fields,prefabParts:parts()},
  ]) {
    const invalid=setup(editor);
    assert.equal(invalid.place("invalid",bad).effects[0].message.code,"invalid_hierarchy_operation");
    assert.equal(invalid.session.revision,0);
  }
  const blocked=setup(editor);
  blocked.authority.dispatch({type:"register_presence",connection:connection({connectionId:"old",userId:"old",
    supportsPrefabSourceOrder:true,supportsPrefabChildScale:true}),requestId:"old",nowUnixMs:2001});
  assert.equal(blocked.place("active",fields).effects.at(-1).message.reason,"hierarchy_prefab_child_active_peer_unsupported");
  assert.equal(blocked.session.hierarchyObjects.size,0);
  const modern=setup(editor);
  const first=modern.place("active",fields).effects.at(-1).message;
  assert.equal(first.type,"hierarchy_applied");
  const marked=first.changedObjects.filter(row=>row.prefabChildActive===true);
  assert.deepEqual(marked.map(row=>row.objectId),[id("b")]);
  assert.equal(marked[0].activeState,"active");
  const edit=modern.operation("later","set_active_state",{objectId:id("b"),activeState:"inactive"}).effects.at(-1).message;
  assert.equal(edit.type,"hierarchy_applied");
  assert.equal(modern.place("active",fields).effects.at(-1).message.type,"hierarchy_applied");
  assert.equal(modern.session.hierarchyObjects.get(key(id("b"))).activeState,"inactive");
  assert.equal(modern.place("active",{...fields,prefabChildActiveIds:[id("c")]}).effects[0].message.code,"operation_id_conflict");
  const checkpoint=JSON.parse(JSON.stringify(captureRealtimeCheckpoint(modern.session)));
  assert.equal(checkpoint.version,3);
  assert.throws(()=>restoreRealtimeCheckpoint({...checkpoint,version:2},config),/checkpoint format/);
  const restored=restoreRealtimeCheckpoint(checkpoint,config);
  assert.equal(restored.hierarchyObjects.get(key(id("b"))).prefabChildActive,true);
  assert.equal(restored.hierarchyObjects.get(key(id("b"))).activeState,"inactive");
  const corrupt=structuredClone(checkpoint);
  delete corrupt.hierarchy.objects.find(row=>row.objectId===rootId).prefabSourceOrderHash;
  assert.throws(()=>restoreRealtimeCheckpoint(corrupt,config),/Prefab child activation/);
  assert.equal(modern.operation("remove","delete_object",{objectId:rootId}).effects.at(-1).message.type,"hierarchy_applied");
  const empty=restoreRealtimeCheckpoint(captureRealtimeCheckpoint(modern.session),config);
  assert.equal(empty.hierarchyObjects.size,0);
  assert.equal(captureRealtimeCheckpoint(empty).version,3);
});


test("real SQLite retains the Prefab child active format fence after the last marked part is deleted", async t => {
  const root = await mkdtemp(path.join(os.tmpdir(),"teamforge-prefab-active-"));
  t.after(()=>rm(root,{recursive:true,force:true}));
  const filePath=path.join(root,"scope.sqlite");
  const scope={projectId:"project-a",sessionId:"session-a",projectUuid:"11111111-1111-4111-8111-111111111111"};
  const epoch="22222222-2222-4222-8222-222222222222";
  const {session,place,operation}=setup(connection({supportsPrefabSourceOrder:true,supportsPrefabChildScale:true,supportsPrefabChildActive:true}));
  const accepted=place("scale",{prefabSourceOrderHash:"a6".repeat(32),prefabChildActiveIds:[id("c")]}).effects.at(-1).message;
  assert.equal(accepted.type,"hierarchy_applied");
  const durableOperation = operationId => {
    const entry=session.operations.get(operationId);
    return {operationId,userId:"editor-a",fingerprint:entry.fingerprint,result:entry.applied};
  };
  let db=openDurableSessionStore({filePath});
  try {
    db.commit({scope,epoch,baseRevision:0,revision:session.revision,checkpoint:{realtime:captureRealtimeCheckpoint(session)},operation:durableOperation("scale")});
  } finally {db.close();}
  db=openDurableSessionStore({filePath});
  try {
    const stored=db.load(scope).checkpoint.realtime;
    assert.equal(stored.version,3);
    const restored=restoreRealtimeCheckpoint(stored,config);
    assert.equal(restored.prefabChildActiveUsed,true);
    assert.equal(restored.hierarchyObjects.get(key(id("c"))).prefabChildActive,true);
    assert.equal(restored.hierarchyObjects.get(key(id("c"))).activeState,"inactive");
    assert.equal(restored.hierarchyObjects.get(key(id("d"))).objectSettingsChanged,true);
    const deleted=operation("remove","delete_object",{objectId:rootId}).effects.at(-1).message;
    assert.equal(deleted.type,"hierarchy_applied");
    db.commit({scope,epoch,baseRevision:accepted.serverRevision,revision:session.revision,checkpoint:{realtime:captureRealtimeCheckpoint(session)},operation:durableOperation("remove")});
  } finally {db.close();}
  db=openDurableSessionStore({filePath});
  try {
    const stored=db.load(scope).checkpoint.realtime;
    assert.equal(stored.version,3);
    const restored=restoreRealtimeCheckpoint(stored,config);
    assert.equal(restored.prefabChildActiveUsed,true);
    assert.equal(restored.hierarchyObjects.size,0);
    assert.equal(captureRealtimeCheckpoint(restored).version,3);
  } finally {db.close();}
});

const overridesEditor = (overrides = {}) => connection({ supportsPrefabSourceOrder: true, supportsPrefabChildScale: true,
  supportsPrefabChildActive: true, supportsPrefabOverrides: true, ...overrides });
const prefabSourceOrderHash = "a6".repeat(32);

test("an object deleted from a placed instance is remembered by its place in the asset (#1143)", () => {
  const { session, operation, place } = setup(overridesEditor());
  place("place", { prefabSourceOrderHash, prefabParts: [
    ...parts(), part(id("e"), id("d"), 0, "Bulb"), part(id("f"), rootId, 2, "Mirror"), part(id("1"), id("f"), 0, "Glass"),
  ] });
  const remove = (operationId, objectId) => {
    const message = operation(operationId, "delete_object", { objectId }).effects.at(-1).message;
    assert.equal(message.type, "hierarchy_applied", JSON.stringify(message));
    return message;
  };
  const root = () => session.hierarchyObjects.get(key(rootId));

  // The second child of the root goes, so the third is the second now.
  const first = remove("one", id("d"));
  assert.deepEqual(first.deletedObjectIds, [id("d"), id("e")]);
  assert.deepEqual(first.changedObjects.map(row => row.objectId).toSorted(), [id("f"), rootId].toSorted());
  assert.deepEqual(root().prefabRemoved, ["1"]);
  assert.equal(session.hierarchyObjects.get(key(id("f"))).siblingIndex, 1);
  remove("two", id("1"));
  assert.deepEqual(root().prefabRemoved, ["1", "2/0"], "it was the third child of the asset");
  remove("three", id("f"));
  assert.deepEqual(root().prefabRemoved, ["1", "2"], "what went with it is not listed again");
  remove("four", id("b"));
  assert.deepEqual(root().prefabRemoved, ["0", "1", "2"]);

  // A Coordinator that would forget it cannot open the Session.
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  assert.equal(stored.version, 4);
  const restored = restoreRealtimeCheckpoint(stored, config);
  assert.deepEqual(restored.hierarchyObjects.get(key(rootId)).prefabRemoved, ["0", "1", "2"]);
  assert.equal(captureRealtimeCheckpoint(restored).version, 4);
  assert.throws(() => restoreRealtimeCheckpoint({ ...stored, version: 3 }, config), /checkpoint format/);
  stored.hierarchy.objects.find(row => row.objectId === rootId).prefabRemoved = ["0", "0/1"];
  assert.throws(() => restoreRealtimeCheckpoint(stored, config), /invalid object record/);
});

test("a changed instance is placed with what it lacks, and only beside Editors that build it so (#1143)", () => {
  const removed = { prefabSourceOrderHash, prefabOverrides: true, prefabRemoved: ["0/1", "2"] };
  const { session, operation, place } = setup(overridesEditor());
  const placed = place("place", removed).effects.at(-1).message;
  assert.equal(placed.type, "hierarchy_applied", JSON.stringify(placed));
  assert.deepEqual(placed.changedObjects.find(row => row.objectId === rootId).prefabRemoved, ["0/1", "2"]);
  assert.equal(operation("delete", "delete_object", { objectId: id("d") }).effects.at(-1).message.type, "hierarchy_applied");
  assert.deepEqual(session.hierarchyObjects.get(key(rootId)).prefabRemoved, ["0/1", "1", "2"]);

  // An instance can have lost every object inside it.
  assert.equal(setup(overridesEditor()).place("place", { ...removed, prefabRemoved: ["0", "1"], prefabParts: [] })
    .effects.at(-1).message.type, "hierarchy_applied");
  for (const wrong of [[], ["0", "0"], ["0", "0/1"], ["01"], ["/0"], ["-1"], "0", [0]]) {
    const refused = setup(overridesEditor());
    refused.place("place", { ...removed, prefabRemoved: wrong });
    assert.equal(refused.session.hierarchyObjects.size, 0, JSON.stringify(wrong));
  }
  for (const missing of ["prefabSourceOrderHash", "prefabOverrides"]) {
    const refused = setup(overridesEditor());
    refused.place("place", { ...removed, [missing]: undefined });
    assert.equal(refused.session.hierarchyObjects.size, 0, missing);
  }

  const older = setup(overridesEditor({ supportsPrefabOverrides: false }));
  assert.equal(older.place("place", removed).effects.at(-1).message.code, "prefab_overrides_not_negotiated");
  const mixed = setup(overridesEditor());
  mixed.session.members.set("peer", { connectionId: "peer", supportsHierarchySync: true, supportsPrefabInstanceCreate: true,
    supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true, supportsPrefabSourceOrder: true,
    supportsPrefabChildScale: true, supportsPrefabChildActive: true });
  assert.equal(mixed.place("place", removed).effects.at(-1).message.reason, "hierarchy_prefab_overrides_peer_unsupported");
});

test("deleting an object inside an instance needs every Editor to know how, also one the Scene was saved with (#1143)", () => {
  const { session, operation } = setup(overridesEditor());
  operation("make", "create_object", { objectId: id("9"), name: "Knob", parentObjectId: "", siblingIndex: 0, ...pose() });
  const remove = (operationId, fields) => operation(operationId, "delete_object", { objectId: id("9"), ...fields }).effects.at(-1).message;
  session.members.set("peer", { connectionId: "peer", supportsHierarchySync: true });
  assert.equal(remove("beside-an-older-one", { prefabOverrides: true }).reason, "hierarchy_prefab_overrides_peer_unsupported");
  session.members.delete("peer");
  assert.equal(remove("alone", { prefabOverrides: true }).type, "hierarchy_applied");
  assert.equal(captureRealtimeCheckpoint(session).version, 4, "an older Editor cannot follow it later either");
  for (const [kind, prefabOverrides] of [["rename_object", true], ["delete_object", false]])
    assert.match(validateHierarchyOperation({ requestId: "wrong", operationId: "wrong", userId: "editor-a", sceneId: "scene", baseRevision: 0,
      objectId: id("9"), name: "Knob", kind, prefabOverrides }, config), /^prefabOverrides must be true/u);
});

test("others can have objects of their own inside an instance, and its parts still count by their place in the asset (#1143)", () => {
  const { session, operation, place } = setup(overridesEditor());
  place("place", { prefabSourceOrderHash });
  const applied = (operationId, kind, fields) => {
    const message = operation(operationId, kind, fields).effects.at(-1).message;
    assert.equal(message.type, "hierarchy_applied", JSON.stringify(message));
    return message;
  };
  const row = objectId => session.hierarchyObjects.get(key(objectId));
  applied("add", "create_object", { objectId: id("e"), name: "Flag", parentObjectId: rootId, siblingIndex: 0, ...pose() });
  applied("loose", "create_object", { objectId: id("f"), name: "Loose", parentObjectId: "", siblingIndex: 1, ...pose() });
  applied("move-in", "reparent_object", { objectId: id("f"), parentObjectId: id("d"), siblingIndex: 0, ...pose() });
  assert.deepEqual([id("e"), id("b"), id("d")].map(objectId => row(objectId).siblingIndex), [0, 1, 2]);
  assert.equal(row(id("e")).prefabPart, undefined);
  assert.equal(operation("part", "reorder_sibling", { objectId: id("b"), siblingIndex: 0 }).effects.at(-1).message.reason, "prefab_instance_structure");

  applied("delete-light", "delete_object", { objectId: id("d") });
  assert.deepEqual(row(rootId).prefabRemoved, ["1"], "it was the asset's second child");
  assert.equal(row(id("f")), undefined);
  applied("delete-own", "delete_object", { objectId: id("e") });
  assert.deepEqual(row(rootId).prefabRemoved, ["1"], "the asset never had that one");

  session.members.set("peer", { connectionId: "peer", supportsHierarchySync: true, supportsPrefabInstanceCreate: true,
    supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true, supportsPrefabSourceOrder: true });
  assert.equal(operation("beside-an-older-one", "create_object", { objectId: id("9"), name: "Late", parentObjectId: id("b"), siblingIndex: 1, ...pose() })
    .effects.at(-1).message.reason, "hierarchy_prefab_overrides_peer_unsupported");
});

test("a marked Prefab part that becomes a UI object is stored and shared without its mark (#1143)", () => {
  const editor = connection({ supportsPrefabSourceOrder: true, supportsPrefabChildScale: true, supportsPrefabChildActive: true });
  const { authority, session, place } = setup(editor);
  const placed = place("place", { prefabSourceOrderHash: "a6".repeat(32), prefabChildScaleIds: [id("b")], prefabChildActiveIds: [id("c")] });
  assert.equal(placed.effects.at(-1).message.type, "hierarchy_applied");
  const measured = hierarchySnapshotAdmissionByteLength(session);
  for (const objectId of [id("b"), id("c")]) {
    const send = (type, fields = {}) => authority.dispatch({ type, connection: editor, nowUnixMs: 4_000, message: {
      requestId: type, userId: editor.userId, sceneId: "scene", objectId, ...fields } }).effects.at(-1).message;
    send("lock_request");
    // Unity turns the Transform into a RectTransform when someone adds an Image.
    const moved = send("transform_update", { operationId: `layout-${objectId}`, baseRevision: session.revision, ...pose(), rectLayout: {
      anchoredPosition: { x: 1, y: 2, z: 0 }, anchorMin: { x: 0, y: 0 }, anchorMax: { x: 1, y: 1 }, pivot: { x: 0.5, y: 0.5 }, sizeDelta: { x: 9, y: 9 } } });
    assert.equal(moved.type, "transform_applied", JSON.stringify(moved));
  }
  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), config);
  const rows = hierarchySnapshotMessage(session).objects;
  assert.deepEqual(hierarchySnapshotMessage(restored).objects, rows);
  assert.equal(rows.some(row => row.prefabChildScale || row.prefabChildActive), false);
  assert.notEqual(hierarchySnapshotAdmissionByteLength(session), measured);
  assert.equal(hierarchySnapshotAdmissionByteLength(session), snapshotAdmissionByteLength(hierarchySnapshotMessage(session)));
});
