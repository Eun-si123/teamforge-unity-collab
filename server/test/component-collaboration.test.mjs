import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { createDescriptor } from "../../project-peer/src/descriptor.mjs";
import { buildManifest } from "../../project-peer/src/manifest.mjs";
import { ProjectCoordinatorCore, createProjectCoordinatorCore } from "../src/project-coordinator-core.mjs";
import { createSessionAuthority, makeSessionKey } from "../src/session-authority.mjs";
import { ComponentCollaboration } from "../src/component-collaboration.mjs";
import { DEFAULTS } from "../src/config.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { temporaryRoot, publicationFixture, cleanup } from "../../project-peer/test/helpers.mjs";

const sceneId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const scenePath = "Assets/Scenes/Shared.unity";
const projectId = "m1-shared-colliders";
const projectUuid = "315b1ce0-5da1-4336-83ba-8ad070f38231";
const boxType = "UnityEngine.BoxCollider", sphereType = "UnityEngine.SphereCollider";
const gid = n => `GlobalObjectId_V1-2-${sceneId}-${n}-0`;
const components = [
  { objectId: gid(10), componentId: gid(20), typeName: boxType },
  { objectId: gid(11), componentId: gid(21), typeName: sphereType },
];
const properties = components.flatMap(identity => [
  { ...identity, propertyPath: "m_IsTrigger", valueKind: "boolean", value: false },
  { ...identity, propertyPath: "m_Center", valueKind: "vector3", value: { x: 0, y: 0, z: 0 } },
  identity.typeName === boxType
    ? { ...identity, propertyPath: "m_Size", valueKind: "vector3", value: { x: 1, y: 2, z: 3 } }
    : { ...identity, propertyPath: "m_Radius", valueKind: "float", value: 0.5 },
]);
const prefabFields = "  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";
const sceneBytes = Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
  `--- !u!1 &10\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: 20}\n` +
  `--- !u!65 &20\nBoxCollider:\n${prefabFields}  m_GameObject: {fileID: 10}\n  m_IsTrigger: 0\n  m_Center: {x: 0, y: 0, z: 0}\n  m_Size: {x: 1, y: 2, z: 3}\n` +
  `--- !u!1 &11\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: 21}\n` +
  `--- !u!135 &21\nSphereCollider:\n${prefabFields}  m_GameObject: {fileID: 11}\n  m_IsTrigger: 0\n  m_Center: {x: 0, y: 0, z: 0}\n  m_Radius: 0.5\n`);
const metaBytes = Buffer.from(`fileFormatVersion: 2\nguid: ${sceneId}\nDefaultImporter:\n  externalObjects: {}\n`);
// A second signed Scene in the same Project proves that an admitted Session
// can release its ledger and admit a different verified Scene.
const scene2Id = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
const scene2Path = "Assets/Scenes/Other.unity";
const gid2 = n => `GlobalObjectId_V1-2-${scene2Id}-${n}-0`;
const scene2Components = [{ objectId: gid2(10), componentId: gid2(20), typeName: boxType }];
const scene2Properties = [
  { ...scene2Components[0], propertyPath: "m_IsTrigger", valueKind: "boolean", value: false },
  { ...scene2Components[0], propertyPath: "m_Center", valueKind: "vector3", value: { x: 0, y: 0, z: 0 } },
  { ...scene2Components[0], propertyPath: "m_Size", valueKind: "vector3", value: { x: 1, y: 2, z: 3 } },
];
const scene2Bytes = Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
  `--- !u!1 &10\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: 20}\n` +
  `--- !u!65 &20\nBoxCollider:\n${prefabFields}  m_GameObject: {fileID: 10}\n  m_IsTrigger: 0\n  m_Center: {x: 0, y: 0, z: 0}\n  m_Size: {x: 1, y: 2, z: 3}\n`);
const scene2MetaBytes = Buffer.from(`fileFormatVersion: 2\nguid: ${scene2Id}\nDefaultImporter:\n  externalObjects: {}\n`);
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
let sequence = 0;
const envelope = (type, fields = {}) => ({ type, protocolVersion: 1, requestId: `m1-${++sequence}`, ...fields });

// Queue complete frames before waiting: a commit can arrive between the two
// peers' awaits, and reconnect deliberately discards an origin's ACK.
async function openClient(url) {
  const socket = new WebSocket(url);
  const queue = [], waiters = [];
  socket.on("message", data => {
    const value = JSON.parse(data.toString("utf8"));
    const index = waiters.findIndex(waiter => waiter.predicate(value));
    if (index < 0) queue.push(value);
    else {
      const [waiter] = waiters.splice(index, 1);
      clearTimeout(waiter.timer);
      waiter.resolve(value);
    }
  });
  await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("WebSocket open timeout")), 3000);
    socket.once("open", () => { clearTimeout(timer); resolve(); });
    socket.once("error", error => { clearTimeout(timer); reject(error); });
  });
  const client = {
    socket,
    send: value => socket.send(JSON.stringify(value)),
    next(predicate = () => true) {
      const index = queue.findIndex(predicate);
      if (index >= 0) return Promise.resolve(queue.splice(index, 1)[0]);
      return new Promise((resolve, reject) => {
        const waiter = { predicate, resolve, timer: null };
        waiter.timer = setTimeout(() => {
          waiters.splice(waiters.indexOf(waiter), 1);
          reject(new Error("Timed out waiting for M1 frame; queued: " + queue.map(value => value.type).join(", ")));
        }, 4000);
        waiters.push(waiter);
      });
    },
    request(value) {
      const result = client.next(reply => reply.requestId === value.requestId);
      client.send(value);
      return result;
    },
    async close() {
      if (socket.readyState === WebSocket.CLOSED) return;
      await new Promise(resolve => { socket.once("close", resolve); socket.terminate(); });
    },
  };
  return client;
}

