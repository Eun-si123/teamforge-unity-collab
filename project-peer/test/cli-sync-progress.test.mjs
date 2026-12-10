import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { cleanup, temporaryRoot } from "./helpers.mjs";

const entrypoint = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));

function fixture(tty, breakActivation) {
  const engine = `
    export class ProjectPeerEngine {
      async importInvite() {
        return { invite: { projectId: "fixture", sessionId: "fixture", serverAddress: "http://localhost" } };
      }
      async syncFromSnapshot({ onProgress, onActivationProgress, trustApproval }) {
        onProgress({ state: "Verifying", completedChunks: 3, totalChunks: 3, remainingBytes: 0 });
        onActivationProgress?.({ state: "Materializing", completedFiles: 0, totalFiles: 2 });
        onActivationProgress?.({ state: "Materializing", completedFiles: 2, totalFiles: 2 });
        onActivationProgress?.({ state: "Verifying" });
        const accepted = await trustApproval({ publisherFingerprint: "public-fixture", ownerKeyId: "public-owner",
          totalFiles: 2, totalBytes: 10, containsScripts: false, containsPackages: false });
        if (accepted) onActivationProgress?.({ state: "Activating" });
        if (${breakActivation}) throw new Error("fixture activation stopped");
        return { activation: { state: accepted ? "Complete" : "AwaitingTrust" }, download: { peers: [] },
          partialServer: { stop: async () => {} } };
      }
    }
    export class CoordinatorClient { async connect() { return {}; } close() {} }
  `;
  const preload = `
    import { registerHooks } from "node:module";
    Object.defineProperty(process.stdout, "isTTY", { value: ${tty} });
    registerHooks({ load(url, context, next) {
      if (url.endsWith("/src/project-peer.mjs")) {
        return { format: "module", shortCircuit: true, source: ${JSON.stringify(engine)} };
      }
      if (url.endsWith("/src/peer-client-identity.mjs")) {
        return { format: "module", shortCircuit: true,
          source: "export async function peerIdentity() { return 'fixture'; }" };
      }
      return next(url, context);
    } });
  `;
  return `data:text/javascript;base64,${Buffer.from(preload).toString("base64")}`;
}

test("sync reports materialization only in a terminal and keeps prompts and the final JSON separate", async () => {
  const root = await temporaryRoot();
  try {
    const run = (tty, approval = "public-fixture", breakActivation = false) => spawnSync(process.execPath, [
      "--import", fixture(tty, breakActivation), entrypoint, "sync", "--managed-root", path.join(root, "managed"),
      "--invite", "fixture", "--approve-publisher", approval,
    ], { cwd: root, encoding: "utf8", timeout: 10_000 });
    const terminal = run(true);
    const piped = run(false);
    for (const result of [terminal, piped]) {
      assert.ifError(result.error);
      assert.equal(result.status, 0, result.stderr);
      const json = result.stdout.slice(result.stdout.lastIndexOf("\n{") + 1);
      assert.equal(JSON.parse(json).state, "Complete");
    }
    assert.match(terminal.stdout, /\rVerifying: 3\/3 chunks[^\r]+\rMaterializing: 0\/2 files/);
    assert.match(terminal.stdout, /\rMaterializing: 2\/2 files[^\r]*\rVerifying materialized project files *\nPublisher fingerprint:/);
    assert.match(terminal.stdout, /\rActivating verified project *\n\{/);
    assert.doesNotMatch(piped.stdout, /\r|Materializing|Activating verified/);
    assert.match(piped.stdout, /^Publisher fingerprint: public-fixture\n/);
    const denied = run(true, "other-fingerprint");
    assert.ifError(denied.error);
    assert.equal(denied.status, 3, denied.stderr);
    assert.doesNotMatch(denied.stdout, /Activating verified|Complete/);
    assert.equal(JSON.parse(denied.stdout.slice(denied.stdout.lastIndexOf("\n{") + 1)).state, "AwaitingTrust");
    const failed = run(true, "public-fixture", true);
    assert.ifError(failed.error);
    assert.equal(failed.status, 1);
    assert.match(failed.stdout, /\rActivating verified project *\n$/);
    assert.match(failed.stderr, /^unexpected_error: fixture activation stopped\n$/);
    assert.doesNotMatch(failed.stdout, /Complete/);
  } finally {
    await cleanup(root);
  }
});
