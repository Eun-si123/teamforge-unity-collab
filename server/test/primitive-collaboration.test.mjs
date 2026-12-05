import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { once } from "node:events";
import { existsSync } from "node:fs";
import { mkdir, readFile, stat, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { ComponentCollaboration, componentSnapshotHash } from "../src/component-collaboration.mjs";
import { openDurableSessionStore } from "../src/durable-session-store.mjs";
import {executeOfflineTransitionPlan,finishOfflineCandidateSelection,cancelOfflineUncommittedTransition} from "../src/project-transition-offline-execute.mjs";
import {readPublishedBaseline} from "../../project-peer/src/stored-publication.mjs";
import { DurableSessionRuntime } from "../src/durable-session-runtime.mjs";
import { ProjectTransitionQuiescence } from "../src/project-transition-quiescence.mjs";
import { planSignedCheckpointTransition } from "../src/project-transition-checkpoint-plan.mjs";
import { hierarchyOperationFingerprint } from "../src/hierarchy-model.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { createDescriptor } from "../../project-peer/src/descriptor.mjs";
import {signPausedGuestChallenge} from "../../project-peer/src/paused-guest-challenge.mjs";
import { generateIdentity, signText } from "../../project-peer/src/identity.mjs";
import { buildManifest } from "../../project-peer/src/manifest.mjs";
import { CoordinatorClient } from "../../project-peer/src/coordinator-client.mjs";
import { assertNoPendingHostRecovery, HOST_RECOVERY_FENCE_NAME, withPublishedPointerLock } from "../../project-peer/src/published-pointer-lock.mjs";
import { temporaryRoot, publicationFixture, cleanup } from "../../project-peer/test/helpers.mjs";

const sceneId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const scenePath = "Assets/Scenes/Shared.unity";
const projectId = "m3-shared-primitives";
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
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
let sequence = 0;
const envelope = (type, fields = {}) => ({ type, protocolVersion: 1, requestId: `m3-${++sequence}`, ...fields });

// Queue complete frames before waiting: a commit can arrive between the two
// peers' awaits, and reconnect deliberately discards an origin's ACK.
async function openClient(url) {
  const socket = new WebSocket(url);
  const queue = [], waiters = [], frames = [];
  socket.on("message", data => {
    const value = JSON.parse(data.toString("utf8"));
    frames.push(value);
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
    socket, frames,
    send: value => socket.send(JSON.stringify(value)),
    next(predicate = () => true) {
      const index = queue.findIndex(predicate);
      if (index >= 0) return Promise.resolve(queue.splice(index, 1)[0]);
      return new Promise((resolve, reject) => {
        const waiter = { predicate, resolve, timer: null };
        waiter.timer = setTimeout(() => {
          waiters.splice(waiters.indexOf(waiter), 1);
          reject(new Error("Timed out waiting for M3 frame; queued: " + queue.map(value =>
            value.type === "error" ? JSON.stringify(value) : value.type).join(", ")));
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

async function startCoordinatorProcess(options) {
  const moduleUrl = new URL("../src/teamforge-server.mjs", import.meta.url).href;
  const source = `
    import { createTeamForgeServer } from ${JSON.stringify(moduleUrl)};
    const server = createTeamForgeServer(JSON.parse(process.argv[1]));
    process.on('message', async message => {
      if (message === 'stop') { await server.stop(); process.exit(0); }
    });
    process.send({ type: 'ready', address: await server.start() });
  `;
  const { logger: _logger, ...serializable } = options;
  const child = spawn(process.execPath, ["--input-type=module", "-e", source, JSON.stringify(serializable)], {
    stdio: ["ignore", "ignore", "pipe", "ipc"],
  });
  let diagnostics = "";
  child.stderr.setEncoding("utf8");
  child.stderr.on("data", chunk => { diagnostics = (diagnostics + chunk).slice(-8192); });
  const exited = new Promise(resolve => child.once("exit", (code, signal) => resolve({ code, signal })));
  const address = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      child.kill("SIGKILL"); reject(new Error("Child Coordinator startup timed out: " + diagnostics));
    }, 10000);
    child.once("message", value => { clearTimeout(timer); resolve(value.address); });
    child.once("error", error => { clearTimeout(timer); reject(error); });
    child.once("exit", code => { clearTimeout(timer); reject(new Error(`Child Coordinator exited before ready (${code}): ${diagnostics}`)); });
  });
  return {
    address, pid: child.pid,
    async stop() {
      if (child.exitCode !== null || child.signalCode !== null) return;
      child.send("stop");
      const timer = setTimeout(() => child.kill("SIGKILL"), 5000);
      const result = await exited;
      clearTimeout(timer);
      assert.equal(result.code, 0, diagnostics);
    },
    async crash() {
      child.kill("SIGKILL");
      await exited;
    },
  };
}

const logical = n => "tf:c:" + n.toString(16).padStart(32, "0");
const signedExtraOwner = `--- !u!1 &12\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: 32}\n` +
  `--- !u!4 &32\nTransform:\n${prefabFields}  m_GameObject: {fileID: 12}\n`;
const emptyScene = Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
  `--- !u!1 &10\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: 30}\n` +
  `--- !u!4 &30\nTransform:\n${prefabFields}  m_GameObject: {fileID: 10}\n` + signedExtraOwner);

async function fixture(t, { empty = false, forgedOwner = false, prefabOwner = false, maximumBytes = 65536,
  enabled = true, enableStructure = true, maximumTombstones = 4096, maxRecentOperations = 4096,
  maxSnapshotBytes, durable = false, subprocess = false } = {}) {
  const extraOwner = prefabOwner ? signedExtraOwner.replace("m_PrefabInstance: {fileID: 0}","m_PrefabInstance: {fileID: 999}") : signedExtraOwner;
  const storedSceneBytes = empty ? emptyScene : Buffer.concat([sceneBytes, Buffer.from(extraOwner)]);
  const seedComponents = empty ? [] : components;
  const seedProperties = empty ? [] : properties;
  const root = await temporaryRoot("teamforge-m3-wire-");
  const publication = await publicationFixture(root, {
    projectId, projectUuid, assetFiles: { [scenePath]: storedSceneBytes, [scenePath + ".meta"]: metaBytes },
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
  const databasePath = path.join(root, "sessions.sqlite");
  const serverOptions = {
    host: "127.0.0.1", port: 0, enableComponentPropertySync: true,
    enableComponentStructureSync: enableStructure, enablePrimitiveTemplateSync: enabled,
    componentProjectManagedRoot: managedRoot, maxRecentOperations,
    maxProjectPeersPerSession: 32, maxMessageBytes: maximumBytes, maxHierarchyTombstones:maximumTombstones,
    ...(maxSnapshotBytes === undefined ? {} : { maxSnapshotBytes }),
    ...(durable ? { durableSessionDatabasePath: databasePath } : {}),
    logger: { info() {}, warn() {}, error() {} },
  };
  let server, address;
  async function startServer() {
    if (subprocess) {
      server = await startCoordinatorProcess(serverOptions);
      address = server.address;
    } else {
      server = createTeamForgeServer(serverOptions);
      address = await server.start();
    }
  }
  await startServer();
  const clients = [];
  const offlineStores=[];
  t.after(async () => {
    for(const store of offlineStores) store.close();
    await Promise.all(clients.map(client => client.close()));
    await server.stop();
    await cleanup(root);
  });
  const f = {
    get server() { return server; },
    get address() { return address; },
    publication, store, databasePath,
    ownOfflineStore(store){offlineStores.push(store);return store;},
    async restart() {
      await Promise.all(clients.map(client => client.close()));
      await server.stop();
      await startServer();
    },
    async stop() {
      await Promise.all(clients.map(client => client.close()));
      await server.stop();
    },
    async crash() {
      assert.equal(subprocess, true, "Crash tests must own an actual child Coordinator process.");
      await server.crash();
      await Promise.all(clients.map(client => client.close()));
    },
    async connect(userId = "editor-a", { capability = true, primitive = true, hierarchy = true,
        presence = true, transform = true, property = true, projectTransfer = true,
        sessionId = "m3-wire-session", expected = "hello_ack",
        recovery = durable, renameRecovery, reparentRecovery, siblingRecovery,
        editPause = false, guestProof = false } = {}) {
      const client = await openClient(`ws://127.0.0.1:${address.port}${address.wsPath}`);
      clients.push(client);
      client.userId = userId;
      client.ack = await client.request(envelope("hello", {
        projectId, sessionId, userId, userName: userId, userColor: "#AABBCC",
        supportsPresence: presence, supportsTransformSync: transform, supportsHierarchySync: hierarchy,
        supportsProjectTransfer: projectTransfer, supportsComponentPropertySync: property,
        supportsComponentStructureSync: capability, supportsPrimitiveTemplateSync: primitive,
        ...(recovery ? { supportsDurableSessionRecovery: true } : {}),
        ...(editPause ? { supportsProjectEditPause: true } : {}),
        ...(guestProof ? { supportsGuestTransitionProof: true } : {}),
        ...(renameRecovery !== undefined ? { supportsHierarchyRenameRecovery: renameRecovery } : {}),
        ...(reparentRecovery !== undefined ? { supportsHierarchyReparentRecovery: reparentRecovery } : {}),
        ...(siblingRecovery !== undefined ? { supportsHierarchySiblingRecovery: siblingRecovery } : {}),
      }));
      assert.equal(client.ack.type, expected, JSON.stringify(client.ack));
      return client;
    },
    async bootstrap(client, seedOverrides = {}) {
      const { descriptorSchemaVersion: _schema, projectId: _project, ...descriptor } = publication.descriptor;
      const published = await client.request(envelope("project_baseline_publish", { userId: client.userId, ...descriptor }));
      assert.equal(published.type, "project_baseline_changed");
      const seeded = await client.request(envelope("hierarchy_seed", {
        userId: client.userId, sceneId, baseRevision: 0,
        ...(durable ? { authorityEpoch: client.ack.authorityEpoch } : {}),
        objects: [...new Set([gid(10), ...(empty ? [] : [gid(11)]), gid(12), ...(forgedOwner ? [gid(99)] : [])])].map((objectId, index) => ({
          objectId, name: "M3 owner " + index, parentObjectId: "", siblingIndex: index,
          localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
          localScale: { x: 1, y: 1, z: 1 },
        })), ...seedOverrides,
      }));
      assert.equal(seeded.type, "hierarchy_seed_accepted");
      return seeded.serverRevision;
    },
    sceneJoinMessage(client, baseRevision = 0, overrides = {}) {
      return envelope("component_scene_join", {
        sceneId, scenePath, sceneFileSha256: sha(storedSceneBytes), sceneMetaSha256: sha(metaBytes),
        baseRevision, components: seedComponents, properties: seedProperties, ...overrides,
        ...(durable ? { authorityEpoch: client.ack.authorityEpoch } : {}),
      });
    },
    join(client, baseRevision = 0, overrides = {}) {
      return client.request(f.sceneJoinMessage(client, baseRevision, overrides));
    },
    async lock(client, objectId = gid(10)) {
      const result = await client.request(envelope("lock_request", { userId: client.userId, sceneId, objectId,
        ...(durable ? { authorityEpoch: client.ack.authorityEpoch } : {}) }));
      assert.equal(result.type, "lock_granted", JSON.stringify(result));
      return result;
    },
    async release(client, objectId = gid(10)) {
      const result = await client.request(envelope("lock_release", { userId: client.userId, sceneId, objectId,
        ...(durable ? { authorityEpoch: client.ack.authorityEpoch } : {}) }));
      assert.equal(result.type, "lock_released");
    },
    structure(snapshot, overrides = {}) {
      return envelope("component_structure_set", {
        operationId: `structure-${++sequence}`, epoch: snapshot.epoch, sceneId,
        baseRevision: snapshot.serverRevision, kind: "add_component",
        objectId: gid(10), componentId: logical(sequence), typeName: boxType,
        expectedComponentRevision: 0, compensatesOperationId: "", ...overrides,
      });
    },
    set(snapshot, componentId, propertyPath, value, overrides = {}) {
      const target = snapshot.properties.find(row => row.componentId === componentId && row.propertyPath === propertyPath);
      assert.ok(target, "A property request must target the actual authoritative row.");
      return envelope("component_property_set", {
        operationId: `property-${++sequence}`, epoch: snapshot.epoch,
        sceneId, objectId: target.objectId, componentId, typeName: target.typeName,
        propertyPath, valueKind: target.valueKind, value,
        baseRevision: snapshot.serverRevision, expectedRevision: target.serverRevision,
        expectedValue: target.value, compensatesOperationId: "", ...overrides,
      });
    },
    snapshot(client, current, overrides = {}) {
      return client.request(envelope("component_snapshot_request", { sceneId, epoch: current.epoch, ...overrides }));
    },
  };
  return f;
}

function assertSnapshot(value, { type = "component_snapshot", count } = {}) {
  assert.equal(value.type, type, JSON.stringify(value));
  assert.equal(value.structureVersion, 1);
  assert.equal(value.sceneId, sceneId);
  assert.ok(Number.isSafeInteger(value.structureRevision));
  assert.ok(value.structureRevision <= value.serverRevision);
  assert.ok(Array.isArray(value.components));
  assert.ok(Array.isArray(value.tombstones));
  if (count !== undefined) assert.equal(value.components.length, count);
  assert.equal(value.properties.length, value.components.length * 3);
  const activeIds = new Set(value.components.map(row => row.componentId));
  assert.equal(activeIds.size, value.components.length);
  for (const row of value.properties) assert.ok(activeIds.has(row.componentId));
  for (const row of value.tombstones) assert.ok(!activeIds.has(row.componentId));
  assert.match(value.epoch, /^[a-f0-9-]{36}$/);
  assert.equal(value.snapshotHash, componentSnapshotHash(value));
}

function assertRejected(value, pattern = /./) {
  assert.equal(value.type, "component_property_rejected", JSON.stringify(value));
  assert.match(value.error, pattern);
}

async function setup(t, options) {
  const f = await fixture(t, options);
  const a = await f.connect();
  assert.equal(a.ack.componentPropertySyncEnabled, true);
  assert.equal(a.ack.componentStructureSyncEnabled, true);
  assert.equal(a.ack.primitiveTemplateSyncEnabled, options?.enabled !== false);
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial, { count: options?.empty ? 0 : 2 });
  return { f, a, initial };
}


const logicalObject = n => "tf:" + n.toString(16).padStart(32,"0");
function hierarchy(client, snapshot, kind = "create_object", overrides = {}) {
  const message=envelope("hierarchy_operation",{
    userId:client.userId,operationId:`primitive-operation-${++sequence}`,kind,sceneId,
    objectId:logicalObject(sequence),baseRevision:snapshot.serverRevision,
    ...(client.ack.durableSessionRecoveryEnabled ? { authorityEpoch: client.ack.authorityEpoch } : {}),
  });
  if(kind==="create_object") Object.assign(message,{
    name:"Shared Cube",parentObjectId:"",siblingIndex:999,
    localPosition:{x:2,y:3,z:4},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1},
    primitiveTemplate:"cube-v1",componentEpoch:snapshot.epoch,
  });
  return {...message,...overrides};
}
function deletion(client,snapshot,objectId,overrides={}) {
  return hierarchy(client,snapshot,"delete_object",{objectId,componentEpoch:snapshot.epoch,...overrides});
}
function assertRefused(value, pattern=/./) {
  assert.ok(["error","hierarchy_conflict","component_property_rejected"].includes(value.type),JSON.stringify(value));
  assert.match(value.code ?? value.error ?? value.reason ?? "",pattern,JSON.stringify(value));
}
async function topologyAfter(client,applied) {
  const snapshot=await client.next(value=>value.type==="component_topology_changed" && value.serverRevision===applied.serverRevision);
  assertSnapshot(snapshot,{type:"component_topology_changed"});
  assert.equal(snapshot.requestId,"");
  return snapshot;
}
function assertOrdered(client,operationId,revision) {
  const hierarchyIndex=client.frames.findIndex(value=>value.type==="hierarchy_applied" && value.operationId===operationId);
  const topologyIndex=client.frames.findIndex(value=>value.type==="component_topology_changed" && value.serverRevision===revision);
  assert.ok(hierarchyIndex>=0,"The regular Hierarchy result must be delivered.");
  assert.ok(topologyIndex>hierarchyIndex,"Topology must follow the Hierarchy object materialization frame.");
}
async function create(f,client,snapshot,overrides={}) {
  const message=hierarchy(client,snapshot,"create_object",overrides);
  const applied=await client.request(message);
  assert.equal(applied.type,"hierarchy_applied",JSON.stringify(applied));
  const topology=await topologyAfter(client,applied);
  assert.equal(topology.serverRevision,snapshot.serverRevision+1);
  assertOrdered(client,message.operationId,topology.serverRevision);
  const catalog=topology.components.filter(row=>row.objectId===message.objectId);
  assert.equal(catalog.length,1,"One primitive template must create exactly one logical Collider.");
  assert.match(catalog[0].componentId,/^tf:c:[0-9a-f]{32}$/);
  assert.equal(applied.changedObjects.find(row=>row.objectId===message.objectId)?.primitiveTemplate,message.primitiveTemplate);
  return {message,applied,topology,collider:catalog[0]};
}

test("M3 native middle-root create, atomic Delete and new-ID Undo compensation shift only exact signed siblings",async t=>{
  const {f,a,initial}=await setup(t);
  const reader=await f.connect("native-middle-root-reader");
  const original=await reader.next(message=>message.type==="hierarchy_snapshot");
  const roots=original.objects.filter(row=>!row.parentObjectId)
    .sort((left,right)=>left.siblingIndex-right.siblingIndex);
  assert.ok(roots.length>=2,"The baseline must prove actual sibling shifts, not an empty Scene.");
  for(let index=0;index<roots.length;index++) assert.equal(roots[index].siblingIndex,index);

  // Unity's ordinary GameObject creation or Undo may insert at index zero.
  // The existing signed M3 create already supports that; the Editor is now
  // required to verify the same exact shifted roots on its receipt.
  const cube=await create(f,a,initial,{siblingIndex:0,name:"Restored native Cube"});
  const created=cube.applied.changedObjects.find(row=>row.objectId===cube.message.objectId);
  assert.equal(created.siblingIndex,0);
  assert.equal(created.hierarchyRevision,cube.applied.serverRevision);
  assert.equal(created.createdRevision,cube.applied.serverRevision);
  assert.equal(cube.applied.changedObjects.length,roots.length+1);
  for(const old of roots){
    const shifted=cube.applied.changedObjects.find(row=>row.objectId===old.objectId);
    assert.ok(shifted,`Old root ${old.objectId} must be included exactly once.`);
    assert.equal(shifted.siblingIndex,old.siblingIndex+1);
    assert.equal(shifted.hierarchyRevision,cube.applied.serverRevision);
    assert.equal(shifted.createdRevision,old.createdRevision);
    assert.equal(shifted.name,old.name);
    assert.equal(shifted.parentObjectId,old.parentObjectId);
    assert.deepEqual(shifted.localPosition,old.localPosition);
    assert.deepEqual(shifted.localRotation,old.localRotation);
    assert.deepEqual(shifted.localScale,old.localScale);
  }
  assert.equal(cube.topology.components.length,initial.components.length+1);
  assert.ok(cube.topology.components.some(row=>row.componentId===cube.collider.componentId));

  await f.lock(a,cube.message.objectId);
  const erased=await a.request(deletion(a,cube.topology,cube.message.objectId));
  assert.equal(erased.type,"hierarchy_applied",JSON.stringify(erased));
  assert.deepEqual(erased.deletedObjectIds,[cube.message.objectId]);
  const removed=await topologyAfter(a,erased);
  assert.equal(removed.components.length,initial.components.length);
  assert.ok(removed.tombstones.some(row=>row.componentId===cube.collider.componentId));
  for(const old of roots){
    const restored=erased.changedObjects.find(row=>row.objectId===old.objectId);
    assert.ok(restored);
    assert.equal(restored.siblingIndex,old.siblingIndex);
    assert.equal(restored.createdRevision,old.createdRevision);
  }

  // A local Unity Undo after remote commit is a NEW authorized M3 create,
  // never a reuse of the retired ID or the previous Collider identity.
  const compensated=await create(f,a,removed,{siblingIndex:0,name:"Undo restored Cube as new shared primitive"});
  assert.notEqual(compensated.message.objectId,cube.message.objectId);
  assert.notEqual(compensated.collider.componentId,cube.collider.componentId);
  assert.ok(compensated.topology.tombstones.some(row=>row.componentId===cube.collider.componentId));
  const after=await f.snapshot(a,compensated.topology);
  assert.equal(after.serverRevision,compensated.topology.serverRevision);
  assert.equal(after.components.length,initial.components.length+1);
  assert.ok(!after.components.some(row=>row.componentId===cube.collider.componentId));
});

test("M3 real WebSocket creates Cube and Sphere, moves/renames/edits exact Collider, late joins and atomically deletes without resurrection",async t=>{
  const {f,a,initial}=await setup(t);
  const b=await f.connect("editor-b");await f.join(b);
  const cube=await create(f,a,initial);
  const cubeAtB=await topologyAfter(b,cube.applied);
  assertOrdered(b,cube.message.operationId,cube.applied.serverRevision);
  assert.deepEqual(cubeAtB.components,cube.topology.components);
  assert.equal(cube.collider.typeName,boxType);
  assert.deepEqual(cube.topology.properties.find(row=>row.componentId===cube.collider.componentId && row.propertyPath==="m_Size").value,{x:1,y:1,z:1});
  await f.lock(a,cube.message.objectId);
  const transform=envelope("transform_update",{operationId:`primitive-move-${++sequence}`,userId:a.userId,sceneId,
    objectId:cube.message.objectId,baseRevision:cube.topology.serverRevision,
    localPosition:{x:9,y:8,z:7},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:2,y:2,z:2}});
  const moved=await a.request(transform);
  assert.equal(moved.type,"transform_applied",JSON.stringify(moved));
  let current=await f.snapshot(a,cube.topology);
  const renamed=await a.request(hierarchy(a,current,"rename_object",{objectId:cube.message.objectId,name:"Shared crafted Cube"}));
  assert.equal(renamed.type,"hierarchy_applied",JSON.stringify(renamed));
  assert.equal(renamed.changedObjects.find(row=>row.objectId===cube.message.objectId)?.primitiveTemplate,"cube-v1");
  current=await f.snapshot(a,current);
  const edited=await a.request(f.set(current,cube.collider.componentId,"m_Center",{x:1.5,y:2.5,z:3.5}));
  assert.equal(edited.type,"component_property_applied",JSON.stringify(edited));
  current=await f.snapshot(a,current);
  const sphere=await create(f,a,current,{primitiveTemplate:"sphere-v1",name:"Shared Sphere"});
  assert.equal(sphere.collider.typeName,sphereType);
  assert.equal(sphere.topology.properties.find(row=>row.componentId===sphere.collider.componentId && row.propertyPath==="m_Radius").value,0.5);
  current=sphere.topology;
  // Additional explicitly shared Components on the primitive owner must be
  // removed with that owner, without touching a different primitive's Collider.
  const extraRequest=f.structure(current,{objectId:cube.message.objectId,typeName:sphereType});
  const extra=await a.request(extraRequest);
  assertSnapshot(extra,{type:"component_structure_applied",count:5});current=extra;
  const late=await f.connect("editor-late");
  const lateHierarchy=await late.next(value=>value.type==="hierarchy_snapshot");
  const lateCube=lateHierarchy.objects.find(row=>row.objectId===cube.message.objectId);
  assert.equal(lateCube.primitiveTemplate,"cube-v1");assert.equal(lateCube.name,"Shared crafted Cube");
  assert.deepEqual(lateCube.localPosition,{x:9,y:8,z:7});
  assert.equal(lateHierarchy.objects.find(row=>row.objectId===sphere.message.objectId)?.primitiveTemplate,"sphere-v1");
  const lateSnapshot=await f.join(late,current.serverRevision,{components:[],properties:[]});
  assert.deepEqual(lateSnapshot.components,current.components);
  assert.deepEqual(lateSnapshot.properties.find(row=>row.componentId===cube.collider.componentId && row.propertyPath==="m_Center").value,{x:1.5,y:2.5,z:3.5});
  const remove=deletion(a,current,cube.message.objectId);
  const peerDeleted=b.next(value=>value.type==="hierarchy_applied" && value.operationId===remove.operationId);
  a.send(remove);const removed=await peerDeleted;
  const deleted=await topologyAfter(b,removed);assertOrdered(b,remove.operationId,removed.serverRevision);
  assert.equal(deleted.components.length,3);
  assert.ok(!deleted.components.some(row=>row.objectId===cube.message.objectId));
  assert.ok(deleted.components.some(row=>row.componentId===sphere.collider.componentId));
  assert.ok(deleted.tombstones.some(row=>row.componentId===cube.collider.componentId));
  assert.ok(deleted.tombstones.some(row=>row.componentId===extraRequest.componentId));
  await a.close();
  const back=await f.connect("editor-a");
  const restoredHierarchy=await back.next(value=>value.type==="hierarchy_snapshot");
  assert.ok(!restoredHierarchy.objects.some(row=>row.objectId===cube.message.objectId));
  assert.equal(restoredHierarchy.objects.find(row=>row.objectId===sphere.message.objectId)?.primitiveTemplate,"sphere-v1");
  const recovered=await f.join(back,deleted.serverRevision,{components:[],properties:[]});
  assert.deepEqual(recovered.components,deleted.components);
  const replay=await back.request({...remove,requestId:`lost-delete-retry-${++sequence}`});
  assert.equal(replay.type,"hierarchy_applied",JSON.stringify(replay));
  assert.equal(replay.serverRevision,removed.serverRevision);
  const after=await f.snapshot(back,recovered);
  assert.equal(after.serverRevision,recovered.serverRevision);assert.deepEqual(after.components,recovered.components);
});

test("M3 matching replay preserves one logical Collider and rejects changed template or retired owner ID reuse",async t=>{
  const {f,a,initial}=await setup(t);
  const cube=await create(f,a,initial);
  await f.lock(a,cube.message.objectId);
  const renamed=await a.request(hierarchy(a,cube.topology,"rename_object",{objectId:cube.message.objectId,name:"Latest Cube name"}));
  assert.equal(renamed.type,"hierarchy_applied",JSON.stringify(renamed));
  const repeated=await a.request({...cube.message,requestId:`create-retry-${++sequence}`});
  assert.equal(repeated.type,"hierarchy_applied",JSON.stringify(repeated));
  assert.equal(repeated.serverRevision,renamed.serverRevision,"A lost create ACK must be rehydrated against current authority.");
  assert.equal(repeated.operationRevision,cube.applied.serverRevision);
  assert.equal(repeated.changedObjects.find(row=>row.objectId===cube.message.objectId)?.name,"Latest Cube name");
  let current=await f.snapshot(a,cube.topology);
  assert.equal(current.components.filter(row=>row.objectId===cube.message.objectId).length,1);
  assert.equal(current.components.find(row=>row.objectId===cube.message.objectId).componentId,cube.collider.componentId);
  assertRefused(await a.request({...cube.message,requestId:`changed-retry-${++sequence}`,primitiveTemplate:"sphere-v1"}),/operation_id_conflict/);
  assertRefused(await a.request({...cube.message,requestId:`wrong-epoch-retry-${++sequence}`,componentEpoch:"33333333-3333-4333-8333-333333333333"}),/epoch/);
  current=await f.snapshot(a,current);
  assert.equal(current.serverRevision,renamed.serverRevision);
  const removed=await a.request(deletion(a,current,cube.message.objectId));
  assert.equal(removed.type,"hierarchy_applied",JSON.stringify(removed));
  const deleted=await topologyAfter(a,removed);
  const retiredReplay=await a.request({...cube.message,requestId:`retired-create-retry-${++sequence}`});
  assert.equal(retiredReplay.type,"hierarchy_applied",JSON.stringify(retiredReplay));
  assert.equal(retiredReplay.serverRevision,deleted.serverRevision);
  assert.equal(retiredReplay.operationRevision,cube.applied.serverRevision);
  assert.ok(!retiredReplay.changedObjects.some(row=>row.objectId===cube.message.objectId),"An old create receipt must not recreate a deleted primitive.");
  assert.ok(retiredReplay.deletedObjectIds.includes(cube.message.objectId));
  assertRefused(await a.request(hierarchy(a,deleted,"create_object",{objectId:cube.message.objectId})),/deleted|tombstone|identity/);
  const after=await f.snapshot(a,deleted);
  assert.equal(after.serverRevision,deleted.serverRevision);
  assert.ok(!after.components.some(row=>row.componentId===cube.collider.componentId));
});

test("M3 primitive create and delete reject missing source admission, invalid tokens and stale epoch with no partial state",async t=>{
  const {f,a,initial}=await setup(t);
  const unjoined=await f.connect("unjoined-editor");
  assertRefused(await unjoined.request(hierarchy(unjoined,initial)),/component|join|primitive/);
  const variants=[{primitiveTemplate:"capsule-v1"},{primitiveTemplate:7},{primitiveTemplate:{type:"cube-v1"}},
    {componentEpoch:""},{componentEpoch:"33333333-3333-4333-8333-333333333333"}];
  for(const variant of variants) {
    assertRefused(await a.request(hierarchy(a,initial,"create_object",variant)),/invalid|primitive|epoch/);
    const after=await f.snapshot(a,initial);
    assert.equal(after.serverRevision,initial.serverRevision);assert.equal(after.snapshotHash,initial.snapshotHash);
  }
  assertRefused(await a.request(hierarchy(a,initial,"rename_object",{objectId:gid(12),name:"Unchanged",primitiveTemplate:"cube-v1"})),/invalid|primitive/);
  const rejectionReader=await f.connect("rejection-reader");
  const afterRejectedHierarchy=await rejectionReader.next(value=>value.type==="hierarchy_snapshot");
  assert.equal(afterRejectedHierarchy.objects.length,3,"Rejected creation must not leave an orphan Hierarchy record.");
  assert.equal(afterRejectedHierarchy.objects.find(row=>row.objectId===gid(12))?.name,"M3 owner 2");
  const cube=await create(f,a,initial);
  await f.lock(a,cube.message.objectId);
  assertRefused(await a.request(deletion(a,cube.topology,cube.message.objectId,{componentEpoch:"33333333-3333-4333-8333-333333333333"})),/epoch/);
  const after=await f.snapshot(a,cube.topology);
  assert.equal(after.serverRevision,cube.topology.serverRevision);assert.deepEqual(after.components,cube.topology.components);
});

test("M3 capability admission rejects incompatible Editors while preserving transfer-only peers and disabled M2 behavior",async t=>{
  const f=await fixture(t);
  const old=await f.connect("old-editor",{primitive:false,expected:"error"});
  assertRefused(old.ack,/invalid_hello/);
  assert.match(old.ack.message,/primitive template.*Component structure/);
  assert.equal(f.server.presenceMemberCount,0,"An incompatible Editor must not partially register a Session member.");
  const missingStructure=await f.connect("without-structure",{capability:false,expected:"error"});
  assertRefused(missingStructure.ack,/primitive|capability|compatib|hello/);
  const badFlag=await f.connect("bad-flag",{primitive:"true",expected:"error"});
  assertRefused(badFlag.ack,/hello|primitive/);
  const transfer=await f.connect("transfer-peer",{presence:false,transform:false,hierarchy:false,property:false,capability:false,primitive:false});
  assert.equal(transfer.ack.projectTransferEnabled,true);
  assert.notEqual(transfer.ack.primitiveTemplateSyncEnabled,true);
  const {f:disabled,a,initial}=await setup(t,{enabled:false});
  const disabledCreate=hierarchy(a,initial);
  assertRefused(await a.request(disabledCreate),/primitive|unsupported|not_negotiated/);
  const after=await disabled.snapshot(a,initial);
  assert.equal(after.serverRevision,initial.serverRevision);assert.deepEqual(after.components,initial.components);
  const disabledReader=await disabled.connect("disabled-reader");
  const disabledHierarchy=await disabledReader.next(value=>value.type==="hierarchy_snapshot");
  assert.ok(!disabledHierarchy.objects.some(row=>row.objectId===disabledCreate.objectId));
});

test("M3 rejects forged baseline primitive templates and treats empty optional DTO values as legacy creation",async t=>{
  const f=await fixture(t);const a=await f.connect();
  const {descriptorSchemaVersion:_schema,projectId:_project,...descriptor}=f.publication.descriptor;
  const published=await a.request(envelope("project_baseline_publish",{userId:a.userId,...descriptor}));
  assert.equal(published.type,"project_baseline_changed");
  const seeded=await a.request(envelope("hierarchy_seed",{userId:a.userId,sceneId,baseRevision:0,objects:[{
    objectId:gid(10),name:"Forged Cube",parentObjectId:"",siblingIndex:0,
    localPosition:{x:0,y:0,z:0},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1},primitiveTemplate:"cube-v1",
  }]}));
  assertRefused(seeded,/invalid|seed|primitive/);
  await f.bootstrap(a);const initial=await f.join(a);
  const plain=await a.request(hierarchy(a,initial,"create_object",{primitiveTemplate:"",componentEpoch:""}));
  assert.equal(plain.type,"hierarchy_applied",JSON.stringify(plain));
  const created=plain.changedObjects.find(row=>row.objectId===plain.objectId);
  assert.equal(Object.hasOwn(created,"primitiveTemplate"),false);
  const after=await f.snapshot(a,initial);
  assert.equal(after.serverRevision,initial.serverRevision+1);
  assert.deepEqual(after.components,initial.components);assert.deepEqual(after.tombstones,initial.tombstones);
});

test("M3 deletion requires owned leases, refuses foreign subtree locks and preserves nonprimitive Collider owners",async t=>{
  const {f,a,initial}=await setup(t);
  const b=await f.connect("editor-b");await f.join(b);
  const cube=await create(f,a,initial);
  assertRefused(await a.request(deletion(a,cube.topology,cube.message.objectId)),/lock|lease/);
  await f.lock(a,cube.message.objectId);
  const child=await create(f,a,cube.topology,{parentObjectId:cube.message.objectId,primitiveTemplate:"sphere-v1",name:"Child Sphere"});
  await f.lock(b,child.message.objectId);
  assertRefused(await a.request(deletion(a,child.topology,cube.message.objectId)),/lock|lease/);
  let current=await f.snapshot(a,child.topology);
  assert.equal(current.serverRevision,child.topology.serverRevision);assert.deepEqual(current.components,child.topology.components);
  await f.lock(a,gid(10));
  const nonprimitive=hierarchy(a,current,"delete_object",{objectId:gid(10)});
  assertRefused(await a.request(nonprimitive),/component_structure|collider|primitive/);
  current=await f.snapshot(a,current);assert.equal(current.serverRevision,child.topology.serverRevision);
  await f.release(b,child.message.objectId);await f.lock(a,child.message.objectId);
  const removed=await a.request(deletion(a,current,cube.message.objectId));
  assert.equal(removed.type,"hierarchy_applied",JSON.stringify(removed));
  const deleted=await topologyAfter(a,removed);
  assert.ok(removed.deletedObjectIds.includes(cube.message.objectId));assert.ok(removed.deletedObjectIds.includes(child.message.objectId));
  assert.equal(deleted.components.length,initial.components.length);
  assert.ok(deleted.tombstones.some(row=>row.componentId===cube.collider.componentId));
  assert.ok(deleted.tombstones.some(row=>row.componentId===child.collider.componentId));
});

test("M3 complete hierarchy and Collider projections refuse budget overflow without publishing a partial primitive",async t=>{
  const {f,a,initial}=await setup(t,{maximumBytes:18000});
  let current=initial,created=0,refused=false;
  for(let index=0;index<30;index++) {
    const request=hierarchy(a,current);
    const response=await a.request(request);
    if(response.type!=="hierarchy_applied") {
      assertRefused(response,/size|limit|budget|snapshot/);refused=true;
      const after=await f.snapshot(a,current);
      assert.equal(after.serverRevision,current.serverRevision);assert.equal(after.snapshotHash,current.snapshotHash);
      assert.deepEqual(after.components,current.components);assert.deepEqual(after.tombstones,current.tombstones);
      const reader=await f.connect("budget-reader");
      const hierarchySnapshot=await reader.next(value=>value.type==="hierarchy_snapshot");
      assert.equal(hierarchySnapshot.serverRevision,current.serverRevision);
      assert.equal(hierarchySnapshot.objects.filter(row=>row.primitiveTemplate).length,created);
      assert.ok(!hierarchySnapshot.objects.some(row=>row.objectId===request.objectId));
      break;
    }
    const changed=await topologyAfter(a,response);assertOrdered(a,request.operationId,response.serverRevision);
    assert.ok(Buffer.byteLength(JSON.stringify(response))<=18000);
    assert.ok(Buffer.byteLength(JSON.stringify(changed))<=18000);
    current=changed;created++;
  }
  assert.ok(created>0,"The budget fixture must exercise at least one actual primitive commit.");
  assert.equal(refused,true,"The finite snapshot budget must eventually refuse growth.");
});

test("M3 creates the first shared primitive from a signed Collider-empty Scene",async t=>{
  const {f,a,initial}=await setup(t,{empty:true});
  assert.equal(initial.components.length,0);assert.equal(initial.properties.length,0);
  const cube=await create(f,a,initial);
  assert.equal(cube.topology.components.length,1);assert.equal(cube.topology.properties.length,3);
  const peer=await f.connect("first-primitive-peer");
  const hierarchySnapshot=await peer.next(value=>value.type==="hierarchy_snapshot");
  assert.equal(hierarchySnapshot.objects.find(row=>row.objectId===cube.message.objectId)?.primitiveTemplate,"cube-v1");
  const recovered=await f.join(peer,cube.topology.serverRevision,{components:[],properties:[]});
  assert.equal(recovered.components[0].componentId,cube.collider.componentId);
  assert.deepEqual(recovered.properties,cube.topology.properties);
});


test("M3 retired primitive owner IDs remain unavailable after bounded Hierarchy tombstone eviction",async t=>{
  const {f,a,initial}=await setup(t,{maximumTombstones:1});
  const cube=await create(f,a,initial);await f.lock(a,cube.message.objectId);
  const firstDelete=await a.request(deletion(a,cube.topology,cube.message.objectId));
  assert.equal(firstDelete.type,"hierarchy_applied",JSON.stringify(firstDelete));
  let current=await topologyAfter(a,firstDelete);
  const sphere=await create(f,a,current,{primitiveTemplate:"sphere-v1",name:"Later Sphere"});
  await f.lock(a,sphere.message.objectId);
  const secondDelete=await a.request(deletion(a,sphere.topology,sphere.message.objectId));
  assert.equal(secondDelete.type,"hierarchy_applied",JSON.stringify(secondDelete));
  current=await topologyAfter(a,secondDelete);
  const reader=await f.connect("eviction-reader");
  const hierarchySnapshot=await reader.next(value=>value.type==="hierarchy_snapshot");
  assert.equal(hierarchySnapshot.tombstones.length,1);
  assert.ok(!hierarchySnapshot.tombstones.some(row=>row.objectId===cube.message.objectId),"The test must actually retire the older bounded Hierarchy tombstone.");
  assertRefused(await a.request(hierarchy(a,current,"create_object",{objectId:cube.message.objectId})),/identity|reuse|retired|tombstone|deleted/);
  assertRefused(await a.request(hierarchy(a,current,"create_object",{objectId:cube.message.objectId,primitiveTemplate:"",componentEpoch:""})),/identity|reuse|retired|tombstone|deleted/);
  const after=await f.snapshot(a,current);
  assert.equal(after.serverRevision,current.serverRevision);assert.deepEqual(after.components,current.components);
  assert.ok(!after.components.some(row=>row.objectId===cube.message.objectId));
});

test("M5 signed candidate server preflight is read-only, registered-member scoped and retains M4 state", async t => {
  const { f, a, initial } = await setup(t, { empty: true, durable: true });
  const cube = await create(f, a, initial);
  await f.lock(a, cube.message.objectId);
  let current = await f.snapshot(a, cube.topology);
  const edit = f.set(current, cube.collider.componentId, "m_Center", { x: 2, y: 3, z: 4 });
  assert.equal((await a.request(edit)).type, "component_property_applied");
  current = await f.snapshot(a, current);
  const original = { epoch:current.epoch, revision:current.serverRevision,
    source:current.source, components:current.components, properties:current.properties };

  // A second M4 Session is persisted without a Collider ledger. The old
  // preflight incorrectly watched only Collider Sessions, missing all
  // Transform/Hierarchy edits in this separately retained Session.
  const otherM4Session = await f.connect("m4-saved-hierarchy-only", {sessionId:"m4-extra-session"});
  const extraRevision = await f.bootstrap(otherM4Session);
  assert.ok(Number.isSafeInteger(extraRevision));

  const sourceRoot = f.publication.projectRoot;
  const metadata = path.join(path.dirname(f.databasePath), "managed", projectUuid, "metadata");
  const stage = async (file, content) => {
    await mkdir(path.dirname(path.join(sourceRoot, file)), { recursive:true });
    await writeFile(path.join(sourceRoot, file), content);
    const { manifest } = await buildManifest({ projectRoot:sourceRoot, projectUuid,
      baselineRevision:2, chunkSize:65536, store:f.store });
    const descriptor = createDescriptor({ projectId, projectUuid, baselineRevision:2,
      manifestHash:manifest.manifestHash, unityVersion:"6000.3.21f1",
      ownerIdentity:f.publication.owner });
    await writeFile(path.join(metadata, "manifests", manifest.manifestHash + ".json"), JSON.stringify(manifest));
    await writeFile(path.join(metadata, "descriptors", descriptor.descriptorHash + ".json"), JSON.stringify(descriptor));
    const { descriptorSchemaVersion:_schema, projectId:_project, ...wire } = descriptor;
    return envelope("project_baseline_transition_preview", { userId:a.userId, ...wire });
  };

  const denied = await a.request(envelope("project_baseline_transition_preview", {
    userId: a.userId, projectUuid, baselineRevision:2,
  }));
  assert.equal(denied.type, "error");
  assert.equal(denied.code, "project_transition_invalid");

  const ownerProposal = await stage("Assets/Imported/Character.fbx", "synthetic-asset-bytes");
  const unknown = await a.request(ownerProposal);
  assert.equal(unknown.type, "project_baseline_transition_preview", JSON.stringify(unknown));
  assert.equal(unknown.currentBaselineRevision, 1);
  assert.equal(unknown.candidateBaselineRevision, 2);
  assert.equal(unknown.status, "source_reconciliation_required", "Missing Unity .meta is not a safe preflight.");
  assert.equal(unknown.blockerCount, 1);
  assert.equal(unknown.retainedComponentSessions, 1);
  assert.equal(unknown.retainedRealtimeSessions, 2,
    "Preflight must also cover the independent Hierarchy-only M4 Session.");
  assert.equal(unknown.retainedDurableCheckpoints, 2);
  assert.equal(unknown.commitPermitted, false);
  assert.equal(unknown.durableCheckpointRequired, true);
  assert.equal(unknown.peerRefreshRequired, true);
  assert.equal(unknown.candidateStoredChunksVerified, true,
    "Fully reconstructed signed candidate chunks and file hashes are now checked.");
  assert.equal(unknown.candidateContentAuditStatus,"verified");
  assert.ok(unknown.candidateVerifiedFileCount > 0);
  assert.ok(unknown.candidateVerifiedChunkCount > 0);
  assert.ok(unknown.candidateVerifiedByteCount > 0);
  assert.equal(unknown.candidateMetadataAuditStatus, "verified");
  assert.ok(unknown.auditedMetadataFiles >= 1);

  const safeProposal = await stage("Assets/Imported/Character.fbx.meta",
    "fileFormatVersion: 2\nguid: 12345678901234567890123456789012\n");
  const sourcePreview = await a.request(safeProposal);
  assert.equal(sourcePreview.type, "project_baseline_transition_preview", JSON.stringify(sourcePreview));
  assert.equal(sourcePreview.status, "source_inputs_unchanged");
  assert.equal(sourcePreview.blockerCount, 0);
  assert.equal(sourcePreview.candidateMetadataAuditStatus, "verified");
  assert.equal(sourcePreview.candidateContentAuditStatus,"verified");
  assert.equal(sourcePreview.candidateStoredChunksVerified,true);
  assert.equal(sourcePreview.duplicateGuidCount, 0);
  assert.equal(sourcePreview.invalidGuidCount, 0);
  assert.equal(sourcePreview.commitPermitted, false,
    "Source preflight is NOT authorization for an M4 checkpoint transition.");

  // Copy-pasted Unity .meta bytes on another imported file carry the exact
  // same GUID. The server must not classify this as source-inputs unchanged.
  await stage("Assets/Imported/Clone.fbx", "synthetic-cloned-asset-bytes");
  const cloneWithDuplicateMeta = await stage("Assets/Imported/Clone.fbx.meta",
    "fileFormatVersion: 2\nguid: 12345678901234567890123456789012\n");
  const collision = await a.request(cloneWithDuplicateMeta);
  assert.equal(collision.type, "project_baseline_transition_preview", JSON.stringify(collision));
  assert.equal(collision.status, "source_reconciliation_required");
  assert.equal(collision.identicalMetaCount, 2,
    "Both newly introduced .meta paths share identical signed bytes.");
  assert.ok(collision.blockerCount >= collision.identicalMetaCount);
  assert.equal(collision.duplicateGuidCount, 2);
  assert.equal(collision.invalidGuidCount, 0);
  assert.equal(collision.commitPermitted, false);

  const modifiedMetaSameGuid = await stage("Assets/Imported/Clone.fbx.meta",
    "fileFormatVersion: 2\nlabels: []\nguid: 12345678901234567890123456789012\n");
  const sameGuid = await a.request(modifiedMetaSameGuid);
  assert.equal(sameGuid.type,"project_baseline_transition_preview",JSON.stringify(sameGuid));
  assert.equal(sameGuid.status,"source_reconciliation_required");
  assert.equal(sameGuid.identicalMetaCount,0,
    "Different .meta bytes cannot be flagged by hash-only collision detection.");
  assert.equal(sameGuid.duplicateGuidCount,2,
    "Verified staged .meta content must still detect the duplicate GUID.");
  assert.equal(sameGuid.commitPermitted,false);

  const invalidMeta = await stage("Assets/Imported/Clone.fbx.meta",
    "fileFormatVersion: 2\nguid: 00000000000000000000000000000000\n");
  const invalid = await a.request(invalidMeta);
  assert.equal(invalid.type,"project_baseline_transition_preview",JSON.stringify(invalid));
  assert.equal(invalid.invalidGuidCount,1);
  assert.equal(invalid.status,"source_reconciliation_required");

  // Project Peer clients must be able to use the exact existing Coordinator
  // transport without interpreting a preview as a successful Publish.
  const coordinatorClient = new CoordinatorClient({
    serverAddress:`http://127.0.0.1:${f.address.port}`,
    realtimePath:f.address.wsPath.slice(1),
    userId:"project-preflight-observer", userName:"Signed Project preflight",
    projectId, sessionId:"m3-wire-session", timeoutMilliseconds:3000,
  });
  try {
    const joined = await coordinatorClient.connect();
    assert.equal(joined.baseline.baselineRevision, 1);
    const exactPreview = await coordinatorClient.previewBaselineTransition(safeProposal);
    assert.equal(exactPreview.status, "source_inputs_unchanged");
    assert.equal(exactPreview.retainedRealtimeSessions, 2);
    assert.equal(exactPreview.retainedDurableCheckpoints, 2);
    assert.equal(exactPreview.candidateStoredChunksVerified,true);
    assert.equal(exactPreview.commitPermitted, false);
    assert.equal(coordinatorClient.snapshot.baseline.baselineRevision, 1,
      "A read-only preview is never a new published Baseline.");
  } finally { coordinatorClient.close(); }

  const changedScene = await stage(scenePath, "synthetic changes to previously published Scene bytes");
  const sceneReview = await a.request(changedScene);
  assert.equal(sceneReview.type, "project_baseline_transition_preview", JSON.stringify(sceneReview));
  assert.equal(sceneReview.status, "source_reconciliation_required");
  assert.ok(sceneReview.sceneSourceChangeCount > 0);
  assert.equal(sceneReview.commitPermitted, false);

  const other = await f.connect("not-the-publisher");
  const otherPreview = await other.request({ ...safeProposal, requestId:`other-${++sequence}`, userId:other.userId });
  assert.equal(otherPreview.type, "project_baseline_transition_preview");
  assert.equal(otherPreview.commitPermitted, false,
    "A signed public descriptor can be replayed for read-only previews; it is never proof of Owner possession.");
  const unregistered = await f.connect("not-a-project-member", {
    projectTransfer:false, recovery:false, expected:"error",
  });
  assert.equal(unregistered.ack.code, "invalid_hello",
    "A peer without durable Project Transfer cannot join the M4 Coordinator to inspect signed candidates.");
  const badSignature = await a.request({ ...safeProposal, requestId:`forged-${++sequence}`,
    descriptorHash:"f".repeat(64) });
  assert.equal(badSignature.type, "error");
  assert.equal(badSignature.code, "project_transition_invalid");
  const damagedAssetBody = "broken-fbx-body-not-metadata";
  const corruptedAssetCandidate = await stage("Assets/Imported/BrokenAsset.fbx",damagedAssetBody);
  await writeFile(f.store.pathForHash(sha(Buffer.from(damagedAssetBody))),"corrupt staged non-metadata bytes");
  const corruptedAssetResponse = await a.request(corruptedAssetCandidate);
  assert.equal(corruptedAssetResponse.type,"error");
  assert.equal(corruptedAssetResponse.code,"project_transition_source_unavailable",
    "A signed but corrupted FBX body cannot be reported as fully chunk-verified.");

  const damagedContent = "fileFormatVersion: 2\nguid: abcdefabcdefabcdefabcdefabcdefab\n";
  const corruptedCandidate = await stage("Assets/Imported/Broken.fbx.meta", damagedContent);
  await writeFile(f.store.pathForHash(sha(Buffer.from(damagedContent))),"corrupt stored content");
  const corruptedResponse = await a.request(corruptedCandidate);
  assert.equal(corruptedResponse.type,"error");
  assert.equal(corruptedResponse.code,"project_transition_source_unavailable",
    "Missing or corrupt staged .meta chunks fail instead of reporting verified GUIDs.");
  const attemptedCommit = await a.request({ ...safeProposal,
    type:"project_baseline_publish", requestId:`publish-${++sequence}` });
  assert.equal(attemptedCommit.type, "error");
  assert.equal(attemptedCommit.code, "durable_checkpoint_required");

  const after = await f.snapshot(a, current);
  assert.equal(after.serverRevision, original.revision);
  assert.equal(after.epoch, original.epoch);
  assert.deepEqual(after.source, original.source);
  assert.deepEqual(after.components, original.components);
  assert.deepEqual(after.properties, original.properties);
  await f.restart();
  const restored = await f.connect("editor-a");
  const recovered = await f.join(restored, original.revision, { components:[], properties:[] });
  assert.equal(recovered.type, "component_snapshot", JSON.stringify(recovered));
  assert.equal(recovered.serverRevision, original.revision);
  assert.deepEqual(recovered.components, original.components);
  assert.deepEqual(recovered.properties, original.properties);
  assert.deepEqual(recovered.source, original.source);
});

test("M4 signed WebSocket edits survive a fresh Coordinator with stable lineage, a new epoch and no old leases", async t => {
  const f = await fixture(t, { empty: true, durable: true });
  const oldEditor = await f.connect("legacy-editor", { recovery: false, expected: "error" });
  assertRefused(oldEditor.ack, /invalid_hello/);
  assert.equal(f.server.presenceMemberCount, 0);
  const a = await f.connect();
  assert.equal(a.ack.durableSessionRecoveryEnabled, true);
  assert.match(a.ack.authorityEpoch, /^[a-f0-9-]{36}$/);
  assert.match(a.ack.durableSessionId, /^[a-f0-9-]{36}$/);
  const otherSession = await f.connect(a.userId, {sessionId:"m4-distinct-session"});
  assert.notEqual(otherSession.ack.authorityEpoch, a.ack.authorityEpoch);
  assert.notEqual(otherSession.ack.durableSessionId, a.ack.durableSessionId);
  assertRefused(await otherSession.request(envelope("hierarchy_seed", {
    userId:otherSession.userId, sceneId, baseRevision:0, objects:[], authorityEpoch:a.ack.authorityEpoch,
  })), /authority_epoch_mismatch/);
  const unsignedSeed = await a.request(envelope("hierarchy_seed", {
    userId: a.userId, sceneId, baseRevision: 0, objects: [], authorityEpoch: a.ack.authorityEpoch,
  }));
  assertRefused(unsignedSeed, /durable_source_required/);
  assert.equal(await f.bootstrap(a), 0, "The first signed Hierarchy seed remains revision zero.");
  // A separate retained Session without any Collider ledger must be rotated
  // in the SAME startup SQLite transaction as the actively edited Session.
  assert.equal(await f.bootstrap(otherSession), 0);
  const publishedBaseline = a.frames.find(frame => frame.type === "project_baseline_changed").baseline;
  assert.equal(publishedBaseline.publishedByUserId, a.userId);
  assert.equal(publishedBaseline.publishedByConnectionId, a.ack.connectionId);
  assert.ok(publishedBaseline.publishedAtUnixMs > 0);
  const initial = await f.join(a, 0);
  assertSnapshot(initial, { count: 0 });
  assert.equal(initial.epoch, a.ack.authorityEpoch);
  const cube = await create(f, a, initial);
  const unscopedLock = await a.request(envelope("lock_request", {
    userId: a.userId, sceneId, objectId: cube.message.objectId,
  }));
  assertRefused(unscopedLock, /authority_epoch_mismatch/);
  assert.equal(f.server.activeLockCount, 0);
  await f.lock(a, cube.message.objectId);
  const move = envelope("transform_update", {
    operationId: `durable-transform-${++sequence}`, userId: a.userId, sceneId,
    objectId: cube.message.objectId, baseRevision: cube.applied.serverRevision,
    localPosition: { x: 9, y: 8, z: 7 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 2, y: 3, z: 4 },
  });
  assertRefused(await a.request(move), /authority_epoch_mismatch/);
  const moved = await a.request({ ...move, requestId: `durable-move-${++sequence}`, authorityEpoch: a.ack.authorityEpoch });
  assert.equal(moved.type, "transform_applied", JSON.stringify(moved));
  let current = await f.snapshot(a, cube.topology);
  const edit = f.set(current, cube.collider.componentId, "m_Center", { x: 1.25, y: 2.5, z: 3.75 });
  const edited = await a.request(edit);
  assert.equal(edited.type, "component_property_applied", JSON.stringify(edited));
  current = await f.snapshot(a, current);
  assert.equal(current.serverRevision, 3);
  assert.equal(f.server.activeLockCount, 1);

  // M5 cannot replace this signed Scene source without a durable transition.
  // A well-formed next-version Owner-signed descriptor still must NOT mutate
  // the runtime revision, active Collider edits or the persisted checkpoint.
  const { manifest: candidate } = await buildManifest({
    projectRoot: f.publication.projectRoot, projectUuid, baselineRevision: 2,
    chunkSize: 65536, store: f.publication.store,
  });
  const nextDescriptor = createDescriptor({
    projectId, projectUuid, baselineRevision: 2, manifestHash: candidate.manifestHash,
    unityVersion: "6000.3.21f1", ownerIdentity: f.publication.owner,
  });
  const { descriptorSchemaVersion: _version, projectId: _projectId, ...nextFields } = nextDescriptor;
  const rejectedUpdate = await a.request(envelope("project_baseline_publish", {
    userId: a.userId, ...nextFields,
  }));
  assert.equal(rejectedUpdate.type, "error", JSON.stringify(rejectedUpdate));
  assert.equal(rejectedUpdate.code, "durable_checkpoint_required");
  const afterRejectedUpdate = await f.snapshot(a, current);
  assert.equal(afterRejectedUpdate.serverRevision, current.serverRevision);
  assert.equal(afterRejectedUpdate.epoch, current.epoch);
  assert.deepEqual(afterRejectedUpdate.source, current.source);
  assert.deepEqual(afterRejectedUpdate.components, current.components);
  assert.deepEqual(afterRejectedUpdate.properties, current.properties);
  await f.stop();

  const stored = openDurableSessionStore({ filePath: f.databasePath });
  const scope = { projectId, sessionId: "m3-wire-session", projectUuid };
  try {
    const otherScope = {projectId,sessionId:"m4-distinct-session",projectUuid};
    const otherSaved = stored.load(otherScope);
    assert.equal(otherSaved.revision, 0);
    assert.equal(otherSaved.epoch, otherSession.ack.authorityEpoch);
    assert.equal(otherSaved.checkpoint.components, null);
    const record = stored.load(scope);
    assert.equal(record.revision, current.serverRevision);
    assert.equal(record.epoch, a.ack.authorityEpoch);
    assert.equal(record.checkpoint.lineageId, a.ack.durableSessionId);
    const receipt = stored.findOperation({ scope, epoch: a.ack.authorityEpoch,
      operationId: cube.message.operationId, userId: a.userId, fingerprint: hierarchyOperationFingerprint(cube.message) });
    assert.equal(receipt.revision, cube.applied.serverRevision);
    assert.equal(receipt.result.type, "hierarchy_applied");
    assert.equal(receipt.result.changedObjects.find(row => row.objectId === cube.message.objectId)?.primitiveTemplate, "cube-v1");
    assert.throws(() => stored.findOperation({ scope, epoch: a.ack.authorityEpoch,
      operationId: cube.message.operationId, userId: "other-editor", fingerprint: hierarchyOperationFingerprint(cube.message) }),
      error => error.code === "OPERATION_CONFLICT");
    const intent = Object.fromEntries(["sceneId", "objectId", "componentId", "typeName", "propertyPath", "valueKind", "value", "baseRevision"].map(key => [key, edit[key]]));
    const propertyReceipt = stored.findOperation({ scope, epoch: a.ack.authorityEpoch,
      operationId: edit.operationId, userId: a.userId, fingerprint: JSON.stringify(["m2-property", a.userId, intent]) });
    assert.equal(propertyReceipt.revision, edited.serverRevision);
    assert.deepEqual(propertyReceipt.result.value, edit.value);
  } finally { stored.close(); }

  await f.restart();
  assert.equal(f.server.activeLockCount, 0);
  assert.equal(f.server.presenceMemberCount, 0);
  const b = await f.connect("editor-a");
  assert.equal(b.ack.durableSessionRecoveryEnabled, true);
  assert.equal(b.ack.durableSessionId, a.ack.durableSessionId);
  assert.notEqual(b.ack.authorityEpoch, a.ack.authorityEpoch);
  const otherRecovered = await f.connect(otherSession.userId,{sessionId:"m4-distinct-session"});
  assert.equal(otherRecovered.ack.durableSessionId,otherSession.ack.durableSessionId);
  assert.notEqual(otherRecovered.ack.authorityEpoch,otherSession.ack.authorityEpoch);
  assert.notEqual(otherRecovered.ack.authorityEpoch,b.ack.authorityEpoch);
  const otherHierarchy = await otherRecovered.next(value=>value.type==="hierarchy_snapshot");
  assert.equal(otherHierarchy.serverRevision,0);
  const restoredRegistry = await b.next(value => value.type === "project_registry_snapshot");
  assert.deepEqual(restoredRegistry.baseline, publishedBaseline,
    "The Editor requires the complete original publication record, including its historic attribution.");
  assert.deepEqual(restoredRegistry.peers, [], "No Project peer is restored from the publication record.");
  const restoredHierarchy = await b.next(value => value.type === "hierarchy_snapshot");
  assert.equal(restoredHierarchy.serverRevision, current.serverRevision);
  const restoredCube = restoredHierarchy.objects.find(row => row.objectId === cube.message.objectId);
  assert.equal(restoredCube?.primitiveTemplate, "cube-v1");
  assert.deepEqual(restoredCube.localPosition, move.localPosition);
  assert.deepEqual(restoredCube.localScale, move.localScale);
  const restoredTransforms = await b.next(value => value.type === "transform_snapshot");
  assert.equal(restoredTransforms.serverRevision, current.serverRevision);
  assert.deepEqual(restoredTransforms.locks, []);
  assert.deepEqual(restoredTransforms.transforms.find(row => row.objectId === cube.message.objectId)?.localPosition, move.localPosition);
  const recovered = await f.join(b, current.serverRevision, { components: [], properties: [] });
  assertSnapshot(recovered, { count: 1 });
  assert.equal(recovered.epoch, b.ack.authorityEpoch);
  assert.deepEqual(recovered.components, current.components);
  assert.deepEqual(recovered.properties, current.properties);
  assert.notEqual(recovered.snapshotHash, current.snapshotHash);
  for (const oldMessage of [
    { ...cube.message },
    { ...move, authorityEpoch: a.ack.authorityEpoch },
    envelope("lock_request", { userId: b.userId, sceneId, objectId: cube.message.objectId, authorityEpoch: a.ack.authorityEpoch }),
  ]) assertRefused(await b.request({ ...oldMessage, requestId: `old-epoch-${++sequence}` }), /authority_epoch_mismatch/);
  assertRejected(await b.request({ ...edit, requestId: `old-component-${++sequence}` }), /epoch/);
  assert.equal(f.server.activeLockCount, 0);
  const noLease = await b.request(f.set(recovered, cube.collider.componentId, "m_Center", { x: 4, y: 5, z: 6 }));
  assertRejected(noLease, /lock/);
  await f.lock(b, cube.message.objectId);
  const next = await b.request(f.set(recovered, cube.collider.componentId, "m_Center", { x: 4, y: 5, z: 6 }));
  assert.equal(next.type, "component_property_applied", JSON.stringify(next));
  assert.equal(next.serverRevision, current.serverRevision + 1);
  const after = await f.snapshot(b, recovered);
  assert.equal(after.components[0].componentId, cube.collider.componentId);
  assert.deepEqual(after.properties.find(row => row.componentId === cube.collider.componentId && row.propertyPath === "m_Center")?.value, { x: 4, y: 5, z: 6 });
});

test("first durable Scene seed preserves confirmed Transform and live lock identities across restart (#671)", async t => {
  const f = await fixture(t, { empty: true, durable: true, enabled: false });
  const legacy = await f.connect("transform-only", { hierarchy: false, property: false,
    capability: false, primitive: false });
  const seeder = await f.connect("seeder");
  const { descriptorSchemaVersion: _schema, projectId: _project, ...descriptor } = f.publication.descriptor;
  const published = await seeder.request(envelope("project_baseline_publish", { userId: seeder.userId, ...descriptor }));
  assert.equal(published.type, "project_baseline_changed");

  const movedObject = gid(10);
  const lockedObject = gid(12);
  await f.lock(legacy, movedObject);
  const moved = await legacy.request(envelope("transform_update", {
    userId: legacy.userId, authorityEpoch: legacy.ack.authorityEpoch, sceneId, objectId: movedObject,
    operationId: `m4-first-seed-${++sequence}`, baseRevision: 0,
    localPosition: { x: 12, y: 2, z: 3 }, localRotation: { x: 0, y: 1, z: 0, w: 0 },
    localScale: { x: 2, y: 3, z: 4 },
  }));
  assert.equal(moved.type, "transform_applied", JSON.stringify(moved));
  await f.release(legacy, movedObject);
  await f.lock(legacy, lockedObject);

  const seedScene = (...objectIds) => seeder.request(envelope("hierarchy_seed", {
    userId: seeder.userId, authorityEpoch: seeder.ack.authorityEpoch, sceneId, baseRevision: moved.serverRevision,
    objects: objectIds.map((objectId, siblingIndex) => ({
      objectId, siblingIndex, name: "Saved object", parentObjectId: "",
      localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
      localScale: { x: 1, y: 1, z: 1 },
    })),
  }));
  assertRefused(await seedScene(lockedObject), /hierarchy_seed_conflict/);
  assertRefused(await seedScene(movedObject), /hierarchy_seed_conflict/);
  assert.equal(f.server.activeLockCount, 1);
  await f.release(legacy, lockedObject);
  const accepted = await seedScene(movedObject);
  assert.equal(accepted.type, "hierarchy_seed_accepted", JSON.stringify(accepted));
  assert.equal(accepted.serverRevision, moved.serverRevision);

  await f.restart();
  const late = await f.connect("late-editor");
  assert.notEqual(late.ack.authorityEpoch, legacy.ack.authorityEpoch);
  assert.equal(late.ack.durableSessionId, legacy.ack.durableSessionId);
  const hierarchy = await late.next((message) => message.type === "hierarchy_snapshot");
  const transforms = await late.next((message) => message.type === "transform_snapshot");
  assert.equal(hierarchy.serverRevision, moved.serverRevision);
  assert.equal(transforms.serverRevision, moved.serverRevision);
  assert.deepEqual(hierarchy.objects.map((row) => row.objectId), [movedObject]);
  assert.deepEqual(transforms.transforms.map((row) => row.objectId), [movedObject]);
  for (const record of [hierarchy.objects[0], transforms.transforms[0]]) {
    assert.deepEqual(record.localPosition, moved.localPosition);
    assert.deepEqual(record.localRotation, moved.localRotation);
    assert.deepEqual(record.localScale, moved.localScale);
  }
  assert.deepEqual(transforms.locks, []);
});

test("M4 disabled retains legacy WebSocket editing and never creates a durable database", async t => {
  const { f, a, initial } = await setup(t, { empty: true });
  for (const key of ["durableSessionRecoveryEnabled", "authorityEpoch", "durableSessionId"])
    assert.equal(Object.hasOwn(a.ack, key), false);
  const cube = await create(f, a, initial);
  await f.lock(a, cube.message.objectId);
  assert.equal(f.server.activeLockCount, 1);
  await assert.rejects(stat(f.databasePath), error => error.code === "ENOENT");
  await f.stop();
  await assert.rejects(stat(f.databasePath), error => error.code === "ENOENT");
});

test("invalid Unicode session admission leaves established durable collaboration healthy", async t => {
  const f = await fixture(t, {empty:true, durable:true});
  const editor = await f.connect("fixture-editor");
  await f.bootstrap(editor);
  const current = await f.join(editor, 0);
  const created = await create(f, editor, current);
  const revision = created.applied.serverRevision;
  const peer = await f.connect("fixture-peer", {sessionId:"한글 🚀"});
  const malformed = "fixture-" + String.fromCharCode(0xd800);
  const refused = await f.connect("fixture-refused", {sessionId:malformed, expected:"error"});
  assert.equal(refused.ack.code, "invalid_hello");
  for (const client of [editor, peer]) {
    assert.equal((await client.request(envelope("ping", {clientTimestampUnixMs:Date.now()}))).type, "pong");
    assert.equal(client.frames.some(frame=>frame.code==="durable_storage_unavailable"), false);
  }
  const fresh = await f.connect("fixture-new");
  assert.equal(fresh.ack.durableSessionId, editor.ack.durableSessionId);
  await f.stop();
  const stored = openDurableSessionStore({filePath:f.databasePath});
  try {
    const record = stored.load({projectId, sessionId:"m3-wire-session", projectUuid});
    assert.equal(record.revision, revision);
    assert.equal(record.checkpoint.lineageId, editor.ack.durableSessionId);
  } finally { stored.close(); }
});


test("M4 reviewed Transform resubmission requires a current lease and both reviewed revisions", async t => {
  const {f,a,initial} = await setup(t, {empty:true, durable:true});
  const cube = await create(f,a,initial);
  const intent = envelope("transform_update", {
    operationId: `review-transform-${++sequence}`, userId:a.userId, sceneId,
    objectId:cube.message.objectId, baseRevision:cube.applied.serverRevision,
    authorityEpoch:a.ack.authorityEpoch, expectedTransformRevision:0,
    localPosition:{x:4,y:0,z:2}, localRotation:{x:0,y:0,z:0,w:1}, localScale:{x:1,y:1,z:1},
  });
  assertRefused(await a.request(intent), /lock_required/);
  await f.lock(a,cube.message.objectId);
  const first = await a.request(intent);
  assert.equal(first.type,"transform_applied",JSON.stringify(first));
  assert.equal(first.serverRevision,cube.applied.serverRevision+1);

  const next = {...intent, operationId:`review-transform-${++sequence}`, baseRevision:first.serverRevision,
    expectedTransformRevision:first.serverRevision, localPosition:{x:5,y:0,z:3}};
  for (const broken of [
    {...next, expectedTransformRevision:0},
    {...next, baseRevision:cube.applied.serverRevision},
  ]) assertRefused(await a.request({...broken, requestId:`stale-review-${++sequence}`}), /transform_recovery_conflict/);
  const unchanged = await f.snapshot(a,cube.topology);
  assert.equal(unchanged.serverRevision,first.serverRevision);
  const second = await a.request({...next, requestId:`confirmed-review-${++sequence}`});
  assert.equal(second.type,"transform_applied",JSON.stringify(second));
  assert.deepEqual(second.localPosition,next.localPosition);
  assert.equal(second.serverRevision,first.serverRevision+1);
  assertRefused(await a.request({...next, requestId:`changed-review-${++sequence}`, expectedTransformRevision:0}),
    /operation_id_conflict/);
});

test("M4 reviewed Hierarchy rename requires a current lease and both reviewed revisions", async t => {
  const f = await fixture(t, { empty: true, durable: true, enabled: false });
  const malformed = await f.connect("bad-offer", { renameRecovery: "true", expected: "error" });
  assertRefused(malformed.ack, /^invalid_hello$/);
  const a = await f.connect("editor-a", { renameRecovery: true });
  assert.equal(a.ack.hierarchyRenameRecoveryEnabled, true);
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial, { count: 0 });
  const b = await f.connect("editor-observer");
  assert.equal(b.ack.durableSessionRecoveryEnabled, true);
  assert.equal(Object.hasOwn(b.ack, "hierarchyRenameRecoveryEnabled"), false);
  await f.join(b);
  const initialSnapshots = client => client.frames
    .filter(row => row.requestId === client.ack.requestId &&
      ["hello_ack", "project_registry_snapshot", "hierarchy_snapshot", "transform_snapshot"].includes(row.type))
    .map(row => row.type);
  assert.deepEqual(initialSnapshots(b), ["hello_ack", "hierarchy_snapshot", "transform_snapshot", "project_registry_snapshot"]);
  const objectId = gid(10);
  const reviewed = hierarchy(a, initial, "rename_object", {
    objectId, name: "Recovered name", expectedHierarchyRevision: 0,
  });
  assertRefused(await a.request(reviewed), /^lock_required$/);
  await f.lock(b, objectId);
  assertRefused(await b.request(hierarchy(b, initial, "rename_object", {
    objectId, name: "Old durable Editor", expectedHierarchyRevision: 0,
  })), /^hierarchy_recovery_not_negotiated$/);
  assertRefused(await a.request(reviewed), /^lock_required$/);
  await f.release(b, objectId);
  await f.lock(a, objectId);

  assertRefused(await a.request({ ...reviewed, authorityEpoch: "00000000-0000-4000-8000-000000000001" }),
    /^authority_epoch_mismatch$/);
  for (const invalid of [
    { expectedHierarchyRevision: -1 },
    { expectedHierarchyRevision: "0" },
    { kind: "delete_object" },
  ]) {
    assertRefused(await a.request({ ...reviewed, ...invalid }), /^invalid_hierarchy_operation$/);
  }
  assertRefused(await a.request({ ...reviewed, expectedHierarchyRevision: 1 }), /^hierarchy_recovery_conflict$/);
  assert.equal((await f.snapshot(a, initial)).serverRevision, initial.serverRevision);

  const applied = await a.request(reviewed);
  assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, initial.serverRevision + 1);
  assert.equal(applied.changedObjects.length, 1);
  assert.equal(applied.changedObjects[0].objectId, objectId);
  assert.equal(applied.changedObjects[0].name, reviewed.name);
  assert.equal(applied.changedObjects[0].hierarchyRevision, applied.serverRevision);
  const received = await b.next(row => row.type === "hierarchy_applied" && row.operationId === reviewed.operationId);
  assert.deepEqual(received.changedObjects, applied.changedObjects);

  const next = hierarchy(a, applied, "rename_object", {
    objectId, name: "Stale draft", expectedHierarchyRevision: applied.serverRevision,
  });
  assertRefused(await a.request({ ...next, baseRevision: initial.serverRevision }), /^hierarchy_recovery_conflict$/);
  assertRefused(await a.request({ ...next, expectedHierarchyRevision: initial.serverRevision }),
    /^hierarchy_recovery_conflict$/);
  assert.equal((await f.snapshot(a, initial)).serverRevision, applied.serverRevision);
  await f.release(a, objectId);
  await f.lock(b, objectId);
  const newer = await b.request(hierarchy(b, applied, "rename_object", { objectId, name: "Peer's newer name" }));
  assert.equal(newer.type, "hierarchy_applied", JSON.stringify(newer));
  assert.equal(newer.serverRevision, applied.serverRevision + 1);

  const retry = await a.request({ ...reviewed, requestId: `retry-rename-${++sequence}` });
  assert.equal(retry.type, "hierarchy_applied", JSON.stringify(retry));
  assert.equal(retry.replayed, true);
  assert.equal(retry.serverRevision, applied.serverRevision);
  assertRefused(await a.request({ ...reviewed, requestId: `changed-rename-${++sequence}`, expectedHierarchyRevision: 1 }),
    /^operation_id_conflict$/);
  await f.snapshot(b, initial);
  assert.equal(b.frames.filter(row => row.type === "hierarchy_applied" && row.operationId === reviewed.operationId).length, 1);

  await f.restart();
  const rejoined = await f.connect(a.userId, {
    renameRecovery: true, property: false, capability: false, primitive: false,
  });
  assert.equal(rejoined.ack.hierarchyRenameRecoveryEnabled, true);
  const snapshot = await rejoined.next(row => row.type === "hierarchy_snapshot");
  assert.equal(snapshot.serverRevision, newer.serverRevision);
  assert.equal(snapshot.objects.find(row => row.objectId === objectId).name, newer.changedObjects[0].name);
  assertRefused(await rejoined.request({ ...reviewed, requestId: `old-epoch-rename-${++sequence}` }), /^authority_epoch_mismatch$/);
  assert.deepEqual(initialSnapshots(rejoined), ["hello_ack", "project_registry_snapshot", "hierarchy_snapshot", "transform_snapshot"]);
  const registry = await rejoined.next(row => row.type === "project_registry_snapshot");
  assert.equal(registry.baseline.descriptorHash, f.publication.descriptor.descriptorHash);
});