async function fixture(t, { enabled = true, maximumOperations = 4096, maximumProjectPeers = 32,
  durable = false, retirement = true } = {}) {
  const root = await temporaryRoot("teamforge-m1-wire-");
  const publication = await publicationFixture(root, {
    projectId, projectUuid, assetFiles: { [scenePath]: sceneBytes, [scenePath + ".meta"]: metaBytes,
      [scene2Path]: scene2Bytes, [scene2Path + ".meta"]: scene2MetaBytes },
  });
  const managedRoot = path.join(root, "managed");
  const metadataRoot = path.join(managedRoot,projectUuid,"metadata");
  await mkdir(metadataRoot,{recursive:true});
  await writeFile(path.join(metadataRoot,"project.json"),JSON.stringify({
    schemaVersion:1,productVersion:"0.5.1",projectId,projectUuid,createdAtUnixMs:Date.now(),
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
  // This is fixture storage, never a production approval bypass. The server
  // still validates its current Coordinator's signed manifest and every byte.
  await writeFile(path.join(metadataRoot,"published.json"), JSON.stringify({
    schemaVersion: 1, projectUuid, baselineRevision: 1,
    manifestHash: publication.manifest.manifestHash,
    descriptorHash: publication.descriptor.descriptorHash,
    ownerKeyId: publication.descriptor.ownerKeyId, approvedAtUnixMs: Date.now(),
  }));
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, enableComponentPropertySync: enabled,
    componentProjectManagedRoot: managedRoot, maxRecentOperations: maximumOperations,
    maxProjectPeersPerSession: maximumProjectPeers,
    ...(retirement ? { enableComponentLedgerRetirement: true } : {}),
    ...(durable ? { durableSessionDatabasePath: path.join(root,"sessions.sqlite") } : {}),
    logger: { info() {}, warn() {}, error() {} },
  });
  const address = await server.start();
  const clients = [];
  t.after(async () => {
    await Promise.all(clients.map(client => client.close()));
    await server.stop();
    await cleanup(root);
  });
  // Fixture storage only; the server still verifies the exact signed bytes.
  async function installRevision(manifest, descriptor) {
    for (const file of manifest.files) {
      for (const chunk of file.chunks) await store.put(await publication.store.read(chunk.hash, chunk.size), chunk.hash);
    }
    for (const [directory, hash, value] of [
      ["manifests", manifest.manifestHash, manifest],
      ["descriptors", descriptor.descriptorHash, descriptor],
    ]) {
      await mkdir(path.join(metadataRoot, directory), { recursive: true });
      await writeFile(path.join(metadataRoot, directory, hash + ".json"), JSON.stringify(value));
    }
    await writeFile(path.join(metadataRoot,"published.json"), JSON.stringify({
      schemaVersion: 1, projectUuid, baselineRevision: manifest.baselineRevision,
      manifestHash: manifest.manifestHash, descriptorHash: descriptor.descriptorHash,
      ownerKeyId: descriptor.ownerKeyId, approvedAtUnixMs: Date.now(),
    }));
  }
  const f = {
    server, publication, store, managedRoot, installRevision,
    async connect(userId = "editor-a", capability = true, sessionId = "m1-wire-session") {
      const client = await openClient(`ws://127.0.0.1:${address.port}${address.wsPath}`);
      clients.push(client);
      client.userId = userId;
      client.ack = await client.request(envelope("hello", {
        projectId, sessionId, userId, userName: userId, userColor: "#AABBCC",
        supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
        supportsProjectTransfer: true, supportsComponentPropertySync: capability,
        ...(durable ? { supportsDurableSessionRecovery: true } : {}),
      }));
      assert.equal(client.ack.type, "hello_ack");
      return client;
    },
    async bootstrap(client) {
      const { descriptorSchemaVersion: _schema, projectId: _project, ...descriptor } = publication.descriptor;
      const published = await client.request(envelope("project_baseline_publish", { userId: client.userId, ...descriptor }));
      assert.equal(published.type, "project_baseline_changed");
      return f.seedScene(client, sceneId, components, 0);
    },
    async seedScene(client, targetSceneId, targetComponents, baseRevision) {
      const seeded = await client.request(envelope("hierarchy_seed", {
        userId: client.userId, sceneId: targetSceneId, baseRevision,
        ...(client.ack.authorityEpoch ? { authorityEpoch: client.ack.authorityEpoch } : {}),
        objects: targetComponents.map((row, index) => ({
          objectId: row.objectId, name: (index ? "Sphere" : "Box") + targetSceneId.slice(0, 4),
          parentObjectId: "", siblingIndex: index,
          localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
          localScale: { x: 1, y: 1, z: 1 },
        })),
      }));
      assert.equal(seeded.type, "hierarchy_seed_accepted", JSON.stringify(seeded));
      return seeded.serverRevision;
    },
    join(client, baseRevision = 0, overrides = {}) {
      return client.request(envelope("component_scene_join", {
        sceneId, scenePath, sceneFileSha256: sha(sceneBytes), sceneMetaSha256: sha(metaBytes),
        baseRevision, components, properties,
        ...(client.ack.authorityEpoch ? { authorityEpoch: client.ack.authorityEpoch } : {}),
        ...overrides,
      }));
    },
    joinScene2(client, baseRevision = 0, overrides = {}) {
      return client.request(envelope("component_scene_join", {
        sceneId: scene2Id, scenePath: scene2Path,
        sceneFileSha256: sha(scene2Bytes), sceneMetaSha256: sha(scene2MetaBytes),
        baseRevision, components: scene2Components, properties: scene2Properties,
        ...(client.ack.authorityEpoch ? { authorityEpoch: client.ack.authorityEpoch } : {}),
        ...overrides,
      }));
    },
    retire(client, ledger, overrides = {}) {
      return client.request(envelope("component_ledger_retire", {
        sceneId: ledger.sceneId, epoch: ledger.epoch, serverRevision: ledger.serverRevision,
        snapshotHash: ledger.snapshotHash, confirm: "retire_ledger", ...overrides,
      }));
    },
    async lock(client, objectId = gid(10)) {
      const result = await client.request(envelope("lock_request", { userId: client.userId, sceneId, objectId }));
      assert.equal(result.type, "lock_granted", JSON.stringify(result));
      return result;
    },
    async release(client, objectId = gid(10)) {
      const result = await client.request(envelope("lock_release", { userId: client.userId, sceneId, objectId }));
      assert.equal(result.type, "lock_released");
    },
    set(snapshot, overrides = {}) {
      const target = snapshot.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger");
      return envelope("component_property_set", {
        operationId: `operation-${++sequence}`, epoch: snapshot.epoch,
        sceneId, objectId: gid(10), componentId: gid(20), typeName: boxType,
        propertyPath: "m_IsTrigger", valueKind: "boolean", value: !target.value,
        baseRevision: snapshot.serverRevision, expectedRevision: target.serverRevision,
        expectedValue: target.value, compensatesOperationId: "", ...overrides,
      });
    },    snapshot(client, current, overrides = {}) {
      return client.request(envelope("component_snapshot_request", { sceneId, epoch: current.epoch, ...overrides }));
    },
  };
  return f;
}

function assertSnapshot(value) {
  assert.equal(value.type, "component_snapshot", JSON.stringify(value));
  assert.equal(value.sceneId, sceneId);
  assert.equal(value.properties.length, 6);
  assert.match(value.epoch, /^[a-f0-9-]{36}$/);
  assert.match(value.snapshotHash, /^[a-f0-9]{64}$/);
}
function assertRejected(value, pattern = /./) {
  assert.equal(value.type, "component_property_rejected", JSON.stringify(value));
  assert.match(value.error, pattern);
}

test("M1 real WebSocket repeats unsaved Box/Sphere edits, shares revisions and reports Editor application separately", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  assert.equal(a.ack.componentPropertySyncEnabled, true);
  assert.equal(a.ack.componentStructureSyncEnabled, false);
  await f.bootstrap(a);
  const first = await f.join(a);
  assertSnapshot(first);
  const b = await f.connect("editor-b");
  const joinedB = await f.join(b);
  assertSnapshot(joinedB);
  assert.equal(joinedB.snapshotHash, first.snapshotHash);
  await f.lock(a);
  const edit = f.set(first);
  const broadcast = b.next(value => value.type === "component_property_applied" && value.operationId === edit.operationId);
  const applied = await a.request(edit);
  assert.equal(applied.type, "component_property_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, first.serverRevision + 1);
  assert.equal(applied.previousValue, false);
  assert.equal((await broadcast).value, true);
  const snapshot = await f.snapshot(b, joinedB);
  assertSnapshot(snapshot);
  assert.equal(snapshot.properties.find(row => row.propertyPath === "m_IsTrigger" && row.componentId === gid(20)).value, true);
  assert.equal(snapshot.serverRevision, applied.serverRevision);

  const report = await b.request(envelope("component_apply_report", {
    sceneId, epoch: snapshot.epoch, serverRevision: snapshot.serverRevision,
    snapshotHash: snapshot.snapshotHash, status: "applied",
  }));
  assert.equal(report.type, "component_apply_report_ack");
  assert.equal(report.status, "editor_report_recorded");
  assert.equal(report.editorStatus, "applied");
  assert.equal(report.diskSaved, false);
  const forgedReport = await b.request(envelope("component_apply_report", {
    sceneId, epoch: snapshot.epoch, serverRevision: snapshot.serverRevision,
    snapshotHash: "f".repeat(64), status: "applied",
  }));
  assertRejected(forgedReport, /report|snapshot|hash/);

  // A Transform update advances the SAME Session revision without invalidating
  // the already admitted runtime Collider ledger or requiring a Scene save.
  const transformed = await a.request(envelope("transform_update", {
    userId: a.userId, sceneId, objectId: gid(10), operationId: `transform-${++sequence}`,
    baseRevision: snapshot.serverRevision, localPosition: { x: 5, y: 0, z: 0 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  }));
  assert.equal(transformed.type, "transform_applied", JSON.stringify(transformed));
  const afterTransform = await f.snapshot(a, snapshot);
  assertSnapshot(afterTransform);
  assert.equal(afterTransform.serverRevision, transformed.serverRevision);
  const second = await a.request(f.set(afterTransform, {
    propertyPath: "m_Center", valueKind: "vector3", value: { x: 1.25, y: -2.5, z: 3 },
    expectedRevision: first.serverRevision, expectedValue: { x: 0, y: 0, z: 0 },
  }));
  assert.equal(second.type, "component_property_applied", JSON.stringify(second));
  assert.equal(second.serverRevision, transformed.serverRevision + 1);
  await f.release(a);
  await f.lock(b, gid(11));
  const sphereState = await f.snapshot(b, joinedB);
  const sphere = await b.request(f.set(sphereState, {
    objectId: gid(11), componentId: gid(21), typeName: sphereType,
    propertyPath: "m_Radius", valueKind: "float", value: 2.75,
    expectedRevision: first.serverRevision, expectedValue: 0.5,
  }));
  assert.equal(sphere.type, "component_property_applied", JSON.stringify(sphere));
  const finalA = await f.snapshot(a, first), finalB = await f.snapshot(b, first);
  assert.deepEqual(finalA.properties, finalB.properties);
  assert.equal(finalA.snapshotHash, finalB.snapshotHash);
});

for (const mode of ["own", "peer", "same-value", "history-evicted"]) {
  test("M1 repeated personal Collider inverse: " + mode, async t => {
    const f = await fixture(t, mode === "history-evicted" ? { maximumOperations: 2 } : {});
    const a = await f.connect();
    await f.bootstrap(a);
    const initial = await f.join(a);
    const b = await f.connect("editor-b");
    await f.join(b);
    await f.lock(a);
    const snapshot = () => f.snapshot(a, initial);
    const center = state => state.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_Center");
    const move = async (client, x, inverse = "") => {
      const current = await snapshot();
      const row = center(current);
      return client.request(f.set(current, {
        propertyPath: row.propertyPath, valueKind: row.valueKind, value: { x, y: 0, z: 0 },
        expectedValue: row.value, expectedRevision: row.serverRevision, compensatesOperationId: inverse,
      }));
    };
    const first = await move(a, 1);
    assert.equal(first.type, "component_property_applied");
    if (mode === "peer" || mode === "own") {
      await f.release(a);
      await f.lock(b);
      // A fresh edit on another field must not invalidate this user's history.
      assert.equal((await b.request(f.set(await snapshot()))).type, "component_property_applied");
      if (mode === "own") { await f.release(b); await f.lock(a); }
    }
    const writer = mode === "peer" ? b : a;
    const second = await move(writer, 2);
    assert.equal(second.type, "component_property_applied");
    const back = await move(writer, 1, mode === "same-value" ? "" : second.operationId);
    assert.equal(back.type, "component_property_applied");
    if (mode === "peer") { await f.release(b); await f.lock(a); }
    const beforeUndo = await snapshot();
    assert.equal(center(beforeUndo).value.x, 1);
    const undo = await move(a, 0, first.operationId);
    if (mode === "own") {
      assert.equal(undo.type, "component_property_applied");
      const redoFirst = await move(a, 1, undo.operationId);
      assert.equal(redoFirst.type, "component_property_applied");
      assert.equal((await move(a, 2, back.operationId)).type, "component_property_applied");
      const after = await snapshot();
      assert.equal(center(after).value.x, 2);
      assert.equal(after.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger").value, true);
    } else {
      assertRejected(undo, /compensation_conflict/);
      assert.equal((await snapshot()).snapshotHash, beforeUndo.snapshotHash);
    }
    assert.equal((await f.snapshot(b, initial)).snapshotHash, (await snapshot()).snapshotHash);
  });
}

test("M1 rejects stale epoch, revision and foreign lock; conditional Undo cannot overwrite a newer peer edit", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial);
  const b = await f.connect("editor-b");
  await f.join(b);
  await f.lock(a);
  assertRejected(await b.request(f.set(initial)), /lock/);
  assertRejected(await a.request(f.set(initial, { epoch: "00000000-0000-0000-0000-000000000001" })), /epoch/);
  assertRejected(await a.request(f.set(initial, { baseRevision: 999 })), /revision/);
  const original = f.set(initial);
  const applied = await a.request(original);
  assert.equal(applied.type, "component_property_applied");
  assertRejected(await a.request(f.set(initial)), /revision/);
  let current = await f.snapshot(a, initial);
  const undo = await a.request(f.set(current, { value: false, compensatesOperationId: original.operationId }));
  assert.equal(undo.type, "component_property_applied", JSON.stringify(undo));
  assert.equal(undo.value, false);
  current = await f.snapshot(a, initial);
  const ownAgain = f.set(current);
  assert.equal((await a.request(ownAgain)).type, "component_property_applied");
  await f.release(a);
  await f.lock(b);
  current = await f.snapshot(b, initial);
  assertRejected(await b.request(f.set(current, { value: false, compensatesOperationId: ownAgain.operationId })), /undo|compensat|owner/);
  const peerEdit = await b.request(f.set(current, { value: false }));
  assert.equal(peerEdit.type, "component_property_applied");
  await f.release(b);
  await f.lock(a);
  const staleUndo = f.set({ ...current, serverRevision: peerEdit.serverRevision }, {
    value: false, expectedValue: true, expectedRevision: peerEdit.serverRevision - 1,
    compensatesOperationId: ownAgain.operationId,
  });
  assertRejected(await a.request(staleUndo), /condition|conflict|revision|undo|compensat/);
  const after = await f.snapshot(a, initial);
  assert.equal(after.serverRevision, peerEdit.serverRevision);
  assert.equal(after.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger").value, false);
});

test("M1 duplicate and lost-ACK reconnect preserve one commit; late peers get dirty runtime values", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial);
  const witness = await f.connect("editor-b");
  await f.join(witness);
  await f.lock(a);
  const edit = f.set(initial);
  const observed = witness.next(value => value.type === "component_property_applied" && value.operationId === edit.operationId);
  a.send(edit);
  const committed = await observed;
  await a.close(); // Discard the origin ACK. The server's commit is authoritative.
  const reconnected = await f.connect("editor-a");
  const recovered = await f.join(reconnected, committed.serverRevision);
  assertSnapshot(recovered);
  assert.equal(recovered.epoch, initial.epoch);
  assert.equal(recovered.serverRevision, committed.serverRevision);
  assert.equal(recovered.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger").value, true);
  const replay = await reconnected.request({ ...edit, requestId: `retry-${++sequence}` });
  assert.equal(replay.type, "component_property_applied", JSON.stringify(replay));
  assert.equal(replay.serverRevision, committed.serverRevision);
  assertRejected(await reconnected.request({ ...edit, requestId: `collision-${++sequence}`, value: false }), /operation_id_conflict/);
  const late = await f.connect("editor-c");
  const lateState = await f.join(late, committed.serverRevision);
  assertSnapshot(lateState);
  assert.deepEqual(lateState.properties, recovered.properties);
  assert.equal(lateState.snapshotHash, recovered.snapshotHash);
  await witness.close();
  await reconnected.close();
  await late.close();
  const allBack = await f.connect("editor-a");
  const afterAllDisconnected = await f.join(allBack, committed.serverRevision);
  assertSnapshot(afterAllDisconnected);
  assert.equal(afterAllDisconnected.epoch, initial.epoch);
  assert.equal(afterAllDisconnected.serverRevision, committed.serverRevision);
});

test("M1 signed source mismatch and legacy capability never acquire edit authority", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  assertRejected(await f.join(a, 0, { sceneFileSha256: "f".repeat(64) }), /source|hash/);
  const tampered = properties.map(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger" ? { ...row, value: true } : row);
  assertRejected(await f.join(a, 0, { properties: tampered }), /source|serialized|collider|value/);
  const initial = await f.join(a);
  assertSnapshot(initial);
  const legacy = await f.connect("legacy-editor", false);
  assert.notEqual(legacy.ack.componentPropertySyncEnabled, true);
  assertRejected(await f.join(legacy), /capab|negotiat|unsupported/);
  const locked = await legacy.request(envelope("lock_request", { userId: legacy.userId, sceneId, objectId: gid(10) }));
  assert.equal(locked.type, "error", JSON.stringify(locked));
  assert.match(locked.code, /component|capab/);
  const transformed = await legacy.request(envelope("transform_update", {
    userId: legacy.userId, sceneId, objectId: gid(10), operationId: "legacy-transform", baseRevision: 0,
    localPosition: { x: 9, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  }));
  assert.equal(transformed.type, "error", JSON.stringify(transformed));
  assert.match(transformed.code, /component|capab/);
  const renamed = await legacy.request(envelope("hierarchy_operation", {
    userId: legacy.userId, sceneId, objectId: gid(10), operationId: "legacy-rename",
    kind: "rename_object", baseRevision: initial.serverRevision, name: "Legacy rename",
  }));
  assert.equal(renamed.type, "error", JSON.stringify(renamed));
  assert.match(renamed.code, /component|capab/);
  const after = await f.snapshot(a, initial);
  assert.equal(after.serverRevision, initial.serverRevision);
});

test("M1 refuses altered signed Scene chunks before first admission", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const scene = f.publication.manifest.files.find(file => file.path === scenePath);
  const chunk = scene.chunks[0];
  const corrupted = Buffer.from(await f.store.read(chunk.hash, chunk.size));
  corrupted[0] ^= 1;
  await writeFile(f.store.pathForHash(chunk.hash), corrupted);
  const result = await f.join(a);
  assertRejected(result, /source|hash|chunk/);
});

test("M1 replay after another peer changes the property never reapplies the old value", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial);
  const b = await f.connect("editor-b");
  await f.join(b);
  await f.lock(a);
  const original = f.set(initial);
  const first = await a.request(original);
  assert.equal(first.type, "component_property_applied");
  await f.release(a);
  await f.lock(b);
  const current = await f.snapshot(b, initial);
  const newer = await b.request(f.set(current));
  assert.equal(newer.type, "component_property_applied");
  const replay = await a.request({ ...original, requestId: `late-retry-${++sequence}` });
  assert.equal(replay.type, "component_property_applied");
  assert.equal(replay.serverRevision, first.serverRevision);
  const after = await f.snapshot(a, initial);
  assert.equal(after.serverRevision, newer.serverRevision);
  assert.equal(after.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger").value, false);
});

