import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS, UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES } from "../src/policy-profile.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { temporaryRoot, publicationFixture, cleanup } from "../../project-peer/test/helpers.mjs";

// The documented Collider capacity is 512 Colliders / 1536 properties. Real
// Unity Scenes use 19-digit YAML file IDs, so these tests size every row like a
// large saved Scene rather than like the short IDs of the other fixtures (#1143).
const sceneId = "cccccccccccccccccccccccccccccccc";
const scenePath = "Assets/Scenes/Capacity.unity";
const projectId = "collider-capacity";
const projectUuid = "7f0b6a4e-2a5d-4c1e-9d3b-5f6e7a8b9c0d";
const boxType = "UnityEngine.BoxCollider";
const largestFileId = 9_223_372_036_854_770_000n; // close to Unity's signed 64-bit YAML file ID
const objectFileId = index => String(largestFileId + BigInt(index * 2));
const componentFileId = index => String(largestFileId + BigInt(index * 2 + 1));
const gid = fileId => `GlobalObjectId_V1-2-${sceneId}-${fileId}-0`;
const prefabFields = "  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";
const metaBytes = Buffer.from(`fileFormatVersion: 2\nguid: ${sceneId}\nDefaultImporter:\n  externalObjects: {}\n`);
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
let sequence = 0;
const epochOf = client => client.ack.authorityEpoch ? { authorityEpoch: client.ack.authorityEpoch } : {};
const envelope = (type, fields = {}) => ({ type, protocolVersion: 1, requestId: `capacity-${++sequence}`, ...fields });

function colliderScene(count, capsuleCount = 0) {
  const capsule = "UnityEngine.CapsuleCollider";
  const components = Array.from({ length: count }, (_, index) => ({
    objectId: gid(objectFileId(index)), componentId: gid(componentFileId(index)), typeName: index < capsuleCount ? capsule : boxType,
  }));
  const properties = components.flatMap(identity => [
    { ...identity, propertyPath: "m_IsTrigger", valueKind: "boolean", value: false },
    { ...identity, propertyPath: "m_Center", valueKind: "vector3", value: { x: -12.345678, y: 0.000123, z: 98.76543 } },
    ...(identity.typeName === capsule ? [
      { ...identity, propertyPath: "m_Radius", valueKind: "float", value: 0.5 },
      { ...identity, propertyPath: "m_Height", valueKind: "float", value: 2 },
      { ...identity, propertyPath: "m_Direction", valueKind: "int32", value: 1 },
    ] : [{ ...identity, propertyPath: "m_Size", valueKind: "vector3", value: { x: 1.25, y: 2.5, z: 3.75 } }]),
  ]);
  const bytes = Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" + components.map((identity, index) =>
    `--- !u!1 &${objectFileId(index)}\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: ${componentFileId(index)}}\n` +
    `--- !u!${identity.typeName === capsule ? "136" : "65"} &${componentFileId(index)}\n${identity.typeName === capsule ? "CapsuleCollider" : "BoxCollider"}:\n${prefabFields}  m_GameObject: {fileID: ${objectFileId(index)}}\n` +
    "  m_IsTrigger: 0\n  m_Center: {x: -12.345678, y: 0.000123, z: 98.76543}\n" +
    (identity.typeName === capsule ? "  m_Radius: 0.5\n  m_Height: 2\n  m_Direction: 1\n" :
      "  m_Size: {x: 1.25, y: 2.5, z: 3.75}\n")).join(""));
  return { components, properties, bytes };
}

async function openClient(url) {
  const socket = new WebSocket(url, { maxPayload: UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES });
  const queue = [], waiters = [];
  socket.on("message", data => {
    const value = JSON.parse(data.toString("utf8"));
    value.frameBytes = data.length;
    const index = waiters.findIndex(waiter => waiter.predicate(value));
    if (index < 0) queue.push(value);
    else waiters.splice(index, 1)[0].resolve(value);
  });
  await new Promise((resolve, reject) => {
    socket.once("open", resolve);
    socket.once("error", reject);
  });
  const client = {
    next(predicate) {
      const index = queue.findIndex(predicate);
      if (index >= 0) return Promise.resolve(queue.splice(index, 1)[0]);
      return new Promise((resolve, reject) => {
        const waiter = { predicate, resolve };
        waiters.push(waiter);
        setTimeout(() => {
          const at = waiters.indexOf(waiter);
          if (at >= 0) { waiters.splice(at, 1); reject(new Error("Timed out; queued: " + queue.map(value => value.type).join(", "))); }
        }, 10_000);
      });
    },
    request(value) {
      const result = client.next(reply => reply.requestId === value.requestId || reply.code === "outbound_message_budget_exceeded");
      socket.send(JSON.stringify(value));
      return result;
    },
    close: () => new Promise(resolve => {
      if (socket.readyState === WebSocket.CLOSED) resolve();
      else { socket.once("close", resolve); socket.terminate(); }
    }),
  };
  return client;
}

