import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { execFile } from "node:child_process";
import { copyFile, mkdir, mkdtemp, realpath, rm, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import test from "node:test";

const exec = promisify(execFile);

test("sequential handoff binds the canonical clone path to the owner run", async t => {
  const root = await realpath(await mkdtemp(path.join(os.tmpdir(), "teamforge-sequential-handoff-")));
  t.after(() => rm(root, {recursive:true, force:true}));
  const script = path.join(root, "server", "scripts", "ci-sequential-handoff.mjs");
  await mkdir(path.dirname(script), {recursive:true});
  await copyFile(fileURLToPath(new URL("../scripts/ci-sequential-handoff.mjs", import.meta.url)), script);
  const token = "123-1-" + "a".repeat(32);
  const other = "124-1-" + "b".repeat(32);
  const sourceSha = "c".repeat(40);
  const run = path.join(root, "test-results", "clone-editor", token);
  const project = path.join(root, "unity-project");
  await mkdir(run, {recursive:true});
  await mkdir(project);
  await writeFile(path.join(run, "owner.json"), JSON.stringify({token,sourceSha}));
  async function fixture(ownerToken) {
    const clonePath = "test-results/clone-editor/" + ownerToken + "/clones/TF-B-" + "d".repeat(32);
    await mkdir(path.join(root, clonePath), {recursive:true});
    const raw = JSON.stringify({token,sourceSha,clonePath});
    await writeFile(path.join(run, "export.json"), raw);
    await writeFile(path.join(run, "verified-export.json"), JSON.stringify({
      token,exportSha256:createHash("sha256").update(raw).digest("hex"),
    }));
  }
  const args = [script, "prepare", "A", token, project, path.join(root, "unused-handoff")];
  await fixture(token);
  await exec(process.execPath, args);
  await fixture(other);
  await assert.rejects(exec(process.execPath, args), error => error.code === 1);
});
