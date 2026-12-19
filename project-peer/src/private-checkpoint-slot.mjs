import { homedir } from "node:os";
import path from "node:path";
import { lstat, mkdir } from "node:fs/promises";
import { fail } from "./errors.mjs";
import { loadLaunchSettings } from "./launch-settings.mjs";
import { UUID_PATTERN } from "./constants.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";

// No arbitrary user-supplied storage path. Linux only until the Windows
// launcher has an independently verified equivalent owner-only ACL.
export async function resolvePrivateCheckpointSlot(input, { create = false } = {}) {
  if (process.platform !== "linux") fail("checkpoint_platform_unverified", "Private checkpoint storage is currently verified only on Linux.");
  const { projectUuid } = input;
  if (typeof projectUuid !== "string" || !UUID_PATTERN.test(projectUuid) || projectUuid !== projectUuid.toLowerCase())
    fail("invalid_host_checkpoint_request", "A canonical Project UUID is required.");
  const home = await assertNoRedirectedDirectorySegments(homedir());
  const uid = process.getuid();
  function privateDirectory(info, strict) {
    return info.isDirectory() && info.uid === uid && (info.mode & (strict ? 0o077 : 0o022)) === 0;
  }
  if (!privateDirectory(await lstat(home), false)) fail("invalid_checkpoint_directory", "Unsafe private checkpoint home.");
  const prospective = path.join(home, ".local", "state", "teamforge-private-checkpoints", projectUuid);
  const launch = await loadLaunchSettings(input.launchSettingsPath, { requireSeedSource: true });
  if (launch.digest !== input.launchSettingsDigest || launch.settings.projectUuid !== projectUuid)
    fail("host_checkpoint_stale", "The pinned Host launch changed.");
  const contains = (parent, child) => {
    const relative = path.relative(parent, child);
    return relative === "" || (!path.isAbsolute(relative) && relative !== ".." && !relative.startsWith(".." + path.sep));
  };
  for (const root of [launch.sourceProjectRoot, launch.managedRoot]) {
    const actual = await assertNoRedirectedDirectorySegments(root);
    if (contains(actual, prospective) || contains(prospective, actual))
      fail("invalid_checkpoint_directory", "Checkpoint storage overlaps active Host files.");
  }
  let parent = home;
  for (const [index, component] of [".local", "state", "teamforge-private-checkpoints", projectUuid].entries()) {
    const entry = path.join(parent, component);
    if (create) {
      try { await mkdir(entry, { mode: 0o700 }); }
      catch (error) { if (error.code !== "EEXIST") throw error; }
    }
    const resolved = await assertNoRedirectedDirectorySegments(entry);
    if (!privateDirectory(await lstat(resolved), index >= 2))
      fail("invalid_checkpoint_directory", "Unsafe private checkpoint directory.");
    parent = resolved;
  }
  return parent;
}
