import { primitiveRequiresExtendedCollider, requiresExtendedColliderRows } from "../src/component-collider-compatibility.mjs";
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { once } from "node:events";
import { createServer as createHttpServer } from "node:http";
import { mkdir, stat, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { WebSocket } from "ws";
import { COLLIDER_TYPES } from "../src/component-collider-contract.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { ComponentCollaboration, componentSnapshotHash } from "../src/component-collaboration.mjs";
import { openDurableSessionStore } from "../src/durable-session-store.mjs";
import { DurableSessionRuntime } from "../src/durable-session-runtime.mjs";
import { hierarchyOperationFingerprint } from "../src/hierarchy-model.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { createDescriptor } from "../../project-peer/src/descriptor.mjs";
import { buildManifest } from "../../project-peer/src/manifest.mjs";
import { temporaryRoot, publicationFixture, cleanup } from "../../project-peer/test/helpers.mjs";

test("Coordinator closes the startup listener when durable epoch rotation rejects", async t => {
  const root = await temporaryRoot("teamforge-epoch-rotation-listener-");
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, componentProjectManagedRoot: root,
    durableSessionDatabasePath: path.join(root, "sessions.sqlite"),
    logger: { info() {}, warn() {}, error() {} },
  });
  t.after(async () => { await server.stop(); await cleanup(root); });
  const prepareRestore = DurableSessionRuntime.prototype.prepareRestore;
  const injected = new Error("test-only durable rotation failure");
  let reachedRotation = false;
  t.mock.method(DurableSessionRuntime.prototype, "prepareRestore", function () {
    t.mock.method(this.store, "rotateRestoredEpochs", () => {
      reachedRotation = true;
      throw injected;
    });
    return prepareRestore.call(this);
  });
  await assert.rejects(server.start(), error => error === injected);
  assert.equal(reachedRotation, true);
  assert.equal(server.httpServer.listening, false);
  assert.equal(server.httpServer.address(), null);
  assert.equal(server.connectionCount, 0);
  assert.equal(server.projectRegistryCount, 0);
});


test("Coordinator releases the bound port even if activation and database close both fail", async t => {
  const root = await temporaryRoot("teamforge-epoch-rotation-cleanup-");
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, componentProjectManagedRoot: root,
    durableSessionDatabasePath: path.join(root, "sessions.sqlite"),
    logger: { info() {}, warn() {}, error() {} },
  });
  const prepareRestore = DurableSessionRuntime.prototype.prepareRestore;
  const startupError = new Error("test-only activation failure");
  const closeError = new Error("test-only close failure");
  t.mock.method(DurableSessionRuntime.prototype, "prepareRestore", async function () {
    await prepareRestore.call(this);
    const close = this.store.close;
    this.store.close = () => { close(); throw closeError; };
    return () => { throw startupError; };
  });
  let boundPort;
  server.httpServer.once("listening", () => { boundPort = server.httpServer.address().port; });
  t.after(async () => { await server.stop(); await cleanup(root); });
  await assert.rejects(server.start(), error => {
    assert.strictEqual(error.cause, startupError);
    assert.deepEqual(error.errors, [startupError, closeError]);
    return true;
  });
  assert.ok(boundPort > 0);
  assert.equal(server.httpServer.address(), null);
  const proof = createHttpServer();
  proof.listen(boundPort, "127.0.0.1");
  await once(proof, "listening");
  await new Promise((resolve, reject) => proof.close(error => error ? reject(error) : resolve()));
});

test("bound Coordinator rejects health and WebSocket clients until durable activation", async t => {
  const root = await temporaryRoot("teamforge-epoch-rotation-ready-");
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, componentProjectManagedRoot: root,
    durableSessionDatabasePath: path.join(root, "sessions.sqlite"),
    logger: { info() {}, warn() {}, error() {} },
  });
  const registered = server.httpServer.once;
  let releaseBind;
  let bound;
  const didBind = new Promise(resolve => { bound = resolve; });
  t.mock.method(server.httpServer, "once", function (event, listener) {
    if (event !== "listening") return registered.call(this, event, listener);
    return registered.call(this, event, () => { releaseBind = listener; bound(this.address().port); });
  });
  const starting = server.start();
  t.after(async () => {
    releaseBind?.();
    await server.stop();
    await cleanup(root);
  });
  const port = await Promise.race([didBind, starting]);
  try {
    const health = await fetch(`http://127.0.0.1:${port}/health`, { signal: AbortSignal.timeout(3000) });
    assert.equal(health.status, 503);
    assert.deepEqual(await health.json(), { error: "server_not_ready" });
    await assert.rejects(openClient(`ws://127.0.0.1:${port}/ws`), /Unexpected server response: 503/);
    assert.equal(server.connectionCount, 0);
  } finally { releaseBind?.(); }
  await starting;
  const health = await fetch(`http://127.0.0.1:${port}/health`);
  assert.equal(health.status, 200);
  await health.json();
  const client = await openClient(`ws://127.0.0.1:${port}/ws`);
  await client.close();
});


