import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { readFile, stat, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
const logger = { info() {}, warn() {}, error() {} };

async function runPublish(args, timeout = 7000) {
  const child = spawn(process.execPath, [cli, "publish", ...args], {
    stdio: ["ignore", "pipe", "pipe"], windowsHide: true,
    env: { ...process.env, TEAMFORGE_AUTH_TOKEN: "" },
  });
  let stdout = "", stderr = "", timedOut = false;
  child.stdout.setEncoding("utf8").on("data", chunk => { stdout += chunk; });
  child.stderr.setEncoding("utf8").on("data", chunk => { stderr += chunk; });
  const timer = setTimeout(() => { timedOut = true; child.kill("SIGKILL"); }, timeout);
  try {
    const [code, signal] = await once(child, "close");
    return { code, signal, stdout, stderr, timedOut };
  } finally {
    clearTimeout(timer);
    if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
  }
}

test("Publish discovery closes on success, rejected base, review refusal and failed connection", { timeout: 40000 }, async () => {
  const root = await temporaryRoot("teamforge-discovery-cleanup-");
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger });
  let observer;
  try {
    const endpoint = await server.start();
    const projectRoot = path.join(root, "source");
    const managedRoot = path.join(root, "managed");
    const projectId = "discovery-cleanup";
    await createUnityProject(projectRoot, { assetFiles: { "Assets/Work.txt": "fixture\n" } });
    const engine = new ProjectPeerEngine({ managedRoot });
    const publication = await engine.preparePublication({ projectRoot, projectId, baselineRevision: 1 });
    await writeFile(path.join(managedRoot, "peer-client.json"),
      JSON.stringify({schemaVersion:1,userId:"fixture-cli",userName:"Fixture CLI"}));
    const serverAddress = `http://127.0.0.1:${endpoint.port}`;
    const args = ["--project-root", projectRoot, "--managed-root", managedRoot,
      "--project-id", projectId, "--session", "editors", "--server", serverAddress,
      "--realtime-path", endpoint.wsPath, "--host", "127.0.0.1", "--port", "0"];
    observer = new CoordinatorClient({ projectId, sessionId: "editors", userId: "fixture-observer",
      userName: "Fixture Observer", serverAddress, realtimePath: endpoint.wsPath });
    await observer.connect();
    const sockets = new Set();
    server.webSocketServer.on("connection", socket => {
      sockets.add(socket);
      socket.once("close", () => sockets.delete(socket));
    });

    async function assertOnlyObserver(stage) {
      // Allow the server to observe the WebSocket closing handshake.
      const deadline = Date.now() + 2000;
      while (sockets.size && Date.now() < deadline) await new Promise(r => setTimeout(r, 10));
      assert.equal(sockets.size, 0, stage + ": Publish socket retained");
      assert.equal(server.connectionCount, 1, stage + ": only the independent observer remains");
    }

    // An empty registry admits the base, but noninteractive publication must still require review.
    const review = await runPublish(args);
    assert.match(review.stderr, /publish_confirmation_required/);
    assert.equal(review.timedOut, false);
    assert.equal(review.code, 1);
    assert.match(review.stdout, /publishReview/);
    await assertOnlyObserver("review refusal");

    // The remote signed baseline now exists, but the source descriptor is not yet synced.
    await observer.publishBaseline(publication.descriptor);
    const refused = await runPublish(args);
    assert.match(refused.stderr, /owner_sync_required/);
    assert.equal(refused.timedOut, false, "CLI failed to exit after base rejection");
    assert.equal(refused.code, 1);
    await assertOnlyObserver("base rejection");

    // Use an independent project so the successful publish cannot mask the
    // base-validation failure above with a prior source-descriptor update.
    const successRoot = path.join(root, "success");
    await createUnityProject(successRoot, { assetFiles: { "Assets/Work.txt": "success fixture\n" } });
    const successArgs = [
      "--project-root", successRoot, "--managed-root", managedRoot,
      "--project-id", "discovery-cleanup-success", "--session", "editors",
      "--server", serverAddress, "--realtime-path", endpoint.wsPath,
      "--host", "127.0.0.1", "--port", "0", "--confirm-publish", "--once",
    ];
    const succeeded = await runPublish(successArgs);
    assert.equal(succeeded.timedOut, false, "CLI failed to exit after successful publish");
    assert.equal(succeeded.code, 0, succeeded.stderr);
    assert.match(succeeded.stdout, /"published"\s*:\s*true/);

    await assertOnlyObserver("successful publish");

    observer.close();
    observer = null;
    await server.stop();
    const disconnected = await runPublish(args);
    assert.equal(disconnected.timedOut, false);
    assert.equal(disconnected.code, 1);
    assert.ok(disconnected.stderr.trim());
  } finally {
    observer?.close();
    await server.stop();
    await cleanup(root);
  }
});

test("Publish rejects a rounded fraction and accepts an exact exponent rate", { timeout: 25000 }, async () => {
  const root = await temporaryRoot("teamforge-rate-publish-");
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger });
  let observer;
  try {
    const endpoint = await server.start();
    const source = path.join(root, "source");
    const managed = path.join(root, "managed");
    const descriptor = path.join(source, "ProjectSettings", "TeamForgeProject.json");
    const projectId = "rate-publish";
    const serverAddress = `http://127.0.0.1:${endpoint.port}`;
    await createUnityProject(source);
    observer = new CoordinatorClient({
      projectId, sessionId: "editors", userId: "rate-observer", userName: "Rate Observer",
      serverAddress, realtimePath: endpoint.wsPath,
    });
    assert.equal((await observer.connect()).baseline, null);
    const args = ["--project-root", source, "--managed-root", managed, "--project-id", projectId,
      "--session", "editors", "--server", serverAddress, "--realtime-path", endpoint.wsPath,
      "--host", "127.0.0.1", "--port", "0", "--confirm-publish", "--once"];

    const rejected = await runPublish([...args, "--max-bytes-per-second", "65536.000000000001"]);
    assert.equal(rejected.timedOut, false);
    assert.equal(rejected.code, 1);
    assert.match(rejected.stderr, /^invalid_cli_option:/m);
    await assert.rejects(stat(descriptor), { code: "ENOENT" });
    assert.equal(observer.snapshot.baseline, null);

    const [[published], succeeded] = await Promise.all([
      once(observer, "project_baseline_changed", { signal: AbortSignal.timeout(7000) }),
      runPublish([...args, "--max-bytes-per-second", "6.5536e4"]),
    ]);
    assert.equal(succeeded.timedOut, false);
    assert.equal(succeeded.code, 0, succeeded.stderr);
    assert.match(succeeded.stdout, /"published"\s*:\s*true/);
    const saved = JSON.parse(await readFile(descriptor, "utf8"));
    assert.equal(saved.baselineRevision, 1);
    assert.equal(published.baseline.manifestHash, saved.manifestHash);
    assert.equal(published.baseline.descriptorHash, saved.descriptorHash);
  } finally {
    observer?.close();
    await server.stop();
    await cleanup(root);
  }
});
