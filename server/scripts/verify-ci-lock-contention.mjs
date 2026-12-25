import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import {join} from "node:path";

const dir = process.argv[2];
const evidence = (name) => JSON.parse(readFileSync(join(dir, name + ".json"), "utf8"));
const target = evidence("peer-target");
const authority = evidence("peer-authoritative-transform");
const release = evidence("peer-release");
const recovery = evidence("peer-saw-unity-recovery-transform");

const hasText = (value) => typeof value === "string" && value.trim() !== "";
assert.ok([target.sceneId, target.objectId, target.unityConnectionId].every(hasText),
  "Missing observed target identity");
assert.equal(authority.operationId, "ci-contention-peer-transform-1", "Unexpected authority operation");
assert.deepEqual(authority.localPosition, {x:20, y:30, z:40}, "Unexpected authoritative position");
assert.equal(release.reason, "client_release", "Expected deliberate peer release");
assert.ok(hasText(recovery.operationId) && recovery.operationId !== authority.operationId,
  "Expected an independent Unity recovery operation");
// These are the positions deliberately applied by the CI peer and Unity fixture.
// Success is what the peer received, not just that it received some transform.
assert.deepEqual(recovery.localPosition, {x:50, y:60, z:70}, "Unexpected post-release Unity position");
const revisions = [authority.serverRevision, release.serverRevision, recovery.serverRevision];
assert.ok(revisions.every((value) => Number.isSafeInteger(value) && value > 0)
  && revisions[0] <= revisions[1] && revisions[1] < revisions[2],
  "Expected recovery to advance the observed server revision after release");
