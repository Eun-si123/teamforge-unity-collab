import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { readFile, writeFile, rename } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { inspectLocalActive } from "../src/guest-recovery-action.mjs";
import { runGuestBridge } from "../src/guest-orchestrator-cli.mjs";
import { PassThrough } from "node:stream";
import { cleanup, temporaryRoot } from "./helpers.mjs";

test("remembered local open uses only the current approved copy after Host shutdown", async t => {
  const parent = await temporaryRoot();
  t.after(() => cleanup(parent));
  const root = path.join(parent, "received");
  // Receives two signed revisions and stops every Seed and the Coordinator before returning.
  await promisify(execFile)(process.execPath, [path.resolve(import.meta.dirname, "../../launcher/tests/signed-guest-launch.mjs"), root]);
  const { approved, earlier } = JSON.parse(await readFile(path.join(root, "receipt.json")));
  const managedRoot = path.join(root, "Guest 작업");
  const stateRoot = path.join(root, "state");
  const frame = { managedRoot, stateRoot, activePath: approved.activePath };
  const check = () => inspectLocalActive(frame, []);
  await assert.rejects(inspectLocalActive({ ...frame, activePath: earlier.activePath }, []), {code: "local_open_unavailable"});
  await assert.rejects(inspectLocalActive({ ...frame, activePath: path.join(root, "host") }, []), {code: "local_open_unavailable"});
  await assert.rejects(inspectLocalActive({ ...frame, stateRoot: path.join(root, "never-approved") }, []), {code: "local_open_unavailable"});

  const settings = path.join(approved.activePath, "ProjectSettings");
  const descriptor = path.join(settings, "TeamForgeProject.json");
  const version = path.join(settings, "ProjectVersion.txt");
  const scene = path.join(approved.activePath, "Assets", "광장.unity");
  const meta = await readFile(scene + ".meta");
  await writeFile(scene, "my unsent changes\n");
  const valid = await check();
  assert.equal(valid.descriptorHash, approved.descriptorHash);
  // Exercise the actual bridge route using the same signed fixture. A
  // misrouted recovery action must not satisfy this exact success result.
  const input = new PassThrough(), output = new PassThrough();
  let text = "";
  const frames = [];
  output.on("data", chunk => {
    text += chunk.toString("utf8");
    for (let newline; (newline = text.indexOf("\n")) >= 0;) {
      const item = JSON.parse(text.slice(0, newline));
      text = text.slice(newline + 1);
      frames.push(item);
      // EOF is a cancellation request for pending bridge work; keep the
      // connection alive until this read actually returns.
      if (item.id === "local" && ["complete", "error"].includes(item.event)) input.end();
    }
  });
  const deadline = setTimeout(() => input.end(), 5000);
  try {
    const run = runGuestBridge({ input, output });
    input.write([
      { id: "local", type: "inspect_local_active", ...frame },
      { id: "receive", type: "start", managedRoot, stateRoot, invite: "{}" },
      { id: "health", type: "health" },
    ].map(item => JSON.stringify(item) + "\n").join(""));
    await run;
  } finally { clearTimeout(deadline); input.end(); }
  assert.deepEqual(frames.find(item => item.id === "local"), { id: "local", event: "complete", result: valid });
  assert.equal(frames.find(item => item.id === "receive")?.error?.code, "guest_operation_busy");
  assert.equal(frames.find(item => item.id === "health")?.result?.ready, true);

  assert.deepEqual(Object.keys(valid).sort(), ["activeManifestHash", "activePath", "activeRevision", "activeUnityVersion", "descriptorHash", "projectUuid"]);
  for (const [file, changed] of [[descriptor, await readFile(path.join(earlier.activePath, "ProjectSettings", "TeamForgeProject.json"))],
                                [version, "m_EditorVersion: 6000.3.99f1\n"]]) {
    const saved = await readFile(file);
    try { await writeFile(file, changed); await assert.rejects(check()); }
    finally { await writeFile(file, saved); }
  }
  const signature = path.join(managedRoot, approved.projectUuid, "metadata", "descriptors", approved.descriptorHash + ".json");
  await rename(signature, signature + ".held");
  try { await assert.rejects(check()); } finally { await rename(signature + ".held", signature); }
  assert.deepEqual(await check(), valid);
  assert.equal(await readFile(scene, "utf8"), "my unsent changes\n");
  assert.deepEqual(await readFile(scene + ".meta"), meta);
});
