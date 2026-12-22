import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { lstat, readFile, readdir, realpath } from "node:fs/promises";
import path from "node:path";

// This is a generated, self-contained platform payload, never a developer
// PATH fallback or a change to the private-checkpoint authorization gate.
export const PRIVATE_STORAGE_DIRECTORY = "platforms/win-x64/private-storage";
export const PRIVATE_STORAGE_EXECUTABLE = PRIVATE_STORAGE_DIRECTORY + "/TeamForge.PrivateStorage.exe";
export const PRIVATE_STORAGE_PROTOCOL = 1;
const MAX_FILES = 512;
export const MAX_PRIVATE_STORAGE_FILE_BYTES = 64 * 1024 * 1024;
const MAX_BYTES = 160 * 1024 * 1024;
const mandatory = ["TeamForge.PrivateStorage.exe", "TeamForge.PrivateStorage.dll",
  "TeamForge.PrivateStorage.deps.json", "TeamForge.PrivateStorage.runtimeconfig.json",
  "TeamForge.Launcher.Core.dll", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll",
  "System.Private.CoreLib.dll"];
const sha256 = bytes => createHash("sha256").update(bytes).digest("hex");

function safeName(name) {
  return /^[A-Za-z0-9][A-Za-z0-9_.-]*$/u.test(name) && !/[. ]$/u.test(name) &&
    !/^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)/iu.test(name);
}
const safeFile = name => /\.(?:dll|json|txt|config)$/iu.test(name) ||
  ["TeamForge.PrivateStorage.exe", "createdump.exe"].includes(name);

// The actual published directory is inspected and hashed before being
// assigned manifest identity. Never follow a link/junction or accept an
// unexpected debug artifact. Bound the separate helper inventory.
export async function inspectPrivateStoragePayload(runtimeRoot, runtimeVersion) {
  assert.match(runtimeVersion, /^\d+\.\d+\.\d+$/u);
  const root = path.resolve(runtimeRoot);
  const dir = path.join(root, ...PRIVATE_STORAGE_DIRECTORY.split("/"));
  let ancestor = root;
  for (const name of ["", ...PRIVATE_STORAGE_DIRECTORY.split("/")]) {
    if (name) ancestor = path.join(ancestor, name);
    const info = await lstat(ancestor);
    assert(info.isDirectory() && !info.isSymbolicLink(), "Private storage directory is missing or redirected.");
    const resolved = await realpath(ancestor);
    assert.equal(process.platform === "win32" ? resolved.toLowerCase() : resolved,
      process.platform === "win32" ? ancestor.toLowerCase() : ancestor,
      "Private storage directory is not canonical.");
  }
  const files = new Map(), identities = new Set(), jsonRecords = new Map();
  let total = 0, entries = 0;
  async function walk(current, prefix = "", depth = 0) {
    assert(depth <= 4, "Private storage directory tree too deep.");
    for (const entry of await readdir(current, { withFileTypes: true })) {
      assert(++entries <= MAX_FILES, "Private storage has too many entries.");
      assert(safeName(entry.name), "Private storage contains an unsafe name.");
      const relative = prefix + entry.name;
      const folded = relative.toLowerCase();
      assert(!identities.has(folded), "Private storage has a case-insensitive collision.");
      identities.add(folded);
      const file = path.join(current, entry.name);
      const info = await lstat(file);
      assert(!info.isSymbolicLink(), "Private storage contains a redirected entry.");
      if (info.isDirectory()) {
        const resolved = await realpath(file);
        assert.equal(process.platform === "win32" ? resolved.toLowerCase() : resolved,
          process.platform === "win32" ? file.toLowerCase() : file,
          "Private storage contains a noncanonical directory.");
        await walk(file, relative + "/", depth + 1);
        continue;
      }
      assert(info.isFile() && safeFile(entry.name), "Unexpected private storage publish file.");
      assert(info.size > 0 && info.size <= MAX_PRIVATE_STORAGE_FILE_BYTES, "Private storage file size exceeds bounds.");
      total += info.size;
      assert(total <= MAX_BYTES, "Private storage payload exceeds bounds.");
      const bytes = await readFile(file);
      const after = await lstat(file);
      assert(after.isFile() && !after.isSymbolicLink() && after.size === bytes.length &&
        info.size === after.size && info.ino === after.ino && info.dev === after.dev &&
        info.mtimeMs === after.mtimeMs && info.ctimeMs === after.ctimeMs, "Private storage publish file changed.");
      if (/\.(?:exe|dll)$/iu.test(entry.name)) assert(bytes.subarray(0,2).equals(Buffer.from("MZ")),
        "Private storage native/managed Windows file is not a PE image.");
      if (relative === "TeamForge.PrivateStorage.runtimeconfig.json" || relative === "TeamForge.PrivateStorage.deps.json") jsonRecords.set(relative, bytes);
      files.set(relative, {path: PRIVATE_STORAGE_DIRECTORY + "/" + relative, size: bytes.length, sha256: sha256(bytes)});
    }
  }
  await walk(dir);
  for (const required of mandatory) assert(files.has(required), "Incomplete self-contained private storage payload: " + required);
  const config = JSON.parse(jsonRecords.get("TeamForge.PrivateStorage.runtimeconfig.json").toString("utf8"));
  assert.equal(config.runtimeOptions?.tfm, "net10.0");
  assert.equal(config.runtimeOptions?.framework, undefined);
  assert.equal(config.runtimeOptions?.frameworks, undefined);
  assert.deepEqual(config.runtimeOptions?.includedFrameworks, [{name:"Microsoft.NETCore.App",version:runtimeVersion}],
    "Private storage requires exactly the pinned self-contained .NET runtime.");
  const deps = JSON.parse(jsonRecords.get("TeamForge.PrivateStorage.deps.json").toString("utf8"));
  assert.equal(deps.runtimeTarget?.name, ".NETCoreApp,Version=v10.0/win-x64", "Private storage RID differs.");
  return {
    platform: {executable: PRIVATE_STORAGE_EXECUTABLE, sha256: files.get("TeamForge.PrivateStorage.exe").sha256,
      protocolVersion: PRIVATE_STORAGE_PROTOCOL, dotnetRuntimeVersion: runtimeVersion},
    files: [...files.values()].sort((a,b)=>a.path.localeCompare(b.path)),
    bytes: total,
  };
}

export async function verifyPrivateStoragePayload(runtimeRoot, manifest, runtimeVersion) {
  const actual = await inspectPrivateStoragePayload(runtimeRoot, runtimeVersion);
  const platforms = manifest.platforms?.filter(item=>item.id==="win-x64");
  assert.equal(platforms?.length,1,"Manifest Windows platform identity differs.");
  const platform=platforms[0];
  assert(platform.os==="win32" && platform.architecture==="x64","Manifest Windows platform identity differs.");
  assert.deepEqual(platform.privateStorage, actual.platform, "Manifest private storage identity differs.");
  const records = manifest.files.filter(item=>item.path.startsWith(PRIVATE_STORAGE_DIRECTORY + "/"))
    .sort((a,b)=>a.path.localeCompare(b.path));
  assert.deepEqual(records, actual.files, "Private storage manifest inventory differs.");
  return actual;
}