async function fixture(t, scene) {
  const root = await temporaryRoot("teamforge-collider-capacity-");
  const publication = await publicationFixture(root, {
    projectId, projectUuid, assetFiles: { [scenePath]: scene.bytes, [scenePath + ".meta"]: metaBytes },
  });
  const managedRoot = path.join(root, "managed");
  const metadataRoot = path.join(managedRoot, projectUuid, "metadata");
  await mkdir(metadataRoot, { recursive: true });
  await writeFile(path.join(metadataRoot, "project.json"), JSON.stringify({
    schemaVersion: 1, productVersion: "0.5.1", projectId, projectUuid, createdAtUnixMs: Date.now(),
  }));
  const store = new ChunkStore(path.join(metadataRoot, "chunks"));
  for (const file of publication.manifest.files) {
    for (const chunk of file.chunks) await store.put(await publication.store.read(chunk.hash, chunk.size), chunk.hash);
  }
  for (const [directory, hash, value] of [
    ["manifests", publication.manifest.manifestHash, publication.manifest],
    ["descriptors", publication.descriptor.descriptorHash, publication.descriptor],
  ]) {
    await mkdir(path.join(metadataRoot, directory), { recursive: true });
    await writeFile(path.join(metadataRoot, directory, hash + ".json"), JSON.stringify(value));
  }
  // Fixture storage only; the server still verifies the signed manifest and every Scene byte.
  await writeFile(path.join(metadataRoot, "published.json"), JSON.stringify({
    schemaVersion: 1, projectUuid, baselineRevision: 1,
    manifestHash: publication.manifest.manifestHash, descriptorHash: publication.descriptor.descriptorHash,
    ownerKeyId: publication.descriptor.ownerKeyId, approvedAtUnixMs: Date.now(),
  }));
  // Default message budgets on purpose: the capacity has to fit what ships.
  const options = {
    host: "127.0.0.1", port: 0, enableComponentPropertySync: true, enableComponentStructureSync: true,
    componentProjectManagedRoot: managedRoot,
    durableSessionDatabasePath: path.join(root, "sessions.sqlite"),
    logger: { info() {}, warn() {}, error() {} },
  };
  let server = createTeamForgeServer(options);
  let address = await server.start();
  const clients = [];
  t.after(async () => {
    await Promise.all(clients.map(client => client.close()));
    await server.stop();
    await cleanup(root);
  });
  return {
    async restart() {
      await Promise.all(clients.map(client => client.close()));
      await server.stop();
      server = createTeamForgeServer(options);
      address = await server.start();
    },
    async connect(userId, { activeState = false, expected = "hello_ack", maxReceivedMessageBytes, extended=false, supportsMessageParts } = {}) {
      const client = await openClient(`ws://127.0.0.1:${address.port}${address.wsPath}`);
      clients.push(client);
      client.userId = userId;
      client.ack = await client.request(envelope("hello", {
        projectId, sessionId: "collider-capacity-session", userId, userName: userId, userColor: "#AABBCC",
        maxReceivedMessageBytes, supportsMessageParts,
        supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
        supportsProjectTransfer: true, supportsComponentPropertySync: true,
        supportsComponentStructureSync: true, supportsDurableSessionRecovery: true,
        ...(extended ? { supportsExtendedCollider:true } : {}),
        ...(activeState ? { supportsHierarchyActiveState: true } : {}),
      }));
      assert.equal(client.ack.type, expected);
      if (expected === "hello_ack") assert.equal(client.ack.componentStructureSyncEnabled, true);
      return client;
    },
    async bootstrap(client, { inactive = false } = {}) {
      const { descriptorSchemaVersion: _schema, projectId: _project, ...descriptor } = publication.descriptor;
      const published = await client.request(envelope("project_baseline_publish", { userId: client.userId, ...descriptor }));
      assert.equal(published.type, "project_baseline_changed");
      const seeded = await client.request(envelope("hierarchy_seed", {
        userId: client.userId, sceneId, baseRevision: 0,
        ...epochOf(client),
        objects: scene.components.map((row, index) => ({
          objectId: row.objectId, name: `Collider ${index}`, parentObjectId: "", siblingIndex: index,
          localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
          localScale: { x: 1, y: 1, z: 1 },
          ...(inactive ? { activeState: "inactive" } : {}),
        })),
      }));
      assert.equal(seeded.type, "hierarchy_seed_accepted", JSON.stringify(seeded).slice(0, 400));
    },
    join(client, baseRevision = 0) {
      return client.request(envelope("component_scene_join", {
        sceneId, scenePath, sceneFileSha256: sha(scene.bytes), sceneMetaSha256: sha(metaBytes),
        baseRevision, components: scene.components, properties: scene.properties,
        ...epochOf(client),
      }));
    },
  };
}

