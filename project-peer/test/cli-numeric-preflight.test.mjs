import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { readdir, stat } from "node:fs/promises";
import path from "node:path";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const exec = promisify(execFile);
const entrypoint = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));

test("invalid numeric transfer options do not create state or contact the Coordinator", { timeout: 35000 }, async (t) => {
  const root = await temporaryRoot("teamforge-cli-numeric-preflight-");
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} },
  });
  try {
    const endpoint = await server.start();
    const address = `http://127.0.0.1:${endpoint.port}`;
    const projectId = "numeric-preflight";
    const sessionId = "editors";
    const projectRoot = path.join(root, "source");
    const invitePath = path.join(root, "invite.json");
    await createUnityProject(projectRoot);
    const owner = new ProjectPeerEngine({ managedRoot: path.join(root, "owner") });
    await owner.ensureProject({ projectId });
    await owner.createInvite({ projectId, sessionId, serverAddress: address, realtimePath: endpoint.wsPath, outputPath: invitePath });
    let connections = 0;
    server.webSocketServer.on("connection", () => { connections += 1; });
    const participant = ["--project-id", projectId, "--session", sessionId];
    const publish = ["publish", ...participant, "--project-root", projectRoot, "--server", address,
      "--realtime-path", endpoint.wsPath, "--confirm-publish", "--once"];
    const sync = ["sync", "--invite", invitePath];
    const run = (args, managedRoot, extra) => exec(process.execPath,
      [entrypoint, ...args, "--managed-root", managedRoot, ...extra], {
        cwd: root, timeout: 8000, windowsHide: true, encoding: "utf8",
        env: { ...process.env, TEAMFORGE_AUTH_TOKEN: "" },
      }).catch(error => error);
    for (const [index, [args, flag, value]] of [
      [publish, "port", "1.0000000000000001"],
      [publish, "chunk-size", "65536.000000000001"],
      [["seed", ...participant], "port", "65536"],
      [sync, "port", "65536"],
      [sync, "concurrency", "65"],
      [sync, "retry-rounds", "-1"],
      [sync, "retry-base-ms", "0"],
      [sync, "retry-max-ms", "60001"],
    ].entries()) {
      await t.test(`${args[0]} --${flag}`, async () => {
        const managedRoot = path.join(root, `managed-${index}`);
        const before = connections;
        const result = await run(args, managedRoot, [`--${flag}`, value]);
        assert.equal(result.code, 1, String(result.stderr));
        assert.equal(result.stdout, "");
        assert.match(result.stderr, new RegExp(`^invalid_cli_option: --${flag} `));
        const exists = await readdir(managedRoot).catch(error => {
          assert.equal(error.code, "ENOENT"); return null;
        });
        assert.deepEqual({ connections: connections - before, managedEntries: exists }, { connections: 0, managedEntries: null });
      });
    }
    await t.test("valid Sync still imports and connects", async () => {
      const managedRoot = path.join(root, "valid");
      const before = connections;
      const result = await run(sync, managedRoot, ["--port", "0", "--concurrency", "1", "--retry-rounds", "0"]);
      assert.equal(result.code, 1, String(result.stderr));
      assert.match(result.stderr, /^baseline_unavailable:/);
      assert.equal(connections - before, 1);
      assert.ok((await readdir(managedRoot)).includes("peer-client.json"));
    });
    await assert.rejects(stat(path.join(projectRoot, "ProjectSettings", "TeamForgeProject.json")), { code: "ENOENT" });
  } finally {
    await server.stop();
    await cleanup(root);
  }
});
