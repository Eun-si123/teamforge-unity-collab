// One real Unity Editor + a Node peer fixture. Uses the production signed
// publication, WebSocket and Collider paths; never counts as two-Editor proof.
import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { mkdir, open, readFile, rename, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { WebSocket, WebSocketServer } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { ProjectPeerEngine } from "../../project-peer/src/project-peer.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { buildManifest } from "../../project-peer/src/manifest.mjs";
import { createDescriptor } from "../../project-peer/src/descriptor.mjs";
import { generateIdentity } from "../../project-peer/src/identity.mjs";
import { createUnityProject } from "../../project-peer/test/helpers.mjs";
import { createComponentFixtureWait } from "./ci-component-fixture-deadline.mjs";

import { createOwnedRelayFault, runOwnedRelayFaultPhase } from "./ci-component-relay-fault.mjs";

const workspace = fileURLToPath(new URL("../../", import.meta.url));
const evidence = path.join(workspace, "test-results/component-e2e");
const projectId = "ci-m1-project", sessionId = "ci-m1-session", userId = "ci-m1-peer";
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
let server, relay, peer, sequence = 0, stopping = false, holdNextAck = false;
const relaySockets = new Set();
let reopenTraffic, prefabTraffic;
const relayFault = createOwnedRelayFault();
const envelope = (type, fields = {}) => ({ type, protocolVersion: 1, requestId: `ci-component-${++sequence}`, ...fields });

async function boundedRead(file, maximum) {
  const input = await open(file, "r");
  try {
    const stat = await input.stat();
    assert(stat.isFile() && stat.size > 0 && stat.size <= maximum, "Invalid fixture file size.");
    const bytes = Buffer.alloc(stat.size + 1);
    let offset = 0;
    while (offset < bytes.length) {
      const { bytesRead } = await input.read(bytes, offset, bytes.length - offset);
      if (!bytesRead) break;
      offset += bytesRead;
    }
    assert.equal(offset, stat.size, "Fixture changed during its bounded read.");
    return bytes.subarray(0, offset);
  } finally { await input.close(); }
}
async function output(name, value) {
  const file = path.join(evidence, name);
  await writeFile(file + ".tmp", JSON.stringify(value));
  await rename(file + ".tmp", file);
}
const { waitForEditorRequest, waitForTraffic: waitJson } = createComponentFixtureWait({
  readJson: async name => JSON.parse(await boundedRead(path.join(evidence, name), 512 * 1024)),
  isStopping: () => stopping,
  trafficMinutes: 15,
});

async function client(url) {
  const socket = new WebSocket(url), queue = [], waiters = [];
  socket.on("message", data => {
    const row = JSON.parse(data.toString("utf8"));
    const index = waiters.findIndex(x => x.predicate(row));
    if (index < 0) queue.push(row);
    else { const [waiter] = waiters.splice(index, 1); clearTimeout(waiter.timer); waiter.resolve(row); }
  });
  await new Promise((resolve, reject) => { socket.once("open", resolve); socket.once("error", reject); });
  function next(predicate) {
    const index = queue.findIndex(predicate);
    if (index >= 0) return Promise.resolve(queue.splice(index, 1)[0]);
    return new Promise((resolve, reject) => {
      const waiter = { predicate, resolve, timer: null };
      waiter.timer = setTimeout(() => { waiters.splice(waiters.indexOf(waiter), 1); reject(new Error("Component CI peer response timeout.")); }, 10_000);
      waiters.push(waiter);
    });
  }
  return { socket, next, async request(value) {
    const answer = next(row => row.requestId === value.requestId);
    socket.send(JSON.stringify(value));
    const result = await answer;
    assert.notEqual(result.type, "error", JSON.stringify(result));
    assert.notEqual(result.type, "component_property_rejected", JSON.stringify(result));
    return result;
  } };
}
async function connectPeer(url, session = sessionId) {
  const connected = await client(url);
  const ack = await connected.request(envelope("hello", {
    projectId, sessionId: session, userId, userName: "CI M1 Node peer", userColor: "#AABBCC",
    supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true,
    supportsProjectTransfer: true, supportsComponentPropertySync: true,
    ...(session === sessionId ? {} : {
      supportsRectTransformLayout: true, supportsPrefabInstanceCreate: true, supportsPrefabSourceOrder: true, supportsPrefabChildScale: true, supportsPrefabChildActive: true, supportsPrefabOverrides: true,
    }),
  }));
  assert.equal(ack.componentPropertySyncEnabled, true);
  if (session !== sessionId) { assert.equal(ack.prefabSourceOrderEnabled, true); assert.equal(ack.prefabChildActiveEnabled, true); }
  return connected;
}
async function startOwnedRelay(upstreamUrl) {
  // Fault injection touches only this fixture's Unity connection. No NIC,
  // firewall, remote management socket or unrelated TeamForge Session changes.
  relay = new WebSocketServer({ host: "127.0.0.1", port: 5082 });
  relay.on("connection", downstream => {
    const upstream = relayFault.admit(downstream, () => new WebSocket(upstreamUrl));
    if (!upstream) return;
    const queued = [];
    relaySockets.add(downstream); relaySockets.add(upstream);
    downstream.on("message", data => {
      if (prefabTraffic) {
        const message = JSON.parse(data.toString("utf8"));
        if (message.type === "component_scene_join" || message.type === "hierarchy_operation") prefabTraffic.push(message);
      }
      if (reopenTraffic) {
        const message = JSON.parse(data.toString("utf8"));
        if (["component_snapshot_request", "component_scene_join", "component_property_set",
          "component_structure_set", "hierarchy_seed"].includes(message.type)) reopenTraffic.push(message.type);
      }
      if (upstream.readyState === WebSocket.OPEN) upstream.send(data.toString("utf8"));
      else queued.push(data.toString("utf8"));
    });
    upstream.on("open", () => {
      for (const frame of queued) upstream.send(frame);
      queued.length = 0;
    });
    upstream.on("message", data => {
      const message = JSON.parse(data.toString("utf8"));
      if (holdNextAck && message.type === "component_property_applied" && message.requestId) {
        holdNextAck = false;
        // The server has committed; the origin intentionally never sees this
        // ACK. Recovery must discover the commit through its real snapshot.
        void output("held-ack.json", { operationId: message.operationId, serverRevision: message.serverRevision });
      } else if (downstream.readyState === WebSocket.OPEN) downstream.send(data.toString("utf8"));
    });
    downstream.on("close", () => { relaySockets.delete(downstream); upstream.terminate(); });
    upstream.on("close", () => { relaySockets.delete(upstream); downstream.terminate(); });
    downstream.on("error", () => upstream.terminate());
    upstream.on("error", () => downstream.terminate());
  });
  await new Promise((resolve, reject) => { relay.once("listening", resolve); relay.once("error", reject); });
}
async function stop() {
  if (stopping) return;
  stopping = true;
  peer?.socket.terminate();
  for (const socket of relaySockets) socket.terminate();
  if (relay) await new Promise(resolve => relay.close(resolve));
  await server?.stop();
}
process.once("SIGTERM", () => void stop());
process.once("SIGINT", () => void stop());

try {
  await mkdir(evidence, { recursive: true });
  await output("waiting.json", { ready: true });
  const request = await waitForEditorRequest();
  assert(/^Assets\/__TeamForgeM1E2E\/[a-f0-9]{32}\.unity$/u.test(request.scenePath), "Invalid fixed fixture Scene path.");
  assert(/^(?!0{32})[a-f0-9]{32}$/u.test(request.sceneId));
  assert(Array.isArray(request.components) && request.components.length === 2);
  assert(Array.isArray(request.properties) && request.properties.length === 6);
  const sceneFile = path.join(workspace, "unity-project", request.scenePath);
  const sceneBytes = await boundedRead(sceneFile, 16 * 1024 * 1024);
  const metaBytes = await boundedRead(sceneFile + ".meta", 64 * 1024);
  const fixtureRoot = path.join(evidence, "fixture");
  const sourceRoot = path.join(fixtureRoot, "source");
  const assetFiles = { [request.scenePath]: sceneBytes, [request.scenePath + ".meta"]: metaBytes };
  if (request.prefabPath) {
    assert.equal(request.prefabPath, request.scenePath.replace(/\.unity$/u, ".prefab"));
    for (const item of [request.prefabPath, request.prefabPath + ".unity"]) {
      const file = path.join(workspace, "unity-project", item);
      assetFiles[item] = await boundedRead(file, 2 * 1024 * 1024);
      assetFiles[item + ".meta"] = await boundedRead(file + ".meta", 64 * 1024);
    }
  }
  await createUnityProject(sourceRoot, { unityVersion: request.unityVersion, assetFiles });
  const projectUuid = randomUUID(), managedRoot = path.join(fixtureRoot, "managed");
  const engine = new ProjectPeerEngine({ managedRoot });
  await engine.ensureProject({ projectId, projectUuid });
  const metadataRoot = engine.metadataRoot(projectUuid);
  const store = new ChunkStore(path.join(metadataRoot, "chunks"));
  const { manifest } = await buildManifest({ projectRoot: sourceRoot, projectUuid, baselineRevision: 1, store });
  const descriptor = createDescriptor({ projectId, projectUuid, baselineRevision: 1,
    manifestHash: manifest.manifestHash, unityVersion: request.unityVersion,
    ownerIdentity: generateIdentity("CI Component fixture") });
  for (const [directory, hash, value] of [["manifests", manifest.manifestHash, manifest], ["descriptors", descriptor.descriptorHash, descriptor]]) {
    await mkdir(path.join(metadataRoot, directory), { recursive: true });
    await writeFile(path.join(metadataRoot, directory, hash + ".json"), JSON.stringify(value));
  }
  await writeFile(engine.publishedPointerPath(projectUuid), JSON.stringify({ schemaVersion: 1,
    projectUuid, baselineRevision: 1, manifestHash: manifest.manifestHash,
    descriptorHash: descriptor.descriptorHash, ownerKeyId: descriptor.ownerKeyId, approvedAtUnixMs: Date.now() }));
  server = createTeamForgeServer({ host: "127.0.0.1", port: 5081,
    enableComponentPropertySync: true, componentProjectManagedRoot: managedRoot });
  const endpoint = await server.start(), serverAddress = `http://127.0.0.1:${endpoint.port}`;
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  await startOwnedRelay(url);
  peer = await connectPeer(url);
  const { descriptorSchemaVersion, projectId: ignoredProjectId, ...baseline } = descriptor;
  const published = await peer.request(envelope("project_baseline_publish", { userId, ...baseline }));
  assert.equal(published.type, "project_baseline_changed");
  const localDescriptor = { schemaVersion: 1 };
  for (const field of ["projectUuid", "baselineRevision", "manifestHash", "descriptorHash", "unityVersion",
    "teamForgePackageVersion", "realtimeProtocolVersion", "transferProtocolVersion", "manifestSchemaVersion"])
    localDescriptor[field] = descriptor[field];
  await output("ready.json", { serverAddress: "http://127.0.0.1:5082", projectId, sessionId, descriptor: localDescriptor });
  const joinScene = baseRevision => peer.request(envelope("component_scene_join", {
    sceneId: request.sceneId, scenePath: request.scenePath,
    sceneFileSha256: sha(sceneBytes), sceneMetaSha256: sha(metaBytes),
    baseRevision, components: request.components, properties: request.properties,
  }));
  // Join before the native gestures. Queue the broadcasts without imposing
  // a per-gesture timeout on the Unity Editor or trusting its own ACKs.
  const watch = await waitJson("phase.json", value => value.phase === "watch_radius");
  const sphere = request.components.find(row => row.typeName === "UnityEngine.SphereCollider");
  assert(sphere && sphere.objectId === request.objectId);
  const radius = view => view.properties.find(row => row.componentId === sphere.componentId &&
    row.objectId === sphere.objectId && row.typeName === sphere.typeName && row.propertyPath === "m_Radius");
  const start = await joinScene(watch.serverRevision);
  assert.equal(start.type, "component_snapshot");
  assert.equal(radius(start).value, 2.5);
  assert.equal(radius(start).serverRevision, start.serverRevision);
  await output("radius-ready.json", { ready: true });

  const phase = await waitJson("phase.json", value => value.phase === "remote");
  assert.equal(phase.sceneId, request.sceneId);
  assert(request.components.some(row => row.objectId === phase.objectId && row.componentId === phase.componentId && row.typeName === "UnityEngine.BoxCollider"));
  const radiusHistory = [];
  for (const inverse of [-1, -1, 1, 0, 3, 2]) {
    const event = await peer.next(value => value.type === "component_property_applied");
    assert.equal(event.requestId, "");
    assert.equal(event.userId, "ci-m1-unity");
    assert(typeof event.operationId === "string" && event.operationId.length > 0);
    assert(!radiusHistory.some(row => row.operationId === event.operationId));
    assert.equal(event.replayed, false);
    assert.equal(event.sceneId, request.sceneId);
    assert.equal(event.epoch, start.epoch);
    assert.equal(event.objectId, sphere.objectId);
    assert.equal(event.componentId, sphere.componentId);
    assert.equal(event.typeName, sphere.typeName);
    assert.equal(event.propertyPath, "m_Radius");
    assert.equal(event.valueKind, "float");
    assert.equal(event.value, radiusHistory.length % 2 ? 2.5 : 3.5);
    assert.equal(event.compensatesOperationId, inverse === -1 ? "" : radiusHistory[inverse].operationId);
    assert(event.serverRevision > (radiusHistory.at(-1)?.serverRevision ?? start.serverRevision));
    radiusHistory.push({ operationId: event.operationId, serverRevision: event.serverRevision });
  }
  // A fresh Hello obtains the common revision after Unity's local commits.
  peer.socket.terminate();
  peer = await connectPeer(url);
  const hierarchy = await peer.next(value => value.type === "hierarchy_snapshot");
  const snapshot = await joinScene(hierarchy.serverRevision);
  assert.equal(snapshot.type, "component_snapshot");
  assert.equal(snapshot.epoch, start.epoch);
  assert.equal(radius(snapshot).value, 2.5);
  assert.equal(radius(snapshot).serverRevision, radiusHistory.at(-1).serverRevision);
  const target = snapshot.properties.find(row => row.componentId === phase.componentId && row.propertyPath === "m_Center");
  assert(target);
  const lock = await peer.request(envelope("lock_request", { userId, sceneId: request.sceneId, objectId: phase.objectId }));
  assert.equal(lock.type, "lock_granted");
  const committed = await peer.request(envelope("component_property_set", {
    operationId: "ci-m1-peer-center", sceneId: request.sceneId, objectId: phase.objectId,
    componentId: phase.componentId, typeName: "UnityEngine.BoxCollider", propertyPath: "m_Center", valueKind: "vector3",
    value: { x: 7, y: 8, z: 9 }, epoch: snapshot.epoch, baseRevision: snapshot.serverRevision,
    expectedRevision: target.serverRevision, expectedValue: target.value, compensatesOperationId: "",
  }));
  assert.equal(committed.type, "component_property_applied");
  const released = await peer.request(envelope("lock_release", { userId, sceneId: request.sceneId, objectId: phase.objectId }));
  assert.equal(released.type, "lock_released");
  assert.equal(released.reason, "client_release");
  assert.equal(released.sceneId, request.sceneId);
  assert.equal(released.objectId, phase.objectId);
  assert.equal(released.previousOwnerUserId, userId);
  assert.equal(released.previousOwnerConnectionId, lock.lockState.ownerConnectionId);
  reopenTraffic = [];
  await output("peer-result.json", {
    remoteCommitted: true, serverRevision: committed.serverRevision, radiusHistory,
    releaseRequestId: released.requestId, releasedOwnerConnectionId: released.previousOwnerConnectionId,
  });
  await waitJson("phase.json", value => value.phase === "scene_closed");
  assert.deepEqual(reopenTraffic, []);
  const recover = () => peer.request(envelope("component_snapshot_request", { sceneId: request.sceneId, epoch: snapshot.epoch }));
  const trigger = view => view.properties.find(row => row.componentId === phase.componentId &&
    row.objectId === phase.objectId && row.typeName === "UnityEngine.BoxCollider" && row.propertyPath === "m_IsTrigger");
  const saved = await recover();
  assert.equal(trigger(saved).value, true);
  const lease = await peer.request(envelope("lock_request", { userId, sceneId: request.sceneId, objectId: phase.objectId }));
  assert.equal(lease.type, "lock_granted");
  const closed = await peer.request(envelope("component_property_set", {
    operationId: "ci-m1-peer-trigger", sceneId: request.sceneId, objectId: phase.objectId,
    componentId: phase.componentId, typeName: "UnityEngine.BoxCollider", propertyPath: "m_IsTrigger", valueKind: "boolean",
    value: false, epoch: snapshot.epoch, baseRevision: saved.serverRevision,
    expectedRevision: trigger(saved).serverRevision, expectedValue: true, compensatesOperationId: "",
  }));
  assert.equal(closed.type, "component_property_applied");
  assert.equal(closed.value, false);
  const unlocked = await peer.request(envelope("lock_release", { userId, sceneId: request.sceneId, objectId: phase.objectId }));
  assert.equal(unlocked.type, "lock_released");
  await output("closed-edit.json", { operationId: closed.operationId, serverRevision: closed.serverRevision,
    snapshotHash: closed.snapshotHash, releaseRequestId: unlocked.requestId });
  await waitJson("phase.json", value => value.phase === "reopened_edit");
  assert.deepEqual(reopenTraffic, ["component_snapshot_request", "component_property_set"]);
  const observedRequests = reopenTraffic;
  reopenTraffic = null;
  const next = await peer.next(value => value.type === "component_property_applied" && value.serverRevision > closed.serverRevision);
  assert.equal(next.requestId, "");
  assert.equal(next.userId, "ci-m1-unity");
  assert.equal(next.sceneId, request.sceneId);
  assert.equal(next.epoch, snapshot.epoch);
  assert.equal(next.objectId, sphere.objectId);
  assert.equal(next.componentId, sphere.componentId);
  assert.equal(next.propertyPath, "m_Radius");
  assert.equal(next.value, 2.75);
  assert.equal(next.baseRevision, closed.serverRevision);
  const current = await recover();
  assert.equal(trigger(current).value, false);
  assert.equal(radius(current).value, next.value);
  assert.equal(radius(current).serverRevision, next.serverRevision);
  await output("reopened-edit.json", { operationId: next.operationId, serverRevision: next.serverRevision,
    observedRequests, baseRevision: next.baseRevision, trigger: trigger(current).value, radius: radius(current).value });
  await waitJson("phase.json", value => value.phase === "hold_next_ack");
  holdNextAck = true;
  await output("fault-ready.json", { ready: true, fault: "origin-commit-ack-loss" });
  // Opt in from a new Editor fixture; legacy runs keep the ACK-only sequence.
  if (request.exerciseAutomaticReconnect === true) {
    await runOwnedRelayFaultPhase({ fault: relayFault, waitJson, output });
  }
  if (request.prefabPath) await exercisePrefabPlacement(url, request.prefabPath, assetFiles);
  const result = await waitJson("result.json", value => value.passed === true);
  assert.equal(result.passed, true);
  await output("fixture-result.json", { passed: true, evidenceClass: "one-unity-editor-plus-node-peer",
    sourceSha: process.env.GITHUB_SHA ?? "local-uncommitted", unityVersion: request.unityVersion,
    remoteCommitted: true });
  await stop();
} catch (error) {
  if (!stopping) {
    await output("failure.json", { passed: false, reason: String(error.message).slice(0, 2048) }).catch(() => {});
    console.error("Component E2E fixture failed:", error.message);
    process.exitCode = 1;
  }
  await stop();
}

// Forward the actual Editor create, with new envelope identity, into two
// independently admitted empty-of-instances Sessions. Never synthesize rows.
async function exercisePrefabPlacement(url, prefabPath, assets) {
  const scenePath = prefabPath + ".unity";
  let placement;
  for (const role of ["active-sender", "active-matching", "sender", "matching", "reordered"]) {
    const activeMode=role.startsWith("active-");
    await waitJson("prefab-" + role + "-start.json");
    peer.socket.terminate();
    peer = await connectPeer(url, sessionId + "-" + role);
    prefabTraffic = [];
    await output("prefab-" + role + "-ready.json", { sessionId: sessionId + "-" + role });
    const step = await waitJson("prefab-" + role + "-admitted.json");
    const joins = prefabTraffic.filter(row => row.type === "component_scene_join");
    assert.equal(joins.length, 1);
    const join = joins[0];
    assert.equal(join.scenePath, scenePath);
    assert.equal(join.sceneFileSha256, sha(assets[scenePath]));
    assert.equal(join.sceneMetaSha256, sha(assets[scenePath + ".meta"]));
    const same = sha(await boundedRead(path.join(workspace, "unity-project", prefabPath), 2 * 1024 * 1024)) === sha(assets[prefabPath]);
    assert.equal(same, role !== "reordered");
    if (role.endsWith("sender")) {
      const applied = await peer.next(row => row.type === "hierarchy_applied" && row.operationId === step.operationId);
      const commands = prefabTraffic.filter(row => row.type === "hierarchy_operation");
      assert.equal(commands.length, 1);
      [placement] = commands;
      assert.equal(placement.kind, "create_object");
      assert.equal(placement.activeState, activeMode ? "active" : "inactive");
      assert.equal(applied.changedObjects.find(row => row.objectId === placement.objectId).activeState, placement.activeState);
      assert.deepEqual(placement.prefabParts.map(part => part.activeState), ["active", activeMode ? "active" : "inactive"]);
      for (const part of placement.prefabParts) {
        assert.equal(applied.changedObjects.find(row => row.objectId === part.objectId).activeState, part.activeState);
      }
      assert.deepEqual(placement.localScale, activeMode ? {x:1,y:1,z:1} : { x: 2, y: 0.5, z: 1.5 });
      assert.deepEqual(applied.changedObjects.find(row => row.objectId === placement.objectId).localScale, placement.localScale);
      assert.equal(placement.operationId, applied.operationId);
      assert.equal(placement.prefabParts.length, 2);
      assert.equal(placement.prefabAssetGuid, step.guid);
      // Unity file IDs can exceed Number.MAX_SAFE_INTEGER. Keep decimal strings.
      const order = [step.rootSourceId, ...step.sourceIds]
        .map((id, i) => `${step.guid}:${id}:${i === 0 ? 2 : 0}\n`).join("");
      assert.equal(placement.prefabSourceOrderHash, sha(order));
      assert.equal(applied.changedObjects.find(row => row.objectId === placement.objectId).prefabSourceOrderHash,
        placement.prefabSourceOrderHash);
      assert.deepEqual(placement.prefabParts.map(part => part.objectId), step.ids);
      if (activeMode) {
        assert.deepEqual(placement.prefabChildActiveIds, [step.ids[1]]);
        assert.equal(placement.prefabChildScaleIds,undefined);
        const marked = applied.changedObjects.filter(row=>row.prefabChildActive===true);
        assert.deepEqual(marked.map(row=>row.objectId),[step.ids[1]]);
        assert.equal(marked[0].activeState,"active");
        assert.deepEqual(placement.prefabParts.map(part=>part.localScale),[{x:1,y:1,z:1},{x:1,y:1,z:1}]);
      } else {
        assert.deepEqual(placement.prefabChildScaleIds, [step.ids[0]]);
        assert.deepEqual(placement.prefabParts[0].localScale, {x:0.5,y:2,z:1.25});
        assert.deepEqual(placement.prefabParts[1].localScale, {x:1,y:1,z:1});
        const marked = applied.changedObjects.filter(row=>row.prefabChildScale===true);
        assert.equal(marked.length,1);
        assert.equal(marked[0].objectId,step.ids[0]);
        assert.deepEqual(marked[0].localScale,placement.prefabParts[0].localScale);
      }
      assert.equal(applied.changedObjects.length, 3);
      await output(activeMode ? "prefab-active-create.json" : "prefab-create.json", placement);
      continue;
    }
    assert.equal(join.sceneId, placement.sceneId);
    const snapshot = await peer.request({ ...join, ...envelope("component_scene_join"), baseRevision: step.serverRevision });
    assert.equal(snapshot.type, "component_snapshot");
    const applied = await peer.request({ ...placement, ...envelope("hierarchy_operation"), userId,
      operationId: "place-" + role, baseRevision: snapshot.serverRevision });
    assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
    assert.equal(applied.changedObjects.length, 3);
    if (activeMode) assert.deepEqual(applied.changedObjects.filter(row=>row.prefabChildActive===true).map(row=>row.objectId),placement.prefabChildActiveIds);
    else assert.deepEqual(applied.changedObjects.filter(row=>row.prefabChildScale===true).map(row=>row.objectId),placement.prefabChildScaleIds);
    await output("prefab-" + role + "-sent.json", { operationId: applied.operationId,
      signedScene: true, matchesSignedPrefab: same, serverRevision: applied.serverRevision });
  }
  prefabTraffic = null;
}