test("a narrow Editor cannot commit an unreadable Collider Scene or disconnect on rejoin", async t => {
  const scene = colliderScene(144);
  const f = await fixture(t, scene);
  const cap = 128 * 1024;
  const narrow = await f.connect("narrow", { maxReceivedMessageBytes: cap });
  assert.equal(narrow.ack.maxOutboundMessageBytes, cap);
  await f.bootstrap(narrow);
  const refused = await f.join(narrow);
  const wide = await f.connect("wide");
  assert.equal(wide.ack.componentPropertySceneId, "", "No undeliverable admission may persist.");
  assert.equal(refused.type, "component_property_rejected");
  assert.equal(refused.error, "component_snapshot_size_limit");
  assert.equal(refused.epoch, "");
  const admitted = await f.join(wide);
  assert.equal(admitted.type, "component_snapshot");
  assert.ok(admitted.frameBytes > cap);
  const again = await f.join(narrow);
  assert.equal(again.error, "component_snapshot_size_limit");
  assert.equal(again.epoch, admitted.epoch);
  assert.equal((await f.join(wide)).snapshotHash, admitted.snapshotHash);
});

test("a saved Scene with the documented 512 Box Colliders and large Unity file IDs is shared (#1143)", async t => {
  const scene = colliderScene(512);
  const f = await fixture(t, scene);
  const a = await f.connect("editor-a");
  await f.bootstrap(a);
  const first = await f.join(a);
  assert.equal(first.type, "component_snapshot", JSON.stringify(first).slice(0, 400));
  assert.equal(first.properties.length, 1536);
  assert.equal(first.components.length, 512);
  // The full snapshot still fits the shipped outbound and Unity receive budgets.
  assert.ok(first.frameBytes <= LEGACY_SERVER_CONNECTION_DEFAULTS.maxSnapshotBytes, `${first.frameBytes} bytes`);
  assert.ok(first.frameBytes <= UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES);
  assert.ok(first.frameBytes > 512 * 1024, "This Scene must exercise a snapshot above the former Unity parse cap.");

  const b = await f.connect("editor-b");
  const joined = await f.join(b);
  assert.equal(joined.type, "component_snapshot", JSON.stringify(joined).slice(0, 400));
  assert.equal(joined.snapshotHash, first.snapshotHash);

  // An edit on the last Collider is accepted and reaches the other Editor.
  const last = scene.components.at(-1);
  const locked = await a.request(envelope("lock_request", { userId: a.userId, sceneId, objectId: last.objectId, ...epochOf(a) }));
  assert.equal(locked.type, "lock_granted", JSON.stringify(locked));
  const target = first.properties.find(row => row.componentId === last.componentId && row.propertyPath === "m_IsTrigger");
  const edit = envelope("component_property_set", {
    operationId: `capacity-edit-${sequence}`, epoch: first.epoch, sceneId, objectId: last.objectId,
    componentId: last.componentId, typeName: boxType, propertyPath: "m_IsTrigger", valueKind: "boolean",
    value: true, baseRevision: first.serverRevision, expectedRevision: target.serverRevision,
    expectedValue: false, compensatesOperationId: "",
  });
  const broadcast = b.next(value => value.type === "component_property_applied" && value.operationId === edit.operationId);
  const applied = await a.request(edit);
  assert.equal(applied.type, "component_property_applied", JSON.stringify(applied));
  assert.equal((await broadcast).value, true);
});