test("M1 conditional Undo preserves unrelated peer edits; malformed numeric and target data cannot mutate", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial);
  const b = await f.connect("editor-b");
  await f.join(b);
  await f.lock(a);
  const original = f.set(initial);
  assert.equal((await a.request(original)).type, "component_property_applied");
  await f.lock(b, gid(11));
  const current = await f.snapshot(b, initial);
  const radiusEdit = await b.request(f.set(current, {
    objectId: gid(11), componentId: gid(21), typeName: sphereType,
    propertyPath: "m_Radius", valueKind: "float", value: 3.5,
    expectedRevision: initial.serverRevision, expectedValue: 0.5,
  }));
  assert.equal(radiusEdit.type, "component_property_applied");
  const beforeUndo = await f.snapshot(a, initial);
  const undo = await a.request(f.set(beforeUndo, { value: false, compensatesOperationId: original.operationId }));
  assert.equal(undo.type, "component_property_applied", JSON.stringify(undo));
  const afterUndo = await f.snapshot(a, initial);
  assert.equal(afterUndo.properties.find(row => row.componentId === gid(21) && row.propertyPath === "m_Radius").value, 3.5);
  for (const invalid of [
    { propertyPath: "m_Size", valueKind: "vector3", value: null, expectedRevision: 0, expectedValue: { x: 1, y: 2, z: 3 } },
    { propertyPath: "m_Size", valueKind: "vector3", value: { x: -1, y: 1, z: 1 }, expectedRevision: 0, expectedValue: { x: 1, y: 2, z: 3 } },
    { propertyPath: "m_Center", valueKind: "vector3", value: { x: 1, y: 2, z: 3, w: 4 }, expectedRevision: 0, expectedValue: { x: 0, y: 0, z: 0 } },
    { propertyPath: "m_Center", valueKind: "vector3", value: { x: 100_001, y: 0, z: 0 }, expectedRevision: 0, expectedValue: { x: 0, y: 0, z: 0 } },
    { propertyPath: "m_Size", valueKind: "vector3", value: { x: 1, y: 100_000.5, z: 1 }, expectedRevision: 0, expectedValue: { x: 1, y: 2, z: 3 } },
    { componentId: gid(999) },
    { propertyPath: "m_Script" },
  ]) assertRejected(await a.request(f.set(afterUndo, invalid)));
  const finalState = await f.snapshot(a, initial);
  assert.equal(finalState.serverRevision, undo.serverRevision);
  assert.deepEqual(finalState.properties, afterUndo.properties);
  // An ordinary large level Collider (a 500-unit floor) is a normal edit.
  const sizeRow = finalState.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_Size");
  const floor = await a.request(f.set(finalState, {
    propertyPath: "m_Size", valueKind: "vector3", value: { x: 500, y: 1, z: 100_000 },
    expectedRevision: sizeRow.serverRevision, expectedValue: sizeRow.value,
  }));
  assert.equal(floor.type, "component_property_applied", JSON.stringify(floor));
  assert.deepEqual((await f.snapshot(a, initial)).properties.find(row =>
    row.componentId === gid(20) && row.propertyPath === "m_Size").value, { x: 500, y: 1, z: 100_000 });
});