test("M4 legacy server rejects reviewed Hierarchy requests and preserves ordinary operations", async t => {
  const f = await fixture(t, { empty: true });
  const a = await f.connect("editor-a", { renameRecovery: true, reparentRecovery: true, siblingRecovery: true });
  assert.equal(Object.hasOwn(a.ack, "hierarchyRenameRecoveryEnabled"), false);
  assert.equal(Object.hasOwn(a.ack, "hierarchyReparentRecoveryEnabled"), false);
  assert.equal(Object.hasOwn(a.ack, "hierarchySiblingRecoveryEnabled"), false);
  await f.bootstrap(a);
  const initial = await f.join(a);
  assertSnapshot(initial, { count: 0 });
  const rename = hierarchy(a, initial, "rename_object", { objectId: gid(10), name: "Normal name" });
  assertRefused(await a.request({ ...rename, expectedHierarchyRevision: 0 }), /^hierarchy_recovery_not_negotiated$/);
  const applied = await a.request(rename);
  assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, initial.serverRevision + 1);
  assert.equal(applied.changedObjects[0].name, rename.name);
  const move = hierarchy(a, applied, "reparent_object", {
    objectId: gid(10), parentObjectId: gid(12), siblingIndex: 999,
    localPosition: { x: 1, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 },
  });
  assertRefused(await a.request({
    ...move, expectedHierarchyRevision: applied.serverRevision, expectedTransformRevision: 0,
  }), /^hierarchy_recovery_not_negotiated$/);
  const moved = await a.request(move);
  assert.equal(moved.type, "hierarchy_applied", JSON.stringify(moved));
  const target = moved.changedObjects.find(row => row.objectId === move.objectId);
  assert.equal(target.parentObjectId, move.parentObjectId);
  assert.equal(target.siblingIndex, 0, "Ordinary reparent preserves its existing sibling-index normalization.");
  const order = hierarchy(a, moved, "reorder_sibling", { objectId: gid(10), siblingIndex: 999 });
  assertRefused(await a.request({
    ...order, parentObjectId: gid(12), expectedHierarchyRevision: moved.serverRevision,
  }), /^hierarchy_recovery_not_negotiated$/);
  const reordered = await a.request(order);
  assert.equal(reordered.type, "hierarchy_applied", JSON.stringify(reordered));
  assert.equal(reordered.changedObjects[0].siblingIndex, 0, "Ordinary sibling reorder still clamps an oversized final index.");
});

