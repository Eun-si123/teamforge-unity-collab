import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { on, once } from "node:events";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

// Exercise the actual shared peer against an isolated Coordinator. A Node
// publisher supplies the wire messages; only the Unity job runs the Editor.
for (const mode of ["default", "fine rotation", "missing turn"]) {
  test("authority peer before takeover: " + mode, { timeout: 15000 }, async t => {
    const dir = await mkdtemp(join(tmpdir(), "teamforge-authority-"));
    const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
    const endpoint = await server.start();
    const url = "ws://127.0.0.1:" + endpoint.port + endpoint.wsPath;
    const peer = spawn(process.execPath, [fileURLToPath(new URL("../scripts/ci-presence-peer.mjs", import.meta.url))], {
      env: { TEAMFORGE_CI_WS_URL: url, TEAMFORGE_CI_EVIDENCE_DIR: dir,
        ...(mode === "default" ? {} : { TEAMFORGE_CI_FINE_ROTATION: "1" }) },
    });
    const closed = once(peer, "close");
    let stderr = "";
    peer.stderr.on("data", data => { stderr += data; });
    let socket;
    t.after(async () => {
      socket?.terminate();
      if (peer.exitCode === null) peer.kill();
      await closed;
      await server.stop();
      await rm(dir, { recursive: true, force: true });
    });
    await Promise.race([once(peer.stdout, "data", { signal: t.signal }), closed]);
    assert.equal(peer.exitCode, null, stderr);
    socket = new WebSocket(url);
    await once(socket, "open", { signal: t.signal });
    const inbox = on(socket, "message", { signal: t.signal });
    async function receive(type) {
      for (;;) {
        const { value: [data] } = await inbox.next();
        const message = JSON.parse(data.toString());
        if (message.type === type) return message;
      }
    }
    let sequence = 0;
    const send = (type, fields) => socket.send(JSON.stringify({
      type, protocolVersion: 1, userId: "ci-unity-a", requestId: "a" + ++sequence, ...fields,
    }));
    send("hello", { userName: "CI Unity A", userColor: "#E57373", projectId: "ci-e2e-project",
      sessionId: "ci-e2e-session", supportsPresence: true, supportsTransformSync: true });
    await receive("transform_snapshot");
    const target = { sceneId: "scene-guid", objectId: "GlobalObjectId_V1-2-scene-guid-123-0" };
    send("lock_request", target);
    await receive("lock_granted");
    const first = join(dir, "peer-saw-unity-transform-before-takeover.json");
    const move = { x: 9, y: 8, z: 7 };
    const fine = mode === "fine rotation";
    const angle = fine ? 0.05 * Math.PI / 360 : 0;
    const pose = { ...target, localScale: { x: 1, y: 1, z: 1 },
      localRotation: { x: 0, y: -Math.sin(angle), z: 0, w: -Math.cos(angle) } };
    if (fine) {
      send("transform_update", { ...pose, baseRevision: 0, operationId: "turn", localPosition: { x: 0, y: 0, z: 0 } });
      await receive("transform_applied");
    }
    send("transform_update", { ...pose, baseRevision: fine ? 1 : 0, operationId: "move", localPosition: move });
    await receive("transform_applied");
    send("lock_release", target);
    const outcome = await Promise.race([
      closed.then(([code]) => code),
      receive("transform_applied").then(message => message.userId),
    ]);
    if (mode === "missing turn") {
      assert.equal(outcome, 1);
      assert.match(stderr, /did not observe the rotation-only/u);
      await assert.rejects(readFile(first), { code: "ENOENT" });
      return;
    }
    assert.equal(outcome, "ci-peer-b", stderr);
    const receipt = JSON.parse(await readFile(first, "utf8"));
    assert.equal(receipt.operationId, "move");
    assert.deepEqual(receipt.localPosition, move);
    assert.equal(receipt.serverRevision, fine ? 2 : 1);
    assert.equal(receipt.unityTurn?.operationId, fine ? "turn" : undefined);
  });
}
