import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdir, rename, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { guestUpdatePreview, reviewGuestSavedWork } from "../src/guest-saved-work-review.mjs";
import { buildManifest } from "../src/manifest.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

test("Guest review keeps complete signed move pairs beside Scene and Prefab samples, even with private edits outside the preview", async t => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const projectUuid = randomUUID();
  const activePath = path.join(root, "A");
  const next = path.join(root, "B");
  const before = {}, after = {};
  for (let i = 0; i < 20; i++) {
    const from = "Assets/Old/" + i + ".mat", to = "Assets/New/" + i + ".mat";
    before[from] = after[to] = "same asset bytes";
    before[from + ".meta"] = after[to + ".meta"] = "fileFormatVersion: 2\nguid: " + String(i + 1).padStart(32, "0") + "\n";
  }
  for (const ext of ["unity", "prefab"]) {
    before["Assets/ZOld." + ext] = "old";
    after["Assets/ZNew." + ext] = "new";
    before["Assets/ZChanged." + ext] = "v1";
    after["Assets/ZChanged." + ext] = "v2";
  }
  // Changed importer, edited content, and a duplicate sidecar are ambiguous.
  after["Assets/New/5.mat.meta"] += "userData: modified\n";
  after["Assets/New/6.mat"] += "modified";
  after["Assets/Duplicate.meta"] = after["Assets/New/7.mat.meta"];
  await createUnityProject(activePath, { assetFiles: before });
  await createUnityProject(next, { assetFiles: after });
  async function scan(projectRoot, baselineRevision) {
    return (await buildManifest({ projectRoot, projectUuid, baselineRevision, store: { put() {} } })).manifest;
  }
  const manifest = await scan(activePath, 1);
  const incoming = await scan(next, 2);
  const diff = new ProjectPeerEngine({ managedRoot: path.join(root, "store") }).summarizePublicationChanges(incoming, manifest);
  const review = async () => guestUpdatePreview(diff, await reviewGuestSavedWork(
    { activePath, projectUuid, baselineRevision: 1, manifest }, incoming));
  const initial = await review();
  assert.equal(initial.assetMoves.count, 17);
  assert.equal(initial.assetMoves.pairs.length, 3);
  assert.equal(initial.assetMoves.localDifferences, 0);
  assert.equal(initial.changes.length, 12);
  for (const ext of ["unity", "prefab"]) {
    for (const sample of ["ZChanged", "ZOld", "ZNew"])
      assert(initial.changes.some(row => row.path === "Assets/" + sample + "." + ext));
  }
  for (const { from, to } of initial.assetMoves.pairs) {
    assert.equal(initial.changes[from].kind, "removed");
    assert.deepEqual(initial.changes[to], { kind: "added", path: initial.changes[from].path.replace("/Old/", "/New/") });
  }

  // Two file differences on one move count once. Matching the Host move on
  // a second asset is not another independent edit. Keep examples identical.
  for (const suffix of ["", ".meta"])
    await writeFile(path.join(activePath, "Assets/Old/9.mat" + suffix), "private edit");
  await mkdir(path.join(activePath, "Assets/New"));
  for (const suffix of ["", ".meta"])
    await rename(path.join(activePath, "Assets/Old/8.mat" + suffix), path.join(activePath, "Assets/New/8.mat" + suffix));
  await writeFile(path.join(activePath, "Assets/PrivateName.txt"), "private content");
  const edited = await review();
  assert.deepEqual(edited.changes, initial.changes);
  assert.deepEqual(edited.assetMoves, { ...initial.assetMoves, localDifferences: 1 });
  assert.deepEqual(edited.savedWork, { state: "compared", localOnly: 1, differentOnBoth: 2, sameAsHost: 4 });
  assert(!JSON.stringify(edited).includes("PrivateName"));
});