test("M4 reviewed reparent uses exact signed Scene placement, both object revisions and a fresh lease", async t => {
  const f = await fixture(t, { empty: true, durable: true, enabled: false });
  const malformed = await f.connect("bad-reparent-offer", { reparentRecovery: "true", expected: "error" });
  assertRefused(malformed.ack, /^invalid_hello$/);
  const a = await f.connect("editor-a", { reparentRecovery: true });
  assert.equal(a.ack.hierarchyReparentRecoveryEnabled, true);
  assert.equal(Object.hasOwn(a.ack, "hierarchyRenameRecoveryEnabled"), false);
  await f.bootstrap(a);
  const initial = await f.join(a);
  const b = await f.connect("rename-only-editor", { renameRecovery: true });
  assert.equal(b.ack.hierarchyRenameRecoveryEnabled, true);
  assert.equal(Object.hasOwn(b.ack, "hierarchyReparentRecoveryEnabled"), false);
  await f.join(b);

  const objectId = gid(10);
  const parentObjectId = gid(12);
  const authorityEpoch = a.ack.authorityEpoch;
  const localRotation = { x: 0, y: 0, z: 0, w: 1 };
  await f.lock(a, objectId);
  const pose = await a.request(envelope("transform_update", {
    operationId: `pre-reparent-pose-${++sequence}`, userId: a.userId, sceneId, objectId, authorityEpoch,
    baseRevision: initial.serverRevision, localPosition: { x: 0, y: 4, z: 0 }, localRotation,
    localScale: { x: 1, y: 1, z: 1 },
  }));
  assert.equal(pose.type, "transform_applied", JSON.stringify(pose));
  const move = hierarchy(a, pose, "reparent_object", {
    objectId, parentObjectId, siblingIndex: 0,
    expectedHierarchyRevision: initial.serverRevision, expectedTransformRevision: pose.serverRevision,
    localPosition: { x: 1, y: 2, z: 3 }, localRotation,
    localScale: { x: 2, y: 3, z: 4 },
  });
  await f.release(a, objectId);
  assertRefused(await a.request(move), /^lock_required$/);
  await f.lock(b, objectId);
  assertRefused(await b.request({ ...move, userId: b.userId }), /^hierarchy_recovery_not_negotiated$/);
  assertRefused(await a.request(move), /^lock_required$/);
  await f.release(b, objectId);
  await f.lock(a, objectId);

  const { expectedHierarchyRevision, expectedTransformRevision, ...ordinary } = move;
  for (const malformed of [
    { ...ordinary, expectedHierarchyRevision },
    { ...ordinary, expectedTransformRevision },
    { ...move, expectedTransformRevision: -1 },
    { ...move, kind: "rename_object", name: "Unexpected rename" },
  ]) assertRefused(await a.request(malformed), /^invalid_hierarchy_operation$/);
  for (const stale of [
    { baseRevision: initial.serverRevision },
    { expectedHierarchyRevision: pose.serverRevision },
    { expectedTransformRevision: initial.serverRevision },
    { siblingIndex: 1 },
    { parentObjectId: "" },
  ]) assertRefused(await a.request({ ...move, ...stale }), /^hierarchy_recovery_conflict$/);
  assertRefused(await a.request({ ...move, parentObjectId: objectId }), /^parent_cycle$/);
  assertRefused(await a.request({ ...move, parentObjectId: logicalObject(987654) }), /^missing_parent$/);
  await f.lock(b, parentObjectId);
  assertRefused(await a.request(move), /^parent_locked_by_other_user$/);
  await f.release(b, parentObjectId);
  assert.equal((await f.snapshot(a, initial)).serverRevision, pose.serverRevision);

  const applied = await a.request(move);
  assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, pose.serverRevision + 1);
  const appliedTarget = applied.changedObjects.find(row => row.objectId === objectId);
  const exactPlacement = row => ({
    parent: row.parentObjectId,
    index: row.siblingIndex,
    position: row.localPosition,
    rotation: row.localRotation,
    scale: row.localScale,
  });
  assert.deepEqual(exactPlacement(appliedTarget), exactPlacement(move));
  const originSibling = applied.changedObjects.find(row => row.objectId === parentObjectId);
  assert.equal(originSibling.siblingIndex, 0, "The same commit normalizes the source parent's child list.");
  const witnessed = await b.next(row => row.type === "hierarchy_applied" && row.operationId === move.operationId);
  assert.deepEqual(witnessed.changedObjects, applied.changedObjects);

  await f.lock(b, parentObjectId);
  const moveBack = hierarchy(a, applied, "reparent_object", {
    objectId, parentObjectId: "", siblingIndex: 1,
    localPosition: move.localPosition, localRotation, localScale: move.localScale,
    expectedHierarchyRevision: applied.serverRevision, expectedTransformRevision: applied.serverRevision,
  });
  assertRefused(await a.request(moveBack), /^parent_locked_by_other_user$/);
  const replay = await a.request({ ...move, requestId: `retry-reparent-${++sequence}` });
  assert.equal(replay.type, "hierarchy_applied", JSON.stringify(replay));
  assert.equal(replay.replayed, true);
  assert.equal(replay.serverRevision, applied.serverRevision);
  assertRefused(await a.request({
    ...move, requestId: `changed-reparent-${++sequence}`, expectedTransformRevision: initial.serverRevision,
  }), /^operation_id_conflict$/);
  await f.snapshot(b, initial);
  assert.equal(b.frames.filter(row => row.type === "hierarchy_applied" && row.operationId === move.operationId).length, 1);

  await f.restart();
  const recovered = await f.connect(a.userId, {
    reparentRecovery: true, property: false, capability: false, primitive: false,
  });
  const hierarchyAfter = await recovered.next(row => row.type === "hierarchy_snapshot");
  assert.equal(hierarchyAfter.serverRevision, applied.serverRevision);
  assert.deepEqual(exactPlacement(hierarchyAfter.objects.find(row => row.objectId === objectId)), exactPlacement(move));
  const transformAfter = await recovered.next(row => row.type === "transform_snapshot");
  assert.deepEqual(transformAfter.locks, []);
  const retainedTransform = transformAfter.transforms.find(row => row.objectId === objectId);
  assert.equal(retainedTransform.serverRevision, applied.serverRevision);
  assert.deepEqual(retainedTransform.localPosition, move.localPosition);
  assertRefused(await recovered.request({ ...move, requestId: `old-epoch-reparent-${++sequence}` }), /^authority_epoch_mismatch$/);
  const snapshotOrder = recovered.frames.filter(row => row.requestId === recovered.ack.requestId &&
    ["hello_ack", "project_registry_snapshot", "hierarchy_snapshot", "transform_snapshot"].includes(row.type)).map(row => row.type);
  assert.deepEqual(snapshotOrder, ["hello_ack", "project_registry_snapshot", "hierarchy_snapshot", "transform_snapshot"]);
});

