// Characterization of the Server dispatch and Component rejection contracts
// (#751). These tests freeze behavior that a future extraction must preserve:
// the per-message admission ladder, the Session/Project command registries, the
// per-module rejection result shapes, the one socket projection that turns a
// Component rejection into a wire frame, and durable commit-before-ACK.
// They assert CURRENT behavior, including its asymmetries; they do not propose
// a universal result adapter, and no domain-specific rejection is collapsed.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import { gzipSync } from "node:zlib";
import test from "node:test";
import { WebSocket } from "ws";
import { DEFAULTS } from "../src/config.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { createProjectCoordinatorCore } from "../src/project-coordinator-core.mjs";
import { createSessionAuthority, makeSessionKey } from "../src/session-authority.mjs";
import { prepareComponentIdentityBaseline } from "../src/component-foundation.mjs";
import { inspectComponentPropertyAuthority } from "../src/component-authority-preflight.mjs";
import { inspectComponentRecoveryPreview } from "../src/component-property-recovery-preview.mjs";
import { inspectSerializedColliderSceneValues } from "../src/serialized-collider-scene.mjs";
import { inspectCurrentSignedProjectForRecoveryPreview } from "../src/component-recovery-project-gate.mjs";
import { ComponentCollaboration } from "../src/component-collaboration.mjs";
import { openDurableSessionStore } from "../src/durable-session-store.mjs";
import { DurableSessionRuntime } from "../src/durable-session-runtime.mjs";
import { createDescriptor } from "../../project-peer/src/descriptor.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { temporaryRoot, publicationFixture, cleanup } from "../../project-peer/test/helpers.mjs";

const silentLogger = { info() {}, warn() {}, error() {} };
const sceneId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const scenePath = "Assets/Scenes/Shared.unity";
const projectId = "m1-shared-colliders";
const projectUuid = "315b1ce0-5da1-4336-83ba-8ad070f38231";
const sessionId = "dispatch-contract-session";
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
const envelope = (type, fields = {}) => ({ type, protocolVersion: 1, requestId: `d-${++sequence}`, ...fields });
// Field order is part of the wire object this server serializes, so the frozen
// projection is asserted as an ordered key list rather than a key set.
const componentRejectedFields = ["type", "protocolVersion", "requestId", "operationId", "sceneId",
  "epoch", "serverRevision", "error", "reason", "repair"];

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
          reject(new Error("Timed out waiting for a frame; queued: " + queue.map(value => value.type).join(", ")));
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

async function plainFixture(t) {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  const address = await server.start();
  const clients = [];
  t.after(async () => {
    await Promise.all(clients.map(client => client.close()));
    await server.stop();
  });
  return {
    server,
    url: `ws://127.0.0.1:${address.port}${address.wsPath}`,
    async connect() {
      const client = await openClient(`ws://127.0.0.1:${address.port}${address.wsPath}`);
      clients.push(client);
      return client;
    },
    async hello(client, fields = {}) {
      client.ack = await client.request(envelope("hello", {
        projectId, sessionId, userId: "editor-a", userName: "Editor A", userColor: "#AABBCC", ...fields,
      }));
      return client.ack;
    },
  };
}

