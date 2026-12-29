// The Coordinator as the packaged Host starts it (durable Sessions, Colliders
// and stock shapes), for the two-Editor Unity E2E tests. Those test whether the
// edits of both sides end up the same. Everything else such a Host needs is
// done here: the signed Baseline of each test's Scene, and what a teammate says
// besides its edits (#1143).
import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { mkdir, mkdtemp, rm } from "node:fs/promises";
import http from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { WebSocket, WebSocketServer } from "ws";
import { hostCoordinatorEnvironment } from "../../project-peer/src/host-orchestrator.mjs";
import { generateIdentity } from "../../project-peer/src/identity.mjs";
import { configFromEnv } from "../src/config.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { signGeneration } from "./ci-signed-scene.mjs";

const MAX_REQUEST_BYTES = 32 * 1024 * 1024;
const sha = (bytes) => createHash("sha256").update(bytes).digest("hex");
const editorCapabilities = Object.fromEntries([
  "supportsProjectTransfer", "supportsComponentPropertySync", "supportsComponentStructureSync", "supportsPrimitiveTemplateSync",
  "supportsExtendedCollider", "supportsStockSurfaces", "supportsDurableSessionRecovery", "supportsHierarchyRenameRecovery",
  "supportsHierarchyReparentRecovery", "supportsHierarchySiblingRecovery",
].map((name) => [name, true]));
const localDescriptorFields = [
  "projectUuid", "baselineRevision", "manifestHash", "descriptorHash", "unityVersion",
  "teamForgePackageVersion", "realtimeProtocolVersion", "transferProtocolVersion", "manifestSchemaVersion",
];

const epochCommands = new Set(["hierarchy_seed", "hierarchy_operation", "transform_update", "asset_edit", "asset_file", "asset_media", "asset_moves", "asset_deletes", "asset_packages",
  "lock_request", "lock_release", "component_scene_join"]);

