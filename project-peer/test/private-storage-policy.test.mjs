import assert from "node:assert/strict";
import { chmod, link, lstat, mkdir, symlink, unlink, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { cleanup, temporaryRoot } from "./helpers.mjs";
import { isOwnerStorageDirectory, isOwnerStorageFile, openPrivateStorageRead,
  requireLinuxPrivateStorage, syncPrivateStorageDirectory } from "../src/private-storage-policy.mjs";

test("private storage fails closed outside its verified platform", { skip: process.platform === "linux" }, async t => {
  const root = await temporaryRoot("teamforge-private-platform-");
  t.after(() => cleanup(root));
  assert.throws(() => requireLinuxPrivateStorage(), { code: "checkpoint_platform_unverified" });
  assert.equal(isOwnerStorageDirectory(await lstat(root)), false);
  await assert.rejects(syncPrivateStorageDirectory(root), { code: "checkpoint_platform_unverified" });
});

test("Linux private storage checks real owner modes, link counts and opened handles", { skip: process.platform !== "linux" }, async t => {
  const root = await temporaryRoot("teamforge-private-platform-");
  t.after(() => cleanup(root));
  const directory = path.join(root, "private");
  await mkdir(directory, { mode: 0o700 });
  const file = path.join(directory, "record");
  await writeFile(file, "reviewed B", { mode: 0o600 });
  const alias = path.join(directory, "alias");
  const redirect = path.join(directory, "redirect");
  for (const bigint of [false, true]) {
    assert.equal(isOwnerStorageDirectory(await lstat(directory, { bigint })), true);
    assert.equal(isOwnerStorageFile(await lstat(file, { bigint })), true);
    assert.equal(isOwnerStorageFile(await lstat(directory, { bigint })), false);
  }
  await chmod(directory, 0o750);
  assert.equal(isOwnerStorageDirectory(await lstat(directory)), false);
  assert.equal(isOwnerStorageDirectory(await lstat(directory), { forbiddenMode: 0o022 }), true);
  await chmod(directory, 0o770);
  assert.equal(isOwnerStorageDirectory(await lstat(directory), { forbiddenMode: 0o022 }), false);
  await chmod(directory, 0o700);
  await chmod(file, 0o640);
  assert.equal(isOwnerStorageFile(await lstat(file)), false);
  await chmod(file, 0o600);
  await link(file, alias);
  assert.equal(isOwnerStorageFile(await lstat(file, { bigint: true })), false);
  const handle = await openPrivateStorageRead(file);
  try {
    assert.equal(isOwnerStorageFile(await handle.stat({ bigint: true })), false);
    await unlink(alias);
    assert.equal(isOwnerStorageFile(await handle.stat()), true);
  } finally { await handle.close(); }
  await symlink(file, redirect);
  assert.equal(isOwnerStorageFile(await lstat(redirect)), false);
  await assert.rejects(openPrivateStorageRead(redirect), { code: "ELOOP" });
  await syncPrivateStorageDirectory(directory);
});