test("late legacy Hierarchy admission is refused after an inactive Scene is restored from SQLite", async t => {
  const scene = colliderScene(1);
  const f = await fixture(t, scene);
  const editor = await f.connect("current-editor", { activeState: true });
  await f.bootstrap(editor, { inactive: true });
  await f.restart();
  const legacy = await f.connect("legacy-editor", { expected: "error" });
  assert.equal(legacy.ack.code, "hierarchy_active_state_upgrade_required");
  const current = await f.connect("rejoined-current-editor", { activeState: true });
  assert.equal(current.ack.hierarchyActiveStateEnabled, true);
  assert.equal(current.ack.durableSessionId, editor.ack.durableSessionId);
  assert.notEqual(current.ack.authorityEpoch, editor.ack.authorityEpoch);
  const snapshot = await current.next(frame => frame.type === "hierarchy_snapshot");
  assert.deepEqual(snapshot.objects.map(row => [row.objectId, row.activeState]),
    [[scene.components[0].objectId, "inactive"]]);
});

test("one Collider over the documented capacity is still refused before admission (#1143)", async t => {
  const scene = colliderScene(513);
  const f = await fixture(t, scene);
  const a = await f.connect("editor-a");
  await f.bootstrap(a);
  const refused = await f.join(a);
  assert.equal(refused.type, "component_property_rejected", JSON.stringify(refused).slice(0, 400));
  // The count limit refuses it, not a byte budget that would hide the real cause.
  assert.equal(refused.error, "component_limit_exceeded");
});

test("a joined narrow peer bounds structural growth until disconnect, including SQLite recovery", async t => {
  const scene = colliderScene(4);
  const f = await fixture(t, scene);
  const wide = await f.connect("owner");
  await f.bootstrap(wide);
  let current = await f.join(wide);
  const narrow = await f.connect("small", { maxReceivedMessageBytes: 16 * 1024 });
  assert.equal((await f.join(narrow)).snapshotHash, current.snapshotHash);
  const objectId = scene.components[0].objectId;
  const lock = client => client.request(envelope("lock_request", { userId: client.userId, sceneId, objectId, ...epochOf(client) }));
  assert.equal((await lock(wide)).type, "lock_granted");
  let refused;
  for (let i = 1; i <= 12; i++) {
    const op = envelope("component_structure_set", {
      operationId: "growth-" + i, epoch: current.epoch, sceneId, objectId,
      baseRevision: current.serverRevision, kind: "add_component", typeName: boxType,
      componentId: "tf:c:" + String(i).padStart(32, "0"),
      expectedComponentRevision: 0, compensatesOperationId: "",
    });
    const result = await wide.request(op);
    if (result.type === "component_property_rejected") {
      assert.equal(result.error, "component_snapshot_size_limit");
      assert.equal(result.serverRevision, current.serverRevision);
      refused = op;
      break;
    }
    assert.equal(result.type, "component_structure_applied");
    const broadcast = await narrow.next(v => v.operationId === op.operationId || v.type === "error");
    assert.equal(broadcast.snapshotHash, result.snapshotHash);
    current = result;
  }
  assert.ok(refused && current.serverRevision > 0);
  const unchanged = await narrow.request(envelope("component_snapshot_request", { sceneId, epoch: current.epoch }));
  assert.equal(unchanged.snapshotHash, current.snapshotHash);
  await f.restart();
  const returned = await f.connect("owner");
  const restored = await f.join(returned, current.serverRevision);
  assert.deepEqual(restored.components, current.components);
  assert.equal(restored.serverRevision, current.serverRevision);
  assert.equal((await lock(returned)).type, "lock_granted");
  const retried = await returned.request({ ...refused, epoch: restored.epoch });
  assert.equal(retried.type, "component_structure_applied");
  assert.equal(retried.serverRevision, restored.serverRevision + 1);
  assert.equal(retried.replayed, false);
});

