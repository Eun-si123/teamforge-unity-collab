// One actual Unity Editor and a Node peer exercise production Component
// lifecycle collaboration. This fixture does not establish two-Editor proof.
import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { chmod, mkdir, open, rename, writeFile } from "node:fs/promises";
import path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { WebSocket, WebSocketServer } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { validateDescriptor } from "../../project-peer/src/descriptor.mjs";
import { createBootstrapInvite, SESSION_JOIN_CODE_FORMAT, SESSION_JOIN_CODE_PREFIX,
  validateBootstrapInvite } from "../../project-peer/src/bootstrap-invite.mjs";
import { PRODUCT_VERSION } from "../../project-peer/src/constants.mjs";
import { createInvite } from "../../project-peer/src/invite.mjs";
import { signGeneration } from "./ci-signed-scene.mjs";
import { generateIdentity } from "../../project-peer/src/identity.mjs";
import { createComponentFixtureWait } from "./ci-component-fixture-deadline.mjs";

const workspace = fileURLToPath(new URL("../../", import.meta.url));
const evidence = path.join(workspace, "test-results/component-structure-e2e");
const projectId = "ci-m2-project", sessionId = "ci-m2-session", userId = "ci-m2-peer";
const guestTarget = { projectId, sessionId, serverAddress: "http://127.0.0.1:5084", realtimePath: "ws" };
const sourceSha = process.env.GITHUB_SHA ?? "local-uncommitted";
// The clone Editor runs later, after the source Editor and its Coordinator exit.
const versionB = process.argv[2] === "--version-b";
const returnA = process.argv[2] === "--return-a";
const followup = versionB || returnA;
const primitiveEnabled = followup || process.env.TEAMFORGE_PRIMITIVE_E2E === "1";
const durableEnabled = followup || process.env.TEAMFORGE_DURABLE_E2E === "1";
const durableTransformEnabled = followup || process.env.TEAMFORGE_DURABLE_TRANSFORM_E2E === "1";
const durableHierarchyEnabled = followup || process.env.TEAMFORGE_DURABLE_HIERARCHY_E2E === "1";
const durableReparentEnabled = followup || process.env.TEAMFORGE_DURABLE_REPARENT_E2E === "1";
const durableSiblingEnabled = followup || process.env.TEAMFORGE_DURABLE_SIBLING_E2E === "1";
const recoveredOwnerName = "M4 reviewed local Hierarchy name";
const authorityEpochCommands = new Set([
  "hierarchy_seed", "hierarchy_operation", "transform_update", "lock_request", "lock_release", "component_scene_join",
]);
const uuid = /^(?!00000000-0000-0000-0000-000000000000$)[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/u;
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
let inspectorProbe;
let server, relay, peer, sequence = 0, stopping = false, holdNextAck = false;
let holdPrimitiveDeleteTarget = "";
let placementProbe, siblingProbe, receivingUndoProbe;
const relaySockets = new Set();
let transitionWrites, renameFault, coldEditorId;
const envelope = (type, fields = {}) => ({
  type, protocolVersion: 1, requestId: "ci-structure-" + ++sequence, ...fields,
});

async function boundedRead(file, maximum) {
  const input = await open(file, "r");
  try {
    const stat = await input.stat();
    assert(stat.isFile() && stat.size > 0 && stat.size <= maximum, "Invalid bounded fixture file.");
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
  // This function emits only the already-published, synthetic top-level
  // fixture evidence. The cold Editor wrapper uses umask 077 for private
  // handoffs; ensure the host runner can read these two public receipts
  // without changing the private nested fixture or the process umask.
  if (versionB && (name === "version-b-ready.json" || name === "version-b-result.json"))
    await chmod(file + ".tmp", 0o644);
  await rename(file + ".tmp", file);
}

const { waitForEditorRequest, waitForTraffic: waitJson } = createComponentFixtureWait({
  readJson: async name => JSON.parse(await boundedRead(path.join(evidence, name), 512 * 1024)),
  isStopping: () => stopping,
  trafficMinutes: 20,
});

async function client(url) {
  const socket = new WebSocket(url), queue = [], waiters = [];
  socket.on("message", data => {
    const row = JSON.parse(data.toString("utf8"));
    const index = waiters.findIndex(waiter => waiter.predicate(row));
    if (index < 0) queue.push(row);
    else {
      const [waiter] = waiters.splice(index, 1);
      clearTimeout(waiter.timer);
      waiter.resolve(row);
    }
  });
  await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("M2 fixture socket open timeout.")), 10_000);
    socket.once("open", () => { clearTimeout(timer); resolve(); });
    socket.once("error", error => { clearTimeout(timer); reject(error); });
  });
  function next(predicate) {
    const index = queue.findIndex(predicate);
    if (index >= 0) return Promise.resolve(queue.splice(index, 1)[0]);
    return new Promise((resolve, reject) => {
      const waiter = { predicate, resolve, timer: null };
      waiter.timer = setTimeout(() => {
        waiters.splice(waiters.indexOf(waiter), 1);
        reject(new Error("M2 fixture response timeout; queued types: " + queue.map(row => row.type).join(", ")));
      }, 15_000);
      waiters.push(waiter);
    });
  }
  const connected = { socket, next, authorityEpoch: "", durableSessionId: "", async request(value) {
    if (durableEnabled && authorityEpochCommands.has(value.type)) {
      assert(uuid.test(connected.authorityEpoch), "A durable write must use its negotiated authority epoch.");
      value = { ...value, authorityEpoch: connected.authorityEpoch };
    }
    const answer = next(row => row.requestId === value.requestId);
    socket.send(JSON.stringify(value));
    const result = await answer;
    assert.notEqual(result.type, "error", JSON.stringify(result));
    assert.notEqual(result.type, "component_property_rejected", JSON.stringify(result));
    assert.notEqual(result.type, "component_structure_rejected", JSON.stringify(result));
    return result;
  } };
  return connected;
}

async function connectPeer(url, peerUserId = userId) {
  const connected = await client(url);
  const acknowledgement = await connected.request(envelope("hello", {
    projectId, sessionId, userId: peerUserId, userName: "CI M2 Node peer", userColor: "#AABBCC",
    supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true,
    supportsProjectTransfer: true, supportsComponentPropertySync: true,
    supportsComponentStructureSync: true,
    ...(primitiveEnabled ? { supportsPrimitiveTemplateSync: true, supportsExtendedCollider: true, supportsStockSurfaces: true } : {}),
    ...(durableEnabled ? { supportsDurableSessionRecovery: true } : {}),
    ...(durableHierarchyEnabled ? { supportsHierarchyRenameRecovery: true } : {}),
    ...(durableReparentEnabled ? { supportsHierarchyReparentRecovery: true } : {}),
    ...(durableSiblingEnabled ? { supportsHierarchySiblingRecovery: true } : {}),
  }));
  assert.equal(acknowledgement.componentPropertySyncEnabled, true);
  assert.equal(acknowledgement.componentStructureSyncEnabled, true);
  if (primitiveEnabled) {
    assert.equal(acknowledgement.primitiveTemplateSyncEnabled, true);
    assert.equal(acknowledgement.extendedColliderEnabled, true);
    assert.equal(acknowledgement.stockSurfacesEnabled, true);
  }
  if (durableEnabled) {
    assert.equal(acknowledgement.durableSessionRecoveryEnabled, true);
    assert(uuid.test(acknowledgement.authorityEpoch));
    assert(uuid.test(acknowledgement.durableSessionId));
    connected.authorityEpoch = acknowledgement.authorityEpoch;
    connected.durableSessionId = acknowledgement.durableSessionId;
  }
  if (durableHierarchyEnabled) assert.equal(acknowledgement.hierarchyRenameRecoveryEnabled, true);
  if (durableReparentEnabled) assert.equal(acknowledgement.hierarchyReparentRecoveryEnabled, true);
  if (durableSiblingEnabled) assert.equal(acknowledgement.hierarchySiblingRecoveryEnabled, true);
  return connected;
}

async function startOwnedRelay(upstreamUrl) {
  // Fault injection owns only this fixture's Editor connection. It never
  // touches NICs, firewalls, remote management or another TeamForge Session.
  relay = new WebSocketServer({ host: "127.0.0.1", port: 5084 });
  relay.on("connection", downstream => {
    const upstream = new WebSocket(upstreamUrl), queued = [];
    let withheldDelete;
    relaySockets.add(downstream); relaySockets.add(upstream);
    downstream.on("message", data => {
      if (inspectorProbe?.drop) {
        const command = JSON.parse(data.toString("utf8"));
        if (command.type === "component_structure_set" && command.kind === "add_component" &&
            command.objectId === inspectorProbe.owner) {
          inspectorProbe.drop(command);
          return;
        }
      }
      if (siblingProbe) {
        const command = JSON.parse(data.toString("utf8"));
        if (command.type === "component_property_set" && command.componentId === siblingProbe.id &&
            command.propertyPath === "m_IsTrigger") {
          siblingProbe.sent.push(command);
          if (siblingProbe.capture) {
            siblingProbe.capture(() => upstream.send(data.toString("utf8")));
            siblingProbe.capture = undefined;
            return;
          }
        }
      }
      if (receivingUndoProbe) {
        const frame = JSON.parse(data.toString("utf8"));
        const commands = frame.type === "realtime_batch" ? frame.messages : [frame];
        receivingUndoProbe.push(...commands.filter(command =>
          command.type === "hierarchy_operation" || command.type === "transform_update"));
      }
      if (placementProbe) {
        const command = JSON.parse(data.toString("utf8"));
        if (command.type === "hierarchy_operation") {
          placementProbe.sent.push(command);
          if (placementProbe.capture && command.kind === "reparent_object" && command.objectId === placementProbe.objectId) {
            placementProbe.capture(() => upstream.send(data.toString("utf8")));
            placementProbe.capture = undefined;
            return;
          }
        }
      }
      if (transitionWrites) {
        const message = JSON.parse(data.toString("utf8"));
        if (versionB && message.type === "hello") {
          assert.match(message.userId, /^[a-f0-9]{32}$/u, "The clean clone must create its own Editor profile.");
          if (coldEditorId) assert.equal(message.userId, coldEditorId);
          coldEditorId = message.userId;
        }
        if (["hierarchy_operation", "transform_update", "component_property_set", "component_structure_set"].includes(message.type))
          transitionWrites.push(message);
        if (renameFault && !renameFault.command && message.type === "hierarchy_operation" &&
            message.kind === "rename_object" && message.sceneId === renameFault.sceneId &&
            message.objectId === renameFault.objectId && message.expectedHierarchyRevision === renameFault.revision) {
          renameFault.command = message;
          if (!renameFault.commit) return; // Separate control. Never forwarded to the Coordinator.
        }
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
      const command = renameFault?.command;
      if (command && message.type === "hierarchy_applied" && message.kind === command.kind &&
          message.requestId === command.requestId && message.operationId === command.operationId &&
          message.userId === command.userId && message.sceneId === command.sceneId && message.objectId === command.objectId) {
        renameFault.held.push(message);
        return; // Only the originating Editor misses the exact reviewed receipt.
      }
      if (renameFault?.gated && (message.type === "hierarchy_snapshot" || renameFault.frames.length)) {
        renameFault.frames.push({ downstream, message });
        return;
      }
      if (inspectorProbe && message.type === "component_structure_applied" && message.requestId &&
          message.kind === "add_component" && message.objectId === inspectorProbe.owner) {
        inspectorProbe.captured(() => downstream.send(data.toString("utf8")));
        return;
      }
      // Of an edit. The Editor's report on a revision that is no longer the latest is refused too.
      if (siblingProbe && message.type === "component_property_rejected" && message.operationId) siblingProbe.refusals.push(message);
      if (placementProbe && message.type === "hierarchy_conflict")
        placementProbe.conflicts.push({ ...message, sentBeforeConflict: placementProbe.sent.length });
      if (message.type === "hierarchy_applied" && message.kind === "delete_object" && message.componentTopologyChanged &&
          (message.objectId === holdPrimitiveDeleteTarget || message.operationId === withheldDelete?.operationId)) {
        if (!withheldDelete) {
          holdPrimitiveDeleteTarget = "";
          withheldDelete = { operationId: message.operationId, objectId: message.objectId, serverRevision: message.serverRevision };
          void output("durable-delete-held.json", withheldDelete).catch(error => {
            console.error("Could not record the fixture's held deletion:", error.code ?? "write_failed");
            process.exitCode = 1;
            void stop();
          });
        }
        return;
      }
      if (message.type === "component_topology_changed" && message.serverRevision === withheldDelete?.serverRevision) return;
      if (holdNextAck && message.type === "component_structure_applied" && message.requestId) {
        holdNextAck = false;
        void output("held-ack.json", {
          operationId: message.operationId, componentId: message.componentId,
          serverRevision: message.serverRevision,
        }).catch(error => {
          console.error("M2 fixture could not record its owned fault marker:", error.code ?? "write_failed");
          process.exitCode = 1;
          void stop();
        });
      } else if (downstream.readyState === WebSocket.OPEN) downstream.send(data.toString("utf8"));
    });
    downstream.on("close", () => { relaySockets.delete(downstream); upstream.terminate(); });
    upstream.on("close", () => { relaySockets.delete(upstream); downstream.terminate(); });
    downstream.on("error", () => upstream.terminate());
    upstream.on("error", () => downstream.terminate());
  });
  await new Promise((resolve, reject) => {
    relay.once("listening", resolve); relay.once("error", reject);
  });
}

// The Editor's Cube edit is on its way when a teammate changes the Sphere
// twice, then adds a Collider to it and removes it again.
async function raceColliderEdits(before, centerOperationId, cubeId, sphereId) {
  const { sceneId, objectId } = before.components.find(row => row.componentId === sphereId);
  const lock = { userId, sceneId, objectId };
  assert.equal((await peer.request(envelope("lock_request", lock))).type, "lock_granted");
  siblingProbe = { id: cubeId, sent: [], refusals: [] };
  const held = new Promise(resolve => { siblingProbe.capture = resolve; });
  await output("sibling-armed.json", { centerOperationId });
  let timer, resume;
  try {
    resume = await Promise.race([held, new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error("Expected an in-flight Collider edit.")), 30_000);
    })]);
  } finally { clearTimeout(timer); }
  let accepted;
  for (const [path, value] of [["m_IsTrigger", true], ["m_Center", { x: 3, y: 0, z: 0 }]]) {
    const field = before.properties.find(row => row.componentId === sphereId && row.propertyPath === path);
    accepted = await peer.request(envelope("component_property_set", {
      operationId: "ci-m3-sibling-peer-" + path, sceneId, epoch: before.epoch, objectId, componentId: sphereId,
      typeName: field.typeName, propertyPath: path, valueKind: field.valueKind, value,
      baseRevision: before.serverRevision, expectedRevision: field.serverRevision,
      expectedValue: field.value, compensatesOperationId: "",
    }));
    assert.equal(accepted.type, "component_property_applied", accepted.error);
  }
  const extra = { sceneId, epoch: before.epoch, objectId, componentId: "tf:c:" + randomUUID().replaceAll("-", ""),
    typeName: "UnityEngine.BoxCollider", baseRevision: before.serverRevision, compensatesOperationId: "" };
  for (const [kind, expected] of [["add_component", 0], ["remove_component", accepted.serverRevision + 1]]) {
    accepted = await peer.request(envelope("component_structure_set", { ...extra, kind,
      operationId: "ci-m3-sibling-peer-" + kind, expectedComponentRevision: expected }));
    assert.equal(accepted.type, "component_structure_applied", accepted.error);
  }
  resume();
  const committed = await peer.next(row => row.type === "component_property_applied" &&
    row.componentId === cubeId && row.propertyPath === "m_IsTrigger");
  const { sent, refusals } = siblingProbe;
  siblingProbe = undefined;
  assert.deepEqual(refusals, []);
  assert.equal(sent.length, 1);
  assert.equal(sent[0].baseRevision, before.serverRevision);
  assert.equal(committed.operationId, sent[0].operationId);
  assert.equal(committed.userId, "ci-m2-unity");
  assert.equal(committed.value, true);
  assert.equal(committed.baseRevision, accepted.serverRevision);
  assert.equal(committed.serverRevision, accepted.serverRevision + 1);
  assert.equal((await peer.request(envelope("lock_release", lock))).type, "lock_released");
  return committed;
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

