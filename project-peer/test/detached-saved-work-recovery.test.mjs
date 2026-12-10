import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdir, readFile, readdir, rename, rm, writeFile, access } from "node:fs/promises";
import path from "node:path";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { ManagedProjectStore } from "../src/managed-project.mjs";
import { recoverDetachedSavedWork } from "../src/detached-saved-work-recovery.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const meta = guid => "fileFormatVersion: 2\nguid: " + guid.repeat(32) + "\n";
const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
const run = promisify(execFile);
async function fixture(t, extra = false) {
  const root = await temporaryRoot("teamforge-detached-recovery-");
  t.after(() => cleanup(root));
  const source = path.join(root, "Host");
  const managedRoot = path.join(root, "Managed");
  const outputParent = path.join(root, "Recovery");
  await mkdir(outputParent);
  await createUnityProject(source, {
    assetFiles: {
      "Assets/Local.mat": "old material",
      "Assets/Local.mat.meta": meta("a"),
      "Assets/Conflict.prefab": "old prefab",
      "Assets/Conflict.prefab.meta": meta("b"),
      "Assets/Removed.txt": "remove this",
      "Assets/Equal.txt": "old",
      "Assets/Host.txt": "old host",
      ...(extra ? {
        "Assets/Moved.mat": "original moved",
        "Assets/Moved.mat.meta": meta("e"),
        "Assets/Folder.meta": "fileFormatVersion: 2\nguid: " + "f".repeat(32) + "\nfolderAsset: yes\n",
        "Assets/Folder/Child.txt": "old child",
      } : {}),
    },
    dependencies: { "com.eunsung.teamforge": "file:com.eunsung.teamforge" },
  });
  await mkdir(path.join(source, "Packages/com.eunsung.teamforge"));
  await writeFile(path.join(source, "Packages/com.eunsung.teamforge/package.json"),
    JSON.stringify({ name: "com.eunsung.teamforge", version: "0.5.1" }));
  const engine = new ProjectPeerEngine({ managedRoot });
  const first = await engine.preparePublication({ projectRoot: source, projectId: "recovery-fixture", baselineRevision: 1 });
  const projectUuid = first.descriptor.projectUuid;
  const managed = new ManagedProjectStore({ managedRoot, projectUuid, chunkStore: first.store });
  const old = await managed.activate({ ...first, trustApproval: async () => true, requireLaunchableProject: true });
  const edit = (root, name, text) => writeFile(path.join(root, "Assets", name), text);
  await edit(old.activePath, "Local.mat", "local material");
  await edit(old.activePath, "Conflict.prefab", "local prefab");
  await edit(old.activePath, "Conflict.prefab.meta", meta("c"));
  await rm(path.join(old.activePath, "Assets/Removed.txt"));
  await edit(old.activePath, "Equal.txt", "equal");
  await edit(old.activePath, "Added.txt", "local new asset");
  await edit(old.activePath, "Added.txt.meta", meta("d"));
  await edit(source, "Conflict.prefab", "host prefab");
  await edit(source, "Equal.txt", "equal");
  await edit(source, "Host.txt", "host update");
  if (extra) {
    // Guest and Host rename the same asset to different paths.
    for (const suffix of ["", ".meta"]) {
      await rename(path.join(old.activePath, "Assets", "Moved.mat" + suffix),
        path.join(old.activePath, "Assets", "GuestMove.mat" + suffix));
      await rename(path.join(source, "Assets", "Moved.mat" + suffix),
        path.join(source, "Assets", "HostMove.mat" + suffix));
    }
    // Host edits a descendant, Guest changes the folder metadata.
    await edit(source, "Folder/Child.txt", "host child");
    await edit(old.activePath, "Folder.meta", "fileFormatVersion: 2\nguid: " + "1".repeat(32) + "\nfolderAsset: yes\n");
  }
  const second = await engine.preparePublication({ projectRoot: source, projectId: "recovery-fixture",
    projectUuid, baselineRevision: 2 });
  const active = await managed.activate({ ...second, trustApproval: async () => true, requireLaunchableProject: true });
  // The current mutable folder is not the signed Host revision.
  await edit(active.activePath, "Host.txt", "unsent current local edit");
  const args = { managedRoot, projectUuid, previousRevision: 1, previousManifestHash: first.manifest.manifestHash,
    previousDescriptorHash: first.descriptor.descriptorHash, outputParent };
  return { ...args, args, root, first, second, old, active, managed, pointer: await readFile(managed.currentPath) };
}

