// Disposable loopback session for TeamForgeSurfaceDuplicateTests. Observe only
// the public wire, including sibling changes to objects other than the copy.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { once } from "node:events";
import { readFile, writeFile } from "node:fs/promises";
import path from "node:path";
import { createInterface } from "node:readline";
import { WebSocket } from "ws";
import { ProjectPeerEngine } from "../../project-peer/src/project-peer.mjs";
import { unityProjectDescriptorFromBaseline } from "../../project-peer/src/unity-project-descriptor.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "../../project-peer/test/helpers.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const [scenePath, unityVersion, mode = "legacy"] = process.argv.slice(2);
assert(["legacy", "modern"].includes(mode));
const modern = mode === "modern";
assert.match(scenePath, /^Assets\/TeamForgeDuplicate-[a-f0-9]{32}\.unity$/u);
const scene = await readFile(path.join("unity-project", scenePath));
const meta = await readFile(path.join("unity-project", scenePath + ".meta"));
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
const projectId = "duplicate-project", sessionId = "duplicate-session";
const root = await temporaryRoot("teamforge-duplicate-");
const managedRoot = path.join(root, "managed");
const server = createTeamForgeServer({
  host: "127.0.0.1", port: 0, componentProjectManagedRoot: managedRoot,
  enableComponentPropertySync: true, enableComponentStructureSync: true, enablePrimitiveTemplateSync: true,
  logger: { info() {}, warn() {}, error: console.error },
});
const sockets = [];
let sequence = 0;
async function connect(url, userId) {
  const socket = new WebSocket(url);
  sockets.push(socket);
  const objects = new Map(), creations = [];
  let revision;
  socket.on("message", bytes => {
    const frame = JSON.parse(bytes);
    if (frame.type === "hierarchy_snapshot") {
      revision = frame.serverRevision;
      objects.clear();
      for (const row of frame.objects) objects.set(row.objectId, row);
    }
    if (frame.type === "hierarchy_applied") {
      for (const row of frame.changedObjects) objects.set(row.objectId, row);
      for (const id of frame.deletedObjectIds) objects.delete(id);
      if (frame.kind === "create_object") creations.push(frame.objectId);
    }
    socket.emit("frame-" + frame.requestId, frame);
  });
  async function request(type, fields, expected) {
    const requestId = "duplicate-" + ++sequence;
    const result = once(socket, "frame-" + requestId, { signal: AbortSignal.timeout(8000) });
    socket.send(JSON.stringify({ type, protocolVersion: 1, requestId, ...fields }));
    const [reply] = await result;
    assert.equal(reply.type, expected, JSON.stringify(reply));
    return reply;
  }
  await once(socket, "open");
  const ack = await request("hello", {
    projectId, sessionId, userId, userName: userId, userColor: "#AABBCC",
    supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
    supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true, supportsProjectTransfer: true,
    supportsComponentPropertySync: true, supportsComponentStructureSync: true,
    supportsPrimitiveTemplateSync: true, supportsExtendedCollider: true, supportsStockSurfaces: true,
    ...(modern ? { supportsAnyComponent: true, supportsRendererMaterials: true, supportsRigidbody: true, supportsAudioSource: true } : {}),
  }, "hello_ack");
  assert.equal(ack.stockSurfacesEnabled, true);
  if (modern) assert.equal(ack.anyComponentEnabled, true);
  return { request, objects, creations, socket, get revision() { return revision; } };
}

try {
  const projectRoot = path.join(root, "source");
  await createUnityProject(projectRoot, { unityVersion, assetFiles: { [scenePath]: scene, [scenePath + ".meta"]: meta } });
  const engine = new ProjectPeerEngine({ managedRoot });
  const { descriptor } = await engine.preparePublication({ projectRoot, projectId, baselineRevision: 1 });
  const { projectUuid, manifestHash, descriptorHash, ownerKeyId } = descriptor;
  await writeFile(engine.publishedPointerPath(projectUuid), JSON.stringify({
    schemaVersion: 1, projectUuid, baselineRevision: 1, manifestHash, descriptorHash, ownerKeyId, approvedAtUnixMs: Date.now(),
  }));
  const { port, wsPath } = await server.start();
  const url = "ws://127.0.0.1:" + port + wsPath;
  const publisher = await connect(url, "publisher");
  const { descriptorSchemaVersion: _schema, projectId: _id, ...baseline } = descriptor;
  await publisher.request("project_baseline_publish", { userId: "publisher", ...baseline }, "project_baseline_changed");
  console.log(JSON.stringify({ projectId, sessionId, serverAddress: "http://127.0.0.1:" + port,
    descriptor: unityProjectDescriptorFromBaseline(descriptor) }));

  let peer;
  for await (const command of createInterface({ input: process.stdin })) {
    assert(["observe", "check", "fresh"].includes(command));
    if (command !== "check") {
      peer?.socket.close();
      peer = await connect(url, command);
    }
    // A round trip on the observing socket drains earlier broadcasts, without
    // replacing the live view with a snapshot after each edit.
    await peer.request("ping", { clientTimestampUnixMs: Date.now() }, "pong");
    const objects = [...peer.objects.values()];
    if (command !== "check" && !modern) {
      const snapshot = await peer.request("component_scene_join", {
        sceneId: objects[0].sceneId, scenePath, sceneFileSha256: sha(scene), sceneMetaSha256: sha(meta),
        baseRevision: peer.revision, components: [], properties: [],
      }, "component_snapshot");
      assert.deepEqual(snapshot.components, []);
    }
    console.log(JSON.stringify({ objects, creations: peer.creations }));
  }
} finally {
  for (const socket of sockets) socket.terminate();
  await server.stop();
  await cleanup(root);
}
