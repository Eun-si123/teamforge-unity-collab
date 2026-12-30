import { lstat, mkdir, open, readFile, rename, rm } from "node:fs/promises";
import path from "node:path";

// Every publication a Guest receives is a Project folder of its own, so that
// saved work in the one before stays. Unity then imported everything again,
// each time, which takes a large Project from many minutes to an hour (#1143).
// It looks up what it imported by the contents and settings of each file, so a
// new folder can go on with that of the one before and only what changed is
// imported.

// Everything else in Library/ stays: what TeamForge keeps for that folder, and
// what Unity makes again in a moment, such as compiled scripts.
const IMPORTED = Object.freeze([
  "SourceAssetDB", "ArtifactDB", "Artifacts", "PackageCache", "ShaderCache", "ShaderCache.db",
  // Which platform it was imported for.
  "EditorUserBuildSettings.asset", "BuildProfileContext.asset", "BuildProfiles",
]);
// Without all of these Unity begins again anyway.
const NEEDED = Object.freeze(IMPORTED.slice(0, 3));
const VERSION = path.join("ProjectSettings", "ProjectVersion.txt");
// Until all of it is there Unity must not take it for a Library.
const COMING = "Library.teamforge";

const entryOf = file => lstat(file).catch(error => {
  if (error.code === "ENOENT" || error.code === "ENOTDIR") return null;
  throw error;
});

async function isOpenInUnity(projectPath) {
  const lockFile = path.join(projectPath, "Temp", "UnityLockfile");
  if (!(await entryOf(lockFile))) return false;
  // Unity removes it when it is closed. After a crash it is there without
  // anyone holding it, which only Windows tells.
  if (process.platform !== "win32") return true;
  try {
    await (await open(lockFile, "r+")).close();
    return false;
  } catch {
    return true;
  }
}

/**
 * Moves what Unity imported from one Project folder to a newer one that was
 * not opened yet. True when it did. Otherwise both are as before, or the older
 * one lacks what Unity can make again.
 */
export async function moveImportCache(from, to, move = rename) {
  const [library, target, coming] = [path.join(from, "Library"), path.join(to, "Library"), path.join(to, COMING)];
  const moved = [];
  try {
    if (!(await entryOf(library))?.isDirectory() || (await entryOf(target)) || (await isOpenInUnity(from))) return false;
    // Another version of Unity has to import everything itself.
    const [before, now] = await Promise.all([from, to].map(root => readFile(path.join(root, VERSION), "utf8")));
    if (before.replaceAll("\r", "") !== now.replaceAll("\r", "")) return false;
    const there = [];
    for (const name of IMPORTED) {
      const entry = await entryOf(path.join(library, name));
      if (entry?.isFile() || entry?.isDirectory()) there.push(name);
    }
    if (!NEEDED.every(name => there.includes(name))) return false;
    await rm(coming, { recursive: true, force: true });
    await mkdir(coming);
    for (const name of there) {
      await move(path.join(library, name), path.join(coming, name));
      moved.push(name);
    }
    await move(coming, target);
    return true;
  } catch {
    // Such as one that another program has open. Unity can import it all.
    for (const name of moved) await rename(path.join(coming, name), path.join(library, name)).catch(() => {});
    await rm(coming, { recursive: true, force: true }).catch(() => {});
    return false;
  }
}
