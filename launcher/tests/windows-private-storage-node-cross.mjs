import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFile, stat } from "node:fs/promises";
import { randomUUID } from "node:crypto";
import path from "node:path";
import { WindowsPrivateStorageClient } from "./windows-private-storage-client.mjs";

const [executable, root, mode] = process.argv.slice(2);
if (process.platform !== "win32" || !path.isAbsolute(executable || "") || !path.isAbsolute(root || ""))
  throw new Error("This Windows product-helper test requires the explicit disposable fixture and executable.");
const contract = JSON.parse(await readFile(new URL("./release-contract.json", import.meta.url), "utf8"));
assert.equal(process.versions.node, contract.node.version);
const env = { ...process.env };
if (mode === "--published") {
  const directory = path.dirname(executable);
  const config = JSON.parse(await readFile(path.join(directory, "TeamForge.PrivateStorage.runtimeconfig.json"), "utf8"));
  assert.equal(config.runtimeOptions.framework, undefined);
  assert.equal(config.runtimeOptions.frameworks, undefined);
  assert.ok(config.runtimeOptions.includedFrameworks.some((entry) => entry.name === "Microsoft.NETCore.App"));
  for (const filename of ["hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "System.Private.CoreLib.dll"])
    assert.ok((await stat(path.join(directory, filename))).size > 0);
  // The published helper must not resolve any installed .NET runtime.
  for (const name of Object.keys(env)) if (/^(PATH|DOTNET_ROOT.*)$/iu.test(name)) delete env[name];
  env.DOTNET_ROOT = env.DOTNET_ROOT_X64 = path.join(root, "nonexistent-dotnet");
  env.PATH = path.join(root, "nonexistent-path");
} else assert.equal(mode, undefined);
const child = spawn(executable, [], { stdio: ["pipe", "pipe", "ignore"], windowsHide: true, shell: false, env });
const client = new WindowsPrivateStorageClient(child);
try {
  const stage = "node-slot\\.candidate-" + randomUUID() + ".tmp";
  const bytes = Buffer.from("Windows native helper Node bridge signed candidate");
  assert.equal(await client.bind(root), "bound");
  assert.equal(await client.createDirectory("node-slot"), "created");
  assert.equal(await client.writeStage(stage, bytes), "staged");
  assert.deepEqual(await client.read(stage, 1024), bytes);
  assert.equal(await client.seal(stage, bytes), "sealed");
  assert.equal(await client.seal(stage, bytes, { recover: true }), "alreadySealed");
  assert.deepEqual(await client.read("node-slot\\candidate.json", 1024), bytes);
  await assert.rejects(client.createDirectory("..\\escape"), { code: "private_storage_invalid_path" });
  await assert.rejects(client.createDirectory("node-slot"), { code: "private_storage_refused" });
  console.log("PASS actual Windows Node to native private storage helper, exact stage/seal/recover"+(mode === "--published" ? " (self-contained runtime)" : ""));
} finally { await client.close(); }