for (const capsuleCount of [128, 255, 256, 257, 258, 384, 512]) {
  const overLedgerBudget = capsuleCount === 384 || capsuleCount === 512;
  const outcome = overLedgerBudget
    ? "rejects the typed join without admitting a partial Scene"
    : "shares an edit with a second peer and restores it after restart";
  test(`signed 512-Collider Scene with ${capsuleCount} capsules: ${outcome}`, async t => {
    const scene = colliderScene(512, capsuleCount);
    const f = await fixture(t, scene);
    const a = await f.connect("typed-a", { extended: true });
    await f.bootstrap(a);
    assert.equal(a.ack.extendedColliderEnabled, true);
    const first = await f.join(a);
    t.diagnostic(JSON.stringify({ capsuleCount, attemptedRows: scene.properties.length,
      result: first.type, error: first.error, reason: first.reason, receivedBytes: first.frameBytes,
      components: first.components?.length, rows: first.properties?.length }));
    if (overLedgerBudget) {
      assert.equal(first.type, "component_property_rejected");
      assert.equal(first.error, "component_transaction_seed_size_limit");
      const observer = await f.connect("typed-observer", { extended: true });
      assert.equal(observer.ack.componentPropertySceneId, "", "No partial Collider Scene may be admitted.");
      const retry = await f.join(observer);
      assert.equal(retry.type, "component_property_rejected");
      assert.equal(retry.error, first.error);
      return;
    }
    assert.equal(first.type, "component_snapshot");
    assert.equal(first.components.length, 512);
    assert.equal(first.properties.length, scene.properties.length);
    const b = await f.connect("typed-b", { extended: true });
    const late = await f.join(b);
    assert.equal(late.snapshotHash, first.snapshotHash);
    const target = first.properties.find(row => row.typeName === "UnityEngine.CapsuleCollider" && row.propertyPath === "m_Height");
    const lock = await a.request(envelope("lock_request", {
      userId: a.userId, sceneId, objectId: target.objectId, ...epochOf(a),
    }));
    assert.equal(lock.type, "lock_granted");
    const edit = envelope("component_property_set", {
      operationId: `mixed-height-${capsuleCount}`, epoch: first.epoch, sceneId, objectId: target.objectId,
      componentId: target.componentId, typeName: target.typeName, propertyPath: "m_Height", valueKind: "float",
      value: 3, baseRevision: first.serverRevision, expectedRevision: target.serverRevision,
      expectedValue: 2, compensatesOperationId: "",
    });
    const peer = b.next(frame => frame.type === "component_property_applied" && frame.operationId === edit.operationId);
    const receipt = await a.request(edit);
    assert.equal(receipt.type, "component_property_applied");
    assert.equal((await peer).value, 3);
    await f.restart();
    const legacy = await f.connect("legacy", { expected: "error" });
    assert.equal(legacy.ack.code, "extended_collider_editor_required");
    const resumed = await f.connect("typed-resumed", { extended: true });
    const after = await f.join(resumed, receipt.serverRevision);
    assert.equal(after.type, "component_snapshot", JSON.stringify(after).slice(0, 500));
    assert.notEqual(after.epoch, first.epoch);
    assert.notEqual(after.snapshotHash, first.snapshotHash);
    assert.deepEqual(after.components, first.components);
    assert.equal(after.properties.length, first.properties.length);
    const row = after.properties.find(item => item.componentId === target.componentId && item.propertyPath === "m_Height");
    assert.equal(row.value, 3);
  });
}

import { prepareComponentIdentityBaseline } from "../src/component-foundation.mjs";
import { prepareColliderPropertySnapshot, prepareComponentPropertySnapshot } from "../src/component-property-foundation.mjs";
import { colliderPropertyPolicy } from "../src/component-collider-contract.mjs";

test("typed Collider admission does not expand the generic property budget or trust caller limits", () => {
  const { components, properties } = colliderScene(512, 258);
  const session = { revision: 0, hierarchySceneIds: new Set([sceneId]),
    hierarchyObjects: new Map(components.map(({ objectId }) =>
      [JSON.stringify([sceneId, objectId]), { sceneId, objectId }])) };
  const policy = colliderPropertyPolicy();
  const identity = prepareComponentIdentityBaseline(session, { sceneId, baseRevision: 0, components },
    { maxComponents: 512, supportedTypes: new Set(policy.allowedProperties.keys()) });
  assert.equal(identity.error, undefined);
  const observation = { sceneId, baseRevision: 0, properties };
  assert.equal(prepareComponentPropertySnapshot(session, identity, observation, policy).error, "component_property_limit_exceeded");
  assert.equal(prepareColliderPropertySnapshot(session, identity, observation).properties.length, 2052);
  const changed = properties.map((row, i) => i === 0 ? { ...row, propertyPath: "m_Unshared" } : row);
  policy.allowedProperties.get("UnityEngine.CapsuleCollider").set("m_Unshared", { kind: "boolean" });
  assert.ok(prepareColliderPropertySnapshot(session, identity, { ...observation, properties: changed }, policy).error);
});

