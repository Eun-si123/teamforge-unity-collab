import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import { WebSocket } from "ws";
import { cleanup, temporaryRoot } from "../../project-peer/test/helpers.mjs";
import { startPackagedHost } from "../scripts/ci-packaged-host.mjs";

const sceneId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", scenePath = "Assets/Scenes/Shared.unity";
const gid = (n) => `GlobalObjectId_V1-2-${sceneId}-${n}-0`;
const prefabFields = "  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n";
const scene = Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" + [10, 11].map((id) =>
  `--- !u!1 &${id}\nGameObject:\n${prefabFields}  m_Component:\n  - component: {fileID: ${id + 20}}\n` +
  `--- !u!4 &${id + 20}\nTransform:\n${prefabFields}  m_GameObject: {fileID: ${id}}\n`).join(""));
const meta = Buffer.from(`fileFormatVersion: 2\nguid: ${sceneId}\nDefaultImporter:\n  externalObjects: {}\n`);
const sha = (bytes) => createHash("sha256").update(bytes).digest("hex");
const pose = { localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } };
let sequence = 0;
const envelope = (type, fields = {}) => ({ type, protocolVersion: 1, requestId: `packaged-${++sequence}`, ...fields });

async function open(t, url) {
  const socket = new WebSocket(url), queue = [], waiters = [];
  t.after(() => socket.terminate());
  socket.on("message", (data) => {
    const message = JSON.parse(data.toString("utf8"));
    const index = waiters.findIndex((waiter) => waiter.predicate(message));
    if (index < 0) queue.push(message); else waiters.splice(index, 1)[0].resolve(message);
  });
  await new Promise((resolve, reject) => { socket.once("open", resolve); socket.once("error", reject); });
  const next = (predicate) => {
    const index = queue.findIndex(predicate);
    if (index >= 0) return Promise.resolve(queue.splice(index, 1)[0]);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`No such frame. Queued: ${queue.map((message) => message.type)}`)), 4000);
      waiters.push({ predicate, resolve: (message) => { clearTimeout(timer); resolve(message); } });
    });
  };
  return { queue, next, send: (message) => { socket.send(JSON.stringify(message)); return next((answer) => answer.requestId === message.requestId); } };
}

const hello = (projectId, sessionId, userId, more = {}) => envelope("hello", { projectId, sessionId, userId, userName: userId, userColor: "#64B5F6",
  supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true, supportsHierarchyActiveState: true,
  supportsHierarchyObjectSettings: true, supportsAnyComponent: true, ...more });
const everything = Object.fromEntries(["ProjectTransfer", "ComponentPropertySync", "ComponentStructureSync", "PrimitiveTemplateSync", "ExtendedCollider",
  "StockSurfaces", "DurableSessionRecovery", "HierarchyRenameRecovery", "HierarchyReparentRecovery", "HierarchySiblingRecovery",
].map((name) => [`supports${name}`, true]));

