import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { createReadStream } from "node:fs";
import { lstat, readdir, readFile } from "node:fs/promises";
import path from "node:path";
import { includeReleaseSourceEntry } from "./release-stage-source-contract.mjs";

export const hostPackageRelative = "unity-package/com.eunsung.teamforge";
export const hostPackageInventoryName = "host-package-inventory.json";

async function hashFile(file) {
  const hash = createHash("sha256");
  for await (const chunk of createReadStream(file)) hash.update(chunk);
  return hash.digest("hex");
}

// Generate before Launcher compilation, based on the exact existing release
// source selection. The complete inventory is later re-derived from staged bytes.
export async function buildHostPackageInventory(packageRoot, productVersion, { staged = false } = {}) {
  assert(path.isAbsolute(packageRoot), "An absolute package root is required.");
  assert((await lstat(packageRoot)).isDirectory(), "Package root must be a real directory.");
  const files = [], seen = new Set();
  async function collect(directory, prefix = "") {
    for (const item of await readdir(directory, { withFileTypes: true })) {
      const relative = prefix + item.name;
      if (!staged && !includeReleaseSourceEntry(hostPackageRelative + "/" + relative, item.isDirectory(), true)) continue;
      assert(!item.isSymbolicLink(), "Unsafe package link: " + relative);
      assert(!/[\\:<>|?*"\x00-\x1f]/u.test(item.name) && !/[. ]$/u.test(item.name) &&
        !/^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)/iu.test(item.name), "Unsafe package path: " + relative);
      const key = relative.toLowerCase();
      assert(!seen.has(key), "Case-insensitive package path collision: " + relative);
      seen.add(key);
      const full = path.join(directory, item.name);
      if (item.isDirectory()) await collect(full, relative + "/");
      else {
        assert(item.isFile(), "Unsupported package entry: " + relative);
        const stat = await lstat(full);
        assert(stat.isFile() && !stat.isSymbolicLink() && Number.isSafeInteger(stat.size), "Unsafe package file: " + relative);
        files.push({ path: relative, size: stat.size, sha256: await hashFile(full) });
      }
    }
  }
  await collect(packageRoot);
  files.sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
  const packageJson = JSON.parse(await readFile(path.join(packageRoot, "package.json"), "utf8"));
  assert.equal(packageJson.name, "com.eunsung.teamforge", "Wrong Host package identity.");
  assert.equal(packageJson.version, productVersion, "Wrong Host package version.");
  assert(files.some(item => item.path === "Runtime~/runtime-manifest.json"), "Missing packaged Runtime.");
  return Buffer.from(JSON.stringify({ schemaVersion: 1, name: packageJson.name, version: productVersion, files }) + "\n", "utf8");
}

export function hostPackageInventorySha256(bytes) {
  return createHash("sha256").update(bytes).digest("hex");
}