test("actual recovery CLI creates a detached candidate, preserves conflict bytes and both Active folders", async t => {
  const d = await fixture(t);
  const { stdout } = await run(process.execPath, [cli, "recover-saved-work", "--managed-root", d.managedRoot,
    "--project-uuid", d.projectUuid, "--previous-revision", "1", "--previous-manifest-hash", d.previousManifestHash,
    "--previous-descriptor-hash", d.previousDescriptorHash, "--output-parent", d.outputParent]);
  const result = JSON.parse(stdout);
  assert.equal(result.state, "unvalidated_recovery_candidate");
  assert.deepEqual([result.applied, result.alreadyEqual, result.conflicts], [4, 1, 2]);
  const project = path.join(result.output, "candidate");
  const read = (root, file) => readFile(path.join(root, "Assets", file), "utf8");
  assert.equal(await read(project, "Local.mat"), "local material");
  assert.equal(await read(project, "Local.mat.meta"), meta("a"));
  assert.equal(await read(project, "Added.txt"), "local new asset");
  assert.equal(await read(project, "Added.txt.meta"), meta("d"));
  assert.equal(await read(project, "Host.txt"), "host update");
  assert.equal(await read(project, "Conflict.prefab"), "host prefab");
  assert.equal(await read(project, "Conflict.prefab.meta"), meta("b"));
  assert.equal(await read(path.join(result.output, "unmerged-local"), "Conflict.prefab"), "local prefab");
  assert.equal(await read(path.join(result.output, "unmerged-local"), "Conflict.prefab.meta"), meta("c"));
  await assert.rejects(access(path.join(project, "Assets/Removed.txt")), { code: "ENOENT" });
  await assert.rejects(access(path.join(project, "ProjectSettings/TeamForgeProject.json")), { code: "ENOENT" });
  const report = JSON.parse(await readFile(path.join(result.output, "recovery-review.json"), "utf8"));
  assert.equal(report.requiresUnityReview, true);
  assert.equal(report.currentLocalEditsIncluded, false);
  assert.ok(report.applied.some(row => row.path === "Assets/Removed.txt" && row.localDeleted));
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.equal(await read(d.old.activePath, "Conflict.prefab"), "local prefab");
  assert.equal(await read(d.active.activePath, "Host.txt"), "unsent current local edit");
  assert.deepEqual((await readdir(result.output)).sort(), ["candidate", "recovery-review.json", "unmerged-local"]);
  const again = await recoverDetachedSavedWork(d.args);
  assert.notEqual(again.output, result.output);
  assert.equal(await read(project, "Local.mat"), "local material");
});

test("wrong revision, managed destination and cancelled selection cannot overwrite managed data", async t => {
  const d = await fixture(t);
  await assert.rejects(recoverDetachedSavedWork({ ...d.args, previousRevision: 2 }), { code: "invalid_recovery_selection" });
  await assert.rejects(recoverDetachedSavedWork({ ...d.args, outputParent: d.old.activePath }), { code: "invalid_recovery_destination" });
  const controller = new AbortController();
  controller.abort();
  await assert.rejects(recoverDetachedSavedWork({ ...d.args, signal: controller.signal }), { code: "download_cancelled" });
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("damaged incoming chunk aborts recovery without exposing a ready candidate", async t => {
  const d = await fixture(t);
  const changed = d.second.manifest.files.find(file => file.path === "Assets/Host.txt");
  await writeFile(d.second.store.pathForHash(changed.chunks[0].hash), "broken chunk");
  await assert.rejects(recoverDetachedSavedWork(d.args));
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.equal(await readFile(path.join(d.old.activePath, "Assets/Local.mat"), "utf8"), "local material");
});

test("competing asset renames and folder metadata versus descendant edits are not applied as independent changes", async t => {
  const d = await fixture(t, true);
  const result = await recoverDetachedSavedWork(d.args);
  const candidate = path.join(result.output, "candidate");
  const recovery = path.join(result.output, "unmerged-local");
  assert.equal(await readFile(path.join(candidate, "Assets/HostMove.mat"), "utf8"), "original moved");
  await assert.rejects(access(path.join(candidate, "Assets/GuestMove.mat")), { code: "ENOENT" });
  assert.equal(await readFile(path.join(recovery, "Assets/GuestMove.mat.meta"), "utf8"), meta("e"));
  assert.equal(await readFile(path.join(candidate, "Assets/Folder/Child.txt"), "utf8"), "host child");
  assert.ok((await readFile(path.join(candidate, "Assets/Folder.meta"), "utf8")).includes("f".repeat(32)));
  assert.ok((await readFile(path.join(recovery, "Assets/Folder.meta"), "utf8")).includes("1".repeat(32)));
  const report = JSON.parse(await readFile(path.join(result.output, "recovery-review.json"), "utf8"));
  assert.ok(report.conflicts.some(row => row.path === "Assets/GuestMove.mat"));
  assert.ok(report.conflicts.some(row => row.path === "Assets/Folder.meta"));
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});