test("M1 Unity float32 values survive differently formatted numeric before-images and replay", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial);
  await f.lock(a);
  const firstEdit = f.set(initial, {
    propertyPath: "m_Center", valueKind: "vector3", value: { x: 0.1, y: -0.2, z: 0.3 },
    expectedValue: { x: 0, y: 0, z: 0 }, expectedRevision: 0,
  });
  const first = await a.request(firstEdit);
  assert.equal(first.type, "component_property_applied", JSON.stringify(first));
  assert.deepEqual(first.value, { x: Math.fround(0.1), y: Math.fround(-0.2), z: Math.fround(0.3) });
  const snapshot = await f.snapshot(a, initial);
  const next = await a.request(f.set(snapshot, {
    propertyPath: "m_Center", valueKind: "vector3", value: { x: 0.4, y: 0.5, z: -0.6 },
    // JsonUtility can emit a short decimal for the same single-precision value.
    expectedValue: { x: 0.1, y: -0.2, z: 0.3 }, expectedRevision: first.serverRevision,
  }));
  assert.equal(next.type, "component_property_applied", JSON.stringify(next));
  const replay = await a.request({
    ...firstEdit, requestId: `float-retry-${++sequence}`,
    value: { x: Math.fround(0.1), y: Math.fround(-0.2), z: Math.fround(0.3) },
  });
  assert.equal(replay.type, "component_property_applied", JSON.stringify(replay));
  assert.equal(replay.serverRevision, first.serverRevision);
  const after = await f.snapshot(a, initial);
  assert.equal(after.serverRevision, next.serverRevision);
  assert.deepEqual(after.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_Center").value,
    { x: Math.fround(0.4), y: Math.fround(0.5), z: Math.fround(-0.6) });
});

test("M1 refuses a signed admission when shared authority changes during actual chunk reads", async t => {
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  await f.lock(a);
  const scene = f.publication.manifest.files.find(file => file.path === scenePath);
  const originalRead = ChunkStore.prototype.read;
  let entered, release, intercepted = false;
  const reading = new Promise(resolve => { entered = resolve; });
  const resume = new Promise(resolve => { release = resolve; });
  let timer;
  ChunkStore.prototype.read = async function(hash, size) {
    if (!intercepted && this.root === f.store.root && hash === scene.chunks[0].hash) {
      intercepted = true;
      entered();
      await resume;
    }
    return originalRead.call(this, hash, size);
  };
  try {
    const pending = f.join(a);
    await Promise.race([reading, new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error("Admission did not reach the real Scene chunk read")), 3000);
    })]);
    clearTimeout(timer);
    const transformed = await a.request(envelope("transform_update", {
      userId: a.userId, sceneId, objectId: gid(10), operationId: "during-source-read", baseRevision: 0,
      localPosition: { x: 8, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    }));
    assert.equal(transformed.type, "transform_applied");
    release();
    const refused = await pending;
    assertRejected(refused, /changed|stale|revision/);
    const admitted = await f.join(a, transformed.serverRevision);
    assertSnapshot(admitted);
    assert.equal(admitted.serverRevision, transformed.serverRevision);
    assert.equal(admitted.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger").value, false);
  } finally {
    clearTimeout(timer);
    release();
    ChunkStore.prototype.read = originalRead;
  }
});

// Node peer tests prove the real server protocol, never native Unity Editor
// writes, Undo history behavior, saved Scene reopening or two-PC operation.


test("M1 runtime save/reopen rejoins changed saved bytes without granting changed Component identity", async t => {
  const f = await fixture(t);
  const a = await f.connect(); await f.bootstrap(a);
  const initial = await f.join(a); assertSnapshot(initial); await f.lock(a);
  const accepted = await a.request(f.set(initial));
  const runtime = await f.snapshot(a,initial);
  assert.equal(accepted.type,"component_property_applied");
  await a.close();
  const back = await f.connect();
  const changedProperties = runtime.properties.map(({objectId,componentId,typeName,propertyPath,valueKind,value})=>
    ({objectId,componentId,typeName,propertyPath,valueKind,value}));
  const reopened = await f.join(back,runtime.serverRevision,{
    sceneFileSha256:"f".repeat(64),properties:changedProperties,
  });
  assertSnapshot(reopened); assert.equal(reopened.epoch,initial.epoch);
  assert.deepEqual(reopened.properties,runtime.properties);
  const wrong = components.map((row,index)=>index ? row : {...row,componentId:gid(22)});
  assertRejected(await f.join(back,runtime.serverRevision,{components:wrong}),/identity|property|collider/);
});