async function drainEditor() {
  const deadline = Date.now() + 5000;
  while (relaySockets.size && Date.now() < deadline) await delay(25);
  assert.equal(relaySockets.size, 0, "Observe all Editor commands through disconnect.");
}

function checkRenameCommand(sent, request, name, epoch) {
  assert.equal(sent.type, "hierarchy_operation");
  assert.equal(sent.kind, "rename_object");
  assert.equal(sent.sceneId, request.sceneId);
  assert.equal(sent.objectId, request.objectId);
  assert.equal(sent.name, name);
  assert.equal(sent.authorityEpoch, epoch);
  assert.equal(sent.userId, versionB ? coldEditorId : "ci-m2-unity");
  assert.match(sent.operationId, /^[a-f0-9]{32}$/u);
  assert.match(sent.requestId, /^[a-f0-9]{32}$/u);
}

function checkRenameApplied(sent, applied, revision) {
  assert.equal(applied.kind, sent.kind);
  assert.equal(applied.requestId, sent.requestId);
  assert.equal(applied.objectId, sent.objectId);
  assert.equal(applied.sceneId, sent.sceneId);
  assert(!applied.replayed);
  assert.equal(applied.operationId, sent.operationId);
  assert.equal(applied.userId, sent.userId);
  assert.equal(applied.changedObjects.length, 1);
  assert.equal(applied.changedObjects[0].name, sent.name);
  assert.equal(applied.serverRevision, revision + 1);
}

async function witnessRename(url, request, phase, revision, name) {
  const { authorityEpoch, durableSessionId } = peer;
  const receipt = await waitJson(phase + "-disconnected.json");
  const applied = await peer.next(row => row.type === "hierarchy_applied");
  await drainEditor();
  assert.equal(transitionWrites.length, 1, phase + " must send only its own edit, including any rejected attempts.");
  const [sent] = transitionWrites;
  if (versionB) assert(coldEditorId, "A B hello must precede its first accepted edit.");
  checkRenameCommand(sent, request, name, authorityEpoch);
  assert.equal(sent.operationId, receipt.operationId);
  checkRenameApplied(sent, applied, revision);
  peer.socket.terminate();
  peer = await connectPeer(url);
  const after = await peer.next(row => row.type === "hierarchy_snapshot");
  assert.equal(after.serverRevision, applied.serverRevision);
  const owner = after.objects.find(row => row.sceneId === request.sceneId && row.objectId === request.objectId);
  assert.equal(owner?.name, name);
  return { operationId: sent.operationId, editorWrites: transitionWrites.length, objectId: request.objectId,
    authorityEpoch, durableSessionId, serverRevision: after.serverRevision, objects: after.objects };
}

// Exercise both outcomes of the same reviewed draft. A matching receipt on
// the relay plus an independent broadcast prove commit before disconnection.
// Neither path requires the Editor to produce an acknowledgement.
async function interruptReviewedRename(url, serverOptions, request, before, commit) {
  const phase = commit ? "return-a-lost" : "return-a-uncommitted";
  const name = "Version A reviewed after return";
  const target = row => row.sceneId === request.sceneId && row.objectId === request.objectId;
  const original = before.objects.find(target);
  const { authorityEpoch, durableSessionId } = peer;
  const fault = renameFault = { commit, sceneId: request.sceneId, objectId: request.objectId,
    revision: original.hierarchyRevision, held: [], frames: [] };
  await output(phase + "-armed.json", { authorityEpoch });
  const submitted = await waitJson(phase + "-submitted.json", () => fault.command && (!commit || fault.held.length));
  const sent = fault.command;
  checkRenameCommand(sent, request, name, authorityEpoch);
  assert.equal(sent.operationId, submitted.operationId);
  assert.notEqual(sent.operationId, before.operationId);
  assert.equal(sent.baseRevision, before.serverRevision);
  assert.deepEqual(transitionWrites, [sent]);
  if (commit) {
    const observed = await peer.next(row => row.type === "hierarchy_applied");
    checkRenameApplied(sent, observed, before.serverRevision);
    assert.deepEqual(fault.held, [observed], "The peer must see exactly the receipt withheld from Unity.");
  }
  const evidence = { operationId: sent.operationId, requestId: sent.requestId, kind: sent.kind,
    expectedHierarchyRevision: sent.expectedHierarchyRevision, objectId: sent.objectId, sceneId: sent.sceneId,
    durableSessionId, authorityEpoch, beforeRevision: before.serverRevision, withheld: fault.held.length,
    witnessedRevision: fault.held[0]?.serverRevision ?? null };
  await output(phase + "-cut.json", evidence);
  const offline = await waitJson(phase + "-offline.json");
  assert.equal(offline.operationId, sent.operationId);
  await drainEditor();
  assert.deepEqual(transitionWrites, [sent], "No automatic retry through disconnect.");
  assert.equal(fault.held.length, commit ? 1 : 0);

  // Reopen the original database without republishing or reseeding.
  peer.socket.terminate();
  await server.stop();
  server = createTeamForgeServer(serverOptions);
  await server.start();
  peer = await connectPeer(url);
  assert.equal(peer.durableSessionId, durableSessionId);
  assert.notEqual(peer.authorityEpoch, authorityEpoch);
  const restored = await peer.next(row => row.type === "hierarchy_snapshot");
  assert.equal(restored.serverRevision, before.serverRevision + Number(commit));
  const expected = commit ? fault.held[0].changedObjects[0] : original;
  assert.equal(expected.name, commit ? name : "Version A saved locally");
  assert.deepEqual(restored.objects, before.objects.map(row => target(row) ? expected : row));

  transitionWrites = [];
  fault.gated = true;
  const result = { ...evidence, restoredEpoch: peer.authorityEpoch, serverRevision: restored.serverRevision,
    hierarchyRevision: expected.hierarchyRevision, name: expected.name, objects: restored.objects };
  await output(phase + "-restart.json", result);
  await waitJson(phase + "-connecting.json", () => fault.frames.length > 0);
  const snapshot = fault.frames[0].message;
  assert.equal(snapshot.type, "hierarchy_snapshot");
  assert.equal(snapshot.serverRevision, restored.serverRevision);
  assert.deepEqual(snapshot.objects, restored.objects);
  await output(phase + "-gated.json", { serverRevision: snapshot.serverRevision });
  await waitJson(phase + "-release.json");
  fault.gated = false;
  for (const { downstream, message } of fault.frames) downstream.send(JSON.stringify(message));
  await waitJson(phase + "-checked.json");
  if (commit) await drainEditor();
  assert.deepEqual(transitionWrites, [], "Reconnecting must not send the archived rename.");
  await output(phase + "-result.json", { ...result, editorWrites: 1, reconnectWrites: transitionWrites.length });
  renameFault = undefined;
  return result;
}

