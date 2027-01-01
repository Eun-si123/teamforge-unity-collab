import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { mkdir, mkdtemp, readFile, readdir, rename, rm, symlink, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { moveImportCache } from "../src/unity-import-cache.mjs";

const version = "m_EditorVersion: 6000.3.28f1\n";
const imported = ["ArtifactDB", "Artifacts/00/one", "BuildProfileContext.asset", "EditorUserBuildSettings.asset", "PackageCache/some/package.json", "SourceAssetDB"];
// As Unity 6000.3 leaves it, among others.
const own = ["Bee/fullprofile.json", "ScriptAssemblies/Game.dll", "TeamForge/saved.json"];

async function write(root, files) {
  for (const file of files) {
    await mkdir(path.dirname(path.join(root, file)), { recursive: true });
    await writeFile(path.join(root, file), file.endsWith("ProjectVersion.txt") ? version : file);
  }
}

async function folders(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-imported-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const [before, now] = [path.join(root, "1-old"), path.join(root, "2-new")];
  await write(before, ["ProjectSettings/ProjectVersion.txt", "Assets/Saved.unity", ...[...imported, ...own].map(file => `Library/${file}`)]);
  await write(now, ["ProjectSettings/ProjectVersion.txt", "Assets/Saved.unity"]);
  return { before, now };
}

const filesIn = async root => (await readdir(root, { recursive: true, withFileTypes: true })).filter(entry => !entry.isDirectory())
  .map(entry => path.relative(root, path.join(entry.parentPath, entry.name)).replaceAll(path.sep, "/")).sort();

async function assertStays({ before, now }, move = undefined) {
  assert.equal(await moveImportCache(before, now, move), false);
  assert.deepEqual(await filesIn(path.join(before, "Library")), [...imported, ...own].sort());
  assert.deepEqual((await readdir(now)).sort(), ["Assets", "ProjectSettings"]);
}

test("a newer Project folder goes on with what Unity imported for the one before (#1143)", async t => {
  const { before, now } = await folders(t);
  assert.equal(await moveImportCache(before, now), true);
  assert.deepEqual(await filesIn(path.join(now, "Library")), imported);
  assert.equal(await readFile(path.join(now, "Library", "Artifacts", "00", "one"), "utf8"), "Library/Artifacts/00/one");
  assert.deepEqual(await filesIn(path.join(before, "Library")), own, "what TeamForge keeps for the older folder stays there");
  assert.deepEqual(await filesIn(path.join(before, "Assets")), ["Saved.unity"]);
  assert.deepEqual((await readdir(now)).sort(), ["Assets", "Library", "ProjectSettings"]);
  assert.equal(await moveImportCache(before, now), false, "there is nothing left to move");
});

test("Unity imports everything itself when it is another version, has the older folder open or did not finish there", async t => {
  const other = await folders(t);
  await writeFile(path.join(other.now, "ProjectSettings", "ProjectVersion.txt"), version.replace("28f1", "29f1"));
  await assertStays(other);
  if (process.platform !== "win32") {
    const open = await folders(t);
    await write(open.before, ["Temp/UnityLockfile"]);
    await assertStays(open);
  }
  const unfinished = await folders(t);
  await rm(path.join(unfinished.before, "Library", "ArtifactDB"));
  assert.equal(await moveImportCache(unfinished.before, unfinished.now), false);
  assert.equal(await moveImportCache(unfinished.now, unfinished.before), false, "it was never opened");
});

test("on Windows an open Unity is told from the lock file that a crash left", { skip: process.platform !== "win32" }, async t => {
  const project = await folders(t);
  await write(project.before, ["Temp/UnityLockfile"]);
  // Held the way Unity holds it: nobody else can open it.
  const file = path.join(project.before, "Temp", "UnityLockfile");
  const unity = spawn("powershell.exe", ["-NoProfile", "-Command",
    `$held = [IO.File]::Open('${file.replaceAll("'", "''")}', 'Open', 'ReadWrite', 'None'); 'held'; [Console]::In.ReadLine(); $held.Close()`], { stdio: ["pipe", "pipe", "inherit"] });
  t.after(() => unity.kill());
  assert.match(String((await once(unity.stdout, "data"))[0]), /held/u);
  assert.equal(await moveImportCache(project.before, project.now), false);
  assert.deepEqual(await filesIn(path.join(project.before, "Library")), [...imported, ...own].sort());
  unity.stdin.end("\n");
  await once(unity, "exit");
  assert.equal(await moveImportCache(project.before, project.now), true);
});

test("a folder that Unity opened already keeps its own, and a link is not followed", async t => {
  const opened = await folders(t);
  await write(opened.now, ["Library/ArtifactDB"]);
  assert.equal(await moveImportCache(opened.before, opened.now), false);
  assert.deepEqual(await filesIn(path.join(opened.now, "Library")), ["ArtifactDB"]);
  if (process.platform === "win32") return;
  const linked = await folders(t);
  const elsewhere = path.join(linked.before, "elsewhere");
  await mkdir(elsewhere);
  await rm(path.join(linked.before, "Library", "Artifacts"), { recursive: true });
  await symlink(elsewhere, path.join(linked.before, "Library", "Artifacts"));
  assert.equal(await moveImportCache(linked.before, linked.now), false);
  assert.deepEqual((await readdir(linked.now)).sort(), ["Assets", "ProjectSettings"]);
});

test("what was moved goes back when the rest cannot be", async t => {
  // Another program can have one of them open, up to the last step.
  for (const stuck of ["PackageCache", "Library.teamforge"])
    await assertStays(await folders(t), async (from, to) => {
      if (path.basename(from) === stuck) throw Object.assign(new Error("in use"), { code: "EBUSY" });
      await rename(from, to);
    });
});