test("M4 reviewed sibling reorder moves one exact target across root and nested sibling lists", async t => {
  const f = await fixture(t, { empty: true, durable: true, enabled: false });
  const malformed = await f.connect("bad-sibling-offer", { siblingRecovery: "true", expected: "error" });
  assertRefused(malformed.ack, /^invalid_hello$/);
  const a = await f.connect("editor-a", { siblingRecovery: true });
  assert.equal(a.ack.hierarchySiblingRecoveryEnabled, true);
  assert.equal(Object.hasOwn(a.ack, "hierarchyReparentRecoveryEnabled"), false);
  await f.bootstrap(a);
  const initial = await f.join(a);
  const b = await f.connect("reparent-only-editor", { reparentRecovery: true });
  assert.equal(b.ack.hierarchyReparentRecoveryEnabled, true);
  assert.equal(Object.hasOwn(b.ack, "hierarchySiblingRecoveryEnabled"), false);
  await f.join(b);

  const targetId = gid(10);
  const parentId = gid(12);
  const thirdId = logicalObject(++sequence);
  const created = await a.request(hierarchy(a, initial, "create_object", {
    objectId: thirdId, primitiveTemplate: undefined, componentEpoch: undefined, name: "Third sibling",
  }));
  assert.equal(created.type, "hierarchy_applied", JSON.stringify(created));
  const transform = {
    localPosition: { x: 4, y: 3, z: 2 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 2, y: 1, z: 2 },
  };
  await f.lock(a, targetId);
  const pose = await a.request(envelope("transform_update", {
    operationId: `pre-order-pose-${++sequence}`, userId: a.userId, sceneId, objectId: targetId,
    authorityEpoch: a.ack.authorityEpoch, baseRevision: created.serverRevision, ...transform,
  }));
  assert.equal(pose.type, "transform_applied", JSON.stringify(pose));
  const reviewedRoot = hierarchy(a, pose, "reorder_sibling", {
    objectId: targetId, parentObjectId: "", siblingIndex: 2, expectedHierarchyRevision: initial.serverRevision,
  });
  await f.release(a, targetId);
  assertRefused(await a.request(reviewedRoot), /^lock_required$/);
  await f.lock(b, targetId);
  assertRefused(await b.request({ ...reviewedRoot, userId: b.userId }), /^hierarchy_recovery_not_negotiated$/);
  assertRefused(await a.request(reviewedRoot), /^lock_required$/);
  await f.release(b, targetId);
  await f.lock(a, targetId);

  for (const malformedOrder of [
    { parentObjectId: undefined }, { parentObjectId: " " }, { parentObjectId: null },
    { siblingIndex: -1 }, { siblingIndex: 0.5 }, { localPosition: transform.localPosition },
    { localRotation: null }, { localScale: transform.localScale }, { expectedTransformRevision: 0 },
  ]) assertRefused(await a.request({ ...reviewedRoot, ...malformedOrder }), /^invalid_hierarchy_operation$/);
  for (const stale of [
    { baseRevision: created.serverRevision }, { expectedHierarchyRevision: pose.serverRevision },
    { parentObjectId: parentId }, { siblingIndex: 3 }, { siblingIndex: 0 },
  ]) assertRefused(await a.request({ ...reviewedRoot, ...stale }), /^hierarchy_recovery_conflict$/);
  assert.equal((await f.snapshot(a, initial)).serverRevision, pose.serverRevision);

  const rooted = await a.request(reviewedRoot);
  assert.equal(rooted.type, "hierarchy_applied", JSON.stringify(rooted));
  assert.equal(rooted.serverRevision, pose.serverRevision + 1);
  assert.deepEqual(rooted.changedObjects.map(row => [row.objectId, row.siblingIndex, row.hierarchyRevision]), [
    [parentId, 0, rooted.serverRevision], [thirdId, 1, rooted.serverRevision], [targetId, 2, rooted.serverRevision],
  ]);
  const copyPose = row => ({ localPosition: row.localPosition, localRotation: row.localRotation, localScale: row.localScale });
  assert.deepEqual(copyPose(rooted.changedObjects.at(-1)), transform);
  const witnessed = await b.next(row => row.type === "hierarchy_applied" && row.operationId === reviewedRoot.operationId);
  assert.deepEqual(witnessed.changedObjects, rooted.changedObjects);

  const nestedChild = await a.request(hierarchy(a, rooted, "reparent_object", {
    objectId: targetId, parentObjectId: parentId, siblingIndex: 0, ...transform,
  }));
  assert.equal(nestedChild.type, "hierarchy_applied", JSON.stringify(nestedChild));
  const nestedSibling = await a.request(hierarchy(a, nestedChild, "reparent_object", {
    objectId: thirdId, parentObjectId: parentId, siblingIndex: 1, ...transform,
  }));
  assert.equal(nestedSibling.type, "hierarchy_applied", JSON.stringify(nestedSibling));
  const reviewedNested = hierarchy(a, nestedSibling, "reorder_sibling", {
    objectId: targetId, parentObjectId: parentId, siblingIndex: 1,
    expectedHierarchyRevision: nestedChild.serverRevision,
  });
  assertRefused(await a.request({ ...reviewedNested, parentObjectId: "" }), /^hierarchy_recovery_conflict$/);
  await f.lock(b, parentId);
  assertRefused(await a.request(reviewedNested), /^parent_locked_by_other_user$/);
  await f.release(b, parentId);
  const reordered = await a.request(reviewedNested);
  assert.equal(reordered.type, "hierarchy_applied", JSON.stringify(reordered));
  assert.deepEqual(reordered.changedObjects.map(row => [row.objectId, row.parentObjectId, row.siblingIndex]), [
    [thirdId, parentId, 0], [targetId, parentId, 1],
  ]);
  assert.deepEqual(copyPose(reordered.changedObjects.at(-1)), transform);

  const replay = await a.request({ ...reviewedRoot, requestId: `retry-root-order-${++sequence}` });
  assert.equal(replay.type, "hierarchy_applied", JSON.stringify(replay));
  assert.equal(replay.replayed, true);
  assert.equal(replay.serverRevision, rooted.serverRevision);
  assertRefused(await a.request({
    ...reviewedRoot, parentObjectId: parentId, requestId: `different-retry-root-order-${++sequence}`,
  }), /^operation_id_conflict$/);
  await f.snapshot(b, initial);
  assert.equal(b.frames.filter(row => row.type === "hierarchy_applied" && row.operationId === reviewedRoot.operationId).length, 1);

  await f.restart();
  const recovered = await f.connect(a.userId, {
    siblingRecovery: true, property: false, capability: false, primitive: false,
  });
  const restoredHierarchy = await recovered.next(row => row.type === "hierarchy_snapshot");
  assert.equal(restoredHierarchy.serverRevision, reordered.serverRevision);
  assert.deepEqual(restoredHierarchy.objects.filter(row => row.parentObjectId === parentId).map(row => row.objectId), [thirdId, targetId]);
  const restoredTransforms = await recovered.next(row => row.type === "transform_snapshot");
  assert.deepEqual(restoredTransforms.locks, []);
  const retainedPose = restoredTransforms.transforms.find(row => row.objectId === targetId);
  assert.equal(retainedPose.serverRevision, nestedChild.serverRevision, "Sibling reorder must not advance retained Transform revision.");
  assert.deepEqual(copyPose(retainedPose), transform);
  assertRefused(await recovered.request({
    ...reviewedNested, requestId: `old-epoch-order-${++sequence}`,
  }), /^authority_epoch_mismatch$/);
  const handshake = recovered.frames.filter(row => row.requestId === recovered.ack.requestId &&
    ["hello_ack", "project_registry_snapshot", "hierarchy_snapshot", "transform_snapshot"].includes(row.type)).map(row => row.type);
  assert.deepEqual(handshake, ["hello_ack", "project_registry_snapshot", "hierarchy_snapshot", "transform_snapshot"]);
});

test("M4 actual Coordinator SIGKILL retains a peer-confirmed Collider commit before origin recovery", async t => {
  const f = await fixture(t, { empty: true, durable: true, subprocess: true });
  const a = await f.connect("editor-origin");
  await f.bootstrap(a);
  const initial = await f.join(a);
  const b = await f.connect("editor-observer");
  await f.join(b);
  const cube = await create(f, a, initial);
  await topologyAfter(b, cube.applied);
  await f.lock(a, cube.message.objectId);
  const edit = f.set(cube.topology, cube.collider.componentId, "m_Size", { x: 2, y: 4, z: 8 });
  const observed = b.next(value => value.type === "component_property_applied" && value.operationId === edit.operationId);
  // The origin does not consume the ACK. A second peer's broadcast proves the
  // real Server completed its before-publication transaction before SIGKILL.
  a.send(edit);
  const committed = await observed;
  assert.equal(committed.serverRevision, 2);
  const firstPid = f.server.pid;
  await f.crash();
  await f.restart();
  assert.notEqual(f.server.pid, firstPid);
  const recovered = await f.connect("editor-origin");
  assert.equal(recovered.ack.durableSessionId, a.ack.durableSessionId);
  assert.notEqual(recovered.ack.authorityEpoch, a.ack.authorityEpoch);
  const hierarchySnapshot = await recovered.next(value => value.type === "hierarchy_snapshot");
  assert.equal(hierarchySnapshot.serverRevision, committed.serverRevision);
  assert.equal(hierarchySnapshot.objects.find(row => row.objectId === cube.message.objectId)?.primitiveTemplate, "cube-v1");
  const transforms = await recovered.next(value => value.type === "transform_snapshot");
  assert.deepEqual(transforms.locks, []);
  const snapshot = await f.join(recovered, committed.serverRevision, { components: [], properties: [] });
  assertSnapshot(snapshot, { count: 1 });
  assert.equal(snapshot.components[0].componentId, cube.collider.componentId);
  assert.deepEqual(snapshot.properties.find(row => row.componentId === cube.collider.componentId && row.propertyPath === "m_Size")?.value, edit.value);
  assertRejected(await recovered.request({ ...edit, requestId: `crash-stale-${++sequence}` }), /epoch/);
  const after = await f.snapshot(recovered, snapshot);
  assert.equal(after.serverRevision, committed.serverRevision);
  assert.equal(after.snapshotHash, snapshot.snapshotHash);
});

test("M4->M5 internal offline freeze rejects occupied signed Editors and prevents newly connected Editors until released",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const editor=await f.connect("quiescence-editor");
  await f.bootstrap(editor);
  const before=await f.join(editor,0);
  const created=await create(f,editor,before);
  const priorRevision=created.topology.serverRevision;
  const priorCollider=created.collider.componentId;
  assert.deepEqual(f.server.tryBeginOfflineProjectFreeze(projectId),
    {error:"project_transition_not_quiescent"},
    "A still-connected Editor never counts as quiesced without its explicit ACK.");
  await editor.close();
  // Client-close delivery precedes the server's own cleanup callback on
  // some loopback schedules. No operator may claim quiescence until the
  // authoritative server actually observes the departed member.
  for(let attempts=0; attempts<100 &&
      (f.server.presenceMemberCount!==0 || f.server.connectionCount!==0);attempts++)
    await new Promise(resolve=>setTimeout(resolve,10));
  assert.equal(f.server.presenceMemberCount,0);
  assert.equal(f.server.connectionCount,0);
  const unrelated=await openClient(`ws://127.0.0.1:${f.address.port}${f.address.wsPath}`);
  t.after(()=>unrelated.close());
  const unrelatedAck=await unrelated.request(envelope("hello",{
    projectId:"second-independent-project",sessionId:"unrelated-session",userId:"observer-2",
    userName:"unrelated-observer",userColor:"#AABBCC",
    supportsPresence:true,supportsTransformSync:false,supportsHierarchySync:false,
    supportsProjectTransfer:false,supportsComponentPropertySync:false,
    supportsComponentStructureSync:false,supportsPrimitiveTemplateSync:false,
  }));
  assert.equal(unrelatedAck.type,"hello_ack",JSON.stringify(unrelatedAck));
  assert.equal(f.server.connectionCount,1);
  const frozen=f.server.tryBeginOfflineProjectFreeze(projectId);
  assert.ok(frozen.ticket,JSON.stringify(frozen));
  const duplicate=f.server.tryBeginOfflineProjectFreeze(projectId);
  assert.deepEqual(duplicate,{error:"project_transition_already_frozen"});
  assert.equal((await unrelated.request(envelope("ping",{clientTimestampUnixMs:Date.now()}))).type,"pong",
    "Pausing one signed Project must not stop other Projects' heartbeats.");
  const refused=await f.connect("late-unity-editor",{expected:"error"});
  assert.equal(refused.ack.code,"project_transition_paused");
  assert.equal(f.server.presenceMemberCount,1,
    "Only the unrelated Project's previously accepted Presence member may remain.");
  assert.equal(f.server.projectPeerCount,0);
  // A replayable signed next Baseline is not sufficient. Only its current
  // Publisher's key can satisfy a fresh transition-bound challenge.
  const futureManifest=(await buildManifest({
    projectRoot:f.publication.projectRoot,projectUuid,baselineRevision:2,
    chunkSize:65536,store:f.publication.store})).manifest;
  const candidate=createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:futureManifest.manifestHash,unityVersion:"6000.3.21f1",
    ownerIdentity:f.publication.owner});
  const challenge=f.server.issueOfflinePublisherChallenge(frozen.ticket,candidate);
  assert.ok(challenge.challengeId && challenge.payload);
  const receipt=f.server.verifyOfflinePublisherChallenge(frozen.ticket,
    challenge.challengeId,signText(f.publication.owner,challenge.payload));
  assert.equal(receipt.verified,true,JSON.stringify(receipt));
  assert.equal(f.server.isOfflinePublisherReceiptCurrent(frozen.ticket,receipt,candidate.descriptorHash),true);
  assert.equal(f.server.isOfflinePublisherReceiptCurrent(frozen.ticket,{...receipt},candidate.descriptorHash),false);
  assert.equal(f.server.isOfflinePublisherReceiptCurrent(frozen.ticket,receipt,f.publication.descriptor.descriptorHash),false);
  assert.equal(f.server.releaseOfflineProjectFreeze({...frozen.ticket}),false);
  assert.equal(f.server.releaseOfflineProjectFreeze(frozen.ticket),true);
  assert.equal(f.server.isOfflinePublisherReceiptCurrent(frozen.ticket,receipt,candidate.descriptorHash),false,
    "Releasing the internal freeze retires the one-use Publisher authority receipt.");
  assert.equal(f.server.releaseOfflineProjectFreeze(frozen.ticket),false);
  const active=await f.connect("late-unity-editor");
  assert.equal(active.ack.type,"hello_ack");
  // The freeze changed no saved M4 revision, signed source, or process epoch.
  const registry=await active.next(value=>value.type==="project_registry_snapshot");
  assert.equal(registry.type,"project_registry_snapshot");
  assert.equal(f.server.projectRegistryCount,1);
  assert.equal(active.ack.durableSessionId,editor.ack.durableSessionId,
    "Releasing the freeze cannot re-seed or re-identify the retained Session lineage.");
  const restored=await f.join(active,priorRevision,{components:[],properties:[]});
  assert.equal(restored.type,"component_snapshot",JSON.stringify(restored));
  assert.equal(restored.serverRevision,priorRevision);
  assert.ok(restored.components.some(row=>row.componentId===priorCollider),
    "A previously accepted native Cube and Collider must survive the complete freeze cycle.");
  await f.lock(active,created.message.objectId);
  const edited=await active.request(f.set(restored,priorCollider,"m_Center",{x:11,y:12,z:13}));
  assert.equal(edited.type,"component_property_applied",JSON.stringify(edited));
  assert.equal(edited.serverRevision,priorRevision+1,
    "After unfreezing, a new valid native edit must advance from the preserved revision.");
});