test('mixed large typed Scene retains nondefault shape edits through structural undo and restart',async t=>{
 const scene=colliderScene(512,258), f=await fixture(t,scene), cap=65536;
 const a=await f.connect("full",{extended:true});
 await f.bootstrap(a);
 const first=await f.join(a);
 assert.equal(first.type,"component_snapshot"); assert.equal(first.properties.length,2052);
 const narrow=await f.connect("narrow",{maxReceivedMessageBytes:cap,extended:true,supportsMessageParts:true});
 const denied=await f.join(narrow);
 assert.equal(denied.error,"component_snapshot_size_limit");
 const b=await f.connect("fullB",{extended:true});const late=await f.join(b);assert.equal(late.snapshotHash,first.snapshotHash);
 const save=(key,x)=>{
   assert.ok(x.frameBytes>cap&&x.frameBytes<=1024*1024);
   t.diagnostic([key,x.type,x.frameBytes,x.serverRevision,x.properties.length].join(" "));
 };
 save("join",late);
 const {objectId,componentId,typeName}=first.components.find(c=>c.typeName.includes("Capsule"));
 const {epoch}=first;
 const lock=await a.request(envelope("lock_request",{userId:a.userId,sceneId,objectId,...epochOf(a)}));assert.equal(lock.type,"lock_granted");
 let rev=first.serverRevision;
 const values={m_Direction:2,m_Height:3.75,m_Radius:0.625,m_IsTrigger:true,m_Center:{x:-12.25,y:0.125,z:9}};
 for (const [propertyPath,value] of Object.entries(values)){
   const target=first.properties.find(row=>row.componentId===componentId && row.propertyPath===propertyPath);
   const op=envelope("component_property_set",{operationId:"set-"+propertyPath,epoch,sceneId,objectId,componentId,typeName,propertyPath,valueKind:target.valueKind,value,baseRevision:rev,expectedRevision:target.serverRevision,expectedValue:target.value,compensatesOperationId:""});
   const result=await a.request(op);
   assert.equal(result.type,"component_property_applied", JSON.stringify(result).slice(0,400));
   rev+=1;
   assert.equal(result.serverRevision,rev);
   const peer=await b.next(v=>v.operationId===op.operationId);assert.deepEqual(peer.value,value);
 }
 const change=(id,kind,baseRevision,expectedComponentRevision,compensatesOperationId="")=>envelope("component_structure_set",{operationId:id,epoch,sceneId,objectId,componentId,typeName,baseRevision,kind,expectedComponentRevision,compensatesOperationId});
 const stale=await a.request(change("stale","remove_component",rev,0));
 assert.equal(stale.error,"component_compensation_conflict");
 const cmd=change("remove","remove_component",rev,rev);
 const removed=await a.request(cmd);assert.equal(removed.type,"component_structure_applied",JSON.stringify(removed).slice(0,300));
 const del=await b.next(v=>v.operationId==="remove");save('remove',del);assert.equal(del.snapshotHash,removed.snapshotHash);assert.equal(del.tombstones.length,1);assert.equal(del.properties.length,2047);
 const undo=change("restore","add_component",removed.serverRevision,removed.serverRevision,"remove");
 const restored=await a.request(undo);assert.equal(restored.type,"component_structure_applied",JSON.stringify(restored).slice(0,400));
 const check=x=>assert.deepEqual(Object.fromEntries(x.properties.filter(p=>p.componentId===componentId).map(p=>[p.propertyPath,p.value])),values);
 const receiver=await b.next(v=>v.operationId==="restore");save('restore',receiver); assert.equal(receiver.snapshotHash,restored.snapshotHash);check(receiver);assert.equal(receiver.tombstones.length,0);
 const replay=await a.request({...cmd,requestId:"again"});
 assert.equal(replay.replayed,true);assert.equal(replay.snapshotHash,restored.snapshotHash);check(replay);
 await f.restart();
 const old=await f.connect("legacy",{extended:false,expected:"error"});
 assert.equal(old.ack.code,"extended_collider_editor_required");
 const c=await f.connect("fullC",{extended:true});
 const restart=await f.join(c,restored.serverRevision);save('restart',restart);
 assert.notEqual(restart.epoch,first.epoch);assert.deepEqual(restart.components,restored.components);check(restart);
 const w=await f.connect('wide-2',{extended:true});const fresh=await f.join(w,restored.serverRevision);
 assert.equal(fresh.snapshotHash,restart.snapshotHash);
 assert.deepEqual(restart.properties,restored.properties);
});