test("M1 refuses Collider owner deletion and raw values that float32 rounding would hide", async t => {
  const f = await fixture(t); const a = await f.connect(); await f.bootstrap(a);
  const initial = await f.join(a); assertSnapshot(initial); await f.lock(a);
  const deletion = await a.request(envelope("hierarchy_operation",{
    operationId:"delete-shared-collider",userId:a.userId,sceneId,objectId:gid(10),
    kind:"delete_object",baseRevision:initial.serverRevision,
  }));
  assert.equal(deletion.type,"hierarchy_conflict");
  assert.equal(deletion.reason,"component_structure_sync_required");
  for (const [propertyPath,value,valueKind,expectedValue] of [
    // float32 rounds 100000.001 to exactly 100000; the raw value must still fail.
    ["m_Center",{x:100_000.001,y:0,z:0},"vector3",{x:0,y:0,z:0}],
    ["m_Size",{x:-1e-50,y:2,z:3},"vector3",{x:1,y:2,z:3}],
  ]) {
    assertRejected(await a.request(f.set(initial,{propertyPath,value,valueKind,expectedValue})),/range/);
  }
  await f.lock(a,gid(11));
  assertRejected(await a.request(f.set(initial,{objectId:gid(11),componentId:gid(21),typeName:sphereType,
    propertyPath:"m_Radius",valueKind:"float",value:-1e-50,expectedValue:0.5})),/range/);
  const after = await f.snapshot(a,initial);
  assert.equal(after.serverRevision,initial.serverRevision);
  assert.deepEqual(after.properties,initial.properties);
});

test("M1 bounded history keeps accepting new edits and cannot resurrect an evicted operation", async t => {
  const f = await fixture(t,{maximumOperations:4}); const a = await f.connect(); await f.bootstrap(a);
  const initial = await f.join(a); assertSnapshot(initial); await f.lock(a);
  let current = initial, first;
  for (let index=0;index<7;index++) {
    const operation = f.set(current);
    if (!first) first = operation;
    const accepted = await a.request(operation);
    assert.equal(accepted.type,"component_property_applied",JSON.stringify(accepted));
    current = await f.snapshot(a,initial);
  }
  assert.equal(current.serverRevision,initial.serverRevision+7);
  assertRejected(await a.request({...first,requestId:"evicted-retry"}),/stale_revision/);
  assert.equal((await f.snapshot(a,initial)).serverRevision,current.serverRevision);
});


test("M1 Hierarchy capability gate uses the same trimmed Scene identity as the actual operation", async t=>{
  const f = await fixture(t); const a = await f.connect(); await f.bootstrap(a);
  const initial = await f.join(a); assertSnapshot(initial);
  for (const capability of [false,true]) {
    const unjoined = await f.connect(capability ? "capable-unjoined" : "legacy-unjoined",capability);
    const rejected = await unjoined.request(envelope("hierarchy_operation",{
      userId:unjoined.userId,sceneId:" "+sceneId+" ",objectId:gid(10),
      operationId:"whitespace-rename-"+capability,baseRevision:initial.serverRevision,
      kind:"rename_object",name:"must not rename shared Collider owner",
    }));
    assert.equal(rejected.type,"error",JSON.stringify(rejected));
    assert.equal(rejected.code,"component_sync_required");
  }
  const retained = await f.snapshot(a,initial);
  assert.equal(retained.serverRevision,initial.serverRevision);
});

test("M1 Project capacity denial disables Collider capability without breaking Hello or Presence", async t=>{
  const f = await fixture(t,{maximumProjectPeers:1}); const first = await f.connect();
  assert.equal(first.ack.componentPropertySyncEnabled,true);
  const rejected = await f.connect("over-capacity");
  assert.equal(rejected.ack.projectTransferEnabled,false);
  assert.equal(rejected.ack.componentPropertySyncEnabled,false);
  assert.equal(rejected.ack.presenceEnabled,true);
  assert.equal(rejected.ack.transformSyncEnabled,true);
  assert.equal((await rejected.request(envelope("ping",{clientTimestampUnixMs:Date.now()}))).type,"pong");
  const presence = await rejected.next(message=>message.type==="presence_snapshot");
  assert(presence.members.some(member=>member.userId===rejected.userId));
  // If a registration fails despite a successful preflight, the final ACK
  // must still advertise the actual result rather than an impossible capability.
  const originalCapacity = ProjectCoordinatorCore.prototype.registrationCapacityError;
  try {
    ProjectCoordinatorCore.prototype.registrationCapacityError = ()=>null;
    const failedRegistration = await f.connect("registration-denied-after-preflight");
    assert.equal(failedRegistration.ack.projectTransferEnabled,false);
    assert.equal(failedRegistration.ack.componentPropertySyncEnabled,false);
    assert.equal(failedRegistration.ack.presenceEnabled,true);
  } finally { ProjectCoordinatorCore.prototype.registrationCapacityError = originalCapacity; }
});

test("M1 preserves accepted runtime state by rejecting Project baseline rotation across Sessions", async t=>{
  const f = await fixture(t); const a = await f.connect(); await f.bootstrap(a);
  const initial = await f.join(a); assertSnapshot(initial); await f.lock(a);
  assert.equal((await a.request(f.set(initial))).type,"component_property_applied");
  const before = await f.snapshot(a,initial);
  const publisher = await f.connect("publisher-other-session",true,"other-session");
  const {descriptorSchemaVersion:_schema,projectId:_project,...sameDescriptor}=f.publication.descriptor;
  const replay = await publisher.request(envelope("project_baseline_publish",{userId:publisher.userId,...sameDescriptor}));
  assert.equal(replay.type,"project_baseline_changed"); assert.equal(replay.idempotent,true);
  const {manifest}=await buildManifest({projectRoot:f.publication.projectRoot,projectUuid,
    baselineRevision:2,chunkSize:65536,store:f.publication.store});
  const next = createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:manifest.manifestHash,unityVersion:"6000.3.21f1",ownerIdentity:f.publication.owner});
  const {descriptorSchemaVersion:_nextSchema,projectId:_nextProject,...wireNext}=next;
  const denied = await publisher.request(envelope("project_baseline_publish",{userId:publisher.userId,...wireNext}));
  assert.equal(denied.type,"error"); assert.equal(denied.code,"component_checkpoint_required");
  const after = await f.snapshot(a,initial); assertSnapshot(after);
  assert.equal(after.epoch,before.epoch); assert.equal(after.serverRevision,before.serverRevision);
  assert.deepEqual(after.properties,before.properties); assert.deepEqual(after.source,before.source);
  const continued = await a.request(f.set(after));
  assert.equal(continued.type,"component_property_applied",JSON.stringify(continued));
});

test("M1 concurrent signed admissions cannot exceed the retained 128-Session capacity", async t=>{
  const f = await fixture(t);
  let retained;
  for (let index=0;index<127;index++) {
    const client = await f.connect("capacity-owner",true,"retained-"+index);
    await f.bootstrap(client);
    const snapshot = await f.join(client); assertSnapshot(snapshot);
    if (index===0) {
      await f.lock(client);
      assert.equal((await client.request(f.set(snapshot))).type,"component_property_applied");
      retained = await f.snapshot(client,snapshot);
    }
    await client.close();
  }
  const a = await f.connect("racer-a",true,"capacity-racer-a");
  const b = await f.connect("racer-b",true,"capacity-racer-b");
  await f.bootstrap(a); await f.bootstrap(b);
  const scene = f.publication.manifest.files.find(file=>file.path===scenePath);
  const originalRead = ChunkStore.prototype.read;
  const blocked = new WeakSet();
  let entrants=0, entered, release, timer;
  const bothReading = new Promise(resolve=>{entered=resolve;});
  const resume = new Promise(resolve=>{release=resolve;});
  ChunkStore.prototype.read = async function(hash,size) {
    if (this.root===f.store.root && hash===scene.chunks[0].hash && !blocked.has(this)) {
      blocked.add(this);
      if (++entrants===2) entered();
      await resume;
    }
    return originalRead.call(this,hash,size);
  };
  try {
    const admissions = [f.join(a),f.join(b)];
    await Promise.race([bothReading,new Promise((_,reject)=>{
      timer=setTimeout(()=>reject(new Error("Both admissions did not reach signed Scene IO")),3000);
    })]);
    clearTimeout(timer); release();
    const results = await Promise.all(admissions);
    assert.equal(results.filter(result=>result.type==="component_snapshot").length,1,
      "Exactly one of the two in-flight admissions may claim the final retained slot.");
    const refused = results.find(result=>result.type==="component_property_rejected");
    assertRejected(refused,/component_session_capacity/);
  } finally {
    clearTimeout(timer); release(); ChunkStore.prototype.read = originalRead;
  }
  const reconnected = await f.connect("capacity-owner",true,"retained-0");
  const recovered = await f.join(reconnected,retained.serverRevision);
  assertSnapshot(recovered);
  assert.equal(recovered.epoch,retained.epoch);
  assert.deepEqual(recovered.properties,retained.properties,
    "Reaching capacity must preserve previously accepted runtime work.");
});