async function run() {
  assert(!durableEnabled || primitiveEnabled, "Durable E2E requires the full shared primitive E2E.");
  assert(!durableTransformEnabled || durableEnabled, "Transform recovery E2E requires durable restart E2E.");
  assert(!durableHierarchyEnabled || durableTransformEnabled, "Hierarchy E2E requires the full durable recovery sequence.");
  assert(!durableReparentEnabled || durableHierarchyEnabled, "Reparent E2E requires the full durable recovery sequence.");
  assert(!durableSiblingEnabled || durableReparentEnabled, "Sibling E2E follows restored root placement.");
  await mkdir(evidence, { recursive: true });
  if (!followup) await output("waiting.json", { ready: true });
  const request = await waitForEditorRequest();
  assert(/^Assets\/__TeamForgeM2E2E\/[a-f0-9]{32}\.unity$/u.test(request.scenePath),
    "Invalid fixed structure fixture Scene path.");
  assert(/^(?!0{32})[a-f0-9]{32}$/u.test(request.sceneId));
  assert(Array.isArray(request.components) && request.components.length === 1);
  assert(Array.isArray(request.properties) && request.properties.length === 3);
  assert(request.components.every(row => row.objectId === request.objectId));
  assert.equal(request.ownerName, "M2 exact Collider owner");
  assert.deepEqual(request.localPosition, { x: 0, y: 0, z: 0 });
  assert.deepEqual(request.localRotation, { x: 0, y: 0, z: 0, w: 1 });
  assert.deepEqual(request.localScale, { x: 1, y: 1, z: 1 });
  assert.equal(request.primitiveEnabled, primitiveEnabled, "Editor and Node must request the same primitive evidence.");
  assert.equal(request.durableEnabled, durableEnabled, "Editor and Node must request the same durable evidence.");
  assert.equal(request.durableTransformEnabled, durableTransformEnabled,
    "Editor and Node must request the same Transform recovery evidence.");
  assert.equal(request.durableHierarchyEnabled ?? false, durableHierarchyEnabled,
    "Editor and Node must request the same Hierarchy recovery evidence.");
  assert.equal(request.durableReparentEnabled ?? false, durableReparentEnabled,
    "Editor and Node must request the same reparent recovery evidence.");
  assert.equal(request.durableSiblingEnabled ?? false, durableSiblingEnabled,
    "Editor and Node must request the same sibling recovery evidence.");
  const sceneFile = path.join(versionB ? process.cwd() : path.join(workspace, "unity-project"), request.scenePath);
  const sceneBytes = await boundedRead(sceneFile, 16 * 1024 * 1024);
  const metaBytes = await boundedRead(sceneFile + ".meta", 64 * 1024);
  const root = path.join(evidence, "fixture");
  const nextRoot = path.join(root, "version-b");
  const managedRoot = path.join(versionB ? nextRoot : root, "managed");
  const signer = followup ? null : generateIdentity("CI structure fixture");
  const handoff = followup ? JSON.parse(await boundedRead(path.join(root, "handoff.json"), 64 * 1024)) : null;
  const descriptor = followup ? (returnA ? handoff.previous : handoff.next) :
    await signGeneration(root, request, sceneBytes, metaBytes, {
      projectId, projectUuid: randomUUID(), baselineRevision: 1, ownerIdentity: signer,
    });
  if (followup) {
    validateDescriptor(handoff.previous, { expectedProjectId: projectId });
    validateDescriptor(handoff.next, { expectedProjectId: projectId, expectedProjectUuid: handoff.previous.projectUuid,
      trustedOwnerKeyId: handoff.previous.ownerKeyId });
    assert.equal(handoff.previous.baselineRevision, 1);
    assert.equal(handoff.next.baselineRevision, 2);
    assert.notEqual(handoff.next.manifestHash, handoff.previous.manifestHash);
    assert.notEqual(handoff.next.descriptorHash, handoff.previous.descriptorHash);
  }
  if (versionB) {
    assert.equal(sha(sceneBytes), handoff.sceneHash);
    assert.equal(sha(metaBytes), handoff.metaHash);
    assert.equal(sha(await boundedRead("Assets/GenerationB.txt", 1024)), handoff.markerHash);
  }
  const serverOptions = {
    host: "127.0.0.1", port: 5083,
    enableComponentPropertySync: true, enableComponentStructureSync: true,
    ...(primitiveEnabled ? { enablePrimitiveTemplateSync: true } : {}),
    ...(durableEnabled ? { durableSessionDatabasePath: path.join(managedRoot, "session-state.sqlite") } : {}),
    componentProjectManagedRoot: managedRoot,
  };
  server = createTeamForgeServer(serverOptions);
  const endpoint = await server.start();
  const url = "ws://127.0.0.1:" + endpoint.port + endpoint.wsPath;
  await startOwnedRelay(url);
  peer = await connectPeer(url);
  const originalAuthorityEpoch = peer.authorityEpoch, durableSessionId = peer.durableSessionId;
  if (returnA) {
    // Reopen the original SQLite database. No publication, seeding or import.
    assert.equal(durableSessionId, handoff.durableSessionId);
    assert.notEqual(originalAuthorityEpoch, handoff.authorityEpoch);
    const before = await peer.next(row => row.type === "hierarchy_snapshot");
    assert.equal(before.serverRevision, handoff.serverRevision);
    const owner = before.objects.find(row => row.sceneId === request.sceneId && row.objectId === request.objectId);
    assert.equal(owner?.name, recoveredOwnerName);
    const b = await waitJson("version-b-result.json");
    assert.notEqual(durableSessionId, b.durableSessionId);
    transitionWrites = [];
    await output("return-a-ready.json", { sourceSha: handoff.sourceSha, authorityEpoch: originalAuthorityEpoch,
      durableSessionId, hierarchyRevision: owner.hierarchyRevision });
    const review = await waitJson("return-a-review.json");
    assert.equal(review.hierarchyRevision, owner.hierarchyRevision);
    assert.deepEqual(transitionWrites, [], "Reopening A must not submit before review.");
    await output("return-a-armed.json", { authorityEpoch: originalAuthorityEpoch });
    const result = await witnessRename(url, request, "return-a", before.serverRevision, "Version A saved locally");
    assert.notEqual(result.operationId, b.operationId);
    transitionWrites = [];
    await output("return-a-result.json", result);
    await waitJson("return-a-draft.json");
    await drainEditor();
    assert.deepEqual(transitionWrites, [], "The new local draft must remain unsent until reviewed.");
    const unchanged = await interruptReviewedRename(url, serverOptions, request, result, false);
    await interruptReviewedRename(url, serverOptions, request, unchanged, true);

    // A separate participant reads B again from its original durable store.
    peer.socket.terminate();
    await server.stop();
    const bRoot = path.join(nextRoot, "managed");
    server = createTeamForgeServer({ ...serverOptions, componentProjectManagedRoot: bRoot,
      durableSessionDatabasePath: path.join(bRoot, "session-state.sqlite") });
    await server.start();
    peer = await connectPeer(url);
    assert.equal(peer.durableSessionId, b.durableSessionId);
    assert.notEqual(peer.authorityEpoch, b.authorityEpoch);
    const fresh = await peer.next(row => row.type === "hierarchy_snapshot");
    assert.equal(fresh.serverRevision, b.serverRevision);
    assert.deepEqual(fresh.objects, b.objects);
    await output("version-b-after-return.json", { durableSessionId: peer.durableSessionId,
      authorityEpoch: peer.authorityEpoch, objects: fresh.objects, serverRevision: fresh.serverRevision });
    return;
  }
  // A fresh explicit publication starts at revision one, even on the new
  // authority. Advance signed history before admitting any Editor or scene.
  if (versionB) {
    const { descriptorSchemaVersion, projectId, ...first } = handoff.previous;
    const initial = await peer.request(envelope("project_baseline_publish", { userId, ...first }));
    assert.equal(initial.type, "project_baseline_changed");
  }
  const { descriptorSchemaVersion: _schema, projectId: _project, ...baseline } = descriptor;
  const published = await peer.request(envelope("project_baseline_publish", { userId, ...baseline }));
  assert.equal(published.type, "project_baseline_changed");
  // Retain an admitted catalog before the first Editor connects. The Scene on
  // disk is still the original signed source; legitimate authority snapshots
  // will change its loaded owner and dirty it before Collider admission.
  const seeded = await peer.request(envelope("hierarchy_seed", {
    userId, sceneId: request.sceneId, baseRevision: 0,
    objects: [{
      objectId: request.objectId, name: request.ownerName, parentObjectId: "", siblingIndex: 0,
      localPosition: request.localPosition, localRotation: request.localRotation,
      localScale: request.localScale,
    }],
  }));
  assert.equal(seeded.type, "hierarchy_seed_accepted");
  const admitted = await peer.request(envelope("component_scene_join", {
    sceneId: request.sceneId, scenePath: request.scenePath,
    sceneFileSha256: sha(sceneBytes), sceneMetaSha256: sha(metaBytes),
    baseRevision: seeded.serverRevision, components: request.components, properties: request.properties,
  }));
  assert.equal(admitted.type, "component_snapshot");
  assert.equal(admitted.structureVersion, 1);
  assert.equal(admitted.components.length, 1);
  const localDescriptor = { schemaVersion: 1 };
  for (const field of [
    "projectUuid", "baselineRevision", "manifestHash", "descriptorHash", "unityVersion",
    "teamForgePackageVersion", "realtimeProtocolVersion", "transferProtocolVersion", "manifestSchemaVersion",
  ]) localDescriptor[field] = descriptor[field];
  if (versionB) {
    assert.notEqual(durableSessionId, handoff.durableSessionId);
    assert.notEqual(originalAuthorityEpoch, handoff.authorityEpoch);
    transitionWrites = [];
    const { envelope, sessionJoin } = validateBootstrapInvite(handoff.invite);
    assert.equal(envelope.ownerKeyId, descriptor.ownerKeyId);
    assert.equal(sessionJoin.projectUuid, descriptor.projectUuid);
    for (const [key, value] of Object.entries(guestTarget)) assert.equal(sessionJoin[key], value);
    assert.deepEqual(sessionJoin.sceneBaseline, {
      scenePath: request.scenePath, sceneGuid: request.sceneId, sha256: sha(sceneBytes),
    });
    // The clone has its own immutable runner path. Model the Launcher output
    // for that path, keeping the signed TF1 out of published test evidence.
    const { projectUuid, baselineRevision, manifestHash, descriptorHash, ownerKeyId, publisherKeyId } = descriptor;
    const guestBytes = Buffer.from(JSON.stringify({
      schemaVersion: 1, projectUuid, baselineRevision, manifestHash, descriptorHash, ownerKeyId, publisherKeyId,
      activeProjectPath: process.cwd(), sessionJoinCode: envelope.sessionJoinCode, createdAtUnixMs: Date.now(),
    }));
    await writeFile(path.join(nextRoot, "guest.json"), guestBytes, { flag: "wx", mode: 0o600 });
    await output("version-b-ready.json", {
      serverAddress: guestTarget.serverAddress, projectId, sessionId, descriptor: localDescriptor, guestSha256: sha(guestBytes),
      authorityEpoch: originalAuthorityEpoch, durableSessionId, sourceSha: handoff.sourceSha,
    });
    const result = await witnessRename(url, request, "version-b", admitted.serverRevision, "Version B reviewed name");
    assert.equal(result.objects.length, 1);
    await output("version-b-result.json", result);
    return;
  }
  const initialLease = await peer.request(envelope("lock_request", {
    userId, sceneId: request.sceneId, objectId: request.objectId,
  }));
  assert.equal(initialLease.type, "lock_granted");
  const lateJoinOwnerName = "M2 authoritative owner before Collider join";
  const renamed = await peer.request(envelope("hierarchy_operation", {
    operationId: "ci-m2-peer-before-join-rename", userId,
    kind: "rename_object", sceneId: request.sceneId, objectId: request.objectId,
    baseRevision: admitted.serverRevision, name: lateJoinOwnerName,
  }));
  assert.equal(renamed.type, "hierarchy_applied");
  const lateJoinLocalPosition = { x: 2.25, y: -1.5, z: 3 };
  const moved = await peer.request(envelope("transform_update", {
    operationId: "ci-m2-peer-before-join-transform", userId,
    sceneId: request.sceneId, objectId: request.objectId, baseRevision: renamed.serverRevision,
    localPosition: lateJoinLocalPosition, localRotation: request.localRotation,
    localScale: request.localScale,
  }));
  assert.equal(moved.type, "transform_applied");
  assert.deepEqual(moved.localPosition, lateJoinLocalPosition);
  const released = await peer.request(envelope("lock_release", {
    userId, sceneId: request.sceneId, objectId: request.objectId,
  }));
  assert.equal(released.type, "lock_released");
  const retained = await peer.request(envelope("component_snapshot_request", {
    sceneId: request.sceneId, epoch: admitted.epoch,
  }));
  assert.equal(retained.type, "component_snapshot");
  assert.equal(retained.components.length, 1);
  assert.equal(retained.serverRevision, moved.serverRevision);
  assert.equal(retained.source.sceneFileSha256, sha(sceneBytes));
  assert.equal(retained.source.sceneMetaSha256, sha(metaBytes));
  await output("ready.json", {
    serverAddress: "http://127.0.0.1:5084", projectId, sessionId, descriptor: localDescriptor, sourceSha,
    lateJoinOwnerName, lateJoinLocalPosition, lateJoinServerRevision: retained.serverRevision,
    primitiveEnabled, durableEnabled, durableTransformEnabled, durableHierarchyEnabled, durableReparentEnabled, durableSiblingEnabled,
    ...(durableEnabled ? { authorityEpoch: originalAuthorityEpoch, durableSessionId } : {}),
  });

  let latestHierarchy;
  async function readSnapshot(connection, hierarchy) {
    const snapshot = await connection.request(envelope("component_scene_join", {
      sceneId: request.sceneId, scenePath: request.scenePath,
      sceneFileSha256: sha(sceneBytes), sceneMetaSha256: sha(metaBytes),
      baseRevision: hierarchy.serverRevision, components: [], properties: [],
    }));
    assert.equal(snapshot.type, "component_snapshot");
    assert.equal(snapshot.structureVersion, 1);
    assert.equal(snapshot.source.sceneFileSha256, sha(sceneBytes));
    assert.equal(snapshot.source.sceneMetaSha256, sha(metaBytes));
    return snapshot;
  }

  async function currentSnapshot() {
    peer.socket.terminate();
    peer = await connectPeer(url);
    latestHierarchy = await peer.next(value => value.type === "hierarchy_snapshot");
    return readSnapshot(peer, latestHierarchy);
  }

  const phase = await waitJson("phase.json", value => value.phase === "remote");
  assert.equal(phase.sceneId, request.sceneId);
  assert.equal(phase.objectId, request.objectId);
  assert(/^tf:c:[a-f0-9]{32}$/u.test(phase.componentId));
  let snapshot = await currentSnapshot();
  assert(snapshot.components.some(row => row.componentId === phase.componentId &&
    row.objectId === phase.objectId && row.typeName === "UnityEngine.BoxCollider"));
  const lease = await peer.request(envelope("lock_request", {
    userId, sceneId: request.sceneId, objectId: phase.objectId,
  }));
  assert.equal(lease.type, "lock_granted");
  const remoteId = "tf:c:" + randomUUID().replaceAll("-", "");
  const added = await peer.request(envelope("component_structure_set", {
    operationId: "ci-m2-peer-add-sphere", sceneId: request.sceneId, epoch: snapshot.epoch,
    baseRevision: snapshot.serverRevision, kind: "add_component", objectId: phase.objectId,
    componentId: remoteId, typeName: "UnityEngine.SphereCollider",
    expectedComponentRevision: 0, compensatesOperationId: "",
  }));
  assert.equal(added.type, "component_structure_applied");
  assert(added.components.some(row => row.componentId === remoteId));
  const radius = added.properties.find(row => row.componentId === remoteId && row.propertyPath === "m_Radius");
  assert(radius);
  const radiusCommit = await peer.request(envelope("component_property_set", {
    operationId: "ci-m2-peer-radius", sceneId: request.sceneId, epoch: added.epoch,
    objectId: phase.objectId, componentId: remoteId, typeName: "UnityEngine.SphereCollider",
    propertyPath: "m_Radius", valueKind: "float", value: 1.75, baseRevision: added.serverRevision,
    expectedRevision: radius.serverRevision, expectedValue: radius.value, compensatesOperationId: "",
  }));
  assert.equal(radiusCommit.type, "component_property_applied");
  snapshot = await peer.request(envelope("component_snapshot_request", {
    sceneId: request.sceneId, epoch: added.epoch,
  }));
  const center = snapshot.properties.find(row => row.componentId === phase.componentId && row.propertyPath === "m_Center");
  assert(center);
  const centerCommit = await peer.request(envelope("component_property_set", {
    operationId: "ci-m2-peer-center", sceneId: request.sceneId, epoch: added.epoch,
    objectId: phase.objectId, componentId: phase.componentId, typeName: "UnityEngine.BoxCollider",
    propertyPath: "m_Center", valueKind: "vector3", value: { x: 7, y: 8, z: 9 },
    baseRevision: snapshot.serverRevision, expectedRevision: center.serverRevision,
    expectedValue: center.value, compensatesOperationId: "",
  }));
  assert.equal(centerCommit.type, "component_property_applied");
  await peer.request(envelope("lock_release", { userId, sceneId: request.sceneId, objectId: phase.objectId }));
  await output("peer-result.json", {
    remoteCommitted: true, serverRevision: centerCommit.serverRevision, addedComponentId: remoteId,
  });

  await waitJson("phase.json", value => value.phase === "hold_next_ack");
  holdNextAck = true;
  // Let the Editor become the sole member. Its following disconnects must
  // retain both committed additions and an empty catalog without a live peer.
  await new Promise(resolve => {
    if (peer.socket.readyState === WebSocket.CLOSED) return resolve();
    peer.socket.once("close", resolve);
    peer.socket.terminate();
  });
  await output("fault-ready.json", { ready: true, fault: "origin-structure-commit-ack-loss" });
  let cubeOwnerId, cubeColliderId, sphereOwnerId, sphereColliderId;
  let durableRestartVerified = false, durableTransformVerified = false, durableHierarchyVerified = false;
  let durableReparentVerified = false;
  let durableSiblingVerified = false, durableDeleteVerified = false;
  if (primitiveEnabled) {
    const primitivePhase = await waitJson("phase.json", value => value.phase === "primitive");
    assert.equal(primitivePhase.sceneId, request.sceneId);
    assert(/^tf:[a-f0-9]{32}$/u.test(primitivePhase.objectId));
    assert(/^tf:c:[a-f0-9]{32}$/u.test(primitivePhase.componentId));
    snapshot = await currentSnapshot();
    cubeOwnerId = primitivePhase.objectId;
    cubeColliderId = primitivePhase.componentId;
    const cube = latestHierarchy.objects.find(row => row.objectId === cubeOwnerId && row.sceneId === request.sceneId);
    assert(cube, "The Editor-created primitive must be present in the real Hierarchy snapshot.");
    assert.equal(cube.primitiveTemplate, "cube-v1");
    assert.deepEqual(cube.localPosition, { x: 4, y: 1, z: -2 });
    assert.deepEqual(cube.localScale, { x: 1.5, y: 2, z: 0.75 });
    assert(Math.abs(cube.localRotation.x) < 0.00001 && Math.abs(cube.localRotation.z) < 0.00001);
    assert(Math.abs(cube.localRotation.y - Math.sin(Math.PI / 12)) < 0.00001);
    assert(Math.abs(cube.localRotation.w - Math.cos(Math.PI / 12)) < 0.00001);
    const cubeRows = snapshot.components.filter(row => row.objectId === cubeOwnerId);
    assert.equal(cubeRows.length, 1);
    assert.equal(cubeRows[0].componentId, cubeColliderId);
    assert.equal(cubeRows[0].typeName, "UnityEngine.BoxCollider");
    assert.deepEqual(snapshot.properties.find(row => row.componentId === cubeColliderId &&
      row.propertyPath === "m_Size").value, { x: 2, y: 3, z: 4 });
    // Observe the Editor menu result on a fresh connection, then send the
    // complementary surface back through the production Hierarchy route.
    const planeId = primitivePhase.otherObjectId;
    const quadId = "tf:" + randomUUID().replaceAll("-", "");
    const verifySurface = (id, template, index) => {
      const row = latestHierarchy.objects.find(item => item.objectId === id);
      assert.equal(row?.primitiveTemplate, template);
      assert.equal(row.parentObjectId, request.objectId);
      assert.equal(row.siblingIndex, index);
      assert.equal(snapshot.components.some(item => item.objectId === id), false);
    };
    verifySurface(planeId, "plane-v1", 0);
    const quad = await peer.request(envelope("hierarchy_operation", {
      operationId:"ci-m3-peer-quad", userId, sceneId:request.sceneId, componentEpoch:snapshot.epoch,
      baseRevision:snapshot.serverRevision, kind:"create_object", objectId:quadId, name:"CI peer Quad",
      parentObjectId:request.objectId, siblingIndex:1, primitiveTemplate:"quad-v1",
      localPosition:{x:0,y:1,z:2}, localRotation:{x:0,y:0,z:0,w:1}, localScale:{x:1,y:1,z:1},
    }));
    assert.equal(quad.type, "hierarchy_applied");
    const surfaces = await peer.next(value => value.type === "component_topology_changed" &&
      value.serverRevision === quad.serverRevision);
    assert.deepEqual(surfaces.components, snapshot.components);
    assert.deepEqual(surfaces.properties, snapshot.properties);
    snapshot = surfaces;
    sphereOwnerId = "tf:" + randomUUID().replaceAll("-", "");
    const createdSphere = await peer.request(envelope("hierarchy_operation", {
      operationId: "ci-m3-peer-create-sphere", userId, sceneId: request.sceneId,
      componentEpoch: snapshot.epoch, baseRevision: snapshot.serverRevision,
      kind: "create_object", objectId: sphereOwnerId, name: "CI Node shared Sphere",
      parentObjectId: "", siblingIndex: latestHierarchy.objects.filter(row =>
        row.sceneId === request.sceneId && row.parentObjectId === "").length,
      primitiveTemplate: "sphere-v1", localPosition: { x: -3, y: 2, z: 1 },
      localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    }));
    assert.equal(createdSphere.type, "hierarchy_applied");
    const sphereTopology = await peer.next(value => value.type === "component_topology_changed" &&
      value.serverRevision === createdSphere.serverRevision);
    assert.equal(sphereTopology.components.length, 3);
    const sphereRows = sphereTopology.components.filter(row => row.objectId === sphereOwnerId);
    assert.equal(sphereRows.length, 1);
    assert.equal(sphereRows[0].typeName, "UnityEngine.SphereCollider");
    sphereColliderId = sphereRows[0].componentId;
    const sphereRadius = sphereTopology.properties.find(row => row.componentId === sphereColliderId &&
      row.propertyPath === "m_Radius");
    assert(sphereRadius);
    const sphereLease = await peer.request(envelope("lock_request", {
      userId, sceneId: request.sceneId, objectId: sphereOwnerId,
    }));
    assert.equal(sphereLease.type, "lock_granted");
    const sphereEdit = await peer.request(envelope("component_property_set", {
      operationId: "ci-m3-peer-sphere-radius", sceneId: request.sceneId, epoch: sphereTopology.epoch,
      objectId: sphereOwnerId, componentId: sphereColliderId, typeName: "UnityEngine.SphereCollider",
      propertyPath: "m_Radius", valueKind: "float", value: 1.25,
      baseRevision: sphereTopology.serverRevision, expectedRevision: sphereRadius.serverRevision,
      expectedValue: sphereRadius.value, compensatesOperationId: "",
    }));
    assert.equal(sphereEdit.type, "component_property_applied");
    await peer.request(envelope("lock_release", { userId, sceneId: request.sceneId, objectId: sphereOwnerId }));
    // Do not race the ordinary Editor poll. Only after the Cube has an
    // unsent center edit may this peer change the original saved owner.
    const armed = await waitJson("phase.json", value => value.phase === "center-armed");
    assert.equal(armed.sceneId, request.sceneId);
    assert.equal(armed.objectId, cubeOwnerId);
    assert.equal(armed.componentId, cubeColliderId);
    const lock = { userId, sceneId: request.sceneId, objectId: request.objectId };
    assert.equal((await peer.request(envelope("lock_request", lock))).type, "lock_granted");
    const extra = { sceneId: request.sceneId, epoch: sphereEdit.epoch, objectId: request.objectId,
      componentId: "tf:c:" + randomUUID().replaceAll("-", ""), typeName: "UnityEngine.BoxCollider",
      compensatesOperationId: "" };
    const addBox = await peer.request(envelope("component_structure_set", { ...extra,
      operationId: "ci-m3-peer-extra-add", baseRevision: sphereEdit.serverRevision,
      kind: "add_component", expectedComponentRevision: 0 }));
    assert.equal(addBox.type, "component_structure_applied");
    const centerUpdate = await peer.next(row => row.type === "component_property_applied" &&
      row.objectId === cubeOwnerId && row.componentId === cubeColliderId && row.propertyPath === "m_Center");
    assert.equal(centerUpdate.userId, "ci-m2-unity");
    assert.equal(centerUpdate.baseRevision, addBox.serverRevision);
    assert.equal(centerUpdate.serverRevision, addBox.serverRevision + 1);
    assert.deepEqual(centerUpdate.value, { x: 73, y: 0, z: 0 });
    const removeBox = await peer.request(envelope("component_structure_set", { ...extra,
      operationId: "ci-m3-peer-extra-remove", baseRevision: centerUpdate.serverRevision,
      kind: "remove_component", expectedComponentRevision: addBox.serverRevision }));
    assert.equal(removeBox.type, "component_structure_applied");
    assert.equal((await peer.request(envelope("lock_release", lock))).type, "lock_released");
    const triggerCommit = await raceColliderEdits(removeBox, centerUpdate.operationId, cubeColliderId, sphereColliderId);
    // Reconnect must recover the templates and catalog without another live
    // participant. Publish the marker only after this peer really closes.
    await new Promise(resolve => {
      if (peer.socket.readyState === WebSocket.CLOSED) return resolve();
      peer.socket.once("close", resolve);
      peer.socket.terminate();
    });
    await output("primitive-peer-result.json", {
      primitiveVerified: true, planeId, quadId, cubeObjectId: cubeOwnerId, cubeComponentId: cubeColliderId,
      sphereObjectId: sphereOwnerId, sphereComponentId: sphereColliderId,
      serverRevision: triggerCommit.serverRevision, centerOperationId: centerUpdate.operationId,
      triggerOperationId: triggerCommit.operationId,
    });
    if (durableEnabled) {
      const restartPhase = await waitJson("phase.json", value => value.phase === "durable-restart");
      assert.equal(restartPhase.sceneId, request.sceneId);
      assert.equal(restartPhase.objectId, cubeOwnerId);
      assert.equal(restartPhase.componentId, cubeColliderId);
      assert.equal(peer.socket.readyState, WebSocket.CLOSED,
        "The Node peer must close before the last Editor requests a durable restart.");
      const closeDeadline = Date.now() + 5000;
      while (relaySockets.size && Date.now() < closeDeadline) await delay(25);
      assert.equal(relaySockets.size, 0, "The Editor must disconnect its owned relay before restart.");
      // Stop the actual authority, close SQLite, and construct a fresh server.
      // Its approved Project source and database are the same exact files;
      // no in-memory Session or operation result is carried across this boundary.
      await server.stop();
      server = createTeamForgeServer(serverOptions);
      const restartedEndpoint = await server.start();
      assert.equal(restartedEndpoint.port, endpoint.port);
      assert.equal(restartedEndpoint.wsPath, endpoint.wsPath);
      snapshot = await currentSnapshot();
      const restoredProjects = await peer.next(value => value.type === "project_registry_snapshot");
      assert.deepEqual(restoredProjects.baseline, published.baseline);
      assert.deepEqual(restoredProjects.peers, []);
      const restoredTransforms = await peer.next(value => value.type === "transform_snapshot");
      assert.deepEqual(restoredTransforms.locks, [], "A durable restart must not restore dead socket leases.");
      assert.notEqual(peer.authorityEpoch, originalAuthorityEpoch);
      assert.equal(peer.durableSessionId, durableSessionId);
      assert.equal(snapshot.epoch, peer.authorityEpoch);
      assert(snapshot.serverRevision >= sphereEdit.serverRevision);
      verifySurface(planeId, "plane-v1", 0);
      verifySurface(quadId, "quad-v1", 1);
      assert.equal(snapshot.components.length, 3);
      assert(snapshot.components.some(row => row.objectId === request.objectId && row.typeName === "UnityEngine.SphereCollider"));
      for (const [ownerId, componentId, template, typeName, position] of [
        [cubeOwnerId, cubeColliderId, "cube-v1", "UnityEngine.BoxCollider", { x: 4, y: 1, z: -2 }],
        [sphereOwnerId, sphereColliderId, "sphere-v1", "UnityEngine.SphereCollider", { x: -3, y: 2, z: 1 }],
      ]) {
        const owner = latestHierarchy.objects.find(row => row.objectId === ownerId);
        assert(owner, "Restart must restore each exact logical primitive owner.");
        assert.equal(owner.primitiveTemplate, template);
        assert.deepEqual(owner.localPosition, position);
        const components = snapshot.components.filter(row => row.objectId === ownerId);
        assert.equal(components.length, 1, "Restart must not duplicate primitive Colliders.");
        assert.equal(components[0].componentId, componentId);
        assert.equal(components[0].typeName, typeName);
        assert.equal(snapshot.properties.find(row => row.componentId === componentId &&
          row.propertyPath === "m_IsTrigger").value, true);
      }
      assert.deepEqual(snapshot.properties.find(row => row.componentId === cubeColliderId &&
        row.propertyPath === "m_Size").value, { x: 2, y: 3, z: 4 });
      assert.equal(snapshot.properties.find(row => row.componentId === sphereColliderId &&
        row.propertyPath === "m_Radius").value, 1.25);
      assert.deepEqual(snapshot.properties.find(row => row.componentId === sphereColliderId &&
        row.propertyPath === "m_Center").value, { x: 3, y: 0, z: 0 });
      assert.deepEqual(snapshot.properties.find(row => row.componentId === cubeColliderId &&
        row.propertyPath === "m_Center").value, centerUpdate.value);
      const authorityEpoch = peer.authorityEpoch;
      await new Promise(resolve => {
        peer.socket.once("close", resolve);
        peer.socket.terminate();
      });
      await output("durable-restart-result.json", {
        durableRestartVerified: true, sourceSha, oldEpoch: originalAuthorityEpoch,
        newEpoch: authorityEpoch, durableSessionId, serverRevision: snapshot.serverRevision,
        cubeObjectId: cubeOwnerId, cubeComponentId: cubeColliderId,
        sphereObjectId: sphereOwnerId, sphereComponentId: sphereColliderId,
      });
      const resubmitPhase = await waitJson("phase.json", value => value.phase === "durable-resubmit");
      assert.equal(resubmitPhase.sceneId, request.sceneId);
      assert.equal(resubmitPhase.objectId, sphereOwnerId);
      assert.equal(resubmitPhase.componentId, sphereColliderId);
      const restoredRevision = snapshot.serverRevision;
      snapshot = await currentSnapshot();
      assert.equal(peer.authorityEpoch, authorityEpoch);
      assert.equal(peer.durableSessionId, durableSessionId);
      assert.equal(snapshot.components.filter(row => row.objectId === sphereOwnerId).length, 1);
      const resubmittedRadius = snapshot.properties.find(row => row.componentId === sphereColliderId &&
        row.propertyPath === "m_Radius");
      assert.equal(resubmittedRadius.value, 2.5,
        "Explicit recovery resubmission must become the shared state seen by another participant.");
      assert(resubmittedRadius.serverRevision > restoredRevision);
      await new Promise(resolve => {
        peer.socket.once("close", resolve);
        peer.socket.terminate();
      });
      durableRestartVerified = true;
      await output("durable-resubmit-result.json", {
        durableResubmitVerified: true, sourceSha, authorityEpoch,
        componentId: sphereColliderId, value: resubmittedRadius.value, serverRevision: resubmittedRadius.serverRevision,
      });
      if (durableTransformEnabled) {
        const transformPhase = await waitJson("phase.json", value => value.phase === "durable-transform-resubmit");
        assert.equal(transformPhase.sceneId, request.sceneId);
        assert.equal(transformPhase.objectId, cubeOwnerId);
        assert.equal(transformPhase.componentId, cubeColliderId);
        snapshot = await currentSnapshot();
        assert.equal(peer.authorityEpoch, authorityEpoch);
        assert.equal(peer.durableSessionId, durableSessionId);
        const transforms = await peer.next(value => value.type === "transform_snapshot");
        const sharedCube = transforms.transforms.find(row => row.objectId === cubeOwnerId && row.sceneId === request.sceneId);
        assert(sharedCube, "Explicit Transform recovery must be visible in another participant's snapshot.");
        assert.deepEqual(sharedCube.localPosition, { x: 6, y: 1, z: -2 });
        assert.deepEqual(sharedCube.localScale, { x: 1.5, y: 2, z: 0.75 });
        assert(Math.abs(sharedCube.localRotation.x) < 0.00001 && Math.abs(sharedCube.localRotation.z) < 0.00001);
        assert(Math.abs(sharedCube.localRotation.y - Math.sin(Math.PI / 12)) < 0.00001);
        assert(Math.abs(sharedCube.localRotation.w - Math.cos(Math.PI / 12)) < 0.00001);
        assert(sharedCube.serverRevision > resubmittedRadius.serverRevision);
        assert.equal(snapshot.serverRevision, sharedCube.serverRevision);
        const hierarchyCube = latestHierarchy.objects.find(row => row.objectId === cubeOwnerId);
        assert.deepEqual(hierarchyCube.localPosition, sharedCube.localPosition);
        assert.equal(snapshot.components.filter(row => row.objectId === cubeOwnerId).length, 1);
        await new Promise(resolve => { peer.socket.once("close", resolve); peer.socket.terminate(); });
        durableTransformVerified = true;
        await output("durable-transform-result.json", {
          durableTransformVerified, sourceSha, authorityEpoch, durableSessionId,
          objectId: cubeOwnerId, localPosition: sharedCube.localPosition,
          localRotation: sharedCube.localRotation, localScale: sharedCube.localScale,
          serverRevision: sharedCube.serverRevision,
        });
      }
      if (durableHierarchyEnabled) {
        const phase = await waitJson("phase.json", value => value.phase === "durable-hierarchy-before");
        assert.equal(phase.sceneId, request.sceneId);
        assert.equal(phase.objectId, request.objectId);
        snapshot = await currentSnapshot();
        assert.equal(peer.authorityEpoch, authorityEpoch);
        assert.equal(peer.durableSessionId, durableSessionId);
        const before = latestHierarchy.objects.find(row => row.sceneId === request.sceneId && row.objectId === request.objectId);
        assert(before, "The signed original owner must be visible to the second participant.");
        assert.equal(before.name, lateJoinOwnerName, "The archived rename must not be replayed on reconnect.");
        await output("durable-hierarchy-ready.json", {
          sourceSha, authorityEpoch, durableSessionId, objectId: before.objectId, name: before.name,
          hierarchyRevision: before.hierarchyRevision, serverRevision: snapshot.serverRevision,
        });
        const committed = await peer.next(value => value.type === "hierarchy_applied" &&
          value.kind === "rename_object" && value.objectId === request.objectId);
        assert.equal(committed.sceneId, request.sceneId);
        assert.equal(committed.changedObjects.length, 1);
        assert.equal(committed.changedObjects[0].name, recoveredOwnerName);
        assert(committed.serverRevision > snapshot.serverRevision);
        snapshot = await currentSnapshot();
        const owner = latestHierarchy.objects.find(row => row.sceneId === request.sceneId && row.objectId === request.objectId);
        assert.equal(owner?.name, recoveredOwnerName);
        assert.equal(owner.hierarchyRevision, committed.serverRevision);
        assert.equal(snapshot.components.filter(row => row.objectId === request.objectId).length, 1,
          "A reviewed rename must preserve the owner's exact Collider topology.");
        durableHierarchyVerified = true;
        await output("durable-hierarchy-result.json", {
          durableHierarchyVerified, sourceSha, authorityEpoch, durableSessionId, objectId: owner.objectId,
          name: owner.name, operationId: committed.operationId, serverRevision: committed.serverRevision,
        });
      }
      if (durableReparentEnabled) {
        const phase = await waitJson("phase.json", value => value.phase === "durable-reparent-before");
        assert.equal(phase.sceneId, request.sceneId);
        assert.equal(phase.objectId, sphereOwnerId);
        snapshot = await currentSnapshot();
        assert.equal(peer.authorityEpoch, authorityEpoch);
        assert.equal(peer.durableSessionId, durableSessionId);
        const transforms = await peer.next(value => value.type === "transform_snapshot");
        const before = latestHierarchy.objects.find(row => row.objectId === sphereOwnerId && row.sceneId === request.sceneId);
        assert(before, "The exact original Sphere must survive Session recovery.");
        assert.equal(before.parentObjectId, "", "The archived placement must not be sent on reconnect.");
        assert.deepEqual(before.localPosition, { x: -3, y: 2, z: 1 });
        const trackedChild = transforms.transforms.find(row => row.objectId === sphereOwnerId && row.sceneId === request.sceneId);
        await output("durable-reparent-ready.json", {
          sourceSha, authorityEpoch, durableSessionId, objectId: before.objectId, parentObjectId: before.parentObjectId,
          localPosition: before.localPosition, hierarchyRevision: before.hierarchyRevision,
          transformRevision: trackedChild?.serverRevision ?? 0, serverRevision: snapshot.serverRevision,
        });

        const committed = await peer.next(value => value.type === "hierarchy_applied" &&
          value.kind === "reparent_object" && value.objectId === sphereOwnerId);
        assert.equal(committed.sceneId, request.sceneId);
        assert(committed.serverRevision > snapshot.serverRevision);
        const moved = committed.changedObjects.find(row => row.objectId === sphereOwnerId);
        assert.equal(moved?.parentObjectId, cubeOwnerId);
        assert.equal(moved.siblingIndex, 0);
        assert.deepEqual(moved.localPosition, { x: 0.25, y: 0.5, z: 0.75 });
        assert.deepEqual(moved.localRotation, { x: 0, y: 0, z: 0, w: 1 });
        assert.deepEqual(moved.localScale, { x: 1, y: 1, z: 1 });
        snapshot = await currentSnapshot();
        const sharedChild = latestHierarchy.objects.find(row => row.sceneId === request.sceneId && row.objectId === sphereOwnerId);
        const unaffectedParent = latestHierarchy.objects.find(row => row.sceneId === request.sceneId && row.objectId === cubeOwnerId);
        assert.deepEqual(sharedChild, moved);
        assert.deepEqual(unaffectedParent.localPosition, { x: 6, y: 1, z: -2 });
        assert.equal(snapshot.components.filter(row => row.objectId === sphereOwnerId).length, 1);
        durableReparentVerified = true;
        await output("durable-reparent-result.json", {
          durableReparentVerified, sourceSha, authorityEpoch, durableSessionId, objectId: sphereOwnerId,
          parentObjectId: cubeOwnerId, siblingIndex: moved.siblingIndex, localPosition: moved.localPosition,
          localRotation: moved.localRotation, localScale: moved.localScale, operationId: committed.operationId,
          serverRevision: committed.serverRevision,
        });
      }
      if (durableSiblingEnabled) {
        const phase = await waitJson("phase.json", value => value.phase === "durable-sibling-before");
        assert.equal(phase.sceneId, request.sceneId);
        assert.equal(phase.objectId, request.objectId);
        snapshot = await currentSnapshot();
        assert.equal(peer.authorityEpoch, authorityEpoch);
        assert.equal(peer.durableSessionId, durableSessionId);
        const group = () => latestHierarchy.objects.filter(row => row.sceneId === request.sceneId && !row.parentObjectId)
          .sort((left, right) => left.siblingIndex - right.siblingIndex);
        const before = group();
        const beforeIds = [request.objectId, cubeOwnerId, sphereOwnerId];
        const afterIds = [cubeOwnerId, sphereOwnerId, request.objectId];
        assert.deepEqual(before.map(row => row.objectId), beforeIds,
          "Rejoining must restore shared root order without publishing the archived move.");
        const tracked = async () => (await peer.next(value => value.type === "transform_snapshot")).transforms
          .filter(row => row.sceneId === request.sceneId && beforeIds.includes(row.objectId))
          .sort((left, right) => left.objectId.localeCompare(right.objectId));
        const beforeTransforms = await tracked();
        const beforeRecord = { sourceSha, authorityEpoch, durableSessionId, objectId: request.objectId,
          parentObjectId: "", order: beforeIds, hierarchyRevision: before[0].hierarchyRevision, serverRevision: snapshot.serverRevision };
        await output("durable-sibling-ready.json", beforeRecord);
        const committed = await peer.next(value => value.type === "hierarchy_applied" &&
          value.kind === "reorder_sibling" && value.objectId === request.objectId);
        assert.equal(committed.sceneId, request.sceneId);
        assert.equal(committed.serverRevision, beforeRecord.serverRevision + 1);
        assert.deepEqual(committed.deletedObjectIds, []);
        assert.deepEqual([...committed.changedObjects].sort((left, right) => left.siblingIndex - right.siblingIndex)
          .map(row => row.objectId), afterIds);
        snapshot = await currentSnapshot();
        const after = group();
        assert.deepEqual(after.map(row => row.objectId), afterIds);
        assert.deepEqual(after.map(row => row.siblingIndex), [0, 1, 2]);
        assert.deepEqual(after.map(row => row.hierarchyRevision), afterIds.map(() => committed.serverRevision));
        assert.deepEqual(await tracked(), beforeTransforms, "Sibling ordering must not publish a Transform update.");
        assert.equal(snapshot.components.length, 3);
        await output("durable-sibling-result.json", { ...beforeRecord, order: afterIds,
          hierarchyRevision: committed.serverRevision, serverRevision: committed.serverRevision,
          operationId: committed.operationId, transformUnchanged: true, durableSiblingVerified: true });

        const arm = await waitJson("phase.json", value => value.phase === "durable-sibling-concurrent-arm");
        assert.equal(arm.sceneId, request.sceneId);
        assert.equal(arm.objectId, cubeOwnerId);
        const extraId = "tf:" + randomUUID().replaceAll("-", "");
        const extra = await peer.request(envelope("hierarchy_operation", {
          operationId: randomUUID(), userId, sceneId: request.sceneId, kind: "create_object", objectId: extraId,
          name: "M4 ordinary sibling deletion fixture", parentObjectId: "", siblingIndex: afterIds.length,
          baseRevision: snapshot.serverRevision, localPosition: { x: 0, y: 0, z: 0 },
          localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
        }));
        assert.equal(extra.type, "hierarchy_applied");
        assert.equal(extra.changedObjects.find(row => row.objectId === extraId)?.siblingIndex, afterIds.length);
        const draftLock = await peer.request(envelope("lock_request", { userId, sceneId: request.sceneId, objectId: cubeOwnerId }));
        assert.equal(draftLock.type, "lock_granted");
        const concurrent = { sourceSha, authorityEpoch, durableSessionId, movedObjectId: cubeOwnerId, deletedObjectId: extraId,
          beforeOrder: [...afterIds, extraId], draftOrder: [...afterIds.slice(1), extraId, cubeOwnerId], serverRevision: extra.serverRevision };
        await output("durable-sibling-concurrent-ready.json", concurrent);
        const collision = await waitJson("phase.json", value => value.phase === "durable-sibling-concurrent-delete");
        assert.equal(collision.sceneId, request.sceneId);
        assert.equal(collision.objectId, extraId);
        const deleted = await peer.request(envelope("hierarchy_operation", {
          operationId: randomUUID(), userId, sceneId: request.sceneId, kind: "delete_object", objectId: extraId,
          baseRevision: extra.serverRevision,
        }));
        assert.equal(deleted.type, "hierarchy_applied");
        assert.deepEqual(deleted.deletedObjectIds, [extraId]);
        assert.deepEqual(deleted.changedObjects, [], "Deleting the last root sends no shifted siblings for the Editor to apply.");
        assert.equal(deleted.serverRevision, extra.serverRevision + 1);
        snapshot = await currentSnapshot();
        assert.deepEqual(group().map(row => row.objectId), afterIds);
        assert.equal(snapshot.components.length, 3);
        durableSiblingVerified = true;
        await output("durable-sibling-concurrent-result.json", { ...concurrent, finalOrder: afterIds,
          serverRevision: deleted.serverRevision, operationId: deleted.operationId });

        const deleteReview = await waitJson("phase.json", value => value.phase === "durable-delete-before");
        assert.equal(deleteReview.sceneId, request.sceneId);
        assert.equal(deleteReview.objectId, cubeOwnerId);
        assert.equal(deleteReview.componentId, cubeColliderId);
        snapshot = await currentSnapshot();
        const cube = latestHierarchy.objects.find(row => row.sceneId === request.sceneId && row.objectId === cubeOwnerId);
        assert.equal(cube?.primitiveTemplate, "cube-v1", "An offline request must not replay automatically.");
        assert(snapshot.components.some(row => row.objectId === cubeOwnerId && row.componentId === cubeColliderId));
        const review = { sourceSha, authorityEpoch, durableSessionId, objectId: cubeOwnerId, componentId: cubeColliderId,
          createdRevision: cube.createdRevision, serverRevision: snapshot.serverRevision };
        holdPrimitiveDeleteTarget = cubeOwnerId;
        await output("durable-delete-before.json", review);

        const removal = await peer.next(value => value.type === "hierarchy_applied" && value.kind === "delete_object" &&
          value.objectId === cubeOwnerId);
        assert.equal(removal.componentTopologyChanged, true);
        assert.deepEqual(removal.deletedObjectIds, [cubeOwnerId]);
        assert.equal(removal.serverRevision, review.serverRevision + 1);
        const topology = await peer.next(value => value.type === "component_topology_changed" && value.serverRevision === removal.serverRevision);
        assert(topology.tombstones.some(row => row.componentId === cubeColliderId && row.objectId === cubeOwnerId &&
          row.serverRevision === removal.serverRevision));
        snapshot = await currentSnapshot();
        assert(latestHierarchy.tombstones.some(row => row.objectId === cubeOwnerId && row.deletedRevision === removal.serverRevision));
        assert(!latestHierarchy.objects.some(row => row.objectId === cubeOwnerId));
        assert(!snapshot.components.some(row => row.componentId === cubeColliderId));
        assert.equal(snapshot.components.length, 2);
        durableDeleteVerified = true;
        await output("durable-delete-result.json", { ...review, serverRevision: removal.serverRevision,
          operationId: removal.operationId, colliderTombstone: true, hierarchyTombstone: true });
      }
    }
  }
  if (primitiveEnabled) for (const action of ["edit", "undo", "disconnect", "unsent"]) {
    const name = "inspector-" + action;
    const phase = await waitJson("phase.json", row => row.phase === name);
    const before = await currentSnapshot();
    const owner = phase.objectId;
    const boxes = rows => rows.filter(row => row.objectId === owner && row.typeName === "UnityEngine.BoxCollider");
    assert.deepEqual(boxes(before.components).map(row => row.componentId), [phase.componentId]);
    const observed = [];
    peer.socket.on("message", data => {
      const row = JSON.parse(data.toString("utf8"));
      if (row.type === "component_structure_applied" && row.objectId === owner) observed.push(row);
    });
    const held = new Promise(resolve => { inspectorProbe = { owner, captured: resolve }; });
    const dropped = action === "unsent" ? new Promise(resolve => { inspectorProbe.drop = resolve; }) : null;
    await output(name + "-ready.json", { owner });
    let lost;
    if (dropped) {
      lost = await dropped;
      await output(name + "-dropped.json", { componentId: lost.componentId });
      await waitJson(name + "-retry.json", row => row.componentId === lost.componentId);
      inspectorProbe.drop = undefined;
      await output(name + "-retry-ready.json", { owner });
    }
    const add = await peer.next(row => row.type === "component_structure_applied" &&
      row.objectId === owner && row.kind === "add_component");
    assert.equal(add.userId, "ci-m2-unity");
    if (lost) {
      assert.equal(add.componentId, lost.componentId);
      assert.notEqual(add.operationId, lost.operationId);
    }
    assert.notEqual(add.componentId, phase.componentId);
    assert.deepEqual(boxes(add.components).map(row => row.componentId).sort(), [phase.componentId, add.componentId].sort());
    let timer;
    const deliver = await Promise.race([held, new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error("Missing Inspector acceptance in the Editor relay.")), 10_000);
    })]).finally(() => clearTimeout(timer));
    await output(name + "-held.json", { componentId: add.componentId });
    await waitJson(name + "-release.json", row => row.componentId === add.componentId);
    if (action !== "disconnect") deliver();
    inspectorProbe = undefined;
    if (action === "edit") {
      const edited = await peer.next(row => row.type === "component_property_applied" &&
        row.componentId === add.componentId && row.propertyPath === "m_Center");
      assert.deepEqual(edited.value, { x: 6, y: 0, z: 0 });
      await output(name + "-edited.json", { componentId: add.componentId });
    }
    const removed = await peer.next(row => row.type === "component_structure_applied" &&
      row.objectId === owner && row.kind === "remove_component");
    assert.equal(removed.componentId, add.componentId);
    assert.deepEqual(observed.map(row => row.kind), ["add_component", "remove_component"]);
    assert.deepEqual(boxes(removed.components).map(row => row.componentId), [phase.componentId]);
    await output(name + "-done.json", { componentId: add.componentId });
    if (action === "edit") {
      await waitJson(name + "-rejoined.json", row => row.componentId === add.componentId);
      // A second socket with the same user ID would supersede the observer.
      const reader = await connectPeer(url, "ci-m2-rejoin-reader");
      try {
        const hierarchy = await reader.next(value => value.type === "hierarchy_snapshot");
        const afterRejoin = await readSnapshot(reader, hierarchy);
        assert.deepEqual(boxes(afterRejoin.components).map(row => row.componentId), [phase.componentId]);
        const originalCenter = snapshot => snapshot.properties.find(row =>
          row.objectId === owner && row.componentId === phase.componentId && row.propertyPath === "m_Center");
        const centerValue = snapshot => {
          const row = originalCenter(snapshot);
          return row == null ? null : { kind: row.valueKind, value: row.value };
        };
        assert.deepEqual(centerValue(afterRejoin), centerValue(before),
          "The original Collider center must not inherit the removed Collider's edit");
        // Drain the original observer's ordered stream through a server reply.
        assert.equal((await peer.request(envelope("ping", { clientTimestampUnixMs: Date.now() }))).type, "pong");
        assert.deepEqual(observed.map(row => row.kind), ["add_component", "remove_component"]);
      } finally {
        reader.socket.terminate();
      }
      await output(name + "-rejoin-verified.json", {
        sourceSha, componentId: add.componentId, originalComponentId: phase.componentId,
        addOperationId: add.operationId, removeOperationId: removed.operationId,
      });
    }
  }
  if (durableReparentEnabled) {
    const name = "native-reparent-undo";
    const phase = await waitJson("phase.json", value => value.phase === name);
    assert.equal(phase.sceneId, request.sceneId);
    const before = await currentSnapshot();
    const rows = latestHierarchy.objects;
    const mover = rows.find(row => row.objectId === phase.objectId);
    const other = rows.find(row => row.objectId === phase.otherObjectId);
    assert(mover && other && mover.objectId !== other.objectId);
    assert.equal(mover.name, other.name);
    assert.equal(mover.parentObjectId, request.objectId);
    assert.equal(other.parentObjectId, request.objectId);
    const order = (all, parent) => all.filter(row => row.sceneId === request.sceneId && row.parentObjectId === parent)
      .sort((a, b) => a.siblingIndex - b.siblingIndex).map(row => row.objectId);
    const originalRoots = order(rows, ""), originalChildren = order(rows, request.objectId);
    const nextRoots = [...originalRoots, mover.objectId];
    const nextChildren = originalChildren.filter(id => id !== mover.objectId);
    const identity = { sourceSha, authorityEpoch: peer.authorityEpoch, durableSessionId: peer.durableSessionId,
      objectId: mover.objectId, otherObjectId: other.objectId };
    placementProbe = { objectId: mover.objectId, sent: [], conflicts: [] };
    await output(name + "-ready.json", { ...identity, serverRevision: before.serverRevision, parentObjectId: request.objectId });
    const operations = [];
    let previousRows = rows;
    const stable = ({ siblingIndex, hierarchyRevision, ...row }) => row;
    const pose = row => [row.localPosition, row.localRotation, row.localScale];
    for (let step = 0; step < 4; step++) {
      const revision = before.serverRevision + step + 1;
      const applied = await peer.next(value => value.type === "hierarchy_applied" &&
        value.serverRevision >= revision);
      assert.equal(applied.serverRevision, revision);
      assert.equal(applied.kind, "reparent_object");
      assert.equal(applied.objectId, mover.objectId);
      assert.equal(applied.userId, "ci-m2-unity");
      assert(!operations.includes(applied.operationId));
      operations.push(applied.operationId);
      const expectedParent = step % 2 === 0 ? "" : request.objectId;
      const accepted = applied.changedObjects.find(row => row.objectId === mover.objectId);
      assert.equal(accepted?.parentObjectId, expectedParent);
      const after = await currentSnapshot();
      assert.equal(after.serverRevision, revision);
      assert.deepEqual(after.components, before.components);
      assert.deepEqual(after.properties, before.properties);
      assert.deepEqual(after.tombstones, before.tombstones);
      const now = latestHierarchy.objects;
      assert.deepEqual(now.map(row => row.objectId).sort(), rows.map(row => row.objectId).sort());
      assert.deepEqual(order(now, ""), step % 2 === 0 ? nextRoots : originalRoots);
      assert.deepEqual(order(now, request.objectId), step % 2 === 0 ? nextChildren : originalChildren);
      const nowMover = now.find(row => row.objectId === mover.objectId);
      assert.equal(nowMover.parentObjectId, expectedParent);
      assert.equal(nowMover.name, mover.name);
      assert.equal(nowMover.createdRevision, mover.createdRevision);
      assert.deepEqual(pose(nowMover), pose(accepted));
      if (step % 2 === 1) assert.deepEqual(pose(nowMover), pose(mover));
      const changedIds = [mover.objectId];
      for (const old of previousRows) if (old.objectId !== mover.objectId) {
        const current = now.find(item => item.objectId === old.objectId);
        assert.deepEqual(stable(current), stable(old));
        if (current.siblingIndex !== old.siblingIndex) {
          assert.equal(current.hierarchyRevision, revision);
          changedIds.push(old.objectId);
        } else assert.deepEqual(current, old);
      }
      assert.deepEqual(applied.changedObjects.map(row => row.objectId).sort(), changedIds.sort());
      assert.equal(nowMover.hierarchyRevision, revision);
      previousRows = now;
      const proof = { ...identity, operationId: applied.operationId, serverRevision: revision, parentObjectId: expectedParent };
      await output(name + "-" + step + ".json", proof);
      const observed = await waitJson(name + "-" + step + "-observed.json", value => value.operationId === applied.operationId);
      assert.deepEqual(observed, proof);
    }
    assert.deepEqual(placementProbe.sent.map(row => row.operationId), operations);
    assert(placementProbe.sent.every(row => row.kind === "reparent_object" && row.objectId === mover.objectId));
    assert.equal(placementProbe.conflicts.length, 0);
    placementProbe = undefined;
    await output(name + "-verified.json", { ...identity, operationIds: operations,
      serverRevision: before.serverRevision + 4, parentObjectId: request.objectId, editorHierarchyCommands: 4 });
  }
  if (durableReparentEnabled) {
    const name = "received-reparent-undo";
    const phase = await waitJson("phase.json", value => value.phase === name);
    assert.equal(phase.sceneId, request.sceneId);
    const before = await currentSnapshot();
    const initialRows = latestHierarchy.objects;
    const mover = initialRows.find(row => row.objectId === phase.objectId);
    const twin = initialRows.find(row => row.objectId === phase.otherObjectId);
    assert(mover && twin && mover.objectId !== twin.objectId);
    assert.equal(mover.name, twin.name);
    assert.equal(mover.parentObjectId, request.objectId);
    assert.equal(twin.parentObjectId, request.objectId);
    const order = (rows, parent) => rows.filter(row => row.sceneId === request.sceneId && row.parentObjectId === parent)
      .sort((a, b) => a.siblingIndex - b.siblingIndex).map(row => row.objectId);
    const rootOrder = order(initialRows, ""), childOrder = order(initialRows, request.objectId);
    const independentId = "tf:" + randomUUID().replaceAll("-", "");
    const identity = { sourceSha, authorityEpoch: peer.authorityEpoch, durableSessionId: peer.durableSessionId,
      objectId: mover.objectId, otherObjectId: twin.objectId, independentId };
    const initialPosition = { x: 0, y: 0, z: 0 }, desired = { x: 3, y: -2, z: 1 };
    const rotation = { x: 0, y: 0, z: 0, w: 1 }, scale = { x: 1, y: 1, z: 1 };
    const independent = await peer.request(envelope("hierarchy_operation", { userId, sceneId: request.sceneId,
      operationId: randomUUID(), kind: "create_object", objectId: independentId, name: "Independent native Transform",
      parentObjectId: "", siblingIndex: rootOrder.length, baseRevision: before.serverRevision,
      localPosition: initialPosition, localRotation: rotation, localScale: scale }));
    assert.equal(independent.type, "hierarchy_applied");
    assert.equal(independent.serverRevision, before.serverRevision + 1);
    const baseline = await currentSnapshot();
    const rows = latestHierarchy.objects;
    const localRoot = rows.find(row => row.objectId === independentId);
    assert(localRoot && localRoot.parentObjectId === "");
    const roots = [...rootOrder, independentId];
    assert.deepEqual(order(rows, ""), roots);
    assert.deepEqual(order(rows, request.objectId), childOrder);
    const ready = { ...identity, operationId: independent.operationId, kind: "create_object", serverRevision: baseline.serverRevision };
    receivingUndoProbe = [];
    await output(name + "-ready.json", ready);
    const operationIds = [], editorOperationIds = [];
    const detachedPosition = { x: 7, y: -3, z: 2 };
    let previous = rows;
    const stable = ({ siblingIndex, hierarchyRevision, localPosition, localRotation, localScale, parentObjectId, ...row }) => row;
    for (let step = 0; step < 6; step++) {
      const revision = baseline.serverRevision + step + 1;
      const remoteMove = step === 1 || step === 5;
      const detached = step >= 1 && step < 5;
      const expectedPosition = [0, 1, 3].includes(step) ? desired : initialPosition;
      let applied;
      if (remoteMove) {
        const lock = { userId, sceneId: request.sceneId, objectId: mover.objectId };
        assert.equal((await peer.request(envelope("lock_request", lock))).type, "lock_granted");
        applied = await peer.request(envelope("hierarchy_operation", { ...lock, operationId: randomUUID(),
          kind: "reparent_object", baseRevision: revision - 1, parentObjectId: detached ? "" : request.objectId,
          siblingIndex: detached ? roots.length : mover.siblingIndex,
          localPosition: detached ? detachedPosition : mover.localPosition,
          localRotation: mover.localRotation, localScale: mover.localScale }));
        assert.equal(applied.type, "hierarchy_applied");
        assert.equal(applied.kind, "reparent_object");
        assert.equal(applied.userId, userId);
        assert.equal(applied.objectId, mover.objectId);
        assert.equal((await peer.request(envelope("lock_release", lock))).type, "lock_released");
      } else {
        applied = await peer.next(value => value.type === "transform_applied" && value.serverRevision >= revision);
        assert.equal(applied.userId, "ci-m2-unity");
        assert.equal(applied.objectId, independentId);
        assert.deepEqual(applied.localPosition, expectedPosition);
        assert.deepEqual(applied.localRotation, rotation);
        assert.deepEqual(applied.localScale, scale);
        editorOperationIds.push(applied.operationId);
      }
      assert.equal(applied.serverRevision, revision);
      assert(!operationIds.includes(applied.operationId));
      operationIds.push(applied.operationId);
      const after = await currentSnapshot();
      assert.equal(after.serverRevision, revision);
      assert.deepEqual(after.components, baseline.components);
      assert.deepEqual(after.properties, baseline.properties);
      assert.deepEqual(after.tombstones, baseline.tombstones);
      const now = latestHierarchy.objects;
      assert.deepEqual(now.map(row => row.objectId).sort(), rows.map(row => row.objectId).sort());
      assert.deepEqual(order(now, ""), detached ? [...roots, mover.objectId] : roots);
      assert.deepEqual(order(now, request.objectId), detached ? childOrder.filter(id => id !== mover.objectId) : childOrder);
      for (const old of previous) {
        const row = now.find(value => value.objectId === old.objectId);
        assert.deepEqual(stable(row), stable(old));
        if (old.objectId === mover.objectId) {
          assert.equal(row.parentObjectId, detached ? "" : request.objectId);
          assert.deepEqual(row.localPosition, detached ? detachedPosition : mover.localPosition);
          assert.deepEqual(row.localRotation, mover.localRotation);
          assert.deepEqual(row.localScale, mover.localScale);
          assert.equal(row.hierarchyRevision, remoteMove ? revision : old.hierarchyRevision);
        } else if (old.objectId === independentId) {
          assert.deepEqual(row, { ...old, localPosition: expectedPosition });
        } else {
          assert.deepEqual(row, remoteMove && row.siblingIndex !== old.siblingIndex
            ? { ...old, siblingIndex: row.siblingIndex, hierarchyRevision: revision } : old);
        }
      }
      previous = now;
      const proof = { ...identity, operationId: applied.operationId, serverRevision: revision,
        kind: remoteMove ? "reparent_object" : "transform_update" };
      await output(name + "-" + step + ".json", proof);
      const observed = await waitJson(name + "-" + step + "-observed.json", value => value.operationId === applied.operationId);
      assert.deepEqual(observed, proof);
    }
    const cleanup = await waitJson(name + "-cleanup.json", value => value.operationId === ready.operationId);
    assert.deepEqual(cleanup, ready);
    assert.deepEqual(receivingUndoProbe.map(row => row.operationId), editorOperationIds);
    assert(receivingUndoProbe.every(row => row.type === "transform_update" && row.objectId === independentId));
    const final = await currentSnapshot();
    assert.equal(final.serverRevision, baseline.serverRevision + 6);
    const removed = await peer.request(envelope("hierarchy_operation", { userId, sceneId: request.sceneId,
      operationId: randomUUID(), kind: "delete_object", objectId: independentId, baseRevision: final.serverRevision }));
    assert.equal(removed.type, "hierarchy_applied");
    assert.deepEqual(removed.deletedObjectIds, [independentId]);
    assert.equal(removed.serverRevision, final.serverRevision + 1);
    const cleaned = await currentSnapshot();
    assert.equal(cleaned.serverRevision, removed.serverRevision);
    assert.deepEqual(order(latestHierarchy.objects, ""), rootOrder);
    assert.deepEqual(order(latestHierarchy.objects, request.objectId), childOrder);
    assert.deepEqual(cleaned.components, baseline.components);
    assert.deepEqual(cleaned.properties, baseline.properties);
    assert.deepEqual(receivingUndoProbe.map(row => row.operationId), editorOperationIds);
    receivingUndoProbe = undefined;
    await output(name + "-verified.json", { ...identity, operationIds, editorOperationIds,
      serverRevision: removed.serverRevision, cleanupOperationId: removed.operationId });
  }
  if (durableReparentEnabled) for (const inFlight of [false, true]) {
    const phaseName = inFlight ? "durable-inflight-insertion" : "durable-held-insertion";
    const hold = await waitJson("phase.json", value => value.phase === phaseName);
    assert.equal(hold.sceneId, request.sceneId);
    const before = await currentSnapshot();
    const rows = latestHierarchy.objects;
    const moving = rows.find(row => row.objectId === hold.objectId);
    const other = rows.find(row => row.objectId === hold.otherObjectId);
    assert.equal(moving?.parentObjectId, request.objectId);
    assert.equal(other?.parentObjectId, request.objectId);
    assert.notEqual(moving.objectId, other.objectId);
    const lock = { userId, sceneId: request.sceneId, objectId: moving.objectId };
    placementProbe = { objectId: moving.objectId, sent: [], conflicts: [] };
    let resume;
    if (inFlight) {
      // Pause exactly the first outbound reparent. The normal peer then
      // acquires its lease before the original frame reaches the Coordinator.
      const held = new Promise(resolve => { placementProbe.capture = resolve; });
      await output(phaseName + "-ready.json", { objectId: moving.objectId });
      let timer;
      try {
        resume = await Promise.race([held, new Promise((_, reject) => {
          timer = setTimeout(() => reject(new Error("Expected an in-flight reparent.")), 15_000);
        })]);
      } finally { clearTimeout(timer); }
    }
    assert.equal((await peer.request(envelope("lock_request", lock))).type, "lock_granted");
    if (resume) resume();
    // Both the known and the racing lease must allow one independent
    // rename, not a move, an insertion, an incidental shift or a retry.
    const renamed = await peer.next(value => value.type === "hierarchy_applied");
    assert.equal(renamed.kind, "rename_object");
    assert.equal(renamed.objectId, other.objectId);
    assert.equal(renamed.userId, "ci-m2-unity");
    assert.equal(renamed.serverRevision, before.serverRevision + 1);
    assert.equal((await peer.request(envelope("lock_release", lock))).type, "lock_released");
    const after = await currentSnapshot();
    assert.equal(after.serverRevision, renamed.serverRevision);
    assert.deepEqual(after.components, before.components);
    const name = inFlight ? "큐브 (1)" : "Renamed while placement held";
    assert.deepEqual(latestHierarchy.objects, rows.map(row => row.objectId === other.objectId
      ? { ...row, name, hierarchyRevision: renamed.serverRevision } : row));
    const { sent, conflicts } = placementProbe;
    const expected = inFlight ? ["reparent_object", "rename_object"] : ["rename_object"];
    assert.deepEqual(sent.map(row => row.kind), expected);
    assert.equal(sent.at(-1).operationId, renamed.operationId);
    if (inFlight) {
      const [refused] = conflicts;
      assert.equal(refused?.reason, "locked_by_other_user");
      assert.equal(refused.sentBeforeConflict, 1, "The rename must follow the refusal.");
      assert.equal(sent[0].sceneId, request.sceneId);
      assert.equal(sent[0].parentObjectId, "");
      assert.equal(sent[0].siblingIndex, 0);
      assert.deepEqual(sent[0].localPosition, { x: 8, y: 9, z: -2 });
      assert.equal(refused.requestId, sent[0].requestId);
      assert.equal(refused.operationId, sent[0].operationId);
      assert.equal(refused.objectId, moving.objectId);
      assert.equal(refused.serverRevision, before.serverRevision);
    }
    await output(phaseName + "-result.json", { sourceSha, authorityEpoch: peer.authorityEpoch,
      durableSessionId: peer.durableSessionId, objectId: other.objectId, name,
      refusedOperationId: conflicts[0]?.operationId ?? "", refusedReason: conflicts[0]?.reason ?? "",
      hierarchyCommands: sent.map(row => row.kind),
      operationId: renamed.operationId, serverRevision: renamed.serverRevision });
    await waitJson(phaseName + "-restored.json", value => value.operationId === renamed.operationId);
    assert.equal(sent.length, expected.length, "No automatic retry after the lease was released.");
    assert.equal(conflicts.length, inFlight ? 1 : 0);
    placementProbe = undefined;
    // Let Unity restore the parent layer only after the wire audit is closed.
    await output(phaseName + "-observed.json", { operationId: renamed.operationId });
  }
  if (durableReparentEnabled) {
    const phaseName = "durable-dirty-reopen";
    const phase = await waitJson("phase.json", value => value.phase === phaseName);
    assert.equal(phase.sceneId, request.sceneId);
    const before = await currentSnapshot();
    const rows = latestHierarchy.objects;
    const child = rows.find(row => row.objectId === phase.objectId);
    assert.equal(child?.parentObjectId, request.objectId);
    assert.equal(child.name, "큐브 (1)");
    const lock = { userId, sceneId: request.sceneId, objectId: child.objectId };
    placementProbe = { objectId: child.objectId, sent: [], conflicts: [] };
    assert.equal((await peer.request(envelope("lock_request", lock))).type, "lock_granted");
    await waitJson(phaseName + "-restored.json", value => value.objectId === child.objectId);
    assert.equal((await peer.request(envelope("lock_release", lock))).type, "lock_released");
    await waitJson(phaseName + "-closed.json", value => value.objectId === child.objectId);
    assert.equal((await peer.request(envelope("lock_request", lock))).type, "lock_granted");
    const name = "Peer renamed while closed";
    const operationId = "ci-m3-rename-closed-child";
    const committed = await peer.request(envelope("hierarchy_operation", {
      ...lock, kind: "rename_object", name, operationId,
      baseRevision: before.serverRevision, expectedHierarchyRevision: child.hierarchyRevision,
    }));
    assert.equal(committed.type, "hierarchy_applied");
    assert.equal(committed.operationId, operationId);
    assert.equal(committed.serverRevision, before.serverRevision + 1);
    assert.equal((await peer.request(envelope("lock_release", lock))).type, "lock_released");
    const result = { sourceSha, authorityEpoch: peer.authorityEpoch, durableSessionId: peer.durableSessionId,
      objectId: child.objectId, name, operationId, serverRevision: committed.serverRevision };
    await output(phaseName + "-result.json", result);
    await waitJson(phaseName + "-observed.json", value => value.operationId === operationId);
    const after = await currentSnapshot();
    assert.equal(after.serverRevision, committed.serverRevision);
    assert.deepEqual(after.components, before.components);
    assert.deepEqual(after.properties, before.properties);
    assert.deepEqual(latestHierarchy.objects, rows.map(row => row.objectId === child.objectId
      ? { ...row, name, hierarchyRevision: committed.serverRevision } : row));
    assert.equal(placementProbe.sent.length, 0, "Restoring and reopening a draft must not submit it.");
    assert.equal(placementProbe.conflicts.length, 0);
    placementProbe = undefined;
    transitionWrites = [];
    await output(phaseName + "-verified.json", { ...result, editorHierarchyCommands: 0 });
  }
  const result = await waitJson("result.json", value => value.passed === true);
  assert.equal(result.sourceSha, sourceSha);
  for (const field of [
    "logicalAddRemove", "multipleSameType", "propertyEdit", "saveReopenBinding",
    "conditionalUndoRedo", "reconnectRecovery", "pendingAckLossRecovery",
  ]) assert.equal(result[field], true, "Editor evidence missing " + field);
  if (primitiveEnabled) {
    for (const field of ["primitiveCreate", "primitiveRemoteApply", "primitiveColliderEdit", "primitiveReconnectDelete"])
      assert.equal(result[field], true, "Editor primitive evidence missing " + field);
  }
  if (durableEnabled) assert.equal(result.durableRestartVerified, true, "Editor did not verify actual durable restart recovery.");
  if (durableTransformEnabled) assert.equal(result.durableTransformVerified, true,
    "Editor did not verify explicit Transform recovery against the restarted authority.");
  if (durableHierarchyEnabled) assert.equal(result.durableHierarchyVerified, true,
    "Editor did not verify the exact reviewed Hierarchy rename and native application.");
  if (durableReparentEnabled) assert.equal(result.durableReparentVerified, true,
    "Editor did not verify the exact reviewed reparent and native application.");
  if (durableSiblingEnabled) assert.equal(result.durableSiblingVerified, true,
    "Editor did not verify the exact reviewed sibling reorder and native application.");
  if (durableSiblingEnabled) assert.equal(result.durableDeleteVerified, true,
    "Editor did not recover the accepted deletion after the origin lost its receipt.");
  snapshot = await currentSnapshot();
  assert.equal(snapshot.components.length, 1, "Final post-empty re-add must contain exactly one Collider.");
  assert.equal(snapshot.components[0].typeName, "UnityEngine.SphereCollider");
  assert.equal(snapshot.properties.length, 3);
  assert.equal(snapshot.properties.find(row => row.propertyPath === "m_Radius").value, 0.5);
  assert(snapshot.tombstones.length >= 4, "Removed Component identities must remain tombstoned.");
  assert(!snapshot.tombstones.some(row => row.componentId === snapshot.components[0].componentId));
  if (primitiveEnabled) {
    // The axis-edit Cylinder and Capsule plus the fitted Editor Cylinder
    // share a Collider type, not a logical owner or Component identity.
    // Verify the retained typed rows over this fresh connection, not just the
    // Editor's local disappearance or the peer's earlier operation stream.
    const typed = snapshot.tombstones.filter(row => row.typeName === "UnityEngine.CapsuleCollider");
    assert.equal(typed.length, 3);
    assert.equal(new Set(typed.map(row => row.objectId)).size, 3);
    assert.equal(new Set(typed.map(row => row.componentId)).size, 3);
    assert.equal(result.nativeCapsuleRows.length, 3);
    for (const row of typed) {
      assert(result.nativeCapsuleRows.some(created => created.sceneId === request.sceneId &&
        created.sceneId === row.sceneId && created.typeName === row.typeName &&
        created.objectId === row.objectId && created.componentId === row.componentId &&
        Number.isSafeInteger(created.serverRevision) && created.serverRevision > 0 &&
        created.serverRevision < row.serverRevision), "A late join must retain each exact native Collider deletion.");
      assert(latestHierarchy.tombstones.some(owner => owner.objectId === row.objectId &&
        owner.deletedRevision === row.serverRevision));
      assert(!latestHierarchy.objects.some(owner => owner.objectId === row.objectId));
    }
    for (const ownerId of [cubeOwnerId, sphereOwnerId]) {
      assert(!latestHierarchy.objects.some(row => row.objectId === ownerId),
        "A fresh late join must observe both primitive deletions.");
      assert(!snapshot.components.some(row => row.objectId === ownerId),
        "A primitive deletion must remove its Collider from the same authoritative state.");
      assert(snapshot.tombstones.some(row => row.objectId === ownerId),
        "The removed primitive Collider must leave its exact tombstone.");
    }
  }
  if (result.versionTransition) {
    await drainEditor();
    assert.deepEqual(transitionWrites, [], "A's saved rename must never reach the wire.");
    assert.equal(latestHierarchy.objects.find(row => row.objectId === request.objectId)?.name, recoveredOwnerName);
    const next = await signGeneration(nextRoot, request, sceneBytes, metaBytes, {
      projectId, projectUuid: descriptor.projectUuid, baselineRevision: 2, ownerIdentity: signer,
    });
    const target = { ...guestTarget, projectUuid: next.projectUuid };
    const sessionJoinCode = SESSION_JOIN_CODE_PREFIX + Buffer.from(JSON.stringify({
      format: SESSION_JOIN_CODE_FORMAT, productVersion: PRODUCT_VERSION, ...target,
      hostDisplayName: "CI Host", createdUtc: new Date().toISOString(),
      sceneBaseline: { scenePath: request.scenePath, sceneGuid: request.sceneId, sha256: sha(sceneBytes) },
    })).toString("base64url");
    const invite = createBootstrapInvite({ projectInvite: createInvite({ ...target, ownerIdentity: signer }),
      sessionJoinCode, ownerIdentity: signer });
    await writeFile(path.join(root, "handoff.json"), JSON.stringify({
      invite,
      previous: descriptor, next, sourceSha, durableSessionId, authorityEpoch: peer.authorityEpoch,
      serverRevision: latestHierarchy.serverRevision,
      sceneHash: sha(sceneBytes), metaHash: sha(metaBytes),
      markerHash: sha(await boundedRead(path.join(nextRoot, "source/Assets/GenerationB.txt"), 1024)),
    }), { flag: "wx" });
  }
  await output("fixture-result.json", {
    passed: true, evidenceClass: "one-unity-editor-plus-node-peer", sourceSha,
    unityVersion: request.unityVersion, remoteCommitted: true,
    ...(primitiveEnabled ? { primitiveVerified: true } : {}),
    ...(durableEnabled ? { durableRestartVerified } : {}),
    ...(durableTransformEnabled ? { durableTransformVerified } : {}),
    ...(durableHierarchyEnabled ? { durableHierarchyVerified } : {}),
    ...(durableReparentEnabled ? { durableReparentVerified } : {}),
    ...(durableSiblingEnabled ? { durableSiblingVerified } : {}),
    ...(durableSiblingEnabled ? { durableDeleteVerified } : {}),
  });
}

try {
  await run();
  await stop();
} catch (error) {
  if (!stopping) {
    await output("failure.json", { passed: false, reason: String(error.message).slice(0, 2048) }).catch(() => {});
    console.error("Component structure E2E fixture failed:", error.message);
    process.exitCode = 1;
  }
  await stop();
}
