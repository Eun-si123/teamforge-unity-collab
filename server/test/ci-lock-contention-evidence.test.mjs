import assert from "node:assert/strict";
import {spawnSync} from "node:child_process";
import {mkdtempSync, rmSync, writeFileSync} from "node:fs";
import {tmpdir} from "node:os";
import {join} from "node:path";
import {test} from "node:test";
import {fileURLToPath} from "node:url";

const verifier = fileURLToPath(new URL("../scripts/verify-ci-lock-contention.mjs", import.meta.url));

function verify(t, {release = {}, recovery = {}} = {}) {
  const dir = mkdtempSync(join(tmpdir(), "tf-contention-"));
  t.after(() => rmSync(dir, {recursive:true, force:true}));
  const files = {
    "peer-target": {sceneId:"scene", objectId:"object", unityConnectionId:"unity-a"},
    "peer-authoritative-transform": {operationId:"ci-contention-peer-transform-1",
      localPosition:{x:20, y:30, z:40}, serverRevision:2},
    "peer-release": {reason:"client_release", serverRevision:2, ...release},
    "peer-saw-unity-recovery-transform": {operationId:"unity-recovery",
      localPosition:{x:50, y:60, z:70}, serverRevision:3, ...recovery},
  };
  for (const [name, data] of Object.entries(files)) {
    writeFileSync(join(dir, name + ".json"), JSON.stringify(data));
  }
  const result = spawnSync(process.execPath, [verifier, dir], {encoding:"utf8"});
  assert.ifError(result.error);
  return result;
}

test("accepts a new authoritative Unity transform after peer release", (t) => {
  const result = verify(t);
  assert.equal(result.status, 0, result.stderr);
});

for (const [name, changes, diagnostic] of [
  ["wrong recovery pose", {recovery:{localPosition:{x:50, y:60, z:69}}}, /post-release Unity position/],
  ["stale recovery revision", {recovery:{serverRevision:2}}, /advance the observed server revision/],
  ["non-numeric recovery revision", {recovery:{serverRevision:"3"}}, /advance the observed server revision/],
  ["lock expired instead of being released", {release:{reason:"timeout"}}, /deliberate peer release/],
]) {
  test("rejects complete files with " + name, (t) => {
    const result = verify(t, changes);
    assert.equal(result.status, 1, result.stderr);
    assert.match(result.stderr, diagnostic);
  });
}