test("M1 Scene readiness metadata precedes snapshots and reconnect Hello while preserving legacy shape", async t=>{
  const f = await fixture(t);
  const a = await f.connect();
  assert.equal(a.ack.componentPropertySceneId,"");
  await f.bootstrap(a);
  const b = await f.connect("already-connected-opt-in");
  assert.equal(b.ack.componentPropertySceneId,"");
  const bNotice = b.next(message=>message.type==="component_scene_required");
  const order = [];
  const captureOrder = data=>{
    const frame = JSON.parse(data.toString("utf8"));
    if (["component_scene_required","component_snapshot"].includes(frame.type)) order.push(frame.type);
  };
  a.socket.on("message",captureOrder);
  const snapshot = await f.join(a); assertSnapshot(snapshot);
  a.socket.off("message",captureOrder);
  assert.deepEqual(order,["component_scene_required","component_snapshot"]);
  const required = await bNotice;
  assert.deepEqual(required,{type:"component_scene_required",protocolVersion:1,
    sceneId,serverRevision:snapshot.serverRevision});
  const ownNotice = await a.next(message=>message.type==="component_scene_required");
  assert.deepEqual(ownNotice,required);
  const joinedB = await f.join(b); assertSnapshot(joinedB);
  await a.close();
  const reconnected = await f.connect();
  assert.equal(reconnected.ack.componentPropertySyncEnabled,true);
  assert.equal(reconnected.ack.componentPropertySceneId,sceneId);
  const legacy = await f.connect("legacy-no-readiness",false);
  assert.equal(Object.hasOwn(legacy.ack,"componentPropertySceneId"),false);
  assert.equal(Object.hasOwn(legacy.ack,"componentPropertySyncEnabled"),false);
  const spoof = await b.request(envelope("component_scene_required",{sceneId,serverRevision:0}));
  assert.equal(spoof.type,"error"); assert.equal(spoof.code,"unsupported_message");
  assert.equal((await f.snapshot(b,joinedB)).epoch,snapshot.epoch);
});

// Issue #560: a retained Collider Session ledger keeps its accepted work and a
// bounded capacity slot. It is never dropped implicitly, and a signed baseline
// change is refused until the exact live ledger is retired explicitly.
test("M5 signed baseline rotation requires an explicit retirement receipt; stale operations and stale signed bytes stay refused", async t=>{
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a); assertSnapshot(initial);
  await f.lock(a);
  const applied = await a.request(f.set(initial));
  assert.equal(applied.type,"component_property_applied",JSON.stringify(applied));
  const accepted = await f.snapshot(a, initial);
  assert.equal(accepted.properties.find(row=>row.componentId===gid(20)&&row.propertyPath==="m_IsTrigger").value,true);
  assert.equal(accepted.source.baselineRevision,1);
  const peer = await f.connect("editor-b");
  assertSnapshot(await f.join(peer,accepted.serverRevision));

  // The next signed Scene saves a different Box size and does NOT contain the
  // accepted runtime trigger edit.
  const nextSceneBytes = Buffer.from(sceneBytes.toString("utf8")
    .replace("m_Size: {x: 1, y: 2, z: 3}","m_Size: {x: 1, y: 2, z: 4}"));
  await writeFile(path.join(f.publication.projectRoot,"Assets","Scenes","Shared.unity"),nextSceneBytes);
  const {manifest:nextManifest} = await buildManifest({projectRoot:f.publication.projectRoot,
    projectUuid,baselineRevision:2,chunkSize:65536,store:f.publication.store});
  const nextDescriptor = createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:nextManifest.manifestHash,unityVersion:"6000.3.21f1",ownerIdentity:f.publication.owner});
  const {descriptorSchemaVersion:_nextSchema,projectId:_nextProject,...wireNext} = nextDescriptor;
  const publisher = await f.connect("publisher-other-session",true,"other-session");
  const publish = () => publisher.request(envelope("project_baseline_publish",{userId:publisher.userId,...wireNext}));

  // Rotation is still fail-closed while the ledger retains accepted work.
  const blocked = await publish();
  assert.equal(blocked.type,"error",JSON.stringify(blocked));
  assert.equal(blocked.code,"component_checkpoint_required");
  const untouched = await f.snapshot(a,initial);
  assert.equal(untouched.epoch,accepted.epoch);
  assert.equal(untouched.snapshotHash,accepted.snapshotHash);

  // Retirement is never implicit: confirmation, exact identity and digest.
  assertRejected(await f.retire(a,accepted,{confirm:"drop_ledger"}),/confirm/);
  const wrongView = await f.retire(a,{...accepted,snapshotHash:"f".repeat(64)});
  assertRejected(wrongView,/stale_view/);
  assert.equal(wrongView.ledger.snapshotHash,accepted.snapshotHash);
  assert.equal(wrongView.ledger.epoch,accepted.epoch);

  const retired = await f.retire(a,accepted);
  assert.equal(retired.type,"component_ledger_retired",JSON.stringify(retired));
  assert.equal(retired.status,"checkpoint_handoff");
  assert.equal(retired.sceneId,sceneId);
  assert.equal(retired.epoch,accepted.epoch);
  assert.equal(retired.serverRevision,accepted.serverRevision);
  assert.equal(retired.snapshotHash,accepted.snapshotHash);
  assert.deepEqual(retired.source,accepted.source);
  assert.equal(retired.source.baselineRevision,1);
  assert.equal(retired.currentBaseline.baselineRevision,1);
  assert.deepEqual(retired.counts,{properties:6,components:0,tombstones:0});
  assert.deepEqual(retired.capacity,{retainedLedgers:0,maximumLedgers:128});
  assert.equal(retired.preservedAcceptedWork,true);
  assert.equal(retired.serverCommitted,true);
  assert.equal(retired.editorApplyVerified,false);
  assert.equal(retired.diskSaved,false);

  // The other joined Editor receives the same receipt and loses edit authority.
  const peerReceipt = await peer.next(message=>message.type==="component_ledger_retired");
  assert.equal(peerReceipt.requestId,"");
  assert.equal(peerReceipt.epoch,retired.epoch);
  assert.equal(peerReceipt.snapshotHash,retired.snapshotHash);
  assert.equal(peerReceipt.status,"checkpoint_handoff");
  assertRejected(await peer.request({...f.set(accepted),requestId:`peer-op-${++sequence}`}),/join|epoch/);

  // The released epoch can no longer mutate anything.
  const staleOperation = await a.request({...f.set(accepted),requestId:`retired-op-${++sequence}`});
  assertRejected(staleOperation,/join|epoch/);

  await f.installRevision(nextManifest,nextDescriptor);
  const published = await publish();
  assert.equal(published.type,"project_baseline_changed",JSON.stringify(published));
  assert.equal(published.baseline.baselineRevision,2);
  assert.equal(published.idempotent,false);

  // Baseline A's signed bytes can never be admitted again.
  assertRejected(await f.join(a,accepted.serverRevision),/source|hash/);

  // Fresh admission of the exact signed B bytes; the retired runtime edit is
  // never merged silently into the new baseline.
  const propertiesB = properties.map(row=>row.componentId===gid(20)&&row.propertyPath==="m_Size"
    ? {...row,value:{x:1,y:2,z:4}} : row);
  const rejoined = await f.join(a,accepted.serverRevision,
    {sceneFileSha256:sha(nextSceneBytes),properties:propertiesB});
  assertSnapshot(rejoined);
  assert.notEqual(rejoined.epoch,accepted.epoch);
  assert.equal(rejoined.source.baselineRevision,2);
  assert.equal(rejoined.source.manifestHash,nextManifest.manifestHash);
  assert.equal(rejoined.properties.find(row=>row.componentId===gid(20)&&row.propertyPath==="m_IsTrigger").value,false);
  assert.deepEqual(rejoined.properties.find(row=>row.componentId===gid(20)&&row.propertyPath==="m_Size").value,
    {x:1,y:2,z:4});

  // A replayed pre-rotation operation never applies to the new baseline.
  assertRejected(await a.request({...f.set(accepted),epoch:rejoined.epoch,
    baseRevision:rejoined.serverRevision,requestId:`replay-${++sequence}`}),/conflict|revision|operation|join/);

  const late = await f.connect("editor-late");
  const lateState = await f.join(late,rejoined.serverRevision,{sceneFileSha256:sha(nextSceneBytes),properties:propertiesB});
  assertSnapshot(lateState);
  assert.equal(lateState.snapshotHash,rejoined.snapshotHash);
  assert.deepEqual(lateState.properties,rejoined.properties);
});

