// Fixture plumbing for the existing three sequential Editors, not a standalone runner.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { constants } from "node:fs";
import { copyFile, lstat, mkdir, readFile, realpath, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
const workspace = fileURLToPath(new URL("../../", import.meta.url)).replace(/\/$/u, "");
const [action, stage, token, project, handoff] = process.argv.slice(2);
assert(["A", "B"].includes(stage) && ["prepare", "handoff"].includes(action));
assert.match(token, /^\d{1,20}-\d{1,10}-[a-f0-9]{32}$/u);
const run = path.join(workspace, "test-results/clone-editor", token);
const evidence = path.join(workspace, "test-results/component-structure-e2e");
const hash = bytes => createHash("sha256").update(bytes).digest("hex");
async function read(file, max = 65536) {
  assert.equal(await realpath(file), file);
  const st = await lstat(file);
  assert(st.isFile() && st.size > 0 && st.size <= max);
  return readFile(file);
}
const json = async file => JSON.parse(await read(file));
const owner = await json(path.join(run, "owner.json"));
assert.equal(owner.token, token);
const raw = await read(path.join(run, "export.json"), 4 * 1024 * 1024);
const receipt = JSON.parse(raw);
assert.deepEqual(await json(path.join(run, "verified-export.json")), { token, exportSha256: hash(raw) });
assert.equal(receipt.token, token);
assert.equal(receipt.sourceSha, owner.sourceSha);
// Check the canonical shape with a fixed expression, then bind its literal
// run component to the already validated owner token.
assert.match(receipt.clonePath, /^test-results\/clone-editor\/\d{1,20}-\d{1,10}-[a-f0-9]{32}\/clones\/TF-B-[a-f0-9]{32}$/u);
assert.equal(receipt.clonePath.split("/")[2], token);
const clone = path.join(workspace, receipt.clonePath);
assert.equal(project, stage === "B" ? clone : path.join(workspace, "unity-project"));
assert.equal(await realpath(project), project);
const fixture = path.join(evidence, "fixture/version-b");
if (action === "prepare") {
  if (stage === "B") {
    const { scenePath } = await json(path.join(evidence, "request.json"));
    assert.match(scenePath, /^Assets\/__TeamForgeM2E2E\/[a-f0-9]{32}\.unity$/u);
    assert.equal(await realpath(path.join(clone, "Assets")), path.join(clone, "Assets"));
    await mkdir(path.dirname(path.join(clone, scenePath)), { recursive: true });
    for (const asset of [scenePath, scenePath + ".meta", "Assets/GenerationB.txt"]) {
      const target = path.join(clone, asset);
      const source = path.join(fixture, "source", asset);
      assert.equal(await realpath(source), source);
      assert.equal(await realpath(path.dirname(target)), path.dirname(target));
      await copyFile(source, target, constants.COPYFILE_EXCL);
    }
  }
} else {
  const ready = await json(path.join(evidence, "version-b-ready.json"));
  const guest = await read(path.join(fixture, "guest.json"));
  assert.equal(hash(guest), ready.guestSha256);
  assert.equal(ready.sourceSha, owner.sourceSha);
  const data = JSON.parse(guest);
  assert.equal(data.activeProjectPath, clone);
  assert.equal(data.descriptorHash, ready.descriptor.descriptorHash);
  assert.equal(data.baselineRevision, 2);
  const local = path.join(project, "ProjectSettings/TeamForgeProject.json");
  assert.equal(await realpath(path.dirname(local)), path.dirname(local));
  if (stage === "B") await writeFile(local, JSON.stringify(ready.descriptor), { flag: "wx" });
  else {
    const a = await json(local);
    assert.equal(a.baselineRevision, 1);
    assert.equal(a.projectUuid, data.projectUuid);
    assert.notEqual(a.descriptorHash, data.descriptorHash);
  }
  // On return only the outer path and freshness change: the signed B join
  // code and descriptor are the original ones, presented against real A.
  const bytes = stage === "B" ? guest : Buffer.from(JSON.stringify({ ...data, activeProjectPath: project, createdAtUnixMs: Date.now() }));
  assert.equal(await realpath(handoff), handoff);
  const file = await lstat(handoff);
  assert(file.isFile() && file.nlink === 1 && file.size === 0 && (file.mode & 0o777) === 0o600);
  await writeFile(handoff, bytes, { flag: "r+" });
  process.stdout.write(hash(bytes));
}