test("stopping at bind leaves the durable restore uncommitted", async t => {
  const root = await temporaryRoot("teamforge-epoch-rotation-stop-");
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, componentProjectManagedRoot: root,
    durableSessionDatabasePath: path.join(root, "sessions.sqlite"),
    logger: { info() {}, warn() {}, error() {} },
  });
  const prepareRestore = DurableSessionRuntime.prototype.prepareRestore;
  const activate = t.mock.fn();
  t.mock.method(DurableSessionRuntime.prototype, "prepareRestore", async function () {
    const apply = await prepareRestore.call(this);
    return () => { activate(); apply(); };
  });
  let stopping;
  server.httpServer.once("listening", () => { stopping = server.stop(); });
  t.after(async () => { await server.stop(); await cleanup(root); });
  await assert.rejects(server.start(), { code: "server_stopping" });
  assert.ok(stopping, "the actual transport bound before shutdown");
  await stopping;
  assert.equal(activate.mock.callCount(), 0);
  assert.equal(server.httpServer.address(), null);
});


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
  maxSnapshotBytes, durable = false, subprocess = false, savedCapsule = false, enableRetirement = false, enablePrivateOfflinePause = false } = {}) {
  const extraOwner = prefabOwner ? signedExtraOwner.replace("m_PrefabInstance: {fileID: 0}","m_PrefabInstance: {fileID: 999}") : signedExtraOwner;
  const capsuleType = "UnityEngine.CapsuleCollider";
  const signedScene = savedCapsule
    ? Buffer.from(sceneBytes.toString().replace("!u!135 &21\nSphereCollider:", "!u!136 &21\nCapsuleCollider:")
      .replace("  m_Radius: 0.5\n", "  m_Radius: 0.5\n  m_Height: 2\n  m_Direction: 1\n"))
    : sceneBytes;
  const storedSceneBytes = empty ? emptyScene : Buffer.concat([signedScene, Buffer.from(extraOwner)]);
  const capsuleIdentity = {...components[1], typeName:capsuleType};
  const seedComponents = empty ? [] : savedCapsule ? [components[0],capsuleIdentity] : components;
  const seedProperties = empty ? [] : savedCapsule ? [
    ...properties.map(row => row.typeName === sphereType ? {...row,typeName:capsuleType} : row),
    {...capsuleIdentity,propertyPath:"m_Height",valueKind:"float",value:2},
    {...capsuleIdentity,propertyPath:"m_Direction",valueKind:"int32",value:1},
  ] : properties;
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
    enableComponentLedgerRetirement: enableRetirement, enablePrivateOfflinePause,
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
  t.after(async () => {
    await Promise.all(clients.map(client => client.close()));
    await server.stop();
    await cleanup(root);
  });
  const f = {
    get server() { return server; },
    publication, store, databasePath, serverOptions,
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
        presence = true, transform = true, property = true, sessionId = "m3-wire-session", expected = "hello_ack",
        surfaces = false, recovery = durable, requestedProjectId = projectId, renameRecovery, reparentRecovery, siblingRecovery, extended = property, objectSettings = false, activeState = false } = {}) {
      const client = await openClient(`ws://127.0.0.1:${address.port}${address.wsPath}`);
      clients.push(client);
      client.userId = userId;
      client.ack = await client.request(envelope("hello", {
        projectId:requestedProjectId, sessionId, userId, userName: userId, userColor: "#AABBCC",
        supportsPresence: presence, supportsTransformSync: transform, supportsHierarchySync: hierarchy,
        supportsProjectTransfer: true, supportsComponentPropertySync: property,
        supportsComponentStructureSync: capability, supportsPrimitiveTemplateSync: primitive,
        ...(extended ? {supportsExtendedCollider: true} : {}),
        ...(surfaces ? {supportsStockSurfaces: true} : {}),
        ...(activeState ? {supportsHierarchyActiveState: true} : {}),
        ...(objectSettings ? {supportsHierarchyObjectSettings: true} : {}),
        ...(recovery ? { supportsDurableSessionRecovery: true } : {}),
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
  assert.equal(value.properties.length, value.components.reduce((sum, row) => sum + COLLIDER_TYPES[row.typeName].length, 0));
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

test("M3 creates Capsule and Cylinder with the capsule Unity fits, and keeps its height and axis in range (#1143)",async t=>{
  const {f,a,initial}=await setup(t);
  const b=await f.connect("editor-b");await f.join(b);
  const capsule=await create(f,a,initial,{primitiveTemplate:"capsule-v1",name:"Capsule"});
  assert.equal(capsule.collider.typeName,"UnityEngine.CapsuleCollider");
  const values=(snapshot,componentId)=>Object.fromEntries(snapshot.properties.filter(row=>row.componentId===componentId)
    .map(row=>[row.propertyPath,[row.valueKind,row.value]]));
  // Unity fits the same capsule to its built-in Capsule and Cylinder meshes.
  const fitted={m_IsTrigger:["boolean",false],m_Center:["vector3",{x:0,y:0,z:0}],m_Radius:["float",0.5],
    m_Height:["float",2],m_Direction:["int32",1]};
  assert.deepEqual(values(capsule.topology,capsule.collider.componentId),fitted);
  assert.deepEqual((await topologyAfter(b,capsule.applied)).components,capsule.topology.components);
  const cylinder=await create(f,a,capsule.topology,{primitiveTemplate:"cylinder-v1",name:"Cylinder"});
  assert.equal(cylinder.collider.typeName,"UnityEngine.CapsuleCollider");
  assert.deepEqual(values(cylinder.topology,cylinder.collider.componentId),fitted);
  let current=cylinder.topology;
  await f.lock(a,capsule.message.objectId);
  current=await f.snapshot(a,current);
  for (const [path,value] of [["m_Height",3.5],["m_Direction",2]]) {
    const edited=await a.request(f.set(current,capsule.collider.componentId,path,value));
    assert.equal(edited.type,"component_property_applied",JSON.stringify(edited));
    current=await f.snapshot(a,current);
  }
  for (const [path,value] of [["m_Direction",3],["m_Direction",-1],["m_Direction",1.5],["m_Height",-1]])
    assertRefused(await a.request(f.set(current,capsule.collider.componentId,path,value)));
  const after=await f.snapshot(a,current);
  assert.deepEqual(values(after,capsule.collider.componentId).m_Height,["float",3.5]);
  assert.deepEqual(values(after,capsule.collider.componentId).m_Direction,["int32",2]);
  assert.deepEqual(values(after,cylinder.collider.componentId),fitted,"Editing one capsule leaves the other untouched.");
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
  const variants=[{primitiveTemplate:"torus-v1"},{primitiveTemplate:7},{primitiveTemplate:{type:"cube-v1"}},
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

test("M3 parented creation preserves local pose and exact sibling order, without bypassing parent authority", async t => {
  const {f,a,initial}=await setup(t);
  const b=await f.connect("editor-b");await f.join(b);
  const parent=gid(10);
  const other=logicalObject(999_999);
  assertRefused(await a.request(hierarchy(a,initial,"create_object",{parentObjectId:other})),/^missing_parent$/);
  await f.lock(b,parent);
  assertRefused(await a.request(hierarchy(a,initial,"create_object",{parentObjectId:parent})),/^parent_locked_by_other_user$/);
  await f.release(b,parent);
  assert.equal((await f.snapshot(a,initial)).serverRevision,initial.serverRevision);
  const first=await create(f,a,initial,{parentObjectId:parent,siblingIndex:0});
  const localPosition={x:1.25,y:-2,z:3.5};
  const second=await create(f,a,first.topology,{
    parentObjectId:parent,siblingIndex:0,primitiveTemplate:"sphere-v1",localPosition,
  });
  const changed=second.applied.changedObjects.map(({objectId,parentObjectId,siblingIndex,localPosition}) =>
    ({objectId,parentObjectId,siblingIndex,localPosition})).sort((x,y)=>x.siblingIndex-y.siblingIndex);
  assert.deepEqual(changed,[
    {objectId:second.message.objectId,parentObjectId:parent,siblingIndex:0,localPosition},
    {objectId:first.message.objectId,parentObjectId:parent,siblingIndex:1,localPosition:first.message.localPosition},
  ]);
  assert.equal(second.collider.typeName,sphereType);
  const observed=await b.next(value=>value.type==="hierarchy_applied" && value.operationId===second.message.operationId);
  assert.deepEqual(observed.changedObjects,second.applied.changedObjects);
  const observedTopology=await topologyAfter(b,observed);
  assert.deepEqual(observedTopology.components,second.topology.components);
});

test("deleting takes shared Colliders along, needs no lock of its own and respects a teammate's (#1143)",async t=>{
  const {f,a,initial}=await setup(t);
  const b=await f.connect("editor-b");await f.join(b);
  const cube=await create(f,a,initial);
  await f.lock(a,cube.message.objectId);
  const child=await create(f,a,cube.topology,{parentObjectId:cube.message.objectId,primitiveTemplate:"sphere-v1",name:"Child Sphere"});
  await f.lock(b,child.message.objectId);
  assertRefused(await a.request(deletion(a,child.topology,cube.message.objectId)),/^subtree_locked_by_other_user$/);
  let current=await f.snapshot(a,child.topology);
  assert.equal(current.serverRevision,child.topology.serverRevision);assert.deepEqual(current.components,child.topology.components);
  await f.release(b,child.message.objectId);await f.release(a,cube.message.objectId);
  const removed=await a.request(deletion(a,current,cube.message.objectId));
  assert.equal(removed.type,"hierarchy_applied",JSON.stringify(removed));
  assert.equal(removed.componentTopologyChanged,true);
  const deleted=await topologyAfter(b,removed);
  assert.deepEqual([...removed.deletedObjectIds].sort(),[cube.message.objectId,child.message.objectId].sort());
  assert.deepEqual(deleted.components,initial.components);
  assert.ok(deleted.tombstones.some(row=>row.componentId===cube.collider.componentId));
  assert.ok(deleted.tombstones.some(row=>row.componentId===child.collider.componentId));

  // An object of the saved Scene that has a Collider is no different.
  const saved=hierarchy(a,deleted,"delete_object",{objectId:gid(10)});
  assertRefused(await a.request(saved),/^component_structure_sync_required$/);
  const gone=await a.request(deletion(a,deleted,gid(10)));
  assert.equal(gone.type,"hierarchy_applied",JSON.stringify(gone));
  const after=await topologyAfter(b,gone);
  assert.deepEqual(after.components,initial.components.filter(row=>row.objectId!==gid(10)));
  assert.ok(after.tombstones.some(row=>row.objectId===gid(10)));
  assert.ok(after.properties.every(row=>row.objectId!==gid(10)));
  const late=await f.connect("editor-late");
  assertSnapshot(await f.join(late,after.serverRevision),{count:after.components.length});
});

test("a teammate moving something else refuses neither a new Cube nor its deletion (#1143)",async t=>{
  const {f,a,initial}=await setup(t);
  const b=await f.connect("editor-b");await f.join(b);
  await f.lock(b,gid(10));
  const drag=async x=>{
    const moved=await b.request(envelope("transform_update",{operationId:`drag-${++sequence}`,userId:b.userId,sceneId,objectId:gid(10),
      baseRevision:initial.serverRevision,localPosition:{x,y:0,z:0},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}}));
    assert.equal(moved.type,"transform_applied",JSON.stringify(moved));
    return moved.serverRevision;
  };
  // A sent both before it heard of the last move.
  const beforeCube=await drag(1);
  const cube=hierarchy(a,initial);
  const created=await a.request(cube);
  assert.equal(created.type,"hierarchy_applied",JSON.stringify(created));
  assert.equal(created.baseRevision,beforeCube);
  const topology=await topologyAfter(a,created);
  const collider=topology.components.find(row=>row.objectId===cube.objectId);
  await f.lock(a,cube.objectId);
  await drag(2);
  const edited=await a.request(f.set(await f.snapshot(a,topology),collider.componentId,"m_Center",{x:1,y:0,z:0}));
  assert.equal(edited.type,"component_property_applied",JSON.stringify(edited));
  assertRefused(await a.request(deletion(a,topology,cube.objectId)),/^stale_revision$/);
  await drag(3);
  const deleted=await a.request(deletion(a,edited,cube.objectId,{componentEpoch:topology.epoch}));
  assert.equal(deleted.type,"hierarchy_applied",JSON.stringify(deleted));
  assert.deepEqual((await topologyAfter(b,deleted)).components,initial.components);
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

test("occupied Coordinator port does not change an acknowledged durable session", async t => {
  const f = await fixture(t, { empty: true, durable: true });
  const editor = await f.connect();
  assert.equal(await f.bootstrap(editor), 0);
  const initial = await f.join(editor, 0);
  const cube = await create(f, editor, initial);
  await f.stop();

  const scope = { projectId, projectUuid, sessionId: "m3-wire-session" };
  function readSaved() {
    const store = openDurableSessionStore({ filePath: f.databasePath });
    try {
      return {
        session: store.load(scope),
        receipt: store.findOperation({ scope, epoch: editor.ack.authorityEpoch,
          operationId: cube.message.operationId, userId: editor.userId,
          fingerprint: hierarchyOperationFingerprint(cube.message) }),
      };
    } finally { store.close(); }
  }
  const before = readSaved();
  assert.equal(before.session.epoch, editor.ack.authorityEpoch);
  assert.equal(before.receipt.revision, cube.applied.serverRevision);

  const blocker = createHttpServer();
  blocker.listen(0, "127.0.0.1");
  await once(blocker, "listening");
  async function releasePort() {
    if (blocker.listening) await new Promise((resolve, reject) =>
      blocker.close(error => error ? reject(error) : resolve()));
  }
  t.after(releasePort);
  const config = f.serverOptions;
  const candidate = createTeamForgeServer({
    ...config, port: blocker.address().port,
    logger: { info() {}, warn() {}, error() {} },
  });
  t.after(() => candidate.stop());
  await assert.rejects(candidate.start(), { code: "EADDRINUSE" });
  assert.equal(candidate.httpServer.listening, false);
  const afterFailure = openDurableSessionStore({ filePath: f.databasePath });
  try { assert.equal(afterFailure.load(scope).epoch, before.session.epoch); }
  finally { afterFailure.close(); }
  assert.deepEqual(readSaved(), before);
  await releasePort();
  const address = await candidate.start();
  const health = await fetch(`http://127.0.0.1:${address.port}${address.healthPath}`);
  assert.equal(health.status, 200);
  await health.json();
  await candidate.stop();

  const persisted = openDurableSessionStore({ filePath: f.databasePath });
  try {
    const after = persisted.load(scope);
    assert.notEqual(after.epoch, before.session.epoch);
    assert.equal(after.revision, before.session.revision);
    assert.deepEqual(after.checkpoint, before.session.checkpoint);
    assert.deepEqual(persisted.findOperation({ scope, epoch: before.session.epoch,
      operationId: cube.message.operationId, userId: editor.userId,
      fingerprint: hierarchyOperationFingerprint(cube.message) }), before.receipt);
  } finally { persisted.close(); }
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
  await f.stop();

  const stored = openDurableSessionStore({ filePath: f.databasePath });
  const scope = { projectId, sessionId: "m3-wire-session", projectUuid };
  try {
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

test("legacy Hierarchy Editor can collaborate on Cube but defers extended primitives until it leaves", async t => {
  const f = await fixture(t, { empty: true, durable: true });
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a, 0);
  const old = await f.connect("legacy-editor", { extended: false });
  assert.equal(Object.hasOwn(old.ack, "extendedColliderEnabled"), false);
  await f.join(old, 0);
  const cube = await create(f, a, initial);
  assert.deepEqual((await topologyAfter(old, cube.applied)).components, cube.topology.components);
  for (const primitiveTemplate of ["capsule-v1", "cylinder-v1"]) {
    const intent = hierarchy(a, cube.topology, "create_object", {primitiveTemplate, name:primitiveTemplate});
    assertRefused(await a.request(intent), /extended_collider_editor_required/);
    assert.equal((await f.snapshot(a, cube.topology)).serverRevision, cube.topology.serverRevision);
    assert.equal(old.frames.some(frame => frame.operationId === intent.operationId), false);
  }
  const presenceDeparture = a.next(frame => frame.type === "user_left" && frame.userId === old.userId);
  await old.close();
  await presenceDeparture;
  const made = await create(f, a, cube.topology, {primitiveTemplate:"cylinder-v1", name:"Cylinder"});
  const late = await f.connect("legacy-late", { extended: false, expected: "error" });
  assert.equal(late.ack.code, "extended_collider_editor_required");
  assert.deepEqual(late.frames.map(frame => frame.type), ["error"]);
  const newEditor = await f.connect("compatible-late");
  const observed = await f.join(newEditor, made.topology.serverRevision, {components:[],properties:[]});
  assert.deepEqual(observed.components, made.topology.components);
});

test("an explicitly retired non-durable Collider ledger leaves native templates guarded", async t => {
  const f = await fixture(t, { empty:true, enableRetirement:true });
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a,0);
  const native = await create(f,a,initial,{primitiveTemplate:"capsule-v1",name:"Native Capsule"});
  const current = await f.snapshot(a,native.topology);
  const retired = await a.request(envelope("component_ledger_retire", {
    sceneId, epoch:current.epoch, serverRevision:current.serverRevision, snapshotHash:current.snapshotHash, confirm:"retire_ledger",
  }));
  assert.equal(retired.type,"component_ledger_retired",JSON.stringify(retired));
  const old = await f.connect("legacy-after-retirement",{extended:false,expected:"error"});
  assert.equal(old.ack.code,"extended_collider_editor_required");
  const newer = await f.connect("typed-after-retirement");
  const hierarchy = await newer.next(frame=>frame.type==="hierarchy_snapshot");
  assert.equal(hierarchy.objects.find(row=>row.objectId===native.message.objectId)?.primitiveTemplate,"capsule-v1");
});

test("a signed Capsule baseline waits for every Hierarchy Editor to negotiate the type", async t => {
  const f = await fixture(t, { savedCapsule:true, durable:true });
  const a = await f.connect();
  await f.bootstrap(a);
  const old = await f.connect("legacy-before-signed-seed", {extended:false});
  const denied = await f.join(a,0);
  assertRefused(denied, /extended_collider_editor_required/);
  assert.equal(old.frames.some(frame => frame.type === "component_scene_required"), false);
  const departed = a.next(frame => frame.type === "user_left" && frame.userId === old.userId);
  await old.close();
  await departed;
  const seeded = await f.join(a,0);
  assertSnapshot(seeded,{count:2});
  assert.equal(seeded.components.find(row => row.componentId === gid(21)).typeName, "UnityEngine.CapsuleCollider");
  assert.equal(seeded.properties.find(row => row.componentId === gid(21) && row.propertyPath === "m_Direction").value,1);
});

test("Capsule and Cylinder both keep the typed capability requirement after deletion and restart", async t => {
  const f = await fixture(t, { empty: true, durable: true });
  const a = await f.connect();
  await f.bootstrap(a);
  const initial = await f.join(a, 0);
  const cube = await create(f, a, initial);
  assert.equal(requiresExtendedColliderRows(cube.topology), false);
  assert.equal(primitiveRequiresExtendedCollider("cube-v1"), false);
  assert.equal(primitiveRequiresExtendedCollider("sphere-v1"), false);
  let snapshot = cube.topology;
  const deleted = [];
  for (const primitiveTemplate of ["capsule-v1", "cylinder-v1"]) {
    assert.equal(primitiveRequiresExtendedCollider(primitiveTemplate), true, primitiveTemplate);
    const created = await create(f, a, snapshot, { primitiveTemplate, name: primitiveTemplate });
    assert.equal(requiresExtendedColliderRows({ components: created.topology.components }), true, primitiveTemplate);
    await f.lock(a, created.message.objectId);
    snapshot = await f.snapshot(a, created.topology);
    const removed = await a.request(deletion(a, snapshot, created.message.objectId));
    assert.equal(removed.type, "hierarchy_applied");
    deleted.push(created.collider.componentId);
    snapshot = await f.snapshot(a, created.topology);
    assert.equal(requiresExtendedColliderRows({ components: snapshot.components, properties: snapshot.properties }), false);
    assert.equal(requiresExtendedColliderRows({ tombstones: snapshot.tombstones }), true, primitiveTemplate);
  }
  await f.stop();
  const persisted = openDurableSessionStore({ filePath: f.databasePath });
  try {
    const stored = persisted.load({ projectId, sessionId: "m3-wire-session", projectUuid });
    assert.equal(requiresExtendedColliderRows(stored.checkpoint.components.collider), true);
  } finally {
    persisted.close();
  }
  await f.restart();
  const old = await f.connect("legacy-editor", { extended: false, expected: "error" });
  assert.equal(old.ack.code, "extended_collider_editor_required");
  const b = await f.connect("editor-a");
  assert.equal(b.ack.extendedColliderEnabled, true);
  const recovered = await f.join(b, snapshot.serverRevision, { components: [], properties: [] });
  assert.equal(requiresExtendedColliderRows(recovered), true);
  assert.deepEqual(recovered.tombstones.map(row => row.componentId).sort(), deleted.sort());
});

test("M4 restores a Scene holding Box and Capsule Colliders, with each type's own property rows (#1143)", async t => {
  const f = await fixture(t, { empty: true, durable: true });
  const a = await f.connect();
  assert.equal(await f.bootstrap(a), 0);
  const initial = await f.join(a, 0);
  const cube = await create(f, a, initial);
  const capsule = await create(f, a, cube.topology, { primitiveTemplate: "capsule-v1", name: "Capsule" });
  await f.lock(a, capsule.message.objectId);
  let current = await f.snapshot(a, capsule.topology);
  const tilted = await a.request(f.set(current, capsule.collider.componentId, "m_Direction", 0));
  assert.equal(tilted.type, "component_property_applied", JSON.stringify(tilted));
  current = await f.snapshot(a, current);
  assert.equal(current.properties.length, 3 + 5);

  await f.restart();
  const b = await f.connect("editor-a");
  assert.equal(b.ack.durableSessionId, a.ack.durableSessionId);
  const recovered = await f.join(b, current.serverRevision, { components: [], properties: [] });
  assertSnapshot(recovered, { count: 2 });
  assert.deepEqual(recovered.components, current.components);
  assert.deepEqual(recovered.properties, current.properties);
  assert.deepEqual(recovered.properties.find(row => row.componentId === capsule.collider.componentId &&
    row.propertyPath === "m_Direction")?.value, 0);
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
  const { port, healthPath } = await f.server.start();
  const healthUrl = `http://127.0.0.1:${port}${healthPath}`;
  const get = await fetch(healthUrl);
  assert.equal(get.status, 503);
  assert.deepEqual(await get.json(), { error: "durable_storage_unavailable" });
  const head = await fetch(healthUrl, { method: "HEAD" });
  assert.equal(head.status, get.status);
  for (const name of ["content-type", "cache-control", "content-length", "x-content-type-options"]) {
    assert.ok(get.headers.get(name), `GET response includes ${name}`);
    assert.equal(head.headers.get(name), get.headers.get(name));
  }
  assert.equal(await head.text(), "");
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


test("a durable Editor frozen by an announced signed Baseline keeps local work but loses lock and writes (#652)", async t => {
  const f = await fixture(t, { durable: true });
  const editor = await f.connect("frozen-editor");
  const baseRevision = await f.bootstrap(editor);
  const current = f.publication.descriptor;
  const wire = descriptor => {
    const { descriptorSchemaVersion: _schema, projectId: _project, ...rest } = descriptor;
    return rest;
  };
  const announce = (client, descriptor, requestId) => envelope("project_peer_announce", {
    ...wire(descriptor), userId: client.userId, requestId,
    completeBaseline: false, availableChunkCount: 0, totalChunkCount: 1,
    endpoint: "http://127.0.0.1:1234", transferToken: "only-a-test-token", ownerProofSignature: "",
  });
  assert.equal((await editor.request(announce(editor, current, "frozen-announce-current"))).type,
    "project_peer_joined");
  await f.lock(editor);

  // A same-revision signed Baseline whose manifest differs is not the published
  // one: the Editor is told to sync and its already-held authority is retired.
  await writeFile(path.join(f.publication.projectRoot, "Assets", "Frozen.txt"), "different source\n");
  const { manifest } = await buildManifest({ projectRoot: f.publication.projectRoot,
    projectUuid, baselineRevision: current.baselineRevision, chunkSize: f.publication.manifest.chunkSize,
    store: f.publication.store });
  const different = createDescriptor({ projectId, projectUuid, baselineRevision: current.baselineRevision,
    manifestHash: manifest.manifestHash, unityVersion: current.unityVersion, ownerIdentity: f.publication.owner });
  const update = announce(editor, different, "frozen-announce-different");
  const warned = editor.next(frame => frame.type === "project_sync_required" && frame.requestId === update.requestId);
  editor.send(update);
  assert.equal((await warned).reason, "manifest_mismatch");
  const revoked = await editor.next(frame => frame.type === "lock_released" && frame.objectId === gid(10));
  assert.equal(revoked.reason, "project_baseline_mismatch");
  assert.equal(revoked.previousOwnerConnectionId, editor.ack.connectionId);

  const editorMove = (baseRevisionValue, x) => envelope("transform_update", {
    userId: editor.userId, authorityEpoch: editor.ack.authorityEpoch, sceneId, objectId: gid(10),
    operationId: `frozen-move-${++sequence}`, baseRevision: baseRevisionValue,
    localPosition: { x, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  });
  const refused = await editor.request(editorMove(baseRevision, 4));
  assert.equal(refused.code, "project_sync_required");
  assert.match(refused.message, /manifest_mismatch/u);
  assert.match(refused.message, /Local unconfirmed work is kept/u);

  // A current Editor joins late, announces the published Baseline, takes the
  // very object the frozen Editor held and commits against it.
  const peer = await f.connect("current-editor");
  assert.equal((await peer.request(announce(peer, current, "current-announce"))).type, "project_peer_joined");
  await f.lock(peer);
  const applied = await peer.request(envelope("transform_update", {
    userId: peer.userId, authorityEpoch: peer.ack.authorityEpoch, sceneId, objectId: gid(10),
    operationId: `current-move-${++sequence}`, baseRevision,
    localPosition: { x: 5, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  }));
  assert.equal(applied.type, "transform_applied");
  assert.equal(applied.serverRevision, baseRevision + 1);

  // The frozen Editor is admitted again only by announcing the published Baseline.
  assert.equal((await editor.request(announce(editor, current, "frozen-announce-recovered"))).type,
    "project_peer_updated");
  await f.lock(editor, gid(11));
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

test("signed native session negotiates object settings and typed Collider independently", async t => {
  const f = await fixture(t, {empty:true, durable:true});
  const a = await f.connect("dual-creator", {objectSettings:true});
  assert.equal(a.ack.extendedColliderEnabled,true);
  assert.equal(a.ack.hierarchyObjectSettingsEnabled,true);
  await f.bootstrap(a);
  const initial = await f.join(a, 0);
  const typed = await create(f,a,initial,{primitiveTemplate:"capsule-v1",name:"Dual Capsule"});
  const settings = hierarchy(a,typed.topology,"create_object",{primitiveTemplate:undefined,componentEpoch:undefined,name:"Visible Layer",tag:"Player",layer:8,staticFlags:4});
  const changed = await a.request(settings);
  assert.equal(changed.type,"hierarchy_applied",JSON.stringify(changed));
  const notTyped = await f.connect("settings-only",{extended:false,objectSettings:true,expected:"error"});
  const notSettings = await f.connect("typed-only",{objectSettings:false,expected:"error"});
  assert.equal(notTyped.ack.code,"extended_collider_editor_required");
  assert.equal(notSettings.ack.code,"hierarchy_object_settings_upgrade_required");
  assert.deepEqual(notTyped.frames.map(x=>x.type),["error"]);
  assert.deepEqual(notSettings.frames.map(x=>x.type),["error"]);
  const b = await f.connect("dual-reader",{objectSettings:true});
  const state = await b.next(x=>x.type==="hierarchy_snapshot");
  const marked = state.objects.find(x=>x.objectId===settings.objectId);
  assert.deepEqual([marked.tag,marked.layer,marked.staticFlags],["Player",8,4]);
  assert.equal(state.objects.find(x=>x.objectId===typed.message.objectId).primitiveTemplate,"capsule-v1");
  const snapshot = await f.join(b,changed.serverRevision,{components:[],properties:[]});
  assert.equal(snapshot.type,"component_snapshot",JSON.stringify(snapshot));
  assert.equal(snapshot.components[0].typeName,"UnityEngine.CapsuleCollider");
  // Restart from the true on-disk checkpoint rather than reusing live
  // member capability state. Both independently incompatible peers must
  // receive only their negotiation error before any authoritative snapshot.
  await f.restart();
  const oldAfter = await f.connect("settings-only-after-restart",{extended:false,objectSettings:true,expected:"error"});
  const noSettingsAfter = await f.connect("typed-only-after-restart",{objectSettings:false,expected:"error"});
  assert.equal(oldAfter.ack.code,"extended_collider_editor_required");
  assert.equal(noSettingsAfter.ack.code,"hierarchy_object_settings_upgrade_required");
  assert.deepEqual(oldAfter.frames.map(x=>x.type),["error"]);
  assert.deepEqual(noSettingsAfter.frames.map(x=>x.type),["error"]);
  const modernAfter = await f.connect("modern-after-restart",{objectSettings:true});
  assert.equal(modernAfter.ack.durableSessionId,a.ack.durableSessionId);
  assert.notEqual(modernAfter.ack.authorityEpoch,a.ack.authorityEpoch);
  const hierarchyAfter = await modernAfter.next(frame=>frame.type==="hierarchy_snapshot");
  assert.equal(hierarchyAfter.objects.find(x=>x.objectId===typed.message.objectId)?.primitiveTemplate,"capsule-v1");
  const restoredSettings = hierarchyAfter.objects.find(x=>x.objectId===settings.objectId);
  assert.deepEqual([restoredSettings.tag,restoredSettings.layer,restoredSettings.staticFlags],["Player",8,4]);
  const restored = await f.join(modernAfter,changed.serverRevision,{components:[],properties:[]});
  assert.deepEqual(restored.components,snapshot.components);
  assert.deepEqual(restored.properties,snapshot.properties);
});


test("M3 inactive native copies keep their own Collider, parent and checkbox through restart (#1143)", async t => {
  const f = await fixture(t, {empty:true, durable:true});
  const modern = {activeState:true, objectSettings:true};
  const a = await f.connect("inactive-creator", modern);
  assert.equal(a.ack.hierarchyActiveStateEnabled,true);
  await f.bootstrap(a);
  let snapshot = await f.join(a, 0);
  const old = await f.connect("legacy-active", {objectSettings:true});
  await f.join(old, 0);
  const fields = { activeState:"inactive", parentObjectId:gid(10), tag:"Untagged", layer:0, staticFlags:0 };
  const blocked = hierarchy(a, snapshot, "create_object", fields);
  assertRefused(await a.request(blocked), /hierarchy_active_state_peer_unsupported/);
  assert.equal((await f.snapshot(a,snapshot)).serverRevision, snapshot.serverRevision);
  assert.equal(old.frames.some(x=>x.operationId===blocked.operationId),false);
  const departure = a.next(x=>x.type==="user_left" && x.userId===old.userId);
  await old.close();
  await departure;
  const b = await f.connect("inactive-peer", modern);
  await f.join(b, 0);
  const made = [];
  for (const primitiveTemplate of ["cube-v1","sphere-v1","capsule-v1","cylinder-v1"]) {
    const copy = await create(f,a,snapshot,{...fields,primitiveTemplate,name:"Duplicate",siblingIndex:made.length});
    const receipt = await b.next(x=>x.type==="hierarchy_applied" && x.operationId===copy.message.operationId);
    const record = receipt.changedObjects.find(x=>x.objectId===copy.message.objectId);
    assert.deepEqual([record.activeState,record.primitiveTemplate,record.parentObjectId,record.siblingIndex],
      ["inactive",primitiveTemplate,gid(10),made.length]);
    assert.deepEqual((await topologyAfter(b,receipt)).components,copy.topology.components);
    assertRefused(await a.request({...copy.message,requestId:"wrong-state-"+made.length,activeState:"active"}), /operation|reus|fingerprint/);
    snapshot = copy.topology;
    made.push(copy);
  }
  await f.restart();
  const legacy = await f.connect("legacy-after", {objectSettings:true,expected:"error"});
  assert.equal(legacy.ack.code,"hierarchy_active_state_upgrade_required");
  assert.deepEqual(legacy.frames.map(x=>x.type),["error"]);
  const late = await f.connect("inactive-late",modern);
  const state = await late.next(x=>x.type==="hierarchy_snapshot");
  const after = await f.join(late,snapshot.serverRevision,{components:[],properties:[]});
  assert.equal(after.components.length,4);
  for (const {message,collider} of made) {
    const record = state.objects.find(x=>x.objectId===message.objectId);
    assert.deepEqual([record.activeState,record.primitiveTemplate,record.parentObjectId,record.siblingIndex],
      ["inactive",message.primitiveTemplate,gid(10),message.siblingIndex]);
    assert.deepEqual(after.components.find(x=>x.objectId===message.objectId),collider);
  }
});

test("configured native primitive duplicate keeps GameObject settings and Collider through restart (#1143)", async t => {
  const f = await fixture(t, {empty:true, durable:true});
  const modern = {activeState:true, objectSettings:true};
  const a = await f.connect("configured-creator", modern);
  await f.bootstrap(a);
  const initial = await f.join(a, 0);
  const legacy = await f.connect("no-settings", {activeState:true});
  await f.join(legacy, 0);
  const fields = {activeState:"inactive", tag:"Player", layer:2, staticFlags:4,
    parentObjectId:gid(10), siblingIndex:0, primitiveTemplate:"cylinder-v1"};
  const blocked = hierarchy(a, initial, "create_object", fields);
  assertRefused(await a.request(blocked), /hierarchy_object_settings_peer_unsupported/);
  assert.equal((await f.snapshot(a, initial)).serverRevision, initial.serverRevision);
  assert.equal(legacy.frames.some(x=>x.operationId===blocked.operationId), false);
  const departure = a.next(x=>x.type==="user_left" && x.userId===legacy.userId);
  await legacy.close();
  await departure;
  const b = await f.connect("configured-peer", modern);
  await f.join(b, 0);
  const copy = await create(f, a, initial, fields);
  const applied = await b.next(x=>x.type==="hierarchy_applied" && x.operationId===copy.message.operationId);
  const assertConfigured = rows => {
    const row = rows.find(x=>x.objectId===copy.message.objectId);
    for (const [key, value] of Object.entries(fields)) assert.equal(row[key], value, key);
  };
  assertConfigured(applied.changedObjects);
  assert.deepEqual((await topologyAfter(b,applied)).components, [copy.collider]);
  for (const change of [{tag:"Untagged"},{layer:0},{staticFlags:0}]) {
    assertRefused(await a.request({...copy.message, requestId:"drift-"+Object.keys(change)[0], ...change}),
      /operation|reus|fingerprint/);
  }
  await f.restart();
  const old = await f.connect("no-settings-after", {activeState:true,expected:"error"});
  assert.equal(old.ack.code,"hierarchy_object_settings_upgrade_required");
  const late = await f.connect("configured-late",modern);
  assertConfigured((await late.next(x=>x.type==="hierarchy_snapshot")).objects);
  const after = await f.join(late,copy.topology.serverRevision,{components:[],properties:[]});
  assert.deepEqual(after.components,[copy.collider]);
});

test("native insertion shifts an existing sibling without changing its agreed built-in settings", async t => {
  const f=await fixture(t,{empty:true,durable:true});
  const modern={activeState:true,objectSettings:true};
  const a=await f.connect("sibling-creator",modern);
  await f.bootstrap(a);
  const initial=await f.join(a,0);
  const existing=await create(f,a,initial,{parentObjectId:gid(10),siblingIndex:0,tag:"Player",layer:2,staticFlags:4,activeState:"inactive"});
  const first=existing.applied.changedObjects.find(row=>row.objectId===existing.message.objectId);
  const b=await f.connect("sibling-peer",modern);
  await f.join(b,existing.topology.serverRevision);
  const next=await create(f,a,existing.topology,{parentObjectId:gid(10),siblingIndex:0,name:"Ahead"});
  const peerReceipt=await b.next(frame=>frame.type==="hierarchy_applied" && frame.operationId===next.message.operationId);
  for (const frame of [next.applied,peerReceipt]) {
    assert.equal(frame.changedObjects.length,2);
    const shifted=frame.changedObjects.find(row=>row.objectId===existing.message.objectId);
    assert.deepEqual(shifted,{...first,siblingIndex:1,hierarchyRevision:next.topology.serverRevision});
  }
  assert.equal(next.topology.components.length,2);
  assert.deepEqual(next.topology.components.find(row=>row.objectId===existing.message.objectId),existing.collider);
});

test("Built-in surfaces negotiate across the entire Hierarchy without changing legacy Cube sessions", async t => {
  const f = await fixture(t, {empty:true});
  const a = await f.connect("new", {surfaces:true});
  assert.equal(a.ack.stockSurfacesEnabled, true);
  await f.bootstrap(a);
  const initial = await f.join(a);
  const legacy = await f.connect("legacy");
  assert.equal(Object.hasOwn(legacy.ack, "stockSurfacesEnabled"), false);
  // Even an Editor waiting for Scene admission receives Hierarchy broadcasts.
  const intent = hierarchy(a, initial, "create_object", {primitiveTemplate:"plane-v1"});
  assertRefused(await a.request(intent), /stock_surface_editor_required/);
  assert.equal((await f.snapshot(a, initial)).serverRevision, initial.serverRevision);
  assert.equal(legacy.frames.some(frame => frame.operationId === intent.operationId), false);
  await f.join(legacy);
  assertRefused(await legacy.request(hierarchy(legacy, initial, "create_object", {primitiveTemplate:"quad-v1"})),
    /stock_surface_editor_required/);
  const cube = await create(f, legacy, initial);
  assert.deepEqual((await topologyAfter(a, cube.applied)).components, cube.topology.components);
  const invalid = await f.connect("missing-dependency", {surfaces:true, primitive:false, expected:"error"});
  assert.equal(invalid.ack.code, "invalid_hello");
});

test("stock Plane and Quad survive a Coordinator crash, reconnect and deletion without phantom geometry", async t => {
  const f = await fixture(t, {empty:true, durable:true, subprocess:true});
  const modern = {surfaces:true, activeState:true, objectSettings:true};
  const a = await f.connect("creator", modern);
  await f.bootstrap(a);
  let snapshot = await f.join(a);
  const b = await f.connect("observer", modern);
  await f.join(b);
  const templates = new Map();
  let last;
  for (const primitiveTemplate of ["plane-v1", "quad-v1"]) {
    const intent = hierarchy(a, snapshot, "create_object", {primitiveTemplate,
      name:"Renamed surface", parentObjectId:gid(10), siblingIndex:templates.size,
      tag:"Player", layer:2, staticFlags:4, activeState:"inactive"});
    const applied = await a.request(intent);
    assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
    const peer = await b.next(x => x.type === "hierarchy_applied" && x.operationId === intent.operationId);
    assert.deepEqual(peer.changedObjects, applied.changedObjects);
    const row = peer.changedObjects.find(x => x.objectId === intent.objectId);
    for (const key of ["primitiveTemplate","parentObjectId","name","siblingIndex","activeState","tag","layer","staticFlags","localScale"])
      assert.deepEqual(row[key], intent[key]);
    templates.set(intent.objectId, row);
    snapshot = await topologyAfter(a, applied);
    assert.deepEqual(await topologyAfter(b, peer), snapshot);
    assertOrdered(b, intent.operationId, peer.serverRevision);
    assert.equal(snapshot.structureRevision, applied.serverRevision);
    assert.deepEqual(snapshot.components, []);
    assert.deepEqual(snapshot.properties, []);
    const replay = await a.request({...intent, requestId:"replay-"+primitiveTemplate});
    assert.equal(replay.replayed, true);
    assert.deepEqual(await topologyAfter(a, replay), snapshot);
    assertRefused(await a.request({...intent, requestId:"conflict-"+primitiveTemplate, name:"Other"}), /operation_id_conflict/);
    last = intent;
  }
  await f.crash();
  await f.restart();
  const old = await f.connect("legacy-late", {activeState:true, objectSettings:true, expected:"error"});
  assert.equal(old.ack.code, "stock_surface_editor_required");
  assert.deepEqual(old.frames.map(x => x.type), ["error"]);
  const resumed = await f.connect("creator", modern);
  assert.notEqual(resumed.ack.authorityEpoch, a.ack.authorityEpoch);
  const restored = await resumed.next(x => x.type === "hierarchy_snapshot");
  for (const [id,row] of templates) assert.deepEqual(restored.objects.find(x => x.objectId === id), row);
  snapshot = await f.join(resumed, snapshot.serverRevision);
  assertSnapshot(snapshot, {count:0});
  assertRefused(await resumed.request({...last,requestId:"old-epoch"}),/authority_epoch_mismatch/);
  for (const objectId of templates.keys()) {
    const removed = await resumed.request(deletion(resumed, snapshot, objectId));
    assert.deepEqual(removed.deletedObjectIds, [objectId]);
    snapshot = await topologyAfter(resumed, removed);
    assert.deepEqual(snapshot.tombstones, []);
    assertRefused(await resumed.request(hierarchy(resumed, snapshot, "create_object", {objectId})), /identity|reuse|retired|tombstone|deleted/);
  }
  const late = await f.connect("legacy-after-delete", {activeState:true, objectSettings:true});
  const current = await late.next(x => x.type === "hierarchy_snapshot");
  assert.equal(current.objects.some(row => templates.has(row.objectId)), false);
  for (const id of templates.keys()) assert(current.tombstones.some(row => row.objectId === id));
});

test("a returning legacy Editor never receives retired stock surfaces through a saved rename receipt", async t => {
  const f = await fixture(t, {empty:true});
  const a = await f.connect("former-owner", {surfaces:true});
  await f.bootstrap(a);
  const initial = await f.join(a);
  const createPlane = hierarchy(a, initial, "create_object", {primitiveTemplate:"plane-v1"});
  const applied = await a.request(createPlane);
  const plane = await topologyAfter(a, applied);
  const objectId = createPlane.objectId;
  await f.lock(a, objectId);
  const rename = hierarchy(a, plane, "rename_object", {objectId, name:"Courtyard"});
  const renamed = await a.request(rename);
  assert.equal(renamed.changedObjects[0].primitiveTemplate, "plane-v1");
  const removed = await a.request(deletion(a, renamed, objectId, {componentEpoch:plane.epoch}));
  const after = await topologyAfter(a, removed);
  await a.close();
  const older = await f.connect("former-owner");
  assertSnapshot(await f.join(older, after.serverRevision), {count:0});
  assertRefused(await older.request({...rename, requestId:"old-rename-receipt"}), /stock_surface_editor_required/);
  assert.equal(older.frames.some(frame => JSON.stringify(frame).includes("plane-v1")), false);
});

test("M5 owner-local offline pause preserves acknowledged A, refuses new A members and resumes only on matching cancel", async t => {
  const f = await fixture(t, {empty:true,durable:true,enablePrivateOfflinePause:true});
  const cut = {projectId,descriptorHash:f.publication.descriptor.descriptorHash};
  const a = await f.connect("editor-a");
  const revision = await f.bootstrap(a);
  const move = (client,baseRevision,x,operationId) => client.request(envelope("transform_update", {
    userId:client.userId,authorityEpoch:client.ack.authorityEpoch,sceneId,objectId:gid(10),
    operationId,baseRevision,localPosition:{x,y:2,z:3},localRotation:{x:0,y:0,z:0,w:1},
    localScale:{x:1,y:1,z:1},
  }));
  await f.lock(a);
  const first = await move(a,revision,17,"pause-before-edit");
  assert.equal(first.type,"transform_applied",JSON.stringify(first));
  assert.throws(()=>f.server.preparePrivateOfflinePause(cut),{code:"private_pause_project_busy"});
  await a.close();
  const drain = async () => {
    const end = Date.now()+2000;
    while (f.server.connectionCount && Date.now()<end) await new Promise(r=>setTimeout(r,5));
    assert.equal(f.server.connectionCount,0);
  };
  await drain();
  assert.throws(()=>f.server.preparePrivateOfflinePause({...cut,descriptorHash:"f".repeat(64)}),{code:"private_pause_checkpoint_mismatch"});
  const pause = f.server.preparePrivateOfflinePause(cut);
  assert.equal(pause.checkpoints.length,1);
  assert.equal(pause.checkpoints[0].revision,first.serverRevision);
  assert.equal(pause.checkpoints[0].epoch,a.ack.authorityEpoch);
  assert.equal(pause.checkpoints[0].lineageId,a.ack.durableSessionId);
  assert.match(pause.checkpoints[0].checksum,/^[a-f0-9]{64}$/);
  assert.equal(pause.commitPermitted,false);
  assert.equal(pause.editorResumePermitted,false);
  assert.throws(()=>f.server.preparePrivateOfflinePause(cut),{code:"private_pause_exists"});
  for (const opts of [{},{hierarchy:false,property:false,presence:false,transform:false,capability:false,primitive:false}]) {
    const blocked = await f.connect("blocked",{...opts,expected:"error"});
    assert.equal(blocked.ack.code,"private_project_paused");
    await blocked.close();
  }
  const unrelated = await f.connect("other",{requestedProjectId:"other-project"});
  assert.equal(unrelated.ack.type,"hello_ack");
  await unrelated.close();
  assert.equal(f.server.cancelPrivateOfflinePause({...cut,token:"wrong"}),false);
  assert.equal(f.server.cancelPrivateOfflinePause({...cut,token:pause.token}),true);
  assert.equal(f.server.cancelPrivateOfflinePause({...cut,token:pause.token}),false);
  await drain();
  const resumed = await f.connect("editor-a");
  assert.equal(resumed.ack.authorityEpoch,a.ack.authorityEpoch);
  assert.equal(resumed.ack.durableSessionId,a.ack.durableSessionId);
  const snapshot = await resumed.next(m=>m.type==="transform_snapshot");
  assert.equal(snapshot.transforms.find(m=>m.objectId===gid(10)).localPosition.x,17);
  await f.lock(resumed);
  const second = await move(resumed,first.serverRevision,31,"pause-after-edit");
  assert.equal(second.type,"transform_applied",JSON.stringify(second));
  assert.equal(second.serverRevision,first.serverRevision+1);
  await resumed.close();
  await drain();
  const expiring = f.server.preparePrivateOfflinePause({...cut,ttlMilliseconds:10});
  await new Promise(r=>setTimeout(r,20));
  assert.equal(f.server.cancelPrivateOfflinePause({...cut,token:expiring.token}),false);
  const again = await f.connect("editor-a");
  assert.equal(again.ack.authorityEpoch,a.ack.authorityEpoch);
  await f.stop();
  const store = openDurableSessionStore({filePath:f.databasePath});
  try {
    const record = store.loadAll().find(r=>r.scope.projectId===projectId);
    assert.equal(record.revision,second.serverRevision);
    assert.equal(record.epoch,pause.checkpoints[0].epoch);
    assert.equal(record.checkpoint.lineageId,pause.checkpoints[0].lineageId);
    assert.equal(record.checkpoint.realtime.transforms.find(m=>m.objectId===gid(10)).localPosition.x,31);
    for (const [operationId,baseRevision,x,expectedRevision] of [
      ["pause-before-edit",revision,17,first.serverRevision],
      ["pause-after-edit",first.serverRevision,31,second.serverRevision],
    ]) {
      const fingerprint=JSON.stringify({messageType:"transform_update",operationId,userId:"editor-a",
        sceneId,objectId:gid(10),baseRevision,localPosition:{x,y:2,z:3},
        localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}});
      const receipt=store.findOperation({scope:record.scope,epoch:record.epoch,operationId,userId:"editor-a",fingerprint});
      assert.equal(receipt.revision,expectedRevision);
      assert.equal(receipt.result.localPosition.x,x);
    }
  } finally {store.close();}
});

test("M5 offline pause refuses a disconnected request still awaiting durable approval", async t => {
  const f = await fixture(t,{empty:true,durable:true,enablePrivateOfflinePause:true});
  const a = await f.connect("editor-pending");
  const revision = await f.bootstrap(a);
  await f.lock(a);
  let enter, release;
  const entered = new Promise(r=>enter=r), gate = new Promise(r=>release=r);
  const approve = DurableSessionRuntime.prototype.approveProject;
  const cached = DurableSessionRuntime.prototype.approvedFor;
  let hold = true;
  t.mock.method(DurableSessionRuntime.prototype,"approvedFor",function(...args){
    return hold ? null : cached.apply(this,args);
  });
  t.mock.method(DurableSessionRuntime.prototype,"approveProject",async function(...args){
    const prior = await approve.apply(this,args);
    enter();
    await gate;
    return prior;
  });
  a.send(envelope("transform_update",{userId:a.userId,authorityEpoch:a.ack.authorityEpoch,sceneId,objectId:gid(10),
    operationId:"pending-disconnected",baseRevision:revision,localPosition:{x:999,y:0,z:0},
    localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}}));
  try {
    await entered;
    await a.close();
    const end = Date.now()+2000;
    while (f.server.connectionCount && Date.now()<end) await new Promise(r=>setTimeout(r,5));
    assert.equal(f.server.connectionCount,0);
    const cut = {projectId,descriptorHash:f.publication.descriptor.descriptorHash};
    assert.throws(()=>f.server.preparePrivateOfflinePause(cut),{code:"private_pause_project_busy"});
    hold=false; release();
    const deadline = Date.now()+2000;
    let prepared;
    while (!prepared && Date.now()<deadline) {
      try {prepared=f.server.preparePrivateOfflinePause(cut);}
      catch(error){if(error.code!=="private_pause_project_busy")throw error;await new Promise(r=>setTimeout(r,5));}
    }
    assert.ok(prepared);
    assert.equal(prepared.checkpoints[0].revision,revision);
    assert.equal(f.server.cancelPrivateOfflinePause({...cut,token:prepared.token}),true);
  } finally {hold=false;release();}
});

test("M5 offline pause is disabled by default and does not accept a non-durable server", async t => {
  const a = await fixture(t,{empty:true,durable:true});
  assert.throws(()=>a.server.preparePrivateOfflinePause({projectId,descriptorHash:a.publication.descriptor.descriptorHash}),{code:"private_pause_unavailable"});
  const b = await fixture(t,{empty:true,enablePrivateOfflinePause:true});
  assert.throws(()=>b.server.preparePrivateOfflinePause({projectId,descriptorHash:b.publication.descriptor.descriptorHash}),{code:"private_pause_unavailable"});
});

test("M5 offline pause preserves a real Collider edit and rejects a stale checkpoint projection", async t => {
  const {f,a,initial} = await setup(t,{durable:true,enablePrivateOfflinePause:true});
  const id = initial.properties.find(row=>row.propertyPath==="m_Center").componentId;
  await f.lock(a, initial.properties.find(row=>row.componentId===id).objectId);
  const edit = f.set(initial,id,"m_Center",{x:4,y:5,z:6});
  const applied = await a.request(edit);
  assert.equal(applied.type,"component_property_applied",JSON.stringify(applied));
  await a.close();
  const end = Date.now()+2000;
  while (f.server.connectionCount && Date.now()<end) await new Promise(r=>setTimeout(r,5));
  assert.equal(f.server.connectionCount,0);
  const cut={projectId,descriptorHash:f.publication.descriptor.descriptorHash};
  const read=ComponentCollaboration.prototype.captureCheckpoint;
  const mock=t.mock.method(ComponentCollaboration.prototype,"captureCheckpoint",function(session){
    const captured=read.call(this,session);
    return captured ? {...captured,collider:{...captured.collider,serverRevision:captured.collider.serverRevision+1}} : captured;
  });
  assert.throws(()=>f.server.preparePrivateOfflinePause(cut),{code:"private_pause_checkpoint_mismatch"});
  mock.mock.restore();
  const pause=f.server.preparePrivateOfflinePause(cut);
  assert.equal(pause.checkpoints[0].revision,applied.serverRevision);
  assert.equal(f.server.cancelPrivateOfflinePause({...cut,token:pause.token}),true);
  const b=await f.connect("editor-a");
  const snap=await f.join(b,applied.serverRevision);
  assertSnapshot(snap);
  assert.deepEqual(snap.properties.find(row=>row.componentId===id && row.propertyPath==="m_Center").value,{x:4,y:5,z:6});
});
