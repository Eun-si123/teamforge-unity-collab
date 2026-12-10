import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdir, readFile, readdir, stat, writeFile } from "node:fs/promises";
import path from "node:path";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { cleanup, temporaryRoot } from "./helpers.mjs";

const exec = promisify(execFile);
const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
// Valid Seed arguments exercise identity initialization. The disposable root
// has no initialized project, so Seed stops before opening a listener.
const noProject = /^project_not_initialized: Managed Project 'identity-fixture' is not initialized\./;
const run = async (root) => {
  try {
    await exec(process.execPath, [cli, "seed", "--managed-root", root, "--project-id", "identity-fixture",
      "--session", "identity-fixture"],
      { timeout: 15000, windowsHide: true, encoding: "utf8" });
    assert.fail("Fixture seed for an uninitialized project unexpectedly succeeded");
  } catch (error) {
    assert.equal(error.code, 1, String(error.stderr ?? error.message));
    assert.equal(error.killed, false);
    return error.stderr;
  }
};

test("concurrent CLI startup establishes one complete identity without rotating it", { timeout: 60000 }, async t => {
  const root = await temporaryRoot("teamforge-peer-client-");
  t.after(() => cleanup(root));
  const managed = path.join(root, "fresh");
  const results = await Promise.all(Array.from({ length: 8 }, () => run(managed)));
  for (const stderr of results) assert.match(stderr, noProject);
  const filename = path.join(managed, "peer-client.json");
  const initial = await readFile(filename, "utf8");
  const identity = JSON.parse(initial);
  assert.match(identity.userId, /^[a-f0-9]{32}$/);
  assert.ok(identity.userName.length);
  assert.equal(identity.schemaVersion, 1);
  assert.deepEqual(await readdir(managed), ["peer-client.json"]);
  if (process.platform !== "win32") assert.equal((await stat(filename)).mode & 0o777, 0o600);
  assert.match(await run(managed), noProject);
  assert.equal(await readFile(filename, "utf8"), initial);
});

test("malformed or incomplete identity is preserved with a stable error", { timeout: 60000 }, async t => {
  const root = await temporaryRoot("teamforge-peer-client-invalid-");
  t.after(() => cleanup(root));
  for (const [i, contents] of ["{}", "{", "null", '{"userId":"a","userName":""}'].entries()) {
    const managed = path.join(root, String(i)); await mkdir(managed);
    const filename = path.join(managed, "peer-client.json");
    await writeFile(filename, contents);
    assert.match(await run(managed), /^invalid_peer_identity:/);
    assert.equal(await readFile(filename, "utf8"), contents);
    assert.deepEqual(await readdir(managed), ["peer-client.json"]);
  }
});

test("parallel processes return the same identity and ignore abandoned unpublished files", { timeout: 60000 }, async t => {
  const root = await temporaryRoot("teamforge-peer-client-atomic-");
  t.after(() => cleanup(root));
  const abandoned = path.join(root, ".peer-client-abandoned.tmp");
  await writeFile(abandoned, "{");
  const moduleUrl = new URL("../src/peer-client-identity.mjs", import.meta.url).href;
  const script = `import {peerIdentity} from ${JSON.stringify(moduleUrl)}; console.log(JSON.stringify(await peerIdentity(process.argv[1])));`;
  const results = await Promise.all(Array.from({length: 12}, () =>
    exec(process.execPath, ["--input-type=module", "-e", script, root],
      {timeout: 15000, windowsHide: true, encoding: "utf8"})));
  const persisted = JSON.parse(await readFile(path.join(root, "peer-client.json"), "utf8"));
  for (const result of results) assert.deepEqual(JSON.parse(result.stdout), persisted);
  assert.equal(await readFile(abandoned, "utf8"), "{");
  assert.deepEqual((await readdir(root)).sort(), [".peer-client-abandoned.tmp", "peer-client.json"]);
});

test("failed atomic publication cleans its temporary file and never falls back to overwrite", { timeout: 30000 }, async t => {
  const root = await temporaryRoot("teamforge-peer-client-link-failure-");
  t.after(() => cleanup(root));
  const moduleUrl = new URL("../src/peer-client-identity.mjs", import.meta.url).href;
  const script = `
    import fs from "node:fs/promises";
    import {syncBuiltinESMExports} from "node:module";
    fs.link = async () => { throw Object.assign(new Error("fixture link denied"), {code:"EPERM"}); };
    syncBuiltinESMExports();
    const {peerIdentity} = await import(${JSON.stringify(moduleUrl)});
    try { await peerIdentity(process.argv[1]); process.exitCode = 2; }
    catch (error) { if (error.code !== "EPERM") throw error; }
  `;
  await exec(process.execPath, ["--input-type=module", "-e", script, root],
    {timeout:15000, windowsHide:true, encoding:"utf8"});
  assert.deepEqual(await readdir(root), []);
  assert.match(await run(root), noProject);
  assert.equal((await readdir(root)).length, 1);
});

test("process interrupted before publishing cannot leave a partial final identity", { timeout: 30000 }, async t => {
  const root = await temporaryRoot("teamforge-peer-client-interrupted-");
  t.after(() => cleanup(root));
  const moduleUrl = new URL("../src/peer-client-identity.mjs", import.meta.url).href;
  const script = `
    import fs from "node:fs/promises";
    import {syncBuiltinESMExports} from "node:module";
    fs.link = async () => { process.exit(97); };
    syncBuiltinESMExports();
    const {peerIdentity} = await import(${JSON.stringify(moduleUrl)});
    await peerIdentity(process.argv[1]);
  `;
  await assert.rejects(exec(process.execPath, ["--input-type=module", "-e", script, root],
    {timeout:15000, windowsHide:true, encoding:"utf8"}), {code:97});
  const before = await readdir(root);
  assert.equal(before.length, 1);
  assert.match(before[0], /^\.peer-client-.*\.tmp$/);
  const abandoned = await readFile(path.join(root, before[0]), "utf8");
  assert.match(await run(root), noProject);
  assert.equal(await readFile(path.join(root, before[0]), "utf8"), abandoned);
  assert.ok(JSON.parse(await readFile(path.join(root,"peer-client.json"), "utf8")).userId);
});