/** The Coordinator listens on `port`; Scenes and teammates come in on `teammatePort`. */
export async function startPackagedHost({ root, port = 0, teammatePort = 0, logger = console }) {
  const managedRoot = path.join(root, "managed");
  await mkdir(managedRoot, { recursive: true });
  const { variables } = await hostCoordinatorEnvironment({ managedRoot }, {});
  const server = createTeamForgeServer({
    ...configFromEnv({ ...variables, TEAMFORGE_HOST: "127.0.0.1", TEAMFORGE_PORT: String(port) }), logger,
    // Each test is a Session of its own, and more of them than one Host ever has.
    maximumDurableSessions: 4096,
  });
  const endpoint = await server.start();
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const ownerIdentity = generateIdentity();
  const scenes = new Map();
  const publishers = new Set();
  const teammates = new Set();
  let count = 0;

  // What a Host does before anyone can join. The publisher stays, as a Seed
  // does, until the next test: the Coordinator takes only so many connections.
  async function publish(request) {
    for (const socket of publishers) socket.terminate();
    const { projectId, sessionId, sceneId, scenePath } = request;
    const sceneBytes = Buffer.from(request.scene, "base64"), metaBytes = Buffer.from(request.meta, "base64");
    const descriptor = await signGeneration(path.join(root, `scene-${++count}`), request, sceneBytes, metaBytes,
      { projectId, projectUuid: randomUUID(), baselineRevision: 1, ownerIdentity, managedRoot });
    const socket = new WebSocket(url);
    publishers.add(socket);
    await new Promise((resolve, reject) => {
      const fail = (reason) => { socket.terminate(); reject(new Error(`The Baseline was not published: ${reason}`)); };
      const timer = setTimeout(() => fail("no answer"), 15_000);
      socket.on("error", (error) => fail(error.message));
      socket.on("close", () => { publishers.delete(socket); fail("closed"); });
      socket.on("open", () => socket.send(JSON.stringify({
        type: "hello", protocolVersion: 1, requestId: "hello", projectId, sessionId, userId: "ci-host-publisher",
        userName: "Host", userColor: "#AABBCC", supportsPresence: true, supportsProjectTransfer: true,
      })));
      socket.on("message", (data) => {
        const message = JSON.parse(data.toString("utf8"));
        if (message.type === "error") fail(`${message.code}: ${message.message}`);
        if (message.type === "hello_ack") {
          const { descriptorSchemaVersion: _schema, projectId: _project, ...baseline } = descriptor;
          socket.send(JSON.stringify({ type: "project_baseline_publish", protocolVersion: 1, requestId: "publish",
            userId: "ci-host-publisher", ...baseline }));
        }
        if (message.type !== "project_baseline_changed") return;
        clearTimeout(timer);
        resolve();
      });
    });
    scenes.set(projectId, { sceneId, scenePath, sceneFileSha256: sha(sceneBytes), sceneMetaSha256: sha(metaBytes) });
    return { schemaVersion: 1, ...Object.fromEntries(localDescriptorFields.map((field) => [field, descriptor[field]])) };
  }

  // Everything goes through as it is, except for what each Editor of such a
  // Session also says: what it supports, for which start of the Coordinator an
  // edit is meant, and that it joined the Scene's Colliders before it edits.
  function pass(near) {
    const far = new WebSocket(url);
    const early = [], waiting = [], sent = new Map();
    let scene, epoch = "", joinId = "", joined = false, required = false;
    teammates.add(near);
    const toServer = (message) => {
      if (epochCommands.has(message.type)) message.authorityEpoch = epoch;
      if (message.requestId) sent.set(message.requestId, message);
      far.send(JSON.stringify(message));
    };
    const join = () => {
      if (joinId || !scene) return;
      joinId = `ci-join-${randomUUID()}`;
      toServer({ type: "component_scene_join", protocolVersion: 1, requestId: joinId, ...scene, baseRevision: 0, components: [], properties: [] });
    };
    const send = (message) => {
      if (message.type === "hello") {
        scene = scenes.get(message.projectId);
        far.send(JSON.stringify({ ...message, ...editorCapabilities }));
      } else if (required && !joined) {
        waiting.push(message);
        join();
      } else toServer(message);
    };
    near.on("message", (data) => {
      const message = JSON.parse(data.toString("utf8"));
      if (far.readyState === WebSocket.OPEN) send(message); else early.push(message);
    });
    far.on("open", () => { for (const message of early.splice(0)) send(message); });
    far.on("message", (data) => {
      const message = JSON.parse(data.toString("utf8"));
      if (message.type === "hello_ack") {
        epoch = message.authorityEpoch;
        required = Boolean(message.componentPropertySceneId);
      } else if (message.type === "component_scene_required") required = true;
      if (joinId && message.requestId === joinId) {
        assert.equal(message.type, "component_snapshot", data.toString("utf8"));
        joined = true;
        for (const held of waiting.splice(0)) toServer(held);
        return;
      }
      // Sent just before the other Editor's join got here.
      if (message.type === "error" && message.code === "component_sync_required" && sent.has(message.requestId)) {
        required = true;
        send(sent.get(message.requestId));
        return;
      }
      if (near.readyState === WebSocket.OPEN) near.send(data.toString("utf8"));
    });
    const close = () => { teammates.delete(near); near.terminate(); far.terminate(); };
    for (const socket of [near, far]) { socket.on("close", close); socket.on("error", close); }
  }

  const front = http.createServer(async (request, response) => {
    const answer = (status, value) => {
      response.writeHead(status, { "content-type": "application/json" });
      response.end(JSON.stringify(value));
    };
    if (request.method === "GET" && request.url === "/health") return answer(200, { ok: true });
    if (request.method !== "POST" || request.url !== "/scene") return answer(404, { error: "not_found" });
    try {
      const chunks = [];
      let size = 0;
      for await (const chunk of request) {
        size += chunk.length;
        assert(size <= MAX_REQUEST_BYTES, "The Scene is too large for this fixture.");
        chunks.push(chunk);
      }
      return answer(200, await publish(JSON.parse(Buffer.concat(chunks).toString("utf8"))));
    } catch (error) {
      logger.error(error);
      return answer(500, { error: error.message });
    }
  });
  const teammateServer = new WebSocketServer({ server: front, path: "/ws" });
  teammateServer.on("connection", pass);
  await new Promise((resolve, reject) => {
    front.once("error", reject);
    front.listen(teammatePort, "127.0.0.1", resolve);
  });

  return {
    url,
    address: `http://127.0.0.1:${endpoint.port}`,
    teammateAddress: `http://127.0.0.1:${front.address().port}`,
    async stop() {
      for (const socket of [...teammates, ...publishers]) socket.terminate();
      teammateServer.close();
      front.closeAllConnections();
      await new Promise((resolve) => front.close(resolve));
      await server.stop();
    },
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const root = await mkdtemp(path.join(tmpdir(), "teamforge-packaged-host-"));
  const host = await startPackagedHost({ root, port: 5085, teammatePort: 5086 });
  console.info(`Packaged Host fixture: Editors ${host.address}, Scenes and teammates ${host.teammateAddress}`);
  const stop = async () => {
    await host.stop();
    await rm(root, { recursive: true, force: true });
  };
  process.once("SIGTERM", () => void stop());
  process.once("SIGINT", () => void stop());
}
