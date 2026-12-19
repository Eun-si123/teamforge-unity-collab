import assert from "node:assert/strict";
import { appendFile, mkdir, readFile, readdir, rename, symlink, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { replacePrivateCheckpointRecord } from "../src/private-checkpoint-record.mjs";
import { temporaryRoot, cleanup } from "./helpers.mjs";

test("verified private record replaces atomically; failure and cancellation preserve previous bytes", async t => {
  const directory = await temporaryRoot();
  t.after(() => cleanup(directory));
  const file = path.join(directory, "candidate.json");
  const put = (text, verify = () => {}, signal) =>
    replacePrivateCheckpointRecord(directory, Buffer.from(text), { verify, signal, maxBytes: 64 });
  await put('{"revision":1}');
  const old = await readFile(file, "utf8");
  await assert.rejects(put("candidate", () => { throw new Error("verification failed"); }), /verification failed/);
  const controller = new AbortController();
  await assert.rejects(put("candidate", () => controller.abort(), controller.signal), { name: "AbortError" });
  await assert.rejects(put("x".repeat(65)), { code: "invalid_checkpoint_record" });
  assert.equal(await readFile(file, "utf8"), old);
  assert.deepEqual(await readdir(directory), ["candidate.json"]);
  await put('{"revision":2}', async bytes => {
    assert.equal(bytes.toString(), '{"revision":2}');
    assert.equal(await readFile(file, "utf8"), old);
    await assert.rejects(put("racing candidate"), {code: "checkpoint_busy"});
  });
  assert.equal(await readFile(file, "utf8"), '{"revision":2}');
});

test("redirected candidate directory is not used", {skip: process.platform === "win32"}, async t => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const actual = path.join(root, "actual");
  await mkdir(actual);
  const redirected = path.join(root, "redirected");
  await symlink(actual, redirected);
  await assert.rejects(replacePrivateCheckpointRecord(redirected, Buffer.from("candidate"),
    { verify() {}, maxBytes: 64 }), { code: "unsafe_filesystem_path" });
  assert.deepEqual(await readdir(actual), []);
});


test("verification cannot commit expanded bytes or a replaced staged inode", async t => {
  const directory = await temporaryRoot();
  t.after(() => cleanup(directory));
  const publish = verify => replacePrivateCheckpointRecord(directory, Buffer.from("abc"), { verify, maxBytes: 3 });
  const current = path.join(directory, "candidate.json");
  const stagingPath = async () => path.join(directory, (await readdir(directory)).find(name => name.endsWith(".tmp")));
  await publish(() => {});
  await assert.rejects(publish(async () => appendFile(await stagingPath(), "extra")), { code: "checkpoint_record_changed" });
  assert.equal(await readFile(current, "utf8"), "abc");
  await assert.rejects(publish(async () => {
    const filename = await stagingPath();
    await rename(filename, filename + ".moved");
    await writeFile(filename, "abc", {flag: "wx"});
  }), { code: "checkpoint_record_changed" });
  assert.equal(await readFile(current, "utf8"), "abc");
});