async function fixture(t, { durable = false, componentSync = true, coalescing = undefined, maxRecentOperations = 4_096 } = {}) {
  const root = await temporaryRoot("teamforge-751-wire-");
  const publication = await publicationFixture(root, {
    projectId, projectUuid, assetFiles: { [scenePath]: sceneBytes, [scenePath + ".meta"]: metaBytes },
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
  // Fixture storage only. The server still validates its current Coordinator's
  // signed manifest and every byte before seeding a Collider ledger.
  await writeFile(path.join(metadataRoot, "published.json"), JSON.stringify({
    schemaVersion: 1, projectUuid, baselineRevision: 1,
    manifestHash: publication.manifest.manifestHash,
    descriptorHash: publication.descriptor.descriptorHash,
    ownerKeyId: publication.descriptor.ownerKeyId, approvedAtUnixMs: Date.now(),
  }));
  const databasePath = path.join(root, "sessions.sqlite");
  const options = {
    host: "127.0.0.1", port: 0, enableComponentPropertySync: componentSync,
    componentProjectManagedRoot: managedRoot,
    ...(durable ? { durableSessionDatabasePath: databasePath } : {}),
    ...(coalescing ? { durableCommitCoalescing: coalescing } : {}),
    maxRecentOperations,
    logger: silentLogger,
  };
  let server = createTeamForgeServer(options);
  let address = await server.start();
  const clients = [];
  t.after(async () => {
    await Promise.all(clients.map(client => client.close()));
    await server.stop();
    await cleanup(root);
  });
  const baselineFields = () => {
    const { descriptorSchemaVersion: _schema, projectId: _project, ...descriptor } = publication.descriptor;
    return descriptor;
  };
  return {
    get server() { return server; }, publication, baselineFields, databasePath,
    async stop() { await Promise.all(clients.map(client => client.close())); await server.stop(); },
    async restart() {
      await Promise.all(clients.map(client => client.close()));
      await server.stop();
      server = createTeamForgeServer(options);
      address = await server.start();
    },
    async connect({ userId = "editor-a", capability = true, durable: durableCapability = durable, targetSession = sessionId, batch = false, assets = false, assetFiles = false, anyComponent = false } = {}) {
      const client = await openClient(`ws://127.0.0.1:${address.port}${address.wsPath}`);
      clients.push(client);
      client.userId = userId;
      client.ack = await client.request(envelope("hello", {
        projectId, sessionId: targetSession, userId, userName: userId, userColor: "#AABBCC",
        supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
        supportsProjectTransfer: true, supportsComponentPropertySync: capability,
        ...(durableCapability ? { supportsDurableSessionRecovery: true } : {}),
        ...(batch ? { supportsRealtimeBatch: true } : {}),
        ...(assets ? { supportsAssetEdits: true } : {}),
        ...(assetFiles ? { supportsAssetFiles: true } : {}),
        ...(anyComponent ? { supportsAnyComponent: true } : {}),
      }));
      assert.equal(client.ack.type, "hello_ack", JSON.stringify(client.ack));
      return client;
    },
    async publishBaseline(client, descriptor = baselineFields()) {
      const published = await client.request(envelope("project_baseline_publish", { userId: client.userId, ...descriptor }));
      assert.equal(published.type, "project_baseline_changed", JSON.stringify(published));
      return published;
    },
    async seed(client) {
      const seeded = await client.request(envelope("hierarchy_seed", {
        userId: client.userId, sceneId, baseRevision: 0,
        ...(client.ack.durableSessionRecoveryEnabled ? { authorityEpoch: client.ack.authorityEpoch } : {}),
        objects: components.map((row, index) => ({
          objectId: row.objectId, name: index ? "Sphere" : "Box", parentObjectId: "", siblingIndex: index,
          localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
          localScale: { x: 1, y: 1, z: 1 },
        })),
      }));
      assert.equal(seeded.type, "hierarchy_seed_accepted", JSON.stringify(seeded));
      return seeded.serverRevision;
    },
    async bootstrap(client) {
      await this.publishBaseline(client);
      return this.seed(client);
    },
    join(client, baseRevision = 0, overrides = {}) {
      return client.request(envelope("component_scene_join", {
        sceneId, scenePath, sceneFileSha256: sha(sceneBytes), sceneMetaSha256: sha(metaBytes),
        baseRevision, components, properties,
        ...(client.ack.durableSessionRecoveryEnabled ? { authorityEpoch: client.ack.authorityEpoch } : {}),
        ...overrides,
      }));
    },
    lock(client, objectId = gid(10)) {
      return client.request(envelope("lock_request", { userId: client.userId, sceneId, objectId,
        ...(client.ack.durableSessionRecoveryEnabled ? { authorityEpoch: client.ack.authorityEpoch } : {}) }));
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
    },
    snapshot(client, current) {
      return client.request(envelope("component_snapshot_request", { sceneId, epoch: current.epoch }));
    },
    announce(client, descriptor) {
      return client.request(envelope("project_peer_announce", {
        userId: client.userId, ...descriptor,
        completeBaseline: true, availableChunkCount: 10, totalChunkCount: 10,
        endpoint: "http://127.0.0.1:5091/teamforge-transfer/v1",
        transferToken: "test-transfer-token-000000000001", ownerProofSignature: "",
      }));
    },
  };
}

function assertComponentRejected(value, expected = {}) {
  assert.equal(value.type, "component_property_rejected", JSON.stringify(value));
  assert.deepEqual(Object.keys(value), componentRejectedFields, JSON.stringify(value));
  for (const [key, expectation] of Object.entries(expected)) assert.equal(value[key], expectation, key);
}

test("per-message admission ladder keeps its exact codes and order before any Session is touched", async t => {
  const f = await plainFixture(t);

  // Binary frames never reach JSON parsing.
  const binary = await f.connect();
  const binaryReply = binary.next(reply => reply.type === "error");
  binary.socket.send(Buffer.from([0x00, 0xff]));
  assert.equal((await binaryReply).code, "binary_not_supported");

  // Malformed JSON is refused before the envelope.
  const malformed = await f.connect();
  const malformedReply = malformed.next(reply => reply.type === "error");
  malformed.socket.send("{not json");
  assert.equal((await malformedReply).code, "invalid_json");

  // A wrong protocol version is an envelope refusal.
  const envelopeMiss = await f.connect();
  envelopeMiss.socket.send(JSON.stringify({ type: "ping", protocolVersion: 2, requestId: "v2" }));
  assert.equal((await envelopeMiss.next(reply => reply.type === "error")).code, "invalid_envelope");

  // An unusable message type is an envelope refusal, not an unsupported type.
  const typeMiss = await f.connect();
  typeMiss.socket.send(JSON.stringify({ type: "", protocolVersion: 1, requestId: "empty-type" }));
  assert.equal((await typeMiss.next(reply => reply.type === "error")).code, "invalid_envelope");

  // Before hello every non-hello message is refused, but the socket stays open.
  const early = await f.connect();
  early.send({ type: "ping", protocolVersion: 1, requestId: "too-early", clientTimestampUnixMs: 1 });
  const earlyReply = await early.next(reply => reply.requestId === "too-early");
  assert.equal(earlyReply.code, "hello_required");
  await f.hello(early, { userId: "editor-a" });
  // Only the last resort is unsupported_message, and it echoes the request ID.
  early.send({ type: "future_message", protocolVersion: 1, requestId: "future" });
  const unsupported = await early.next(reply => reply.requestId === "future");
  assert.deepEqual([unsupported.type, unsupported.code], ["error", "unsupported_message"]);
  // A refused message leaves the connection usable and the shared Session at 0.
  early.send({ type: "ping", protocolVersion: 1, requestId: "alive", clientTimestampUnixMs: 7 });
  const pong = await early.next(reply => reply.requestId === "alive");
  assert.deepEqual([pong.type, pong.clientTimestampUnixMs], ["pong", 7]);
});

test("an unnegotiated Component capability still receives the full rejection envelope", async t => {
  const f = await fixture(t);
  const client = await f.connect({ capability: false });
  assert.equal(client.ack.componentPropertySyncEnabled, undefined);
  await f.bootstrap(client);

  const rejected = await client.request(f.set({ epoch: "e", serverRevision: 0, properties: [
    { componentId: gid(20), propertyPath: "m_IsTrigger", serverRevision: 0, value: false }] }));
  assertComponentRejected(rejected, {
    error: "component_sync_not_negotiated", reason: "Collider property synchronization was not negotiated.",
    repair: "resnapshot_required", epoch: "", serverRevision: 0,
  });
  assert.equal(rejected.requestId.length > 0, true);
  assert.equal(rejected.operationId.length > 0, true);
  assert.equal(rejected.sceneId, sceneId);

  // The echoes are bounded by validation, never by client-supplied length.
  const bounded = await client.request(envelope("component_property_set", {
    operationId: "spoofed\noperation", sceneId: "not-a-scene-guid", epoch: "e",
    objectId: gid(10), componentId: gid(20), typeName: boxType, propertyPath: "m_IsTrigger",
    valueKind: "boolean", value: true, baseRevision: 0, expectedRevision: 0,
    expectedValue: false, compensatesOperationId: "",
  }));
  assertComponentRejected(bounded, { error: "component_sync_not_negotiated", operationId: "", sceneId: "" });
});

test("the Project-sync admission gate runs before the Component handler and keeps an empty epoch", async t => {
  const f = await fixture(t);
  const client = await f.connect({ capability: true });
  assert.equal(client.ack.componentPropertySyncEnabled, true);
  await f.publishBaseline(client);
  const announced = await f.announce(client, f.baselineFields());
  assert.notEqual(announced.type, "error", JSON.stringify(announced));

  // A newer signed Baseline makes this Editor's announced Baseline outdated.
  const revisionTwo = createDescriptor({
    projectId, projectUuid, baselineRevision: 2, manifestHash: "d".repeat(64),
    unityVersion: "6000.3.21f1", ownerIdentity: f.publication.owner,
  });
  const { descriptorSchemaVersion: _schema, projectId: _project, ...nextBaseline } = revisionTwo;
  await f.publishBaseline(client, nextBaseline);

  const blockedMessage = f.set({ epoch: "e", serverRevision: 0, properties: [
    { componentId: gid(20), propertyPath: "m_IsTrigger", serverRevision: 0, value: false }] });
  const blocked = await client.request(blockedMessage);
  // Admission wins over the handler's own capability/join checks, and it never
  // knows a ledger epoch, so the frame carries an empty epoch.
  assertComponentRejected(blocked, {
    error: "project_sync_required",
    reason: "Update to the current signed Project before editing. Local unconfirmed work is kept.",
    repair: "resnapshot_required", epoch: "", serverRevision: 0, sceneId,
    operationId: blockedMessage.operationId, requestId: blockedMessage.requestId,
  });

  // Announcing the current Baseline lifts the gate, and the handler then answers
  // with its own domain rejection instead of the admission frame.
  const renewed = await f.announce(client, nextBaseline);
  assert.notEqual(renewed.type, "error", JSON.stringify(renewed));
  const admitted = await client.request(f.set({ epoch: "e", serverRevision: 0, properties: [
    { componentId: gid(20), propertyPath: "m_IsTrigger", serverRevision: 0, value: false }] }));
  assertComponentRejected(admitted, { error: "component_epoch_mismatch", epoch: "", repair: "resnapshot_required" });
});

test("domain repair directives survive the shared envelope and a rejection never advances state", async t => {
  const f = await fixture(t);
  const a = await f.connect({ userId: "editor-a" });
  const revision = await f.bootstrap(a);
  const joinedA = await f.join(a, revision);
  assert.equal(joinedA.type, "component_snapshot", JSON.stringify(joinedA));
  const b = await f.connect({ userId: "editor-b" });
  const joinedB = await f.join(b, revision);
  assert.equal(joinedB.type, "component_snapshot", JSON.stringify(joinedB));
  assert.equal((await f.lock(a)).type, "lock_granted");

  // 1. Authority preflight owns this directive: a lock it never had is "none",
  //    because resnapshotting would not grant one.
  const foreignLock = await b.request(f.set(joinedB));
  assertComponentRejected(foreignLock, {
    error: "component_property_locked_by_other", repair: "none",
    epoch: joinedB.epoch, serverRevision: joinedB.serverRevision,
  });
  // 2. Collaboration keeps its own default directive for a malformed request.
  const malformed = await a.request(f.set(joinedA, { valueKind: "text", value: "true" }));
  assertComponentRejected(malformed, { error: "component_operation_invalid", repair: "resnapshot_required" });
  // 3. A stale Editor report is recoverable by resnapshot.
  const staleReport = await a.request(envelope("component_apply_report", {
    sceneId, epoch: joinedA.epoch, serverRevision: joinedA.serverRevision,
    snapshotHash: "f".repeat(64), status: "applied",
  }));
  assertComponentRejected(staleReport, { error: "component_apply_report_stale", repair: "resnapshot_required" });

  // Every rejection above is side-effect free: the shared revision, epoch and
  // property values are exactly what the join produced.
  const current = await f.snapshot(a, joinedA);
  assert.equal(current.serverRevision, joinedA.serverRevision);
  assert.equal(current.snapshotHash, joinedA.snapshotHash);
  assert.equal(current.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger").value, false);

  // The same envelope still carries an accepted edit immediately afterwards.
  const applied = await a.request(f.set(current));
  assert.equal(applied.type, "component_property_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, current.serverRevision + 1);
});

test("pipelined edits from one connection apply in arrival order", async t => {
  const f = await fixture(t);
  const a = await f.connect({ userId: "editor-a" });
  const revision = await f.bootstrap(a);
  const joined = await f.join(a, revision);
  assert.equal(joined.type, "component_snapshot", JSON.stringify(joined));
  assert.equal((await f.lock(a)).type, "lock_granted");
  const target = joined.properties.find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger");
  const first = f.set(joined);
  // The second edit is written against the expected outcome of the first and is
  // sent before the first is acknowledged.
  const second = f.set(joined, {
    baseRevision: joined.serverRevision + 1, expectedRevision: joined.serverRevision + 1,
    expectedValue: !target.value, value: target.value,
  });
  const firstReply = a.request(first);
  const secondReply = a.request(second);
  const appliedFirst = await firstReply, appliedSecond = await secondReply;
  assert.equal(appliedFirst.type, "component_property_applied", JSON.stringify(appliedFirst));
  assert.equal(appliedSecond.type, "component_property_applied", JSON.stringify(appliedSecond));
  assert.deepEqual([appliedFirst.serverRevision, appliedSecond.serverRevision],
    [joined.serverRevision + 1, joined.serverRevision + 2]);
  assert.equal(appliedSecond.previousValue, !target.value);
});

test("Session and Project command registries reject unknown commands loudly", () => {
  const authority = createSessionAuthority({ ...DEFAULTS });
  const coordinator = createProjectCoordinatorCore({ ...DEFAULTS });
  assert.throws(() => authority.dispatch({ type: "no_such_authority_command" }),
    error => error instanceof TypeError && error.message === "Unsupported Session Authority command: no_such_authority_command");
  assert.throws(() => coordinator.dispatch({ type: "no_such_coordinator_command" }),
    error => error instanceof TypeError && error.message === "Unsupported Project Coordinator command: no_such_coordinator_command");
  // A routed command with no work still answers with the effects envelope, so
  // an unknown command can never be confused with a quiet one.
  assert.deepEqual(authority.dispatch({ type: "expire_locks", nowUnixMs: 1 }), { effects: [] });
  // Session/Coordinator keys are derived identically for the same scope.
  const connection = { projectId: "p", sessionId: "s", userId: "u", connectionId: "c" };
  assert.equal(makeSessionKey(connection.projectId, connection.sessionId), JSON.stringify(["p", "s"]));
});

test("Component rejection result shapes stay per-module, so one adapter cannot replace them", () => {
  // Each producer below is called at its first refusal branch. The frozen
  // shapes differ in exactly the ways a shared adapter would flatten.
  const authority = inspectComponentPropertyAuthority(undefined, {}, {}, {}, "operation", { userId: "u", connectionId: "c" }, 0);
  assert.deepEqual(Object.keys(authority), ["error", "reason", "serverRevision", "repair"]);
  assert.deepEqual([authority.error, authority.serverRevision, authority.repair],
    ["component_authority_context_invalid", null, "none"]);
  assert.equal(Object.isFrozen(authority), true);

  const preview = inspectComponentRecoveryPreview(null, null, {});
  assert.deepEqual(Object.keys(preview), ["error", "reason", "repair", "serverRevision"]);
  assert.deepEqual([preview.error, preview.serverRevision, preview.repair],
    ["component_recovery_context_invalid", null, "none"]);
  assert.equal(Object.isFrozen(preview), true);

  const identity = prepareComponentIdentityBaseline(null, {}, {});
  assert.deepEqual(Object.keys(identity), ["error", "reason"]);
  assert.equal(identity.error, "component_authority_unavailable");
  assert.equal(Object.isFrozen(identity), false);

  const witness = inspectSerializedColliderSceneValues({
    sceneBytes: Buffer.from(""), sceneGuid: sceneId, identityBaseline: {}, propertySnapshot: {},
  });
  assert.deepEqual(Object.keys(witness), ["error", "reason"]);
  assert.equal(witness.error, "wp6_serialized_collider_values_mismatch");
  assert.equal(Object.isFrozen(witness), true);

  const gate = inspectCurrentSignedProjectForRecoveryPreview({}, {}, {});
  assert.deepEqual(Object.keys(gate), ["error", "reason"]);
  assert.equal(gate.error, "component_recovery_project_membership_required");
  assert.equal(Object.isFrozen(gate), true);

  const collaboration = new ComponentCollaboration({
    coordinator: createProjectCoordinatorCore({ ...DEFAULTS }),
    authority: createSessionAuthority({ ...DEFAULTS }),
    managedRoot: "/nonexistent", maximumBytes: 4096, maximumOperations: 16,
  });
  const denied = collaboration.report({ userId: "u", connectionId: "c" }, {});
  assert.deepEqual(Object.keys(denied), ["error", "reason", "repair"]);
  assert.deepEqual([denied.error, denied.repair], ["component_apply_report_invalid", "resnapshot_required"]);
  assert.equal(Object.hasOwn(denied, "serverRevision"), false);
  assert.equal(Object.isFrozen(denied), false);
});

test("a durable Component ACK is only published after the exact checkpoint is on disk", async t => {
  const f = await fixture(t, { durable: true });
  const a = await f.connect({ userId: "editor-a", durable: true });
  assert.equal(a.ack.durableSessionRecoveryEnabled, true);
  const revision = await f.bootstrap(a);
  const joined = await f.join(a, revision);
  assert.equal(joined.type, "component_snapshot", JSON.stringify(joined));
  assert.equal((await f.lock(a)).type, "lock_granted");

  const applied = await a.request(f.set(joined));
  assert.equal(applied.type, "component_property_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, joined.serverRevision + 1);

  // No later write is issued: whatever is on disk now was there when the ACK
  // was sent. A rejected edit afterwards must not move it either.
  const rejected = await a.request(f.set({ ...joined, epoch: joined.epoch }, { expectedRevision: joined.serverRevision }));
  assert.equal(rejected.type, "component_property_rejected", JSON.stringify(rejected));

  await f.stop();
  const store = openDurableSessionStore({ filePath: f.databasePath });
  try {
    const record = store.load({ projectId, sessionId, projectUuid });
    assert.equal(record.revision, applied.serverRevision);
    assert.equal(record.checkpoint.realtime.revision, applied.serverRevision);
    const stored = record.checkpoint.components.collider.properties
      .find(row => row.componentId === gid(20) && row.propertyPath === "m_IsTrigger");
    assert.equal(stored.value, applied.value);
    assert.equal(stored.serverRevision, applied.serverRevision);
  } finally {
    store.close();
  }
});

test("a durable batch saves its edits in one checkpoint and acknowledges each after it is on disk", async t => {
  const f = await fixture(t, { durable: true });
  const a = await f.connect({ userId: "editor-a", durable: true, batch: true });
  const revision = await f.bootstrap(a);
  const epoch = { authorityEpoch: a.ack.authorityEpoch };
  const locks = [gid(10), gid(11)].map(objectId =>
    envelope("lock_request", { userId: a.userId, sceneId, objectId, ...epoch }));
  const moves = [gid(10), gid(11)].map((objectId, index) => envelope("transform_update", {
    operationId: `operation-${++sequence}`, userId: a.userId, sceneId, objectId, baseRevision: revision,
    localPosition: { x: index, y: 2, z: 3 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 }, ...epoch }));
  a.send(envelope("realtime_batch", { messages: [...locks, ...moves] }));
  for (const lock of locks)
    assert.equal((await a.next(reply => reply.requestId === lock.requestId)).type, "lock_granted");
  const applied = [];
  for (const move of moves) applied.push(await a.next(reply => reply.requestId === move.requestId));
  assert.deepEqual(applied.map(reply => [reply.type, reply.serverRevision]),
    [["transform_applied", revision + 1], ["transform_applied", revision + 2]]);

  await f.stop();
  const { DatabaseSync } = await import("node:sqlite");
  const db = new DatabaseSync(f.databasePath, { readOnly: true });
  try {
    const checkpoint = db.prepare("SELECT revision, checksum FROM session_checkpoints WHERE session_id = ?").get(sessionId);
    assert.equal(checkpoint.revision, revision + 2);
    const rows = db.prepare("SELECT operation_id, base_revision, revision, checkpoint_checksum FROM operation_results " +
      "WHERE session_id = ? AND revision > ? ORDER BY revision").all(sessionId, revision);
    // One checkpoint write: both rows name the checkpoint that holds them both.
    assert.deepEqual(rows.map(row => ({ ...row })), moves.map((move, index) => ({
      operation_id: move.operationId, base_revision: revision + index, revision: revision + index + 1,
      checkpoint_checksum: checkpoint.checksum })));
  } finally {
    db.close();
  }
});

// A slow checkpoint write (a large Scene) is shared by the same Editor's next
// batches, and nothing is acknowledged before it is on disk (#1143). The
// policy below makes every write count as slow so the test does not depend on
// timing; a long window keeps the batches waiting until something saves them.
const slowWrites = { slowCommitMs: 0, minWindowMs: 5_000, maxDelayMs: 300 };
function batchedMove(client, revision, objectId, x) {
  return envelope("transform_update", { operationId: `operation-${++sequence}`, userId: client.userId, sceneId,
    objectId, baseRevision: revision, localPosition: { x, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 }, authorityEpoch: client.ack.authorityEpoch });
}
async function lockedBatchEditor(f) {
  const a = await f.connect({ userId: "editor-a", durable: true, batch: true });
  const revision = await f.bootstrap(a);
  for (const objectId of [gid(10), gid(11)])
    assert.equal((await a.request(envelope("lock_request", { userId: a.userId, sceneId, objectId,
      authorityEpoch: a.ack.authorityEpoch }))).type, "lock_granted");
  return { a, revision };
}
function frameOrder(client) {
  const order = [];
  client.socket.on("message", data => order.push(JSON.parse(data.toString("utf8"))));
  return order;
}
async function storedOperations(databasePath, revision) {
  const { DatabaseSync } = await import("node:sqlite");
  const db = new DatabaseSync(databasePath, { readOnly: true });
  try {
    return {
      checkpoint: { ...db.prepare("SELECT revision, checksum FROM session_checkpoints WHERE session_id = ?").get(sessionId) },
      rows: db.prepare("SELECT operation_id, revision, checkpoint_checksum FROM operation_results " +
        "WHERE session_id = ? AND revision > ? ORDER BY revision").all(sessionId, revision).map(row => ({ ...row })),
    };
  } finally {
    db.close();
  }
}

test("a slow durable Session saves the same Editor's next batches with one write, after their wait", async t => {
  const f = await fixture(t, { durable: true, coalescing: slowWrites });
  const { a, revision } = await lockedBatchEditor(f);
  const first = batchedMove(a, revision, gid(10), 1), second = batchedMove(a, revision, gid(11), 2);
  const sentAt = performance.now();
  a.send(envelope("realtime_batch", { messages: [first] }));
  a.send(envelope("realtime_batch", { messages: [second] }));
  const applied = [await a.next(reply => reply.requestId === first.requestId),
    await a.next(reply => reply.requestId === second.requestId)];
  assert.deepEqual(applied.map(reply => [reply.type, reply.serverRevision]),
    [["transform_applied", revision + 1], ["transform_applied", revision + 2]]);
  assert.ok(performance.now() - sentAt >= 250, "the replies waited for the shared write");
  await f.stop();
  const stored = await storedOperations(f.databasePath, revision);
  assert.equal(stored.checkpoint.revision, revision + 2);
  assert.deepEqual(stored.rows.map(row => [row.operation_id, row.checkpoint_checksum]),
    [[first.operationId, stored.checkpoint.checksum], [second.operationId, stored.checkpoint.checksum]],
    "both batches were written in the same checkpoint");
});

test("a dragged Material value waits for the shared write like a move, and is saved without one (#1143)", async t => {
  const f = await fixture(t, { durable: true, coalescing: slowWrites });
  const a = await f.connect({ userId: "editor-a", durable: true, batch: true, assets: true });
  const revision = await f.bootstrap(a);
  assert.equal((await a.request(envelope("lock_request", { userId: a.userId, sceneId, objectId: gid(10),
    authorityEpoch: a.ack.authorityEpoch }))).type, "lock_granted");
  const drag = value => envelope("asset_edit", { userId: a.userId, asset: `${"a".repeat(32)}:2100000`, assetType: "UnityEngine.Material, UnityEngine.CoreModule",
    values: [{ path: "float:_Metallic", kind: "number", value }], authorityEpoch: a.ack.authorityEpoch });
  const edits = [drag("0.1"), drag("0.2")], move = batchedMove(a, revision, gid(10), 1);
  const sentAt = performance.now();
  a.send(edits[0]);
  a.send(envelope("realtime_batch", { messages: [move] }));
  a.send(edits[1]);
  const replies = [];
  for (const { requestId } of [edits[0], move, edits[1]]) replies.push((await a.next(reply => reply.requestId === requestId)).type);
  assert.deepEqual(replies, ["asset_edit_applied", "transform_applied", "asset_edit_applied"]);
  assert.ok(performance.now() - sentAt >= 250, "the replies waited for the shared write");
  await f.stop();
  const store = openDurableSessionStore({ filePath: f.databasePath });
  try {
    const { checkpoint, revision: saved } = store.load({ projectId, sessionId, projectUuid });
    assert.equal(saved, revision + 1);
    assert.match(JSON.stringify(checkpoint), /"value":"0\.2"/);
  } finally {
    store.close();
  }
});

test("any other command saves a waiting batch first, and its replies keep their order", async t => {
  const f = await fixture(t, { durable: true, coalescing: slowWrites });
  const { a, revision } = await lockedBatchEditor(f);
  const order = frameOrder(a);
  const move = batchedMove(a, revision, gid(10), 1);
  a.send(envelope("realtime_batch", { messages: [move] }));
  const release = envelope("lock_release", { userId: a.userId, sceneId, objectId: gid(11),
    authorityEpoch: a.ack.authorityEpoch });
  const released = await a.request(release);
  const ids = order.map(frame => frame.requestId);
  assert.ok(ids.indexOf(move.requestId) >= 0 && ids.indexOf(move.requestId) < ids.indexOf(released.requestId),
    "the waiting batch's reply went out before the next command's");
  await f.stop();
  const stored = await storedOperations(f.databasePath, revision);
  assert.deepEqual(stored.rows.map(row => row.operation_id), [move.operationId]);
});

test("a waiting batch goes out before a replacing connection takes its locks and before a Collider answer (#1143)", async t => {
  const f = await fixture(t, { durable: true, coalescing: slowWrites });
  const { a, revision } = await lockedBatchEditor(f);
  const joined = await f.join(a, revision);
  const b = await f.connect({ userId: "editor-b", durable: true, batch: true });
  assert.equal((await f.join(b, revision)).type, "component_snapshot");
  const seenByA = frameOrder(a), seenByB = frameOrder(b);
  const batchOf = move => envelope("realtime_batch", { messages: [envelope("lock_request", { userId: a.userId, sceneId,
    objectId: gid(10), authorityEpoch: a.ack.authorityEpoch }), move] });
  const first = batchedMove(a, revision, gid(10), 1), second = batchedMove(a, revision + 1, gid(10), 2);
  a.send(batchOf(first));
  assert.equal((await f.snapshot(a, joined)).serverRevision, revision + 1);
  assert.deepEqual(seenByA.map(frame => frame.type), ["lock_granted", "transform_applied", "component_snapshot"]);
  a.send(batchOf(second));
  await a.request(envelope("ping", { clientTimestampUnixMs: 1 }));
  const replacement = await f.connect({ userId: "editor-a", durable: true, batch: true });
  await b.request(envelope("ping", { clientTimestampUnixMs: 1 }));
  assert.deepEqual(seenByB.filter(frame => /^lock_|^transform_|^presence_/u.test(frame.type)).map(frame => frame.type),
    ["lock_state_changed", "transform_applied", "lock_state_changed", "transform_applied", "lock_released", "lock_released", "presence_updated"]);
  assert.equal(replacement.ack.type, "hello_ack");
});

test("an edit of any size or text, and a batch longer than the remembered operations, is saved (#1143)", async t => {
  const f = await fixture(t, { durable: true, maxRecentOperations: 1 });
  const a = await f.connect({ userId: "editor-a", durable: true, batch: true, anyComponent: true });
  let revision = await f.bootstrap(a);
  const edit = (objectId, values) => envelope("hierarchy_operation", { userId: a.userId, operationId: `operation-${++sequence}`,
    kind: "set_component_edits", sceneId, objectId, baseRevision: revision, authorityEpoch: a.ack.authorityEpoch, hasComponentEdits: true,
    componentEdits: [{ type: "Game.Sign, Assembly-CSharp", index: 0, count: 1, values: values.map((value, index) =>
      ({ path: `m_Text${index}`, kind: "text", value })) }] });
  const large = edit(gid(10), Array.from({ length: 4 }, () => "x".repeat(10_000)));
  for (const message of [large, edit(gid(11), ["delete\u007f"])]) {
    const applied = await a.request(message);
    assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied).slice(0, 300));
    assert.equal(applied.serverRevision, ++revision);
  }
  assert.equal((await a.request({ ...large, requestId: "again" })).code, "operation_already_recorded");
  for (const objectId of [gid(10), gid(11)]) assert.equal((await f.lock(a, objectId)).type, "lock_granted");
  const moves = [batchedMove(a, revision, gid(10), 1), batchedMove(a, revision, gid(11), 2)];
  a.send(envelope("realtime_batch", { messages: moves }));
  for (const { requestId } of moves)
    assert.equal((await a.next(reply => reply.requestId === requestId || reply.code === "durable_storage_unavailable")).serverRevision, ++revision);
  await f.stop();
  assert.equal((await storedOperations(f.databasePath, 0)).rows.length, 4);
});

test("stopping the Coordinator saves a batch that is still waiting", async t => {
  const f = await fixture(t, { durable: true, coalescing: { ...slowWrites, maxDelayMs: 1_000 } });
  const { a, revision } = await lockedBatchEditor(f);
  const move = batchedMove(a, revision, gid(10), 1);
  const applied = a.next(reply => reply.requestId === move.requestId);
  a.send(envelope("realtime_batch", { messages: [move] }));
  await new Promise(resolve => setTimeout(resolve, 100));
  const stopping = f.server.stop();
  assert.equal((await applied).serverRevision, revision + 1, "the reply went out once the batch was on disk");
  await stopping;
  const store = openDurableSessionStore({ filePath: f.databasePath });
  try {
    assert.equal(store.load({ projectId, sessionId, projectUuid }).revision, revision + 1);
  } finally {
    store.close();
  }
});

test("a failed write of a waiting batch stops editing and sends none of its replies", async t => {
  const f = await fixture(t, { durable: true, coalescing: slowWrites });
  const { a, revision } = await lockedBatchEditor(f);
  const peer = await f.connect({ userId: "editor-b", durable: true, batch: true });
  const order = frameOrder(a);
  const move = batchedMove(a, revision, gid(10), 1);
  a.send(envelope("realtime_batch", { messages: [move] }));
  await new Promise(resolve => setTimeout(resolve, 50));
  const mocked = t.mock.method(DurableSessionRuntime.prototype, "commit", () => {
    throw Object.assign(new Error("Injected checkpoint failure"), { code: "STORAGE_ERROR" });
  });
  try {
    const outcomes = [a, peer].map(client => client.next(frame => frame.code === "durable_storage_unavailable"));
    await Promise.all(outcomes);
    assert.equal(order.some(frame => frame.requestId === move.requestId), false);
  } finally {
    mocked.mock.restore();
  }
});

test("in a durable Session every batched item is admitted, committed and acknowledged as if sent alone", async t => {
  const f = await fixture(t, { durable: true });
  const a = await f.connect({ userId: "editor-a", durable: true, batch: true });
  assert.equal(a.ack.realtimeBatchEnabled, true);
  const revision = await f.bootstrap(a);
  const epoch = { authorityEpoch: a.ack.authorityEpoch };
  const lockFor = (objectId, fields) => envelope("lock_request", { userId: a.userId, sceneId, objectId, ...fields });

  // The authority epoch is checked per item: the item without it is refused
  // alone and the other lock is still granted.
  const withEpoch = lockFor(gid(10), epoch), withoutEpoch = lockFor(gid(11));
  a.send(envelope("realtime_batch", { messages: [withEpoch, withoutEpoch] }));
  assert.equal((await a.next(reply => reply.requestId === withEpoch.requestId)).type, "lock_granted");
  const refused = await a.next(reply => reply.requestId === withoutEpoch.requestId);
  assert.equal(refused.code, "authority_epoch_mismatch", JSON.stringify(refused));

  const move = envelope("transform_update", { operationId: `operation-${++sequence}`, userId: a.userId, sceneId,
    objectId: gid(10), baseRevision: revision, localPosition: { x: 4, y: 5, z: 6 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 }, ...epoch });
  a.send(envelope("realtime_batch", { messages: [move] }));
  const applied = await a.next(reply => reply.requestId === move.requestId);
  assert.equal(applied.type, "transform_applied", JSON.stringify(applied));
  assert.equal(applied.serverRevision, revision + 1);

  await f.stop();
  const store = openDurableSessionStore({ filePath: f.databasePath });
  try {
    assert.equal(store.load({ projectId, sessionId, projectUuid }).revision, applied.serverRevision);
  } finally {
    store.close();
  }
});


test("a durable Session retains a newly shared Scene file after local withdrawal and Coordinator restart (#1143)", async t => {
  const f = await fixture(t, { durable: true });
  const a = await f.connect({ userId: "scene-a", assets: true, assetFiles: true });
  assert.equal(a.ack.durableSessionRecoveryEnabled, true);
  await f.publishBaseline(a);
  const b = await f.connect({ userId: "scene-b", assets: true, assetFiles: true });
  const newScene = "77777777777777777777777777777777";
  const objectId = `GlobalObjectId_V1-2-${newScene}-1234-0`;
  const scene = { asset: newScene + ":102900000", path: "Assets/Cave.unity",
    data: gzipSync("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &1234\nGameObject:\n  m_Name: Rock\n").toString("base64") };
  const seed = await a.request(envelope("hierarchy_seed", { userId: a.userId, sceneId: newScene,
    authorityEpoch: a.ack.authorityEpoch, baseRevision: 0, objects: [{ objectId, name: "Rock", parentObjectId: "", siblingIndex: 0,
      localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } }] }));
  assert.equal(seed.type, "hierarchy_seed_accepted", JSON.stringify(seed));
  const added = await a.request(envelope("asset_file", { userId: a.userId, authorityEpoch: a.ack.authorityEpoch, ...scene }));
  assert.deepEqual([added.type, added.outcome], ["asset_file_applied", "added"], JSON.stringify(added));
  const removed = await b.request(envelope("asset_file", { userId: b.userId, authorityEpoch: b.ack.authorityEpoch,
    asset: scene.asset, path: "", data: "" }));
  assert.equal(removed.type, "asset_file_applied", JSON.stringify(removed));
  const edited = await a.request(envelope("hierarchy_operation", { userId: a.userId, authorityEpoch: a.ack.authorityEpoch,
    operationId: "rename-durable-scene", kind: "rename_object", sceneId: newScene, objectId, baseRevision: seed.serverRevision, name: "Boulder" }));
  assert.equal(edited.type, "hierarchy_applied", JSON.stringify(edited));
  await f.restart();
  const late = await f.connect({ userId: "scene-late", assets: true, assetFiles: true });
  assert.equal(late.ack.durableSessionId, a.ack.durableSessionId);
  assert.notEqual(late.ack.authorityEpoch, a.ack.authorityEpoch);
  const hierarchy = await late.next(m => m.type === "hierarchy_snapshot");
  assert.deepEqual(hierarchy.sceneIds, [newScene]);
  assert.equal(hierarchy.serverRevision, edited.serverRevision);
  assert.deepEqual(hierarchy.objects.map(o => [o.objectId, o.name]), [[objectId, "Boulder"]]);
  // The hello sends the asset-edits snapshot after all asset-file pages.
  const files = [];
  for (;;) {
    const message = await late.next(m => m.type === "asset_files_snapshot" || m.type === "asset_edits_snapshot");
    if (message.type === "asset_edits_snapshot") break;
    files.push(...message.files);
  }
  assert.deepEqual(files, [scene]);
  assert.equal(removed.outcome, "kept");
});