test("M5 a Scene-divergent ledger is released explicitly and the same Session admits another signed Scene", async t=>{
  const f = await fixture(t);
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a); assertSnapshot(initial);
  await f.lock(a);
  assert.equal((await a.request(f.set(initial))).type,"component_property_applied");
  const accepted = await f.snapshot(a,initial);
  await f.seedScene(a,scene2Id,scene2Components,accepted.serverRevision);
  const refusal = await f.joinScene2(a,accepted.serverRevision);
  assertRejected(refusal,/component_source_epoch_changed/);
  assert.equal(refusal.stale,"scene_changed");
  assert.equal(refusal.ledger.snapshotHash,accepted.snapshotHash);
  assert.equal(refusal.ledger.epoch,accepted.epoch);
  assert.equal(refusal.ledger.counts.properties,6);

  const retired = await f.retire(a,refusal.ledger);
  assert.equal(retired.type,"component_ledger_retired",JSON.stringify(retired));
  assert.equal(retired.status,"checkpoint_handoff");
  assert.equal(retired.sceneId,sceneId);
  assert.equal(retired.source.scenePath,scenePath);
  assert.equal(retired.counts.properties,6);

  const joined = await f.joinScene2(a,accepted.serverRevision);
  assert.equal(joined.type,"component_snapshot",JSON.stringify(joined));
  assert.notEqual(joined.epoch,accepted.epoch);
  assert.equal(joined.sceneId,scene2Id);
  assert.equal(joined.source.scenePath,scene2Path);
  assert.equal(joined.properties.length,3);
  assertRejected(await a.request({...f.set(accepted),epoch:accepted.epoch,requestId:`scene2-${++sequence}`}),/join|epoch|scene/);
});

test("M5 explicit retirement reclaims the bounded retained-ledger capacity", async t=>{
  const f = await fixture(t);
  let first;
  for (let index=0;index<128;index++) {
    const client = await f.connect("capacity-owner",true,"retained-"+index);
    await f.bootstrap(client);
    const snapshot = await f.join(client);
    if (index===0) first = snapshot;
    await client.close();
  }
  const extra = await f.connect("capacity-extra",true,"capacity-extra");
  await f.bootstrap(extra);
  assertRejected(await f.join(extra),/component_session_capacity/);
  const owner = await f.connect("capacity-owner",true,"retained-0");
  const recovered = await f.join(owner,first.serverRevision);
  assertSnapshot(recovered);
  const retired = await f.retire(owner,recovered);
  assert.equal(retired.type,"component_ledger_retired",JSON.stringify(retired));
  assert.deepEqual(retired.capacity,{retainedLedgers:127,maximumLedgers:128});
  const admitted = await f.join(extra);
  assertSnapshot(admitted);
});

test("M5 ledger retirement stays operator opt-in and never releases a durable Session", async t=>{
  const off = await fixture(t,{retirement:false});
  const client = await off.connect();
  await off.bootstrap(client);
  const snapshot = await off.join(client); assertSnapshot(snapshot);
  assertRejected(await off.retire(client,snapshot),/not_enabled/);
  const stillThere = await off.snapshot(client,snapshot);
  assert.equal(stillThere.snapshotHash,snapshot.snapshotHash);

  const durable = await fixture(t,{durable:true});
  const lasting = await durable.connect();
  assert.match(lasting.ack.authorityEpoch,/^[a-f0-9-]{36}$/);
  await durable.bootstrap(lasting);
  const durableState = await durable.join(lasting); assertSnapshot(durableState);
  assertRejected(await durable.retire(lasting,durableState),/durable/);
  const retained = await durable.snapshot(lasting,durableState);
  assert.equal(retained.snapshotHash,durableState.snapshotHash);
});