test("M4->M5 real two-Editor pause ACKs do not grant a commit, block native edits and allow safe cancel/reconnect",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("pause-editor-a",{editPause:true});
  await f.bootstrap(a);
  const b=await f.connect("pause-editor-b",{editPause:true});
  await f.join(a,0);
  await f.join(b,0);
  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(opened.pauseId,JSON.stringify(opened));
  assert.equal(opened.expectedCount,2);
  assert.equal(opened.commitPermitted,false);
  const r1=await a.next(message=>message.type==="project_edit_pause_request");
  const r2=await b.next(message=>message.type==="project_edit_pause_request");
  assert.equal(r1.pauseId,r2.pauseId);
  assert.equal(r1.descriptorHash,f.publication.descriptor.descriptorHash);
  assert.equal(r1.serverRevision,r2.serverRevision);
  const late=await f.connect("pause-late-editor",{editPause:true,expected:"error"});
  assert.equal(late.ack.code,"project_transition_paused");
  assert.equal(f.server.inspectOnlineProjectPause(projectId,opened.pauseId).expectedCount,2);
  const blocked=await a.request(envelope("hierarchy_seed",{
    userId:a.userId,sceneId,baseRevision:r1.serverRevision,
    authorityEpoch:a.ack.authorityEpoch,objects:[],
  }));
  assertRefused(blocked,/project_transition_paused/);
  const ack=(request,client,changes={})=>envelope("project_edit_pause_ack",{
    pauseId:request.pauseId,status:"ready",serverRevision:request.serverRevision,
    authorityEpoch:request.authorityEpoch,durableSessionId:request.durableSessionId,
    ...changes,
  });
  const first=await a.request(ack(r1,a));
  assert.equal(first.type,"project_edit_pause_acknowledged",JSON.stringify(first));
  assert.equal(first.allEditorsReportedReady,false);
  assert.equal(first.commitPermitted,false);
  assert.deepEqual(f.server.inspectOnlineProjectPause(projectId,opened.pauseId),{
    ready:false,confirmedCount:1,expectedCount:2,commitPermitted:false});
  const second=await b.request(ack(r2,b));
  assert.equal(second.type,"project_edit_pause_acknowledged");
  assert.equal(second.allEditorsReportedReady,true);
  assert.equal(second.commitPermitted,false);
  assert.deepEqual(f.server.inspectOnlineProjectPause(projectId,opened.pauseId),{
    ready:true,confirmedCount:2,expectedCount:2,commitPermitted:false});
  assert.equal(f.server.tryBeginOfflineProjectFreeze(projectId).error,"project_transition_already_frozen");
  assert.equal(f.server.cancelOnlineProjectPause(projectId,opened.pauseId),true);
  assert.equal(f.server.cancelOnlineProjectPause(projectId,opened.pauseId),false);
  assert.equal((await a.next(message=>message.type==="project_edit_pause_cancelled")).pauseId,opened.pauseId);
  assert.equal((await b.next(message=>message.type==="project_edit_pause_cancelled")).pauseId,opened.pauseId);
  const current=await f.join(a,0);
  const cube=await create(f,a,current);
  assert.equal(cube.topology.serverRevision,1);
});

test("M4->M5 real Editor busy ACK and disconnect abort a pending online pause rather than treating partial acknowledgements as safe",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("pause-busy-a",{editPause:true});
  await f.bootstrap(a);
  const b=await f.connect("pause-busy-b",{editPause:true});
  const first=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(first.pauseId,JSON.stringify(first));
  const r1=await a.next(value=>value.type==="project_edit_pause_request");
  const r2=await b.next(value=>value.type==="project_edit_pause_request");
  const busy=await b.request(envelope("project_edit_pause_ack",{
    pauseId:r2.pauseId,status:"busy",serverRevision:r2.serverRevision,
    authorityEpoch:r2.authorityEpoch,durableSessionId:r2.durableSessionId,
  }));
  assert.equal(busy.type,"error",JSON.stringify(busy));
  assert.equal(busy.code,"project_transition_editor_busy");
  assert.equal(f.server.inspectOnlineProjectPause(projectId,first.pauseId),null);
  assert.equal((await a.next(value=>value.type==="project_edit_pause_cancelled")).pauseId,first.pauseId);
  assert.equal((await b.next(value=>value.type==="project_edit_pause_cancelled")).pauseId,first.pauseId);
  const second=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(second.pauseId,JSON.stringify(second));
  const nextA=await a.next(value=>value.type==="project_edit_pause_request" && value.pauseId===second.pauseId);
  await b.next(value=>value.type==="project_edit_pause_request" && value.pauseId===second.pauseId);
  await b.close();
  for(let i=0;i<50 && f.server.inspectOnlineProjectPause(projectId,second.pauseId);i++)
    await new Promise(resolve=>setTimeout(resolve,10));
  assert.equal(f.server.inspectOnlineProjectPause(projectId,second.pauseId),null);
  assert.equal((await a.next(value=>value.type==="project_edit_pause_cancelled" &&
    value.pauseId===second.pauseId)).pauseId,second.pauseId);
  const stale=await a.request(envelope("project_edit_pause_ack",{
    pauseId:nextA.pauseId,status:"ready",serverRevision:nextA.serverRevision,
    authorityEpoch:nextA.authorityEpoch,durableSessionId:nextA.durableSessionId,
  }));
  assert.equal(stale.code,"project_transition_pause_stale");
});


test("M4->M5 refuses initiating an online pause if any connected Editor did not explicitly negotiate the pause contract",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const legacy=await f.connect("legacy-unpaused-editor");
  await f.bootstrap(legacy);
  const modern=await f.connect("modern-editor",{editPause:true});
  const attempt=f.server.tryBeginOnlineProjectPause(projectId);
  assert.equal(attempt.error,"project_transition_editor_capability_required");
  assert.equal(f.server.presenceMemberCount,2);
  assert.equal(f.server.inspectOnlineProjectPause(projectId,"nonexistent"),null);
  const echo=await modern.request(envelope("project_edit_pause_ack",{
    pauseId:"no-request",status:"ready",serverRevision:0,
    authorityEpoch:modern.ack.authorityEpoch,durableSessionId:modern.ack.durableSessionId,
  }));
  assert.equal(echo.code,"project_transition_pause_stale");
  const unsigned=await legacy.request(envelope("project_edit_pause_ack",{
    pauseId:"no-request",status:"ready",serverRevision:0,
    authorityEpoch:legacy.ack.authorityEpoch,durableSessionId:legacy.ack.durableSessionId,
  }));
  assert.equal(unsigned.code,"project_transition_pause_invalid_ack");
  assert.equal(f.server.projectRegistryCount,1);
});


test("M4->M5 online pause binds Editor ACK to its OWN independent durable Session, not another Editor's receipt",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("online-session-a",{editPause:true,sessionId:"session-a"});
  assert.equal(await f.bootstrap(a),0);
  const b=await f.connect("online-session-b",{editPause:true,sessionId:"session-b"});
  assert.equal(await f.bootstrap(b),0);
  assert.notEqual(a.ack.durableSessionId,b.ack.durableSessionId);
  assert.notEqual(a.ack.authorityEpoch,b.ack.authorityEpoch);
  const paused=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(paused.pauseId,JSON.stringify(paused));
  assert.equal(paused.expectedCount,2);
  const r1=await a.next(value=>value.type==="project_edit_pause_request");
  const r2=await b.next(value=>value.type==="project_edit_pause_request");
  assert.notEqual(r1.durableSessionId,r2.durableSessionId);
  assert.notEqual(r1.authorityEpoch,r2.authorityEpoch);
  const spoofed=await a.request(envelope("project_edit_pause_ack",{
    pauseId:r1.pauseId,status:"ready",serverRevision:r1.serverRevision,
    // This is a valid credential for B's current Session but not the
    // authenticated A connection's actual Session generation.
    authorityEpoch:r2.authorityEpoch,durableSessionId:r2.durableSessionId,
  }));
  assert.equal(spoofed.type,"error",JSON.stringify(spoofed));
  assert.equal(spoofed.code,"project_transition_editor_stale");
  assert.equal(f.server.inspectOnlineProjectPause(projectId,paused.pauseId),null);
  assert.equal((await a.next(value=>value.type==="project_edit_pause_cancelled")).pauseId,paused.pauseId);
  assert.equal((await b.next(value=>value.type==="project_edit_pause_cancelled")).pauseId,paused.pauseId);
  assert.equal(f.server.projectRegistryCount,1);
});

test("M4->M5 paused source gate requires ALL real Editor ACKs, verifies saved asset and GUID chunks, never commits",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("source-a",{editPause:true});
  await f.bootstrap(a);
  const b=await f.connect("source-b",{editPause:true});
  const sourceRoot=f.publication.projectRoot;
  const metadata=path.join(path.dirname(f.databasePath),"managed",projectUuid,"metadata");
  async function stage(relative,bytes) {
    await mkdir(path.dirname(path.join(sourceRoot,relative)),{recursive:true});
    await writeFile(path.join(sourceRoot,relative),bytes);
    const {manifest}=await buildManifest({projectRoot:sourceRoot,projectUuid,
      baselineRevision:2,chunkSize:65536,store:f.store});
    const descriptor=createDescriptor({projectId,projectUuid,baselineRevision:2,
      manifestHash:manifest.manifestHash,unityVersion:"6000.3.21f1",
      ownerIdentity:f.publication.owner});
    await writeFile(path.join(metadata,"manifests",manifest.manifestHash+".json"),JSON.stringify(manifest));
    await writeFile(path.join(metadata,"descriptors",descriptor.descriptorHash+".json"),JSON.stringify(descriptor));
    return descriptor;
  }
  let candidate=await stage("Assets/Imported/Character.fbx","binary-fbx-body");
  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(opened.pauseId,JSON.stringify(opened));
  const reqA=await a.next(value=>value.type==="project_edit_pause_request");
  const reqB=await b.next(value=>value.type==="project_edit_pause_request");
  const ack=request=>envelope("project_edit_pause_ack",{
    pauseId:request.pauseId,status:"ready",serverRevision:request.serverRevision,
    authorityEpoch:request.authorityEpoch,durableSessionId:request.durableSessionId});
  assert.equal((await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate)).error,
    "project_transition_all_editors_required");
  const one=await a.request(ack(reqA));
  assert.equal(one.allEditorsReportedReady,false);
  assert.equal((await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate)).error,
    "project_transition_all_editors_required");
  const two=await b.request(ack(reqB));
  assert.equal(two.allEditorsReportedReady,true);
  const invalid=await f.server.inspectPausedProjectSources(projectId,opened.pauseId,
    {...candidate,descriptorHash:"f".repeat(64)});
  assert.equal(invalid.error,"project_transition_candidate_invalid");
  const missing=await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate);
  assert.equal(missing.status,"source_reconciliation_required",JSON.stringify(missing));
  assert.equal(missing.oldSignedContentStatus,"verified");
  assert.equal(missing.candidateSignedContentStatus,"verified");
  assert.equal(missing.metadataAuditStatus,"verified");
  assert.ok(missing.blockerCount>0,"An imported FBX without its .meta is not source-safe.");
  assert.equal(missing.commitPermitted,false);

  candidate=await stage("Assets/Imported/Character.fbx.meta",
    "fileFormatVersion: 2\nguid: 98765432109876543210987654321098\n");
  const clean=await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate);
  assert.equal(clean.status,"verified_source_only",JSON.stringify(clean));
  assert.equal(clean.blockerCount,0);
  assert.equal(clean.candidateSignedContentStatus,"verified");
  assert.equal(clean.metadataAuditStatus,"verified");
  assert.ok(clean.candidateVerifiedFiles>=3);
  assert.ok(clean.candidateVerifiedChunks>=3);
  assert.equal(clean.commitPermitted,false);
  assert.equal(f.server.cancelOnlineProjectPause(projectId,opened.pauseId),true);
  assert.equal((await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate)).error,
    "project_transition_all_editors_required");
  assert.equal((await a.next(v=>v.type==="project_edit_pause_cancelled")).pauseId,opened.pauseId);
  assert.equal((await b.next(v=>v.type==="project_edit_pause_cancelled")).pauseId,opened.pauseId);
  assert.equal(f.server.projectRegistryCount,1);
});

test("M4->M5 paused audit rejects corrupt signed staged asset bytes and an expired/cancelled Editor pause",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("audit-corruption",{editPause:true});
  await f.bootstrap(a);
  const root=f.publication.projectRoot;
  const metadata=path.join(path.dirname(f.databasePath),"managed",projectUuid,"metadata");
  await mkdir(path.join(root,"Assets","Imported"),{recursive:true});
  const bytes=Buffer.from("trusted-body-to-corrupt-after-hash");
  await writeFile(path.join(root,"Assets/Imported/Character.fbx"),bytes);
  await writeFile(path.join(root,"Assets/Imported/Character.fbx.meta"),
    "fileFormatVersion: 2\nguid: 98765432109876543210987654321098\n");
  const {manifest}=await buildManifest({projectRoot:root,projectUuid,
    baselineRevision:2,chunkSize:65536,store:f.store});
  const descriptor=createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:manifest.manifestHash,unityVersion:"6000.3.21f1",
    ownerIdentity:f.publication.owner});
  await writeFile(path.join(metadata,"manifests",manifest.manifestHash+".json"),JSON.stringify(manifest));
  await writeFile(path.join(metadata,"descriptors",descriptor.descriptorHash+".json"),JSON.stringify(descriptor));
  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(opened.pauseId,JSON.stringify(opened));
  const request=await a.next(value=>value.type==="project_edit_pause_request");
  const ack=await a.request(envelope("project_edit_pause_ack",{
    pauseId:request.pauseId,status:"ready",serverRevision:request.serverRevision,
    authorityEpoch:request.authorityEpoch,durableSessionId:request.durableSessionId}));
  assert.equal(ack.allEditorsReportedReady,true);
  const good=await f.server.inspectPausedProjectSources(projectId,opened.pauseId,descriptor);
  assert.equal(good.status,"verified_source_only",JSON.stringify(good));
  await writeFile(f.store.pathForHash(sha(bytes)),"corrupted-chunk-content");
  const damaged=await f.server.inspectPausedProjectSources(projectId,opened.pauseId,descriptor);
  assert.equal(damaged.error,"project_transition_source_unavailable",JSON.stringify(damaged));
  assert.equal(damaged.commitPermitted,false);
  assert.equal(f.server.cancelOnlineProjectPause(projectId,opened.pauseId),true);
  assert.equal((await f.server.inspectPausedProjectSources(projectId,opened.pauseId,descriptor)).error,
    "project_transition_all_editors_required");
});

test("M4->M5 cancelling the exact online pause while source scan is in flight invalidates its final report",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("cancel-during-source-audit",{editPause:true});
  await f.bootstrap(a);
  const sourceRoot=f.publication.projectRoot;
  const metadata=path.join(path.dirname(f.databasePath),"managed",projectUuid,"metadata");
  await mkdir(path.join(sourceRoot,"Assets/Imported"),{recursive:true});
  await writeFile(path.join(sourceRoot,"Assets/Imported/Safe.prefab"),"%YAML 1.1\n--- !u!1 &1\nGameObject:\n");
  await writeFile(path.join(sourceRoot,"Assets/Imported/Safe.prefab.meta"),
    "fileFormatVersion: 2\nguid: 98765432109876543210987654321098\n");
  const {manifest}=await buildManifest({projectRoot:sourceRoot,projectUuid,
    baselineRevision:2,chunkSize:65536,store:f.store});
  const candidate=createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:manifest.manifestHash,unityVersion:"6000.3.21f1",
    ownerIdentity:f.publication.owner});
  await writeFile(path.join(metadata,"manifests",manifest.manifestHash+".json"),JSON.stringify(manifest));
  await writeFile(path.join(metadata,"descriptors",candidate.descriptorHash+".json"),JSON.stringify(candidate));
  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(opened.pauseId);
  const request=await a.next(value=>value.type==="project_edit_pause_request");
  const ack=await a.request(envelope("project_edit_pause_ack",{
    pauseId:request.pauseId,status:"ready",serverRevision:request.serverRevision,
    authorityEpoch:request.authorityEpoch,durableSessionId:request.durableSessionId}));
  assert.equal(ack.allEditorsReportedReady,true);
  const pending=f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate);
  assert.equal(f.server.cancelOnlineProjectPause(projectId,opened.pauseId),true);
  const result=await pending;
  assert.equal(result.error,"project_transition_source_stale",JSON.stringify(result));
  assert.equal(result.commitPermitted,false);
  assert.equal((await a.next(v=>v.type==="project_edit_pause_cancelled")).pauseId,opened.pauseId);
});

async function stageOnlineTransitionCandidate(f) {
  const root=f.publication.projectRoot;
  const metadata=path.join(path.dirname(f.databasePath),"managed",projectUuid,"metadata");
  await mkdir(path.join(root,"Assets/Imported"),{recursive:true});
  await writeFile(path.join(root,"Assets/Imported/NewMesh.fbx"),"new imported mesh content");
  await writeFile(path.join(root,"Assets/Imported/NewMesh.fbx.meta"),
    "fileFormatVersion: 2\nguid: 4580688490814676b5435b822e1bd4f0\n");
  const {manifest}=await buildManifest({projectRoot:root,projectUuid,
    baselineRevision:2,chunkSize:65536,store:f.store});
  const candidate=createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:manifest.manifestHash,unityVersion:"6000.3.21f1",
    ownerIdentity:f.publication.owner});
  await writeFile(path.join(metadata,"manifests",manifest.manifestHash+".json"),JSON.stringify(manifest));
  await writeFile(path.join(metadata,"descriptors",candidate.descriptorHash+".json"),JSON.stringify(candidate));
  return candidate;
}

async function prepareOnlineHostReview(t) {
  const f=await fixture(t,{empty:true,durable:true});
  const editor=await f.connect("host-boundary-editor",{editPause:true});
  await f.bootstrap(editor);
  const candidate=await stageOnlineTransitionCandidate(f);
  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(opened.pauseId,JSON.stringify(opened));
  const pause=await editor.next(frame=>frame.type==="project_edit_pause_request");
  const ack=await editor.request(envelope("project_edit_pause_ack",{
    pauseId:pause.pauseId,status:"ready",serverRevision:pause.serverRevision,
    authorityEpoch:pause.authorityEpoch,durableSessionId:pause.durableSessionId}));
  assert.equal(ack.allEditorsReportedReady,true);
  const metadata=path.join(path.dirname(f.databasePath),"managed",projectUuid,"metadata");
  const audit=()=>f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate);
  const issue=()=>f.server.issueOnlinePublisherChallenge(projectId,opened.pauseId,candidate);
  const verify=challenge=>f.server.verifyOnlinePublisherChallenge(projectId,opened.pauseId,candidate,
    challenge.challengeId,signText(f.publication.owner,challenge.payload));
  return {f,metadata,audit,issue,verify};
}

test("M4->M5 Host recovery marker blocks an initial online source audit",async t=>{
  const review=await prepareOnlineHostReview(t);
  const fence=path.join(review.metadata,HOST_RECOVERY_FENCE_NAME);
  const bytes="{interrupted";
  await writeFile(fence,bytes,{flag:"wx"});
  const blocked=await review.audit();
  assert.equal(blocked.error,"host_transition_recovery_required",JSON.stringify(blocked));
  assert.equal(blocked.commitPermitted,false);
  assert.equal(review.issue().error,"project_transition_source_attestation_required");
  assert.equal(await readFile(fence,"utf8"),bytes);
});

test("M4->M5 Host recovery starting during the Publisher audit revokes that proof",async t=>{
  const review=await prepareOnlineHostReview(t);
  assert.equal((await review.audit()).status,"verified_source_only");
  const challenge=review.issue();
  assert.ok(challenge.challengeId);
  const gate=holdSignedSceneRead(t,review.f);
  const fence=path.join(review.metadata,HOST_RECOVERY_FENCE_NAME);
  const bytes="{interrupted during audit";
  const pending=review.verify(challenge);
  try {
    await gate.wait();
    // The Host can acquire its real publication lock during the long chunk scan.
    await withPublishedPointerLock(review.metadata,()=>writeFile(fence,bytes,{flag:"wx"}));
  } finally {gate.release();}
  const blocked=await pending;
  assert.equal(blocked.error,"host_transition_recovery_required",JSON.stringify(blocked));
  assert.equal(blocked.commitPermitted,false);
  assert.equal(review.issue().error,"project_transition_source_attestation_required");
  assert.equal(await readFile(fence,"utf8"),bytes);
});

test("M4->M5 Publisher recheck and SQLite comparison use the same Host publication lock",async t=>{
  const review=await prepareOnlineHostReview(t);
  const lockPath=path.join(review.metadata,"published.lock");
  const pointerPath=path.join(review.metadata,"published.json");
  const pointer=await readFile(pointerPath);
  assert.equal((await review.audit()).status,"verified_source_only");
  const challenge=review.issue();
  assert.ok(challenge.challengeId);
  await withPublishedPointerLock(review.metadata,async ()=>{
    const owner=await readFile(lockPath);
    const blocked=await review.verify(challenge);
    assert.equal(blocked.error,"published_pointer_busy",JSON.stringify(blocked));
    assert.equal(blocked.commitPermitted,false);
    assert.deepEqual(await readFile(lockPath),owner);
  });
  assert.equal(review.issue().error,"project_transition_source_attestation_required");
  assert.equal((await review.audit()).status,"verified_source_only");
  const inspect=DurableSessionRuntime.prototype.inspectTransitionCheckpoints;
  const guarded=t.mock.method(DurableSessionRuntime.prototype,"inspectTransitionCheckpoints",function (...args) {
    assert.equal(existsSync(lockPath),true,"The Host lock must still protect the SQLite comparison.");
    return inspect.apply(this,args);
  });
  const renewed=review.issue();
  assert.ok(renewed.challengeId && renewed.challengeId!==challenge.challengeId);
  const prepared=await review.verify(renewed);
  assert.equal(prepared.verified,true,JSON.stringify(prepared));
  assert.equal(prepared.commitPermitted,false);
  assert.equal(guarded.mock.callCount(),1);
  assert.equal(existsSync(lockPath),false);
  assert.deepEqual(await readFile(pointerPath),pointer);
});

