import assert from "node:assert/strict";
import test from "node:test";
import { mkdtemp, mkdir, writeFile, rm, symlink } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { buildHostPackageInventory, hostPackageInventorySha256 } from "./release-host-package-inventory.mjs";

async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), "tf-host-package-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  async function put(relative, content) {
    const file = path.join(root, relative);
    await mkdir(path.dirname(file), { recursive: true });
    await writeFile(file, content);
  }
  await put("package.json", JSON.stringify({ name: "com.eunsung.teamforge", version: "0.5.1" }));
  await put("Runtime~/runtime-manifest.json", "{}");
  await put("Editor/Plugin.cs", "public class Plugin {}");
  return { root, put };
}

test("pre-compile inventory ignores the same development files as stage and retains runtime ws", async t => {
  const { root, put } = await fixture(t);
  await put("Library/no", "not shipped");
  await put("node_modules/no", "not shipped");
  await put("Runtime~/backend/server/node_modules/ws/index.js", "present");
  await put("Runtime~/backend/server/node_modules/other/index.js", "not shipped");
  const inventory = await buildHostPackageInventory(root, "0.5.1");
  assert.deepEqual(JSON.parse(inventory).files.map(x => x.path), [
    "Editor/Plugin.cs", "Runtime~/backend/server/node_modules/ws/index.js",
    "Runtime~/runtime-manifest.json", "package.json"
  ]);
  assert.equal(hostPackageInventorySha256(inventory), hostPackageInventorySha256(await buildHostPackageInventory(root, "0.5.1")));
  assert.notDeepEqual(inventory, await buildHostPackageInventory(root, "0.5.1", { staged: true }));
});

test("inventory distinguishes changed bytes, added files and package identity", async t => {
  const { root, put } = await fixture(t);
  const original = await buildHostPackageInventory(root, "0.5.1");
  await put("Editor/Plugin.cs", "public class RogueX {}");
  assert.notEqual(hostPackageInventorySha256(original), hostPackageInventorySha256(await buildHostPackageInventory(root, "0.5.1")));
  await put("Editor/Extra.cs", "extra");
  assert.equal(JSON.parse(await buildHostPackageInventory(root, "0.5.1")).files.length, 4);
  await assert.rejects(buildHostPackageInventory(root, "0.5.2"), /Wrong Host package version/);
});

test("inventory refuses links and Windows-unsafe paths rather than silently omitting them", async t => {
  const { root, put } = await fixture(t);
  if (process.platform !== "win32") {
    await put("Editor/CON.txt", "unsafe");
    await assert.rejects(buildHostPackageInventory(root, "0.5.1"), /Unsafe package path/);
    await rm(path.join(root,"Editor/CON.txt"));
    await put("Editor/plugin.cs", "collision");
    await assert.rejects(buildHostPackageInventory(root, "0.5.1"), /collision/);
    await rm(path.join(root,"Editor/plugin.cs"));
    await symlink(path.join(root,"Editor/Plugin.cs"),path.join(root,"Editor/link.cs"));
    await assert.rejects(buildHostPackageInventory(root, "0.5.1"), /Unsafe package link/);
  } else {
    await assert.rejects(buildHostPackageInventory(path.join(root,"missing"),"0.5.1"));
  }
});