// The exact failure path in issue #560 at the authority layer: a signed
// baseline replacement happens outside the server's Collider rotation gate
// (here the real Coordinator verifies and accepts the next signed baseline), so
// the retained ledger's sourcePin diverges. Every operation and recovery is
// then refused, the ledger still holds a capacity slot, and only an explicit
// retirement of its frozen exact identity preserves the statement of accepted
// work before the Session admits the new signed bytes.
test("M5 a ledger stranded by an authority-verified baseline replacement is retired without losing its accepted identity", async t=>{
  const root = await temporaryRoot("teamforge-m5-rotate-");
  t.after(()=>cleanup(root));
  const publication = await publicationFixture(root,{projectId,projectUuid,
    assetFiles:{[scenePath]:sceneBytes,[scenePath+".meta"]:metaBytes}});
  const managedRoot = path.join(root,"managed");
  const metadataRoot = path.join(managedRoot,projectUuid,"metadata");
  await mkdir(metadataRoot,{recursive:true});
  await writeFile(path.join(metadataRoot,"project.json"),JSON.stringify({
    schemaVersion:1,productVersion:"0.5.1",projectId,projectUuid,createdAtUnixMs:Date.now()}));
  const store = new ChunkStore(path.join(metadataRoot,"chunks"));
  async function installRevision(manifest,descriptor) {
    for (const file of manifest.files) {
      for (const chunk of file.chunks) await store.put(await publication.store.read(chunk.hash,chunk.size),chunk.hash);
    }
    for (const [directory,hash,value] of [
      ["manifests",manifest.manifestHash,manifest],["descriptors",descriptor.descriptorHash,descriptor],
    ]) {
      await mkdir(path.join(metadataRoot,directory),{recursive:true});
      await writeFile(path.join(metadataRoot,directory,hash+".json"),JSON.stringify(value));
    }
    await writeFile(path.join(metadataRoot,"published.json"),JSON.stringify({
      schemaVersion:1,projectUuid,baselineRevision:manifest.baselineRevision,
      manifestHash:manifest.manifestHash,descriptorHash:descriptor.descriptorHash,
      ownerKeyId:descriptor.ownerKeyId,approvedAtUnixMs:Date.now()}));
  }
  await installRevision(publication.manifest,publication.descriptor);

  const config = {...DEFAULTS};
  const coordinator = createProjectCoordinatorCore(config);
  const authority = createSessionAuthority(config);
  const connection = {connectionId:"m5-connection-a",userId:"editor-a",userName:"Editor A",
    userColor:"#AABBCC",projectId,sessionId:"m5-rotate-session",
    supportsComponentPropertySync:true,supportsProjectTransfer:true,
    supportsHierarchySync:true,supportsTransformSync:true,supportsPresence:true};
  connection.sessionKey = makeSessionKey(projectId,connection.sessionId);
  assert.equal(coordinator.dispatch({type:"register_client",connection,nowUnixMs:1000}).error,null);
  authority.dispatch({type:"register_presence",connection,requestId:"presence",nowUnixMs:1000});
  const publish = (descriptor,requestId) => coordinator.dispatch({type:"baseline_publish",connection,
    message:{type:"project_baseline_publish",protocolVersion:1,requestId,userId:connection.userId,...descriptor},nowUnixMs:2000});
  const {descriptorSchemaVersion:_schema,projectId:_project,...firstDescriptor} = publication.descriptor;
  const firstPublished = publish(firstDescriptor,"publish-1").effects
    .find(effect=>effect.message?.type==="project_baseline_changed");
  assert.equal(firstPublished.message.baseline.baselineRevision,1);
  const seeded = authority.dispatch({type:"hierarchy_seed",connection,nowUnixMs:3000,
    message:{type:"hierarchy_seed",protocolVersion:1,requestId:"seed",userId:"editor-a",
      sceneId,baseRevision:0,objects:components.map((row,index)=>({
        objectId:row.objectId,name:["Box","Sphere"][index],parentObjectId:"",siblingIndex:index,
        localPosition:{x:0,y:0,z:0},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}}))}});
  assert.equal(seeded.effects[0].message.type,"hierarchy_seed_accepted");

  const collaboration = new ComponentCollaboration({coordinator,authority,managedRoot,
    maximumBytes:1024*1024,maximumOperations:4096});
  collaboration.connections = new Map();
  const join = () => collaboration.join(connection,{type:"component_scene_join",protocolVersion:1,
    requestId:"join-1",sceneId,scenePath,sceneFileSha256:sha(sceneBytes),
    sceneMetaSha256:sha(metaBytes),baseRevision:0,components,properties},()=>true);
  // Not where someone shared a saved Collider with the other Components before.
  const {hierarchyObjects} = authority.activeSession(connection).session;
  const [key,row] = [...hierarchyObjects].find(([,value])=>value.objectId===gid(10));
  hierarchyObjects.set(key,{...row,componentEdits:[{type:"UnityEngine.BoxCollider, UnityEngine.PhysicsModule",
    index:0,count:1,values:[{path:"m_Enabled",kind:"boolean",value:"0"}]}]});
  assert.equal((await join()).error,"component_scene_shared_otherwise");
  hierarchyObjects.set(key,row);
  const joined = await join();
  assert.equal(joined.type,"component_snapshot",JSON.stringify(joined));
  const locked = authority.dispatch({type:"lock_request",connection,nowUnixMs:4000,
    message:{type:"lock_request",protocolVersion:1,requestId:"lock",userId:"editor-a",sceneId,objectId:gid(10)}});
  assert.equal(locked.effects[0].message.type,"lock_granted",JSON.stringify(locked.effects[0]?.message));
  const target = joined.properties.find(row=>row.componentId===gid(20)&&row.propertyPath==="m_IsTrigger");
  const edited = collaboration.commit(connection,{type:"component_property_set",protocolVersion:1,
    requestId:"set-1",operationId:"m5-accepted-operation",epoch:joined.epoch,sceneId,
    objectId:gid(10),componentId:gid(20),typeName:boxType,propertyPath:"m_IsTrigger",
    valueKind:"boolean",value:true,baseRevision:joined.serverRevision,
    expectedRevision:target.serverRevision,expectedValue:target.value,compensatesOperationId:""},5000);
  assert.equal(edited.type,"component_property_applied",JSON.stringify(edited));
  const accepted = collaboration.snapshot(collaboration.ledgers.get(authority.activeSession(connection).session));
  assert.equal(accepted.properties.find(row=>row.componentId===gid(20)&&row.propertyPath==="m_IsTrigger").value,true);

  // The real Coordinator verifies and accepts the next signed baseline. In the
  // workspace server this publish is refused while the ledger retains work; this
  // test reproduces the stranded ledger such a replacement leaves behind.
  const nextSceneBytes = Buffer.from(sceneBytes.toString("utf8")
    .replace("m_Size: {x: 1, y: 2, z: 3}","m_Size: {x: 1, y: 2, z: 4}"));
  await writeFile(path.join(publication.projectRoot,"Assets","Scenes","Shared.unity"),nextSceneBytes);
  const {manifest:nextManifest} = await buildManifest({projectRoot:publication.projectRoot,
    projectUuid,baselineRevision:2,chunkSize:65536,store:publication.store});
  const nextDescriptor = createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:nextManifest.manifestHash,unityVersion:"6000.3.21f1",ownerIdentity:publication.owner});
  await installRevision(nextManifest,nextDescriptor);
  const {descriptorSchemaVersion:_nextSchema,projectId:_nextProject,...wireNext} = nextDescriptor;
  const nextPublished = publish(wireNext,"publish-2").effects
    .find(effect=>effect.message?.type==="project_baseline_changed");
  assert.equal(nextPublished.message.baseline.baselineRevision,2);

  // Every operation and recovery now names the exact frozen ledger instead of
  // dropping it.
  const stranded = collaboration.recover(connection,{type:"component_snapshot_request",
    protocolVersion:1,requestId:"recover-1",sceneId,epoch:joined.epoch});
  assert.equal(stranded.error,"component_source_epoch_changed");
  assert.equal(stranded.stale,"signed_baseline_replaced");
  assert.equal(stranded.ledger.sceneId,sceneId);
  assert.equal(stranded.ledger.epoch,joined.epoch);
  assert.equal(stranded.ledger.snapshotHash,accepted.snapshotHash);
  assert.equal(collaboration.ledgers.size,1,"A stranded ledger is never dropped implicitly.");
  assert.equal(collaboration.retire(connection,{type:"component_ledger_retire",protocolVersion:1,
    requestId:"retire-wrong",sceneId,epoch:joined.epoch,serverRevision:accepted.serverRevision,
    snapshotHash:"f".repeat(64),confirm:"retire_ledger"},6000).error,"component_ledger_retire_stale_view");

  const retired = collaboration.retire(connection,{type:"component_ledger_retire",protocolVersion:1,
    requestId:"retire-1",sceneId,epoch:joined.epoch,serverRevision:accepted.serverRevision,
    snapshotHash:accepted.snapshotHash,confirm:"retire_ledger"},6000);
  assert.equal(retired.message?.type,"component_ledger_retired",JSON.stringify(retired));
  assert.equal(retired.message.status,"stale_ledger_retired");
  assert.equal(retired.message.epoch,joined.epoch);
  assert.equal(retired.message.snapshotHash,accepted.snapshotHash);
  assert.deepEqual(retired.message.counts,{properties:6,components:0,tombstones:0});
  assert.equal(retired.message.source.baselineRevision,1);
  assert.equal(retired.message.currentBaseline.baselineRevision,2);
  assert.equal(retired.message.preservedAcceptedWork,true);
  assert.deepEqual(retired.message.capacity,{retainedLedgers:0,maximumLedgers:128});
  assert.equal(collaboration.ledgers.size,0);

  // The released epoch and the retired signed bytes cannot mutate or re-admit.
  assert.match(collaboration.commit(connection,{type:"component_property_set",protocolVersion:1,
    requestId:"set-2",operationId:"m5-stale-operation",epoch:joined.epoch,sceneId,
    objectId:gid(10),componentId:gid(20),typeName:boxType,propertyPath:"m_IsTrigger",
    valueKind:"boolean",value:false,baseRevision:accepted.serverRevision,
    expectedRevision:target.serverRevision,expectedValue:true,compensatesOperationId:""},7000)
    .error,/component_(?:scene_join_required|epoch_mismatch)/);
  const staleBytes = await collaboration.join(connection,{type:"component_scene_join",protocolVersion:1,
    requestId:"join-stale",sceneId,scenePath,sceneFileSha256:sha(sceneBytes),
    sceneMetaSha256:sha(metaBytes),baseRevision:accepted.serverRevision,components,properties},()=>true);
  assert.equal(staleBytes.error,"component_join_source_mismatch");

  const propertiesB = properties.map(row=>row.componentId===gid(20)&&row.propertyPath==="m_Size"
    ? {...row,value:{x:1,y:2,z:4}} : row);
  const readmitted = await collaboration.join(connection,{type:"component_scene_join",protocolVersion:1,
    requestId:"join-2",sceneId,scenePath,sceneFileSha256:sha(nextSceneBytes),
    sceneMetaSha256:sha(metaBytes),baseRevision:accepted.serverRevision,
    components,properties:propertiesB},()=>true);
  assert.equal(readmitted.type,"component_snapshot",JSON.stringify(readmitted));
  assert.notEqual(readmitted.epoch,joined.epoch);
  assert.equal(readmitted.source.baselineRevision,2);
  assert.equal(readmitted.properties.find(row=>row.componentId===gid(20)&&row.propertyPath==="m_IsTrigger").value,false);
  assert.deepEqual(readmitted.properties.find(row=>row.componentId===gid(20)&&row.propertyPath==="m_Size").value,
    {x:1,y:2,z:4});
  assert.equal(collaboration.ledgers.size,1);
});