test("M4->M5 online Publisher proof verifies every retained checkpoint after restart without committing",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const sessionA={sessionId:"online-sign-session-a",editPause:true};
  const sessionB={sessionId:"online-sign-session-b",editPause:true};
  const beforeA=await f.connect("online-sign-a",sessionA);
  await f.bootstrap(beforeA);
  assertSnapshot(await f.join(beforeA),{count:0});
  await f.lock(beforeA);
  const savedEdit=await beforeA.request(envelope("transform_update",{
    userId:beforeA.userId,sceneId,objectId:gid(10),operationId:"online-sign-saved-transform",
    baseRevision:0,authorityEpoch:beforeA.ack.authorityEpoch,
    localPosition:{x:2,y:0,z:0},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1},
  }));
  assert.equal(savedEdit.type,"transform_applied",JSON.stringify(savedEdit));
  const beforeB=await f.connect("online-sign-b",sessionB);
  await f.bootstrap(beforeB);
  const offline=await f.connect("retained-offline",{sessionId:"retained-offline-session"});
  await f.bootstrap(offline);
  await f.restart();
  const a=await f.connect("online-sign-a",sessionA);
  const b=await f.connect("online-sign-b",sessionB);
  assert.notEqual(a.ack.authorityEpoch,beforeA.ack.authorityEpoch);
  assert.notEqual(b.ack.authorityEpoch,beforeB.ack.authorityEpoch);
  const candidate=await stageOnlineTransitionCandidate(f);

  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(opened.pauseId,JSON.stringify(opened));
  const r1=await a.next(v=>v.type==="project_edit_pause_request");
  const r2=await b.next(v=>v.type==="project_edit_pause_request");
  assert.equal(r1.serverRevision,savedEdit.serverRevision);
  assert.equal(r2.serverRevision,0);
  const noSource=()=>f.server.issueOnlinePublisherChallenge(projectId,opened.pauseId,candidate);
  assert.equal(noSource().error,"project_transition_source_attestation_required");
  const ack=r=>envelope("project_edit_pause_ack",{
    pauseId:r.pauseId,status:"ready",serverRevision:r.serverRevision,
    authorityEpoch:r.authorityEpoch,durableSessionId:r.durableSessionId});
  assert.equal((await a.request(ack(r1))).allEditorsReportedReady,false);
  assert.equal(noSource().error,"project_transition_source_attestation_required");
  assert.equal((await b.request(ack(r2))).allEditorsReportedReady,true);
  assert.equal(noSource().error,"project_transition_source_attestation_required",
    "ACKs alone can never issue a Publisher challenge before file verification.");
  const sources=await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate);
  assert.equal(sources.status,"verified_source_only",JSON.stringify(sources));
  const forged=f.server.issueOnlinePublisherChallenge(projectId,opened.pauseId,
    {...candidate,descriptorHash:"f".repeat(64)});
  assert.equal(forged.error,"project_transition_candidate_mismatch");
  const issued=noSource();
  assert.ok(issued.challengeId && issued.payload,JSON.stringify(issued));
  assert.equal(issued.commitPermitted,false);
  assert.equal(issued.payload.includes(candidate.descriptorHash),true);
  assert.equal(issued.payload.includes(f.publication.descriptor.descriptorHash),true);
  assert.equal(noSource().error,"project_transition_challenge_pending");
  const wrong=await f.server.verifyOnlinePublisherChallenge(projectId,opened.pauseId,candidate,
    issued.challengeId,signText(generateIdentity("unauthorized outsider"),issued.payload));
  assert.equal(wrong.error,"project_transition_publisher_proof_invalid");
  assert.equal(wrong.commitPermitted,false);
  assert.equal((await f.server.verifyOnlinePublisherChallenge(projectId,opened.pauseId,candidate,
    issued.challengeId,signText(f.publication.owner,issued.payload))).error,
    "project_transition_challenge_missing",
    "A failed proof consumes the challenge even when the real Publisher signs later.");
  const fresh=noSource();
  assert.ok(fresh.challengeId && fresh.challengeId!==issued.challengeId);
  assert.notEqual(fresh.payload,issued.payload);
  assert.ok(fresh.expiresAtUnixMs<=opened.expiresAtUnixMs);
  const result=await f.server.verifyOnlinePublisherChallenge(projectId,opened.pauseId,candidate,
    fresh.challengeId,signText(f.publication.owner,fresh.payload));
  assert.equal(result.verified,true,JSON.stringify(result));
  assert.equal(result.sourceVerified,true);
  assert.deepEqual(result.checkpointPreflight,{status:"verified",sessionCount:3});
  assert.equal(result.commitPermitted,false);
  assert.ok(result.expiresAtUnixMs<=opened.expiresAtUnixMs);
  assert.equal((await f.server.verifyOnlinePublisherChallenge(projectId,opened.pauseId,candidate,
    fresh.challengeId,signText(f.publication.owner,fresh.payload))).error,
    "project_transition_challenge_missing","A signature and nonce must not be replayable.");
  assert.equal(f.server.cancelOnlineProjectPause(projectId,opened.pauseId),true);
  assert.equal(noSource().error,"project_transition_source_attestation_required");
  assert.equal((await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate)).commitPermitted,false);
  assert.equal(f.server.projectRegistryCount,1,
    "The verified online Publisher did not overwrite the current M4 Baseline.");
});

test("M4->M5 online Publisher preparation rejects changed SQLite bytes at the same Session revision",async t=>{
  let runtime;
  const approvedFor=DurableSessionRuntime.prototype.approvedFor;
  t.mock.method(DurableSessionRuntime.prototype,"approvedFor",function (...args) {
    runtime=this;
    return approvedFor.apply(this,args);
  });
  const f=await fixture(t,{empty:true,durable:true});
  const editor=await f.connect("checkpoint-editor",{editPause:true});
  await f.bootstrap(editor);
  const candidate=await stageOnlineTransitionCandidate(f);
  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  const pause=await editor.next(frame=>frame.type==="project_edit_pause_request");
  const ack=await editor.request(envelope("project_edit_pause_ack",{
    pauseId:pause.pauseId,status:"ready",serverRevision:pause.serverRevision,
    authorityEpoch:pause.authorityEpoch,durableSessionId:pause.durableSessionId}));
  assert.equal(ack.allEditorsReportedReady,true);
  const audited=await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate);
  assert.equal(audited.status,"verified_source_only");
  const challenge=f.server.issueOnlinePublisherChallenge(projectId,opened.pauseId,candidate);
  assert.ok(challenge.challengeId);

  // Change only the fixture's actual SQLite checkpoint. The retained runtime
  // cursor, signed baseline, epoch and revision all still match the pause.
  const [before]=runtime.store.loadAll();
  const changed=structuredClone(before.checkpoint);
  changed.realtime.hierarchy.objects[0].name="different saved value";
  const saved=runtime.store.commit({scope:before.scope,epoch:before.epoch,
    baseRevision:before.revision,revision:before.revision,checkpoint:changed});
  assert.notEqual(saved.checksum,before.checksum);

  const result=await f.server.verifyOnlinePublisherChallenge(projectId,opened.pauseId,candidate,
    challenge.challengeId,signText(f.publication.owner,challenge.payload));
  assert.equal(result.error,"project_transition_plan_checkpoint_conflict",JSON.stringify(result));
  assert.equal(result.commitPermitted,false);
  assert.equal(f.server.issueOnlinePublisherChallenge(projectId,opened.pauseId,candidate).error,
    "project_transition_source_attestation_required");
  assert.equal(runtime.store.load(before.scope).checksum,saved.checksum);
  assert.deepEqual(runtime.store.listProjectTransitionJournals(),[]);
});

test("M4->M5 cancelled online Publisher preparation revokes pending signature and stale audit results",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("online-uncertain",{editPause:true});
  await f.bootstrap(a);
  const candidate=await stageOnlineTransitionCandidate(f);
  const opened=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(opened.pauseId);
  const request=await a.next(v=>v.type==="project_edit_pause_request");
  const ack=await a.request(envelope("project_edit_pause_ack",{
    pauseId:request.pauseId,status:"ready",serverRevision:request.serverRevision,
    authorityEpoch:request.authorityEpoch,durableSessionId:request.durableSessionId}));
  assert.equal(ack.allEditorsReportedReady,true);
  assert.equal((await f.server.inspectPausedProjectSources(projectId,opened.pauseId,candidate)).status,"verified_source_only");
  const challenge=f.server.issueOnlinePublisherChallenge(projectId,opened.pauseId,candidate);
  assert.ok(challenge.challengeId);
  const raced=f.server.verifyOnlinePublisherChallenge(projectId,opened.pauseId,candidate,
    challenge.challengeId,signText(f.publication.owner,challenge.payload));
  assert.equal(f.server.cancelOnlineProjectPause(projectId,opened.pauseId),true);
  const rejected=await raced;
  assert.equal(rejected.error,"project_transition_source_or_publisher_stale",JSON.stringify(rejected));
  assert.equal(rejected.commitPermitted,false);
  assert.equal(f.server.issueOnlinePublisherChallenge(projectId,opened.pauseId,candidate).error,
    "project_transition_source_attestation_required");
  assert.equal((await a.next(v=>v.type==="project_edit_pause_cancelled")).pauseId,opened.pauseId);
});


test("M4 real Coordinator checkpoints can produce a complete read-only signed M5 plan after safe shutdown",async t=>{
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("live-planner-a",{sessionId:"live-session-a"});
  await f.bootstrap(a);
  const b=await f.connect("live-planner-b",{sessionId:"live-session-b"});
  await f.bootstrap(b);
  const root=f.publication.projectRoot;
  await mkdir(path.join(root,"Assets/Imported"),{recursive:true});
  await writeFile(path.join(root,"Assets/Imported/NewModel.fbx"),"new binary model");
  await writeFile(path.join(root,"Assets/Imported/NewModel.fbx.meta"),
    "fileFormatVersion: 2\nguid: 45b1688490814676b5435b822e1bd4f0\n");
  const {manifest}=await buildManifest({projectRoot:root,projectUuid,
    baselineRevision:2,chunkSize:65536,store:f.store});
  const candidate=createDescriptor({projectId,projectUuid,baselineRevision:2,
    manifestHash:manifest.manifestHash,unityVersion:"6000.3.21f1",
    ownerIdentity:f.publication.owner});
  // SQLite's live Coordinator owns the exclusive writer. A separate readonly
  // connection is only valid after the server has cleanly stopped.
  await f.stop();
  const observer=openDurableSessionStore({filePath:f.databasePath,readOnly:true});
  try {
    const original=observer.loadAll().filter(row=>row.scope.projectId===projectId);
    assert.equal(original.length,2,"Both actually committed independent M4 Sessions need migration.");
    assert.ok(original.every(row=>row.checkpoint.version===1));
    assert.ok(original.every(row=>row.checkpoint.project.projectId===undefined),
      "The actual Coordinator's M4 stored descriptor is scoped outside of its signed payload.");
    const plan=planSignedCheckpointTransition({store:observer,projectId,
      previousDescriptor:f.publication.descriptor,candidateDescriptor:candidate,
      publication:{publishedByUserId:a.userId,publishedByConnectionId:a.ack.connectionId,
        publishedAtUnixMs:Date.now()}});
    assert.equal(plan.status,"read_only_intent",JSON.stringify(plan));
    assert.equal(plan.sessionCount,2);
    assert.equal(plan.commitPermitted,false);
    assert.deepEqual(observer.loadAll().filter(row=>row.scope.projectId===projectId),original);
    assert.deepEqual(observer.listProjectTransitionJournals(),[]);
    for(const migration of plan.migrationInput.sessions) {
      const originalRow=original.find(row=>row.scope.sessionId===migration.scope.sessionId);
      assert.ok(originalRow);
      assert.equal(migration.expectedChecksum,originalRow.checksum);
      assert.deepEqual(migration.checkpoint.realtime,originalRow.checkpoint.realtime);
      assert.equal(migration.checkpoint.lineageId,originalRow.checkpoint.lineageId);
      assert.equal(migration.checkpoint.project.descriptorHash,candidate.descriptorHash);
    }
    assert.equal(plan.migrationInput.projectId,projectId);
    assert.equal(plan.migrationInput.candidateDescriptorHash,candidate.descriptorHash);
  } finally { observer.close(); }
});

test("M4 a full durable Session store refuses only the new Session and keeps unrelated live editing (#670)", { timeout: 120_000 }, async t => {
  const f = await fixture(t, { empty: true, durable: true });
  const a = await f.connect();
  await f.bootstrap(a);
  const seedNewSession = client => client.request(envelope("hierarchy_seed", {
    userId: client.userId, sceneId, baseRevision: 0, authorityEpoch: client.ack.authorityEpoch,
    objects: [{ objectId: gid(10), name: "capacity", parentObjectId: "", siblingIndex: 0,
      localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } }],
  }));
  // Leave exactly one of the default 128 durable Session slots free.
  for (let index = 1; index < 127; index++) {
    const filler = await f.connect(`filler-${index}`, { sessionId: `capacity-${index}` });
    const seeded = await seedNewSession(filler);
    assert.equal(seeded.type, "hierarchy_seed_accepted", JSON.stringify(seeded));
    await filler.close();
  }
  const candidates = await Promise.all(["capacity-racer-a", "capacity-racer-b"].map(async sessionId =>
    ({ sessionId, client: await f.connect(sessionId, { sessionId }) })));
  // Both distinct signed scopes submit their first write without waiting for
  // the other. No test-controlled interleaving or reduced capacity is needed.
  const replies = await Promise.all(candidates.map(({ client }) => seedNewSession(client)));
  const admitted = replies.findIndex(reply => reply.type === "hierarchy_seed_accepted");
  assert.notEqual(admitted, -1, JSON.stringify(replies));
  const denied = 1 - admitted;
  assert.equal(replies[denied].code, "durable_session_capacity", JSON.stringify(replies));

  async function moveEstablished(client, baseRevision, x) {
    const current = await f.join(client, baseRevision);
    assert.equal(current.type, "component_snapshot", JSON.stringify(current));
    await f.lock(client, gid(10));
    const applied = await client.request(envelope("transform_update", {
      operationId: `capacity-move-${++sequence}`, userId: client.userId, sceneId, objectId: gid(10),
      baseRevision: current.serverRevision, authorityEpoch: client.ack.authorityEpoch,
      localPosition: { x, y: 5, z: 6 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
      localScale: { x: 1, y: 1, z: 1 },
    }));
    assert.equal(applied.type, "transform_applied", JSON.stringify(applied));
    assert.equal(client.frames.some(frame => frame.code === "durable_storage_unavailable"), false);
    return applied;
  }

  const moved = await moveEstablished(a, 0, 4);
  await f.restart();

  const again = await f.connect(candidates[denied].client.userId, { sessionId: candidates[denied].sessionId });
  const refused = await seedNewSession(again);
  assert.equal(refused.code, "durable_session_capacity", JSON.stringify(refused));
  const existing = await f.connect(a.userId);
  assert.equal(existing.ack.durableSessionId, a.ack.durableSessionId);
  assert.notEqual(existing.ack.authorityEpoch, a.ack.authorityEpoch);
  const snapshot = await existing.next(frame => frame.type === "transform_snapshot");
  assert.equal(snapshot.serverRevision, moved.serverRevision);
  assert.equal(snapshot.transforms.find(row => row.objectId === gid(10))?.localPosition.x, 4);
  const movedAfterRestart = await moveEstablished(existing, moved.serverRevision, 8);
  assert.equal(movedAfterRestart.serverRevision, moved.serverRevision + 1);
  await f.stop();

  const stored = openDurableSessionStore({ filePath: f.databasePath });
  try {
    assert.equal(stored.loadAll().length, 128);
    assert.equal(stored.load({ projectId, sessionId: candidates[denied].sessionId, projectUuid }), null);
    const won = stored.load({ projectId, sessionId: candidates[admitted].sessionId, projectUuid });
    assert.ok(won, "the winning scope must retain its checkpoint after restart");
    const retained = stored.load({ projectId, sessionId: "m3-wire-session", projectUuid });
    assert.equal(retained.revision, movedAfterRestart.serverRevision);
    assert.equal(retained.checkpoint.lineageId, a.ack.durableSessionId);
  } finally {
    stored.close();
  }
});

test("evicted durable Transform and Hierarchy receipts cannot reapply or fault a live Session (#655)", async t => {
  const f = await fixture(t, { durable: true, maxRecentOperations: 1 });
  const editor = await f.connect("receipt-owner");
  await f.bootstrap(editor);
  const peer = await f.connect("receipt-peer");
  const objectId = gid(10);
  const epoch = editor.ack.authorityEpoch;
  await f.lock(editor, objectId);
  const move = (baseRevision, x) => envelope("transform_update", {
    userId: editor.userId, authorityEpoch: epoch, sceneId, objectId, operationId: `receipt-move-${++sequence}`,
    baseRevision, localPosition: { x, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 },
  });
  const original = move(0, 1);
  assert.equal((await editor.request(original)).type, "transform_applied");
  const rename = envelope("hierarchy_operation", {
    userId: editor.userId, authorityEpoch: epoch, sceneId, objectId, operationId: `receipt-name-${++sequence}`,
    baseRevision: 1, kind: "rename_object", name: "Confirmed name",
  });
  assert.equal((await editor.request(rename)).type, "hierarchy_applied");
  assert.equal((await editor.request(move(2, 9))).serverRevision, 3);

  const replay = (client, saved, overrides = {}) => {
    const message = { ...saved, requestId: `receipt-retry-${++sequence}`, ...overrides };
    const response = client.next((frame) => frame.requestId === message.requestId || frame.code === "durable_storage_unavailable");
    client.send(message);
    return response;
  };
  for (const originalRequest of [original, rename]) {
    const repeated = await replay(editor, originalRequest);
    assert.equal(repeated.code, "operation_already_recorded", JSON.stringify(repeated));
    assert.equal(Object.hasOwn(repeated, "localPosition"), false);
    assert.equal(Object.hasOwn(repeated, "changedObjects"), false);
  }
  assertRefused(await replay(editor, original, { localPosition: { x: 99, y: 0, z: 0 } }), /operation_id_conflict/);
  assertRefused(await replay(peer, original, { userId: peer.userId }), /operation_id_conflict/);
  assertRefused(await replay(editor, { ...rename, operationId: original.operationId }), /operation_id_conflict/);

  const other = await f.connect(editor.userId, { sessionId: "independent-receipt-scope" });
  await f.lock(other, objectId);
  const separate = await other.request({ ...original, authorityEpoch: other.ack.authorityEpoch });
  assert.equal(separate.type, "transform_applied");
  assert.equal(separate.serverRevision, 1);

  await f.release(editor, objectId);
  await f.lock(peer, objectId);
  const next = await peer.request({ ...move(3, 12), userId: peer.userId });
  assert.equal(next.type, "transform_applied");
  assert.equal(next.serverRevision, 4);
  assert.equal(peer.frames.some((frame) => frame.code === "durable_storage_unavailable"), false);
  assert.equal(peer.frames.filter((frame) => frame.operationId === original.operationId).length, 1);
  await f.restart();
  const restored = await f.connect(editor.userId);
  assertRefused(await replay(restored, original), /authority_epoch_mismatch/);
  const transforms = await restored.next((frame) => frame.type === "transform_snapshot");
  const hierarchy = await restored.next((frame) => frame.type === "hierarchy_snapshot");
  assert.equal(transforms.serverRevision, 4);
  assert.equal(hierarchy.serverRevision, 4);
  assert.equal(transforms.transforms.find((row) => row.objectId === objectId).localPosition.x, 12);
  assert.equal(hierarchy.objects.find((row) => row.objectId === objectId).name, "Confirmed name");
});

for (const enableStructure of [true, false]) {
  test(`evicted durable Collider receipts require refresh (${enableStructure ? "structure-capable" : "properties-only"}) (#655)`, async t => {
    const f = await fixture(t, { durable: true, enabled: false, enableStructure, maxRecentOperations: 1 });
    const editor = await f.connect("collider-receipt-owner");
    await f.bootstrap(editor);
    const admitted = await f.join(editor);
    assert.equal(admitted.type, "component_snapshot", JSON.stringify(admitted));
    await f.lock(editor);
    const property = f.set(admitted, gid(20), "m_Size", { x: 4, y: 5, z: 6 });
    assert.equal((await editor.request(property)).type, "component_property_applied");
    let current = await f.snapshot(editor, admitted);
    const previous = [property];
    if (enableStructure) {
      const structure = f.structure(current);
      assert.equal((await editor.request(structure)).type, "component_structure_applied");
      previous.push(structure);
      current = await f.snapshot(editor, admitted);
    }
    const latestValue = { x: 7, y: 8, z: 9 };
    assert.equal((await editor.request(f.set(current, gid(20), "m_Size", latestValue))).type, "component_property_applied");
    const prior = await f.snapshot(editor, admitted);
    for (const request of previous) {
      const repeat = await editor.request({ ...request, requestId: `collider-retry-${++sequence}` });
      assertRejected(repeat, /^operation_already_recorded$/u);
      assert.equal(repeat.repair, "resnapshot_required");
      assert.equal(repeat.serverRevision, prior.serverRevision);
      assert.equal(Object.hasOwn(repeat, "properties"), false);
    }
    const conflict = f.set(prior, gid(20), "m_Size", { x: 9, y: 8, z: 7 }, { operationId: property.operationId });
    assertRejected(await editor.request(conflict), /^operation_id_conflict$/u);
    const after = await f.snapshot(editor, admitted);
    assert.equal(after.serverRevision, prior.serverRevision);
    assert.equal(after.snapshotHash, prior.snapshotHash);
    assert.deepEqual(after.properties.find((row) => row.componentId === gid(20) && row.propertyPath === "m_Size").value, latestValue);
  });
}