// What the two-Editor Unity tests do, with a teammate that knows nothing of
// Colliders, durable Sessions or Baselines.
test("The packaged Host fixture lets a plain teammate edit beside a complete Editor", async (t) => {
  const root = await temporaryRoot("teamforge-packaged-host-test-");
  const host = await startPackagedHost({ root, logger: { info() {}, warn() {}, error() {} } });
  t.after(async () => { await host.stop(); await cleanup(root); });

  for (const [projectId, teammateFirst] of [["ci-packaged-one", true], ["ci-packaged-two", false]]) {
    const sessionId = `${projectId}-session`;
    const response = await fetch(`${host.teammateAddress}/scene`, { method: "POST", body: JSON.stringify({
      projectId, sessionId, sceneId, scenePath, unityVersion: "6000.3.21f1", scene: scene.toString("base64"), meta: meta.toString("base64"),
    }) });
    const descriptor = await response.json();
    assert.equal(response.status, 200, JSON.stringify(descriptor));
    assert.equal(descriptor.baselineRevision, 1);
    const teammateUrl = `${host.teammateAddress.replace("http", "ws")}/ws`;

    const editor = await open(t, host.url);
    const ack = await editor.send(hello(projectId, sessionId, "editor", everything));
    for (const name of ["componentStructureSyncEnabled", "primitiveTemplateSyncEnabled", "durableSessionRecoveryEnabled", "hierarchyRenameRecoveryEnabled",
      "hierarchyReparentRecoveryEnabled", "hierarchySiblingRecoveryEnabled"]) assert.equal(ack[name], true, name);
    const registry = await editor.next((message) => message.type === "project_registry_snapshot");
    assert.equal(registry.baseline.descriptorHash, descriptor.descriptorHash);
    const edit = (message) => editor.send({ ...message, authorityEpoch: ack.authorityEpoch });
    const seeded = await edit(envelope("hierarchy_seed", { userId: "editor", sceneId, baseRevision: 0, objects: [10, 11].map((id, index) => ({
      objectId: gid(id), name: `Object ${id}`, parentObjectId: "", siblingIndex: index, activeState: "active", tag: "Untagged", layer: 0, staticFlags: 0, ...pose })) }));
    assert.equal(seeded.type, "hierarchy_seed_accepted", JSON.stringify(seeded));

    let teammate, revision = seeded.serverRevision;
    const enter = async () => {
      teammate = await open(t, teammateUrl);
      assert.equal((await teammate.send(hello(projectId, sessionId, "teammate"))).type, "hello_ack");
      const snapshot = await teammate.next((message) => message.type === "hierarchy_snapshot");
      assert.equal(snapshot.serverRevision, revision);
    };
    if (teammateFirst) await enter();
    const join = await edit(envelope("component_scene_join", { sceneId, scenePath, sceneFileSha256: sha(scene), sceneMetaSha256: sha(meta),
      baseRevision: revision, components: [], properties: [] }));
    assert.equal(join.type, "component_snapshot", JSON.stringify(join));
    assert.equal(join.structureVersion, 1);
    if (!teammateFirst) await enter();

    const operate = async (from, message) => {
      const applied = await (from === "editor" ? edit : teammate.send)(envelope("hierarchy_operation", {
        operationId: `operation-${++sequence}`, userId: from, sceneId, baseRevision: revision, ...message }));
      assert.equal(applied.type, "hierarchy_applied", JSON.stringify(applied));
      revision = applied.serverRevision;
      const seen = await (from === "editor" ? teammate : editor).next((other) => other.operationId === applied.operationId);
      assert.deepEqual(seen.changedObjects, applied.changedObjects);
      return applied;
    };
    await operate("teammate", { kind: "rename_object", objectId: gid(10), name: "Renamed by the teammate" });
    await operate("teammate", { kind: "create_object", objectId: `tf:${"b".repeat(32)}`, name: "Theirs", parentObjectId: "", siblingIndex: 0,
      activeState: "active", tag: "Untagged", layer: 0, staticFlags: 0, ...pose });
    await operate("editor", { kind: "reparent_object", objectId: gid(11), parentObjectId: `tf:${"b".repeat(32)}`, siblingIndex: 0, ...pose });
    await operate("editor", { kind: "reorder_sibling", objectId: gid(10), parentObjectId: "", siblingIndex: 0 });
    const cube = await operate("editor", { kind: "create_object", objectId: `tf:${"c".repeat(32)}`, name: "Cube", parentObjectId: "", siblingIndex: 1,
      activeState: "active", tag: "Untagged", layer: 0, staticFlags: 0, primitiveTemplate: "cube-v1", componentEpoch: join.epoch, ...pose });
    assert.equal(cube.componentTopologyChanged, true);
    const lock = await teammate.send(envelope("lock_request", { userId: "teammate", sceneId, objectId: gid(10) }));
    assert.equal(lock.type, "lock_granted", JSON.stringify(lock));
    assert.equal((await teammate.send(envelope("lock_release", { userId: "teammate", sceneId, objectId: gid(10) }))).type, "lock_released");

    const late = await open(t, teammateUrl);
    await late.send(hello(projectId, sessionId, "late"));
    const snapshot = await late.next((message) => message.type === "hierarchy_snapshot");
    assert.deepEqual(snapshot.objects.map((row) => row.name).sort(), ["Cube", "Object 11", "Renamed by the teammate", "Theirs"]);
    assert.equal(teammate.queue.some((message) => message.type === "error"), false);
  }
});
