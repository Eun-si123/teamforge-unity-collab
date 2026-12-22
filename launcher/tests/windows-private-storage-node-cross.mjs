import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFile } from "node:fs/promises";
import { randomUUID } from "node:crypto";
import path from "node:path";
import { WindowsPrivateStorageClient } from "./windows-private-storage-client.mjs";

const [executable, root] = process.argv.slice(2);
if (process.platform !== "win32" || !path.isAbsolute(executable || "") || !path.isAbsolute(root || ""))
  throw new Error("This Windows product-helper test requires the explicit disposable fixture and executable.");
const contract = JSON.parse(await readFile(new URL("./release-contract.json", import.meta.url), "utf8"));
assert.equal(process.versions.node, contract.node.version);
const child = spawn(executable, [], { stdio: ["pipe", "pipe", "ignore"], windowsHide: true, shell: false });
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
  console.log("PASS actual Windows Node to native private storage helper, exact stage/seal/recover");
} finally { await client.close(); }