test("an oversized edit leaves a bounded durable Session recoverable for both editors (#672)", async t => {
  const f = await fixture(t, { durable: true, maxSnapshotBytes: 1_750 });
  const editor = await f.connect("snapshot-owner");
  await f.bootstrap(editor);
  const peer = await f.connect("snapshot-peer");
  await f.lock(editor);
  const move = (client, baseRevision, x, overrides = {}) => envelope("transform_update", {
    userId: client.userId, authorityEpoch: client.ack.authorityEpoch, sceneId, objectId: gid(10),
    operationId: `snapshot-move-${++sequence}`, baseRevision,
    localPosition: { x, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    ...overrides,
  });
  const first = move(editor, 0, 1);
  assert.equal((await editor.request(first)).type, "transform_applied");
  assert.equal((await peer.next(reply => reply.operationId === first.operationId)).serverRevision, 1);
  const rejected = move(editor, 1, 2, { requestId: "가".repeat(128), operationId: "나".repeat(128) });
  assert.equal((await editor.request(rejected)).code, "snapshot_size_limit");
  assert.equal((await peer.request(envelope("ping", { clientTimestampUnixMs: Date.now() }))).type, "pong");
  assert.equal(peer.frames.some(reply => reply.operationId === rejected.operationId), false);

  await f.restart();
  const resumed = await f.connect(editor.userId);
  const resumedPeer = await f.connect(peer.userId);
  for (const client of [resumed, resumedPeer]) {
    const snapshot = await client.next(reply => reply.type === "transform_snapshot");
    assert.equal(snapshot.serverRevision, 1);
    assert.deepEqual(snapshot.transforms.map(row => [row.operationId, row.localPosition.x]), [[first.operationId, 1]]);
  }
  await f.lock(resumed);
  const next = move(resumed, 1, 3);
  assert.equal((await resumed.request(next)).serverRevision, 2);
  assert.equal((await resumedPeer.next(reply => reply.operationId === next.operationId)).serverRevision, 2);
});

test("a failed receipt read faults closed before another shared mutation (#655)", async t => {
  const f = await fixture(t, { durable: true });
  const editor = await f.connect("receipt-io-owner");
  await f.bootstrap(editor);
  const peer = await f.connect("receipt-io-peer");
  await f.lock(editor);
  const move = (baseRevision, x) => envelope("transform_update", {
    userId: editor.userId, authorityEpoch: editor.ack.authorityEpoch, sceneId, objectId: gid(10),
    operationId: `receipt-io-${++sequence}`, baseRevision,
    localPosition: { x, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  });
  assert.equal((await editor.request(move(0, 1))).type, "transform_applied");
  const mocked = t.mock.method(DurableSessionRuntime.prototype, "inspectOperation", () => {
    throw Object.assign(new Error("Injected receipt read failure"), { code: "STORAGE_ERROR" });
  });
  try {
    const request = move(1, 2);
    const outcomes = [editor, peer].map((client) => client.next((frame) => frame.code === "durable_storage_unavailable"));
    editor.send(request);
    await Promise.all(outcomes);
    assert.equal(peer.frames.some((frame) => frame.operationId === request.operationId), false);
  } finally {
    mocked.mock.restore();
  }
  await f.stop();
  const stored = openDurableSessionStore({ filePath: f.databasePath });
  try {
    const { revision, checkpoint } = stored.load({ projectId, projectUuid, sessionId: "m3-wire-session" });
    assert.equal(revision, 1);
    assert.equal(checkpoint.realtime.transforms[0].localPosition.x, 1);
  } finally { stored.close(); }
});

for (const durable of [false, true]) {
  test(`M4 ordered transform_update then lock_release keep their order (${durable ? "durable" : "memory"}) (#673)`, async t => {
    const f = await fixture(t, { empty: true, durable });
    const a = await f.connect();
    await f.bootstrap(a);
    const repeat = durable ? 2 : 1; // the second round also exercises the cached-approval path
    for (let round = 0; round < repeat; round++) {
      await f.lock(a, gid(10));
      const move = envelope("transform_update", {
        operationId: `ordered-move-${++sequence}`, userId: a.userId, sceneId, objectId: gid(10),
        baseRevision: round, localPosition: { x: round + 1, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
        localScale: { x: 1, y: 1, z: 1 }, ...(durable ? { authorityEpoch: a.ack.authorityEpoch } : {}),
      });
      const release = envelope("lock_release", { userId: a.userId, sceneId, objectId: gid(10),
        ...(durable ? { authorityEpoch: a.ack.authorityEpoch } : {}) });
      const moved = a.next(reply => reply.requestId === move.requestId);
      const released = a.next(reply => reply.requestId === release.requestId);
      // Deliver both frames in one TCP write so the server reads them together.
      a.socket._socket.cork();
      a.send(move);
      a.send(release);
      process.nextTick(() => a.socket._socket.uncork());
      const [moveReply, releaseReply] = await Promise.all([moved, released]);
      assert.equal(moveReply.type, "transform_applied", JSON.stringify(moveReply));
      assert.equal(releaseReply.type, "lock_released", JSON.stringify(releaseReply));
    }
  });
}

async function pausedRosterFixture(t,{secondProof=true}={}){
  const f=await fixture(t,{empty:true,durable:true});
  const a=await f.connect("roster-a",{editPause:true,guestProof:true});
  await f.bootstrap(a);
  const b=await f.connect("roster-b",{editPause:true,guestProof:secondProof});
  assert.equal(a.ack.guestTransitionProofEnabled,true);
  const pause=f.server.tryBeginOnlineProjectPause(projectId);
  assert.ok(pause.pauseId,JSON.stringify(pause));
  const requests=await Promise.all([a,b].map(c=>c.next(v=>v.type==="project_edit_pause_request")));
  const identities=[generateIdentity("A"),generateIdentity("B")];
  const enrollments=[a,b].map((c,i)=>({connectionId:c.ack.connectionId,participantId:"participant-"+i,
    keyId:identities[i].keyId,publicKey:identities[i].publicKey}));
  const ack=(c,request)=>c.request(envelope("project_edit_pause_ack",{pauseId:request.pauseId,status:"ready",
    serverRevision:request.serverRevision,authorityEpoch:request.authorityEpoch,durableSessionId:request.durableSessionId}));
  const issue=(roster=enrollments)=>f.server.issuePausedGuestRosterChallenges(projectId,pause.pauseId,roster);
  const capture=()=>f.server.inspectPausedGuestRoster(projectId,pause.pauseId);
  const challenges=()=>Promise.all([a,b].map(c=>c.next(v=>v.type==="project_guest_transition_challenge")));
  const localContext=(c)=>({...requests[c===a?0:1],projectId,connectionId:c.ack.connectionId,
    sessionId:"m3-wire-session",participantId:enrollments[c===a?0:1].participantId});
  const prove=(c,challenge,identity)=>c.request(envelope("project_guest_transition_proof",
    {pauseId:challenge.pauseId,challengeId:challenge.challengeId,signature:signText(identity,challenge.payload)}));
  const proveChecked=(c,challenge,identity)=>c.request(envelope("project_guest_transition_proof",
    signPausedGuestChallenge({challenge,context:localContext(c),identity})));
  return {f,a,b,pause,requests,identities,enrollments,ack,issue,capture,challenges,prove,proveChecked,localContext};
}

test("M5 real socket roster requires every paused Editor and distinct provisioned key; capture is not commit permission",async t=>{
  const r=await pausedRosterFixture(t);
  assert.equal(r.issue().error,"guest_roster_pause_or_capability_required");
  await r.ack(r.a,r.requests[0]);
  assert.equal(r.issue().error,"guest_roster_pause_or_capability_required");
  await r.ack(r.b,r.requests[1]);
  assert.equal(r.issue(r.enrollments.slice(0,1)).error,"guest_roster_invalid_enrollment");
  assert.equal(r.issue([r.enrollments[0],{...r.enrollments[1],keyId:r.enrollments[0].keyId,
    publicKey:r.enrollments[0].publicKey}]).error,"guest_roster_invalid_enrollment");
  assert.equal(r.issue([r.enrollments[0],{...r.enrollments[1],connectionId:r.enrollments[0].connectionId}]).error,"guest_roster_invalid_enrollment");
  assert.equal(r.issue([r.enrollments[0],{...r.enrollments[1],keyId:r.f.publication.owner.keyId,
    publicKey:r.f.publication.owner.publicKey}]).error,"guest_roster_invalid_enrollment");
  assert.deepEqual(r.issue(),{expectedCount:2,commitPermitted:false});
  const [ca,cb]=await r.challenges();
  assert.notEqual(ca.challengeId,cb.challengeId);
  assert.notEqual(ca.payload,cb.payload);
  assert.equal(r.issue().error,"guest_roster_round_exists");
  assert.throws(()=>signPausedGuestChallenge({challenge:cb,context:r.localContext(r.a),identity:r.identities[0]}),
    {code:"guest_roster_challenge_invalid"});
  assert.throws(()=>signPausedGuestChallenge({challenge:{...ca,payload:"arbitrary text"},context:r.localContext(r.a),identity:r.identities[0]}),
    {code:"guest_roster_challenge_invalid"});
  assert.equal((await r.proveChecked(r.a,ca,r.identities[0])).confirmedCount,1);
  const pending=r.capture();
  assert.equal(pending.status,"guest_roster_pending");
  assert.equal(pending.guestParticipants,undefined);
  assert.equal((await r.prove(r.a,ca,r.identities[0])).code,"guest_roster_proof_stale");
  assert.equal((await r.proveChecked(r.b,cb,r.identities[1])).confirmedCount,2);
  const result=r.capture();
  assert.equal(result.status,"paused_guest_roster_verified");
  assert.deepEqual(result.guestParticipants,r.enrollments.map(({connectionId,...rest})=>rest));
  assert.equal(result.offlineParticipantsVerified,false);
  assert.equal(result.commitPermitted,false);
  assert.equal(result.editorResumePermitted,false);
  result.guestParticipants.pop();
  assert.equal(r.capture().guestParticipants.length,2);
  const blocked=await r.a.request(envelope("hierarchy_seed",{userId:r.a.userId,
    sceneId,baseRevision:0,authorityEpoch:r.a.ack.authorityEpoch,objects:[]}));
  assertRefused(blocked,/project_transition_paused/);
  assert.equal(r.f.server.cancelOnlineProjectPause(projectId,r.pause.pauseId),true);
  assert.equal(r.capture().error,"guest_roster_proof_stale");
  assert.equal((await r.prove(r.b,cb,r.identities[1])).code,"guest_roster_proof_stale");
});

test("M5 socket proof cannot impersonate a different paused connection or reuse its challenge",async t=>{
  const r=await pausedRosterFixture(t);
  await r.ack(r.a,r.requests[0]);await r.ack(r.b,r.requests[1]);
  assert.equal(r.issue().expectedCount,2);
  const [ca,cb]=await r.challenges();
  const wrong=await r.prove(r.a,cb,r.identities[1]);
  assert.equal(wrong.code,"guest_roster_proof_invalid");
  assert.equal(r.capture().error,"guest_roster_proof_stale");
  assert.equal((await r.prove(r.b,cb,r.identities[1])).code,"guest_roster_proof_stale");
  assert.equal(r.issue().expectedCount,2);
  const [freshA,freshB]=await r.challenges();
  assert.notEqual(freshA.challengeId,ca.challengeId);
  assert.equal((await r.prove(r.a,ca,r.identities[0])).code,"guest_roster_proof_invalid");
  assert.equal((await r.prove(r.b,freshB,r.identities[1])).code,"guest_roster_proof_stale");
});

test("M5 roster proof refuses unsupported Editors and disconnect invalidates the entire captured roster",async t=>{
  await t.test("legacy pause-only Editor",async t=>{
    const r=await pausedRosterFixture(t,{secondProof:false});
    await r.ack(r.a,r.requests[0]);await r.ack(r.b,r.requests[1]);
    assert.equal(r.issue().error,"guest_roster_pause_or_capability_required");
    assert.equal(r.capture().error,"guest_roster_proof_stale");
  });
  await t.test("disconnect after confirmation",async t=>{
    const r=await pausedRosterFixture(t);
    await r.ack(r.a,r.requests[0]);await r.ack(r.b,r.requests[1]);
    assert.equal(r.issue().expectedCount,2);
    const [ca,cb]=await r.challenges();
    await r.prove(r.a,ca,r.identities[0]);await r.prove(r.b,cb,r.identities[1]);
    assert.equal(r.capture().status,"paused_guest_roster_verified");
    await r.b.close();
    await r.a.next(v=>v.type==="project_edit_pause_cancelled");
    assert.equal(r.capture().error,"guest_roster_proof_stale");
    assert.equal((await r.prove(r.a,ca,r.identities[0])).code,"guest_roster_proof_stale");
  });
});

async function readyPausedRosterPlanFixture(t){
  const r=await pausedRosterFixture(t);
  const root=r.f.publication.projectRoot;
  const metadata=path.join(path.dirname(r.f.databasePath),"managed",projectUuid,"metadata");
  await mkdir(path.join(root,"Assets/Imported"),{recursive:true});
  await writeFile(path.join(root,"Assets/Imported/Roster.mat"),"new material bytes");
  await writeFile(path.join(root,"Assets/Imported/Roster.mat.meta"),
    "fileFormatVersion: 2\nguid: 45b1688490814676b5435b822e1bd4f0\n");
  const {manifest}=await buildManifest({projectRoot:root,projectUuid,baselineRevision:2,chunkSize:65536,store:r.f.store});
  const candidate=createDescriptor({projectId,projectUuid,baselineRevision:2,manifestHash:manifest.manifestHash,
    unityVersion:"6000.3.21f1",ownerIdentity:r.f.publication.owner});
  await writeFile(path.join(metadata,"manifests",manifest.manifestHash+".json"),JSON.stringify(manifest));
  await writeFile(path.join(metadata,"descriptors",candidate.descriptorHash+".json"),JSON.stringify(candidate));
  const publication={publishedByUserId:r.a.userId,publishedByConnectionId:r.a.ack.connectionId,publishedAtUnixMs:Date.now()};
  const plan=(pub=publication)=>r.f.server.preparePausedGuestTransitionPlan(projectId,r.pause.pauseId,candidate,pub);
  await r.ack(r.a,r.requests[0]);await r.ack(r.b,r.requests[1]);
  assert.equal((await plan()).error,"guest_roster_all_participants_required");
  assert.equal(r.issue().expectedCount,2);
  const [ca,cb]=await r.challenges();
  await r.proveChecked(r.a,ca,r.identities[0]);await r.proveChecked(r.b,cb,r.identities[1]);
  assert.equal((await plan()).error,"project_transition_source_or_publisher_stale");
  assert.equal((await r.f.server.inspectPausedProjectSources(projectId,r.pause.pauseId,candidate)).status,"verified_source_only");
  const proof=r.f.server.issueOnlinePublisherChallenge(projectId,r.pause.pauseId,candidate);
  assert.ok(proof.challengeId);
  const verified=await r.f.server.verifyOnlinePublisherChallenge(projectId,r.pause.pauseId,candidate,
    proof.challengeId,signText(r.f.publication.owner,proof.payload));
  assert.equal(verified.verified,true);
  assert.equal((await plan({...publication,publishedByUserId:"unrelated"})).error,"project_transition_plan_publication_invalid");
  return {r,candidate,plan};
}

async function liveRosterPlanFixture(t){
  const {r,candidate,plan}=await readyPausedRosterPlanFixture(t);
  const result=await plan();
  assert.equal(result.status,"read_only_intent",JSON.stringify(result));
  assert.equal(result.commitPermitted,false);
  assert.equal(result.connectedRosterVerified,true);
  assert.equal(result.offlineParticipantsVerified,false);
  assert.deepEqual(result.migrationInput.guestParticipants,r.enrollments.map(({connectionId,...rest})=>rest));
  assert.equal(result.migrationInput.candidateDescriptorHash,candidate.descriptorHash);
  assert.ok(result.migrationInput.sessions.length>0);
  assert.equal(r.f.server.cancelOnlineProjectPause(projectId,r.pause.pauseId),true);
  assert.equal((await plan()).error,"guest_roster_all_participants_required");
  await r.f.stop();
  const observer=openDurableSessionStore({filePath:r.f.databasePath,readOnly:true});
  try{
    assert.deepEqual(observer.listProjectTransitionJournals(),[]);
    const records=observer.loadAll().filter(x=>x.scope.projectId===projectId);
    assert.equal(records.length,result.migrationInput.sessions.length);
    for(const row of records){
      const intended=result.migrationInput.sessions.find(x=>x.scope.sessionId===row.scope.sessionId);
      assert.equal(row.checksum,intended.expectedChecksum);
      assert.equal(row.checkpoint.project.descriptorHash,r.f.publication.descriptor.descriptorHash);
      assert.deepEqual(row.checkpoint.realtime,intended.checkpoint.realtime);
    }
  }finally{observer.close();}
  return {r,result,candidate,managedRoot:path.join(path.dirname(r.f.databasePath),"managed")};
}

test("M5 live paused roster and Publisher proof feed the real SQLite migration planner without writing",async t=>{
  await liveRosterPlanFixture(t);
});

for(const changeAfterPreflight of [false,true]){
  const timing=changeAfterPreflight?"after the locked preflight":"after Publisher verification";
  test(`M5 paused Guest plan rejects a same-revision SQLite change ${timing}`,async t=>{
    let runtime;
    const approvedFor=DurableSessionRuntime.prototype.approvedFor;
    t.mock.method(DurableSessionRuntime.prototype,"approvedFor",function (...args){
      runtime=this;
      return approvedFor.apply(this,args);
    });
    const {r,plan}=await readyPausedRosterPlanFixture(t);
    const [before]=runtime.store.loadAll(projectId);
    const changed=structuredClone(before.checkpoint);
    changed.realtime.hierarchy.objects[0].name="different saved value";
    let changedChecksum;
    const changeCheckpoint=()=>{
      const saved=runtime.store.commit({scope:before.scope,epoch:before.epoch,
        baseRevision:before.revision,revision:before.revision,checkpoint:changed});
      changedChecksum=saved.checksum;
      assert.notEqual(changedChecksum,before.checksum);
    };
    if(changeAfterPreflight){
      const inspect=runtime.inspectTransitionCheckpoints;
      t.mock.method(runtime,"inspectTransitionCheckpoints",function (...args){
        const report=inspect.apply(this,args);
        assert.equal(report.status,"verified");
        changeCheckpoint();
        return report;
      });
    }else{
      changeCheckpoint();
    }

    assert.deepEqual(await plan(),{error:"project_transition_plan_checkpoint_conflict",commitPermitted:false});
    assert.equal(runtime.store.load(before.scope).checksum,changedChecksum);
    assert.deepEqual(runtime.store.listProjectTransitionJournals(),[]);
    assert.equal(r.capture().status,"paused_guest_roster_verified");
  });
}

test("M5 actual stopped Coordinator executes verified roster plan, preserves checkpoints, and stays fenced until Guest reconciliation",async t=>{
  const {r,result,candidate,managedRoot}=await liveRosterPlanFixture(t);
  const store=openDurableSessionStore({filePath:r.f.databasePath});
  r.f.ownOfflineStore(store);
  const before=store.loadAll();
  const pointer=await readPublishedBaseline({managedRoot,projectUuid});
  const opts={store,managedRoot,plan:result,ownerIdentity:r.f.publication.owner,publisherIdentity:r.f.publication.owner};
  const declined=await executeOfflineTransitionPlan({...opts,approve:async()=>false});
  assert.equal(declined.status,"offline_transition_declined");
  assert.deepEqual(store.loadAll(),before);
  assert.deepEqual(store.listProjectTransitionJournals(),[]);
  assert.deepEqual(await readPublishedBaseline({managedRoot,projectUuid}),pointer);
  await assert.rejects(executeOfflineTransitionPlan({...opts,publisherIdentity:generateIdentity(),approve:async()=>assert.fail("wrong key")}));
  const changed=structuredClone(result);changed.migrationInput.sessions[0].checkpoint.realtime.revision++;
  await assert.rejects(executeOfflineTransitionPlan({...opts,plan:changed,approve:async()=>assert.fail("tampered plan")}));
  const selected=await executeOfflineTransitionPlan({...opts,approve:async summary=>{
    assert.deepEqual(summary.participantIds,result.migrationInput.guestParticipants.map(p=>p.participantId));
    assert.equal(summary.requiresStoppedWritersAndCompleteRosterAttestation,true);return true;
  }});
  assert.equal(selected.status,"offline_host_sqlite_candidate_selected");
  assert.equal(selected.editorResumePermitted,false);
  assert.equal(selected.hostPointerChanged,true);
  const metadata=path.join(managedRoot,projectUuid,"metadata");
  await assert.rejects(assertNoPendingHostRecovery(metadata),{code:"host_transition_recovery_required"});
  const journal=store.listProjectTransitionJournals()[0];
  assert.equal(journal.transitionId,selected.transitionId);
  assert.deepEqual(JSON.parse(await readFile(path.join(metadata,HOST_RECOVERY_FENCE_NAME),"utf8")),journal.hostForwardFence);
  assert.deepEqual(journal.guestRoster.participants,result.migrationInput.guestParticipants);
  for(const row of before){
    const saved=store.readProjectTransitionBackup({projectId,sessionId:row.scope.sessionId});
    assert.deepEqual(saved.checkpoint,row.checkpoint);
    assert.deepEqual(store.load(row.scope).checkpoint.realtime,row.checkpoint.realtime);
    assert.equal(store.load(row.scope).checkpoint.project.descriptorHash,candidate.descriptorHash);
  }
  assert.equal((await readPublishedBaseline({managedRoot,projectUuid})).descriptorHash,candidate.descriptorHash);
  const retry=await finishOfflineCandidateSelection({...opts,request:journal,approve:async()=>true});
  assert.equal(retry.hostPointerChanged,false);
  assert.deepEqual(store.listProjectTransitionJournals(),[journal]);
  await assert.rejects(executeOfflineTransitionPlan({...opts,approve:async()=>true}));
});

test("M5 interruption after actual SQLite commit leaves exact pending journal and forward selection is retryable",async t=>{
  const {r,result,candidate,managedRoot}=await liveRosterPlanFixture(t);
  const store=openDurableSessionStore({filePath:r.f.databasePath});
  r.f.ownOfflineStore(store);
  const previous=await readPublishedBaseline({managedRoot,projectUuid});
  const original=store.transitionProjectCheckpoints.bind(store);
  const interrupted={...store,transitionProjectCheckpoints(input){
    original(input);
    throw new Error("injected interruption after actual SQLite commit");
  }};
  const opts={managedRoot,plan:result,ownerIdentity:r.f.publication.owner,publisherIdentity:r.f.publication.owner,approve:async()=>true};
  await assert.rejects(executeOfflineTransitionPlan({...opts,store:interrupted}),/injected interruption/);
  assert.deepEqual(await readPublishedBaseline({managedRoot,projectUuid}),previous);
  const journal=store.listProjectTransitionJournals()[0];
  const saved=store.loadAll();
  store.close();
  const reopened=openDurableSessionStore({filePath:r.f.databasePath});
  r.f.ownOfflineStore(reopened);
  assert.deepEqual(reopened.listProjectTransitionJournals(),[journal]);
  await assert.rejects(finishOfflineCandidateSelection({...opts,store:reopened,request:{...journal,transitionId:"00000000-0000-4000-8000-000000000000"}}));
  const recovered=await finishOfflineCandidateSelection({...opts,store:reopened,request:journal});
  assert.equal(recovered.hostPointerChanged,true);
  assert.equal(recovered.editorResumePermitted,false);
  assert.equal((await readPublishedBaseline({managedRoot,projectUuid})).descriptorHash,candidate.descriptorHash);
  assert.deepEqual(reopened.loadAll(),saved);
  assert.deepEqual(reopened.listProjectTransitionJournals(),[journal]);
});

test("M5 paused roster cannot be resurrected by clock rollback after expiry",async t=>{
  const r=await pausedRosterFixture(t);
  await r.ack(r.a,r.requests[0]);await r.ack(r.b,r.requests[1]);
  assert.equal(r.issue().expectedCount,2);
  const [ca,cb]=await r.challenges();
  await r.proveChecked(r.a,ca,r.identities[0]);
  const clock=t.mock.method(Date,"now",()=>r.pause.expiresAtUnixMs+1);
  try{assert.equal(r.capture().error,"guest_roster_proof_stale");}
  finally{clock.mock.restore();}
  assert.equal(r.capture().error,"guest_roster_proof_stale");
  assert.equal((await r.prove(r.b,cb,r.identities[1])).code,"guest_roster_proof_stale");
});

test("M5 real SIGKILL around Host pointer rename after SQLite commit preserves pending journal and supports exact retry",async t=>{
  if(process.platform!=="linux") return t.skip("Linux SIGKILL; native Windows validation separate");
  for(const phase of ["before_rename","after_rename"]) await t.test(phase,async t=>{
    const {r,result,candidate,managedRoot}=await liveRosterPlanFixture(t);
    const pointerPath=path.join(managedRoot,projectUuid,"metadata","published.json");
    const before=await readPublishedBaseline({managedRoot,projectUuid});
    const ownerIdentity=r.f.publication.owner;
    const source=`
      import fs from "node:fs";
      import {syncBuiltinESMExports} from "node:module";
      const input=JSON.parse(fs.readFileSync(0,"utf8"));
      const rename=fs.promises.rename;
      fs.promises.rename=async (...args)=>{
        if(args[1]!==input.pointerPath) return rename(...args);
        if(input.phase==="after_rename") await rename(...args);
        fs.writeSync(1,"forward-boundary:"+input.phase);
        process.kill(process.pid,"SIGKILL");
      };
      syncBuiltinESMExports();
      const {openDurableSessionStore}=await import(${JSON.stringify(new URL("../src/durable-session-store.mjs",import.meta.url).href)});
      const {executeOfflineTransitionPlan}=await import(${JSON.stringify(new URL("../src/project-transition-offline-execute.mjs",import.meta.url).href)});
      const store=openDurableSessionStore({filePath:input.filePath});
      await executeOfflineTransitionPlan({store,managedRoot:input.managedRoot,plan:input.plan,
        ownerIdentity:input.ownerIdentity,publisherIdentity:input.ownerIdentity,approve:async()=>true});
      process.exit(3);
    `;
    // Test-only ephemeral keys via stdin, not process arguments or output.
    const killed=spawnSync(process.execPath,["--input-type=module","-e",source],{encoding:"utf8",timeout:15000,
      input:JSON.stringify({filePath:r.f.databasePath,managedRoot,plan:result,ownerIdentity,pointerPath,phase})});
    assert.equal(killed.signal,"SIGKILL",killed.stderr);
    assert.equal(killed.stdout,"forward-boundary:"+phase);
    const store=openDurableSessionStore({filePath:r.f.databasePath});
    r.f.ownOfflineStore(store);
    const journal=store.listProjectTransitionJournals()[0],selected=store.loadAll();
    assert.equal(journal.stage,"sqlite_committed");
    await assert.rejects(assertNoPendingHostRecovery(path.dirname(pointerPath)),{code:"host_transition_recovery_required"});
    assert.deepEqual(JSON.parse(await readFile(path.join(path.dirname(pointerPath),HOST_RECOVERY_FENCE_NAME),"utf8")),journal.hostForwardFence);
    assert.deepEqual(journal.guestRoster.participants,result.migrationInput.guestParticipants);
    assert.equal((await readPublishedBaseline({managedRoot,projectUuid})).descriptorHash,
      phase==="before_rename"?before.descriptorHash:candidate.descriptorHash);
    const recovery=await finishOfflineCandidateSelection({store,managedRoot,request:journal,ownerIdentity,
      publisherIdentity:ownerIdentity,approve:async()=>true});
    assert.equal(recovery.hostPointerChanged,phase==="before_rename");
    assert.equal(recovery.editorResumePermitted,false);
    assert.deepEqual(store.loadAll(),selected);
    assert.deepEqual(store.listProjectTransitionJournals(),[journal]);
    assert.equal((await readPublishedBaseline({managedRoot,projectUuid})).descriptorHash,candidate.descriptorHash);
  });
});

test("M5 offline execution refuses stale approval-time Host pointer and SQLite changes before writing",async t=>{
  const {r,result,managedRoot}=await liveRosterPlanFixture(t);
  const store=openDurableSessionStore({filePath:r.f.databasePath});
  r.f.ownOfflineStore(store);
  const original=store.loadAll(),pointer=await readPublishedBaseline({managedRoot,projectUuid});
  const pointerPath=path.join(managedRoot,projectUuid,"metadata","published.json");
  const opts={store,managedRoot,plan:result,ownerIdentity:r.f.publication.owner,publisherIdentity:r.f.publication.owner};
  await assert.rejects(executeOfflineTransitionPlan({...opts,approve:async()=>{
    await writeFile(pointerPath,JSON.stringify({...pointer,approvedAtUnixMs:pointer.approvedAtUnixMs+1}));return true;
  }}));
  assert.deepEqual(store.loadAll(),original);
  assert.deepEqual(store.listProjectTransitionJournals(),[]);
  await writeFile(pointerPath,JSON.stringify(pointer));
  const controller=new AbortController();
  await assert.rejects(executeOfflineTransitionPlan({...opts,signal:controller.signal,approve:async()=>{
    controller.abort();return true;
  }}));
  assert.deepEqual(store.loadAll(),original);
  assert.deepEqual(store.listProjectTransitionJournals(),[]);
  store.rotateRecoveredEpochs({sessions:original.map(row=>({scope:row.scope,previousEpoch:row.epoch,
    nextEpoch:randomUUID(),revision:row.revision,expectedChecksum:row.checksum}))});
  const rotated=store.loadAll();
  await assert.rejects(executeOfflineTransitionPlan({...opts,approve:async()=>assert.fail("stale cursor must refuse")}));
  assert.deepEqual(store.loadAll(),rotated);
  assert.deepEqual(store.listProjectTransitionJournals(),[]);
  assert.deepEqual(await readPublishedBaseline({managedRoot,projectUuid}),pointer);
});

test("M5 precommit Host fence survives failed SQLite write and allows only exact approved cancellation or retry",async t=>{
  const {r,result,managedRoot}=await liveRosterPlanFixture(t);
  const store=r.f.ownOfflineStore(openDurableSessionStore({filePath:r.f.databasePath}));
  const before=store.loadAll(),pointer=await readPublishedBaseline({managedRoot,projectUuid});
  const metadata=path.join(managedRoot,projectUuid,"metadata"),marker=path.join(metadata,HOST_RECOVERY_FENCE_NAME);
  const opts={store,managedRoot,plan:result,ownerIdentity:r.f.publication.owner,publisherIdentity:r.f.publication.owner,approve:async()=>true};
  const interrupted={...store,transitionProjectCheckpoints(){throw new Error("interrupted before SQLite commit");}};
  await assert.rejects(executeOfflineTransitionPlan({...opts,store:interrupted}),/interrupted before/);
  assert.deepEqual(store.loadAll(),before);
  assert.deepEqual(store.listProjectTransitionJournals(),[]);
  assert.deepEqual(await readPublishedBaseline({managedRoot,projectUuid}),pointer);
  await assert.rejects(assertNoPendingHostRecovery(metadata),{code:"host_transition_recovery_required"});
  const fence=JSON.parse(await readFile(marker,"utf8"));
  assert.equal(fence.kind,"host_baseline_forward");
  const wrong=structuredClone(result);wrong.migrationInput.sessions[0].nextEpoch=randomUUID();
  await assert.rejects(cancelOfflineUncommittedTransition({...opts,plan:wrong}));
  assert.deepEqual(JSON.parse(await readFile(marker,"utf8")),fence);
  assert.equal((await cancelOfflineUncommittedTransition({...opts,approve:async()=>false})).status,"offline_transition_declined");
  assert.equal((await cancelOfflineUncommittedTransition(opts)).status,"offline_uncommitted_transition_cancelled");
  await assertNoPendingHostRecovery(metadata);
  assert.deepEqual(store.loadAll(),before);
  await assert.rejects(executeOfflineTransitionPlan({...opts,store:interrupted}),/interrupted before/);
  const second=JSON.parse(await readFile(marker,"utf8"));
  const selected=await executeOfflineTransitionPlan(opts);
  assert.equal(selected.transitionId,second.transitionId);
  assert.deepEqual(store.listProjectTransitionJournals()[0].hostForwardFence,second);
  await assert.rejects(cancelOfflineUncommittedTransition(opts));
  await assert.rejects(assertNoPendingHostRecovery(metadata),{code:"host_transition_recovery_required"});
});

test("M5 precommit crash leaves durable Host marker and stopped Coordinator cannot restore until cancellation",async t=>{
  if(process.platform!=="linux") return t.skip("Linux SIGKILL fixture; native Windows separate");
  const {r,result,managedRoot}=await liveRosterPlanFixture(t);
  const marker=path.join(managedRoot,projectUuid,"metadata",HOST_RECOVERY_FENCE_NAME);
  const source=`
    import {writeSync} from "node:fs";
    import fs from "node:fs";
    const input=JSON.parse(fs.readFileSync(0,"utf8"));
    const {openDurableSessionStore}=await import(${JSON.stringify(new URL("../src/durable-session-store.mjs",import.meta.url).href)});
    const {executeOfflineTransitionPlan}=await import(${JSON.stringify(new URL("../src/project-transition-offline-execute.mjs",import.meta.url).href)});
    const store=openDurableSessionStore({filePath:input.filePath});
    const interrupted={...store,transitionProjectCheckpoints(){
      writeSync(1,"before-repin");process.kill(process.pid,"SIGKILL");
    }};
    await executeOfflineTransitionPlan({store:interrupted,managedRoot:input.managedRoot,plan:input.plan,
      ownerIdentity:input.ownerIdentity,publisherIdentity:input.ownerIdentity,approve:async()=>true});
    process.exit(3);
  `;
  const killed=spawnSync(process.execPath,["--input-type=module","-e",source],{encoding:"utf8",timeout:15000,
    input:JSON.stringify({filePath:r.f.databasePath,managedRoot,plan:result,ownerIdentity:r.f.publication.owner})});
  assert.equal(killed.signal,"SIGKILL",killed.stderr);assert.equal(killed.stdout,"before-repin");
  const fence=JSON.parse(await readFile(marker,"utf8"));
  assert.equal(fence.kind,"host_baseline_forward");
  // Existing Host publication/seed gate and actual Coordinator restore both
  // reject the precommit marker, even without a pending SQLite journal.
  await assert.rejects(assertNoPendingHostRecovery(path.dirname(marker)),{code:"host_transition_recovery_required"});
  await assert.rejects(r.f.restart(),/Host Baseline transition recovery is unresolved/);
  await r.f.stop();
  const store=r.f.ownOfflineStore(openDurableSessionStore({filePath:r.f.databasePath}));
  assert.deepEqual(store.listProjectTransitionJournals(),[]);
  const before=store.loadAll();
  await assert.rejects(cancelOfflineUncommittedTransition({store,managedRoot,request:{...fence,transitionId:randomUUID()},
    ownerIdentity:r.f.publication.owner,approve:async()=>true}));
  const cancelled=await cancelOfflineUncommittedTransition({store,managedRoot,request:fence,
    ownerIdentity:r.f.publication.owner,approve:async summary=>{assert.equal(summary.cancelUncommitted,true);return true;}});
  assert.equal(cancelled.status,"offline_uncommitted_transition_cancelled");
  assert.deepEqual(store.loadAll(),before);
  await assertNoPendingHostRecovery(path.dirname(marker));
  store.close();
  await r.f.restart();
});

function holdSignedSceneRead(t, f) {
  const entered = Promise.withResolvers();
  const resume = Promise.withResolvers();
  const scene = f.publication.manifest.files.find(file => file.path === scenePath);
  const read = ChunkStore.prototype.read;
  let held = false;
  t.mock.method(ChunkStore.prototype, "read", async function (hash, size) {
    if (!held && this.root === f.store.root && hash === scene.chunks[0].hash) {
      held = true;
      entered.resolve();
      await resume.promise;
    }
    return read.call(this, hash, size);
  });
  return {
    async wait() {
      let timeout;
      try {
        await Promise.race([entered.promise, new Promise((_, reject) => {
          timeout = setTimeout(() => reject(new Error("Signed Scene verification did not reach the read gate")), 3000);
        })]);
      } finally { clearTimeout(timeout); }
    },
    release: resume.resolve,
  };
}

test("closing an Editor cancels pending signed Scene admission and queued lock requests (#673)", async t => {
  const f = await fixture(t, { durable: true });
  const connected = once(f.server.webSocketServer, "connection");
  const editor = await f.connect("closing-editor");
  const [serverSocket] = await connected;
  const baseRevision = await f.bootstrap(editor);
  const peer = await f.connect("remaining-editor");
  await f.lock(editor, gid(11));

  const gate = holdSignedSceneRead(t, f);
  const settled = Promise.withResolvers();
  const join = ComponentCollaboration.prototype.join;
  t.mock.method(ComponentCollaboration.prototype, "join", async function (...args) {
    try {
      const result = await join.apply(this, args);
      settled.resolve(result);
      return result;
    } catch (error) {
      settled.reject(error);
      throw error;
    }
  });

  const source = { userId: editor.userId, sceneId, authorityEpoch: editor.ack.authorityEpoch };
  const ping = client => client.request(envelope("ping", { clientTimestampUnixMs: Date.now() }));
  try {
    editor.send(f.sceneJoinMessage(editor, baseRevision));
    await gate.wait();
    editor.send(envelope("lock_request", { ...source, objectId: gid(10) }));
    editor.send(envelope("lock_release", { ...source, objectId: gid(11) }));
    assert.equal((await ping(editor)).type, "pong");
    await f.lock(peer, gid(12));

    // Keep the real WebSocket Close handshake in flight until the verified
    // Scene and the queued lease requests have had a chance to complete.
    editor.socket.pause();
    serverSocket.close(1001, "closing Editor");
    gate.release();
    const result = await settled.promise;
    assert.equal((await ping(peer)).type, "pong");
    assert.equal(serverSocket.readyState, WebSocket.CLOSING);
    const oldReleases = peer.frames.filter(frame => frame.type === "lock_released" && frame.objectId === gid(11));
    const oldGrants = peer.frames.filter(frame => frame.type === "lock_state_changed" && frame.lockState.objectId === gid(10));
    assert.deepEqual({ sceneAdmitted: !result.error, locks: f.server.activeLockCount, releases: oldReleases.length, grants: oldGrants.length },
      { sceneAdmitted: false, locks: 2, releases: 0, grants: 0 });
  } finally {
    gate.release();
    editor.socket.resume();
    await editor.close();
  }

  const released = await peer.next(frame => frame.type === "lock_released" && frame.objectId === gid(11));
  assert.equal(released.reason, "connection_closed");
  await f.lock(peer, gid(11));
  await f.restart();
  const recovered = await f.connect(peer.userId);
  assert.equal(recovered.ack.componentStructureSceneId, "");
  const snapshot = await recovered.next(frame => frame.type === "transform_snapshot");
  assert.equal(snapshot.serverRevision, baseRevision);
  assert.deepEqual(snapshot.locks, []);
  const stale = await recovered.request(envelope("lock_request", {
    userId: recovered.userId, sceneId, objectId: gid(11), authorityEpoch: peer.ack.authorityEpoch,
  }));
  assert.equal(stale.code, "authority_epoch_mismatch");
  await f.lock(recovered, gid(11));
});

test("queued edits and lock acquisition recheck the signed Project after admission waits (#673)", async t => {
  const f = await fixture(t, { durable: true });
  const editor = await f.connect("waiting-editor");
  const baseRevision = await f.bootstrap(editor);
  const peer = await f.connect("active-editor");
  const current = f.publication.descriptor;
  await writeFile(path.join(f.publication.projectRoot, "Assets", "Different.txt"), "different source\n");
  const { manifest } = await buildManifest({ projectRoot: f.publication.projectRoot,
    projectUuid, baselineRevision: current.baselineRevision, chunkSize: f.publication.manifest.chunkSize,
    store: f.publication.store });
  const different = createDescriptor({ projectId, projectUuid, baselineRevision: current.baselineRevision,
    manifestHash: manifest.manifestHash, unityVersion: current.unityVersion, ownerIdentity: f.publication.owner });
  const announce = descriptor => {
    const { descriptorSchemaVersion: _schema, projectId: _project, ...wire } = descriptor;
    return envelope("project_peer_announce", { ...wire, userId: editor.userId,
      completeBaseline: false, availableChunkCount: 0, totalChunkCount: 1,
      endpoint: "http://127.0.0.1:1234", transferToken: "only-a-test-token", ownerProofSignature: "" });
  };
  assert.equal((await editor.request(announce(current))).type, "project_peer_joined");
  await f.lock(editor);
  const gate = holdSignedSceneRead(t, f);
  const source = { userId: editor.userId, sceneId, authorityEpoch: editor.ack.authorityEpoch };
  const move = envelope("transform_update", { ...source, objectId: gid(10), baseRevision,
    operationId: "queued-project-move", localPosition: { x: 7, y: 0, z: 0 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } });
  const pending = [f.join(editor, baseRevision)];
  try {
    await gate.wait();
    pending.push(editor.request(move), editor.request(envelope("lock_request", { ...source, objectId: gid(11) })),
      editor.request(envelope("lock_release", { ...source, objectId: gid(10) })));
    const update = announce(different);
    const warned = editor.next(frame => frame.type === "project_sync_required" && frame.requestId === update.requestId);
    editor.send(update);
    assert.equal((await warned).reason, "manifest_mismatch");
    await f.lock(peer, gid(12));
    gate.release();
    const [joined, edit, lock, release] = await Promise.all(pending);
    assertSnapshot(joined, { count: 2 });
    assert.deepEqual([edit.code, lock.code, release.type], ["project_sync_required", "project_sync_required", "lock_released"]);
    assert.equal(peer.frames.some(frame => frame.operationId === move.operationId), false);
    assert.equal((await f.snapshot(editor, joined)).serverRevision, baseRevision);
  } finally {
    gate.release();
    await Promise.allSettled(pending);
  }
});


for (const cached of [false, true]) {
  test(`M4 signed Scene admission precedes same-connection edits and release (${cached ? "cached" : "fresh"} approval)`, async t => {
    let runtime;
    const approvedFor = DurableSessionRuntime.prototype.approvedFor;
    t.mock.method(DurableSessionRuntime.prototype, "approvedFor", function (project, baseline) {
      runtime = this;
      return approvedFor.call(this, project, baseline);
    });

    const f = await fixture(t, { durable: true });
    const editor = await f.connect();
    const baseRevision = await f.bootstrap(editor);
    await f.lock(editor);
    assert.ok(approvedFor.call(runtime, projectId, f.publication.descriptor));
    // The seeded fixture normally warms approval. Force the same signed
    // publication through the cache-miss verification path as well.
    if (!cached) assert.equal(runtime.approvedProjects.delete(projectId), true);

    const gate = holdSignedSceneRead(t, f);

    const joinId = `ordered-scene-join-${++sequence}`;
    const join = f.join(editor, baseRevision, { requestId: joinId });
    const move = envelope("transform_update", {
      operationId: `ordered-admission-move-${++sequence}`, userId: editor.userId,
      sceneId, objectId: gid(10), baseRevision, authorityEpoch: editor.ack.authorityEpoch,
      localPosition: { x: 7, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
      localScale: { x: 1, y: 1, z: 1 },
    });
    const release = envelope("lock_release", {
      userId: editor.userId, sceneId, objectId: gid(10), authorityEpoch: editor.ack.authorityEpoch,
    });
    const orderedIds = [joinId, move.requestId, release.requestId];
    const responses = () => editor.frames.filter(frame => orderedIds.includes(frame.requestId));

    let moved, released;
    try {
      await gate.wait();
      moved = editor.request(move);
      released = editor.request(release);
      // A ping can complete while the Scene read waits. Its reply establishes
      // that the server has already processed those requests from the socket.
      const pong = await editor.request(envelope("ping", { clientTimestampUnixMs: Date.now() }));
      assert.equal(pong.type, "pong");
      assert.deepEqual(responses().map(frame => frame.type), [],
        "Scene-dependent requests must wait for the earlier signed admission");

      gate.release();
      const [joined, updated, unlocked] = await Promise.all([join, moved, released]);
      assertSnapshot(joined, { count: 2 });
      assert.equal(updated.type, "transform_applied", JSON.stringify(updated));
      assert.equal(updated.serverRevision, baseRevision + 1);
      assert.equal(unlocked.type, "lock_released", JSON.stringify(unlocked));
      assert.deepEqual(responses().map(frame => frame.requestId), orderedIds);
    } finally {
      gate.release();
      await Promise.allSettled([join, moved, released]);
    }
  });
}

test("M5 online pause remains fenced throughout cached signed Scene admission",async t=>{
  const f=await fixture(t,{durable:true});
  const editor=await f.connect("ordered-pause-editor",{editPause:true});
  const revision=await f.bootstrap(editor);
  const scene=f.publication.manifest.files.find(file=>file.path===scenePath);
  const read=ChunkStore.prototype.read;
  let enter,unblock,intercepted=false;
  const entered=new Promise(resolve=>{enter=resolve;});
  const resume=new Promise(resolve=>{unblock=resolve;});
  t.mock.method(ChunkStore.prototype,"read",async function(hash,size){
    if(!intercepted && this.root===f.store.root && hash===scene.chunks[0].hash){
      intercepted=true;
      enter();
      await resume;
    }
    return read.call(this,hash,size);
  });
  const join=f.join(editor,revision);
  let timer;
  try {
    await Promise.race([entered,new Promise((_,reject)=>{
      timer=setTimeout(()=>reject(new Error("Signed Scene admission did not reach gate")),3000);
    })]);
    assert.deepEqual(f.server.tryBeginOnlineProjectPause(projectId),
      {error:"project_transition_not_quiescent"});
    assert.equal(editor.frames.some(frame=>frame.type==="project_edit_pause_request"),false);
    unblock();
    assertSnapshot(await join,{count:2});
    // A subsequent socket turn establishes that the admission promise and
    // its release callback have settled, not just that the snapshot was sent.
    assert.equal((await editor.request(envelope("ping",{clientTimestampUnixMs:Date.now()}))).type,"pong");
    const paused=f.server.tryBeginOnlineProjectPause(projectId);
    assert.ok(paused.pauseId,JSON.stringify(paused));
    const request=await editor.next(frame=>frame.type==="project_edit_pause_request");
    assert.equal(request.pauseId,paused.pauseId);
    assert.equal(f.server.cancelOnlineProjectPause(projectId,paused.pauseId),true);
  } finally {
    clearTimeout(timer);
    unblock();
    await Promise.allSettled([join]);
  }
});

test("M5 cannot freeze in the gap between signed Scene admission and its queued lock request",async t=>{
  const f=await fixture(t,{durable:true});
  const editor=await f.connect("queued-lock-pause-editor",{editPause:true});
  const revision=await f.bootstrap(editor);
  const scene=f.publication.manifest.files.find(file=>file.path===scenePath);
  const read=ChunkStore.prototype.read;
  let enter,unblock,intercepted=false,interleaved;
  const entered=new Promise(resolve=>{enter=resolve;});
  const resume=new Promise(resolve=>{unblock=resolve;});
  t.mock.method(ChunkStore.prototype,"read",async function(hash,size){
    if(!intercepted && this.root===f.store.root && hash===scene.chunks[0].hash){
      intercepted=true;
      enter();
      await resume;
    }
    return read.call(this,hash,size);
  });
  const begin=ProjectTransitionQuiescence.prototype.beginSourceAdmission;
  let admissionNumber=0;
  t.mock.method(ProjectTransitionQuiescence.prototype,"beginSourceAdmission",function(id){
    const release=begin.call(this,id);
    if(!release) return release;
    const number=++admissionNumber;
    return ()=>{
      const result=release();
      // Deterministically schedule the trusted pause caller at the precise
      // promise boundary after the signed join releases its admission but
      // before the next queued lock operation executes.
      if(number===1) interleaved=f.server.tryBeginOnlineProjectPause(projectId);
      return result;
    };
  });
  const join=f.join(editor,revision);
  let timer,locked;
  try {
    await Promise.race([entered,new Promise((_,reject)=>{
      timer=setTimeout(()=>reject(new Error("Signed Scene admission did not reach gate")),3000);
    })]);
    locked=f.lock(editor);
    assert.equal((await editor.request(envelope("ping",{clientTimestampUnixMs:Date.now()}))).type,"pong");
    unblock();
    assertSnapshot(await join,{count:2});
    const lock=await locked;
    assert.equal(lock.type,"lock_granted");
    assert.deepEqual(interleaved,{error:"project_transition_not_quiescent"},
      "A queued lock is pending work even after its predecessor released.");
    await f.release(editor);
    await editor.request(envelope("ping",{clientTimestampUnixMs:Date.now()}));
    const paused=f.server.tryBeginOnlineProjectPause(projectId);
    assert.ok(paused.pauseId,JSON.stringify(paused));
    assert.equal(f.server.cancelOnlineProjectPause(projectId,paused.pauseId),true);
  } finally {
    clearTimeout(timer);
    unblock();
    await Promise.allSettled([join,locked]);
    if(interleaved?.pauseId) f.server.cancelOnlineProjectPause(projectId,interleaved.pauseId);
  }
});

for(const mode of ["cancel-precommit","finish-pointer"]){
  test("M5 actual local recovery worker "+mode+" after interrupted forward update",{timeout:30000},async t=>{
    const {r,result,managedRoot,candidate}=await liveRosterPlanFixture(t);
    const metadata=path.join(managedRoot,projectUuid,"metadata");
    const marker=path.join(metadata,HOST_RECOVERY_FENCE_NAME);
    await mkdir(path.join(metadata,"private"),{recursive:true});
    await writeFile(path.join(metadata,"private","owner-key.json"),JSON.stringify(r.f.publication.owner),{mode:0o600});
    const store=r.f.ownOfflineStore(openDurableSessionStore({filePath:r.f.databasePath}));
    const before=store.loadAll(),pointer=await readPublishedBaseline({managedRoot,projectUuid});
    const original=store.transitionProjectCheckpoints.bind(store);
    const interrupted={...store,transitionProjectCheckpoints(input){
      if(mode==="finish-pointer")original(input);
      throw Error("test interruption");
    }};
    await assert.rejects(executeOfflineTransitionPlan({store:interrupted,managedRoot,plan:result,
      ownerIdentity:r.f.publication.owner,publisherIdentity:r.f.publication.owner,approve:async()=>true}),/test interruption/);
    const fence=JSON.parse(await readFile(marker,"utf8"));
    const pending=store.listProjectTransitionJournals();
    const retained=store.loadAll();
    store.close();
    const cli=new URL("../src/forward-transition-recovery-cli.mjs",import.meta.url);
    const base=[(await import("node:url")).fileURLToPath(cli),r.f.databasePath,managedRoot,projectUuid];
    const inspect=()=>spawnSync(process.execPath,base,{encoding:"utf8",timeout:10000});
    const observed=inspect();
    assert.equal(observed.status,0,observed.stderr);
    const report=JSON.parse(observed.stdout);
    assert.equal(report.state,mode==="finish-pointer"?"committed_pointer_pending":"precommit_fence");
    assert.equal(report.transitionId,fence.transitionId);
    const ordinary=spawnSync(process.execPath,[(await import("node:url")).fileURLToPath(
      new URL("../src/inspect-transition-recovery-cli.mjs",import.meta.url)),r.f.databasePath,managedRoot],{encoding:"utf8",timeout:10000});
    assert.equal(ordinary.status,0,ordinary.stderr);
    const ordinaryReport=JSON.parse(ordinary.stdout);
    assert.equal(ordinaryReport.pendingTransitionCount,mode==="finish-pointer"?1:0);
    assert.deepEqual(ordinaryReport.forwardRecoveryReports,[Object.fromEntries(Object.entries(report).filter(([k])=>k!=="status"))]);
    assert.equal(report.editorResumePermitted,false);
    assert.equal(observed.stdout.includes(managedRoot),false);
    assert.equal(observed.stdout.includes(r.f.publication.owner.privateKey),false);
    assert.equal(spawnSync(process.execPath,[...base,mode,randomUUID(),"--all-writers-stopped"],{encoding:"utf8",timeout:10000}).status,1);
    async function attempt(approve){
      const child=spawn(process.execPath,[...base,mode,fence.transitionId,"--all-writers-stopped"],{stdio:["pipe","pipe","pipe"]});
      let stdout="",stderr="",review;
      child.stderr.on("data",b=>stderr+=b);
      const done=once(child,"close");
      t.after(async()=>{if(child.exitCode===null&&child.signalCode===null)child.kill();await done;});
      const started=new Promise((resolve,reject)=>{
        child.stdout.on("data",b=>{
          stdout+=b;
          if(!review&&stdout.includes("\n")){
            try{review=JSON.parse(stdout.split("\n")[0]).review;
              assert.equal(review.observationHash,report.observationHash);
              child.stdin.end(approve(review));resolve();}
            catch(e){reject(e);}
          }
        });
        done.then(([code])=>reject(Error("No review: "+code+" "+stderr)),reject);
      });
      await started;
      const [code]=await done;
      assert.equal(stdout.includes(managedRoot),false);
      assert.equal(stderr.includes(managedRoot),false);
      return {code,frames:stdout.trim().split("\n").map(JSON.parse)};
    }
    assert.equal((await attempt(()=>undefined)).frames.at(-1).status,"offline_transition_declined");
    const confirmation=review=>({review,allWritersStoppedAttested:true,completeRosterAttested:true});
    assert.equal((await attempt(review=>JSON.stringify(confirmation({...review,observationHash:"0".repeat(64)})))).code,1);
    assert.deepEqual(JSON.parse(await readFile(marker,"utf8")),fence);
    assert.deepEqual(await readPublishedBaseline({managedRoot,projectUuid}),pointer);
    const complete=await attempt(review=>JSON.stringify(confirmation(review)));
    assert.equal(complete.code,0);
    assert.equal(complete.frames.at(-1).editorResumePermitted,false);
    const recovered=r.f.ownOfflineStore(openDurableSessionStore({filePath:r.f.databasePath}));
    assert.deepEqual(recovered.loadAll(),mode==="finish-pointer"?retained:before);
    assert.deepEqual(recovered.listProjectTransitionJournals(),pending);
    if(mode==="finish-pointer"){
      assert.equal(complete.frames.at(-1).status,"offline_host_sqlite_candidate_selected");
      assert.equal((await readPublishedBaseline({managedRoot,projectUuid})).descriptorHash,candidate.descriptorHash);
      assert.deepEqual(JSON.parse(await readFile(marker,"utf8")),fence);
    }else{
      assert.equal(complete.frames.at(-1).status,"offline_uncommitted_transition_cancelled");
      await assert.rejects(readFile(marker),{code:"ENOENT"});
      assert.deepEqual(await readPublishedBaseline({managedRoot,projectUuid}),pointer);
    }
  });
}
