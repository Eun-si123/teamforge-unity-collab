import assert from "node:assert/strict";
import fs from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { tmpdir } from "node:os";
import path from "node:path";
import { test } from "node:test";
import { buildManifest } from "../src/manifest.mjs";
import { reviewGuestSavedWork } from "../src/guest-saved-work-review.mjs";

for (const [phase, gateIndex] of [["discovery", 1], ["hash preparation", 2], ["final rescan", 4]]) {
  test(`Guest saved-work review stops before the next file in ${phase}`, async (t) => {
    const activePath = await fs.mkdtemp(path.join(tmpdir(), "teamforge-review-cancel-"));
    t.after(() => fs.rm(activePath, { recursive: true, force: true }));
    for (const dir of ["Assets", "Packages", "ProjectSettings"]) {
      await fs.mkdir(path.join(activePath, dir));
    }
    const first = path.join(activePath, "Assets", "A.txt");
    const next = path.join(activePath, "Assets", "B.txt");
    await fs.writeFile(first, "");
    await fs.writeFile(next, "");
    await fs.writeFile(path.join(activePath, "Packages", "manifest.json"), "{}");
    await fs.writeFile(path.join(activePath, "Packages", "packages-lock.json"), "{}");

    const projectUuid = "aa18bcb2-7026-42e4-83c0-41d9b14a2b9d";
    const baselineRevision = 1;
    const { manifest } = await buildManifest({
      projectRoot: activePath, projectUuid, baselineRevision, store: { put() {} },
    });
    const current = { activePath, projectUuid, baselineRevision, manifest };
    assert.deepEqual(await reviewGuestSavedWork(current, manifest), {
      state: "compared", localOnly: 0, sameAsHost: 0, differentOnBoth: 0,
    });

    const controller = new AbortController();
    const original = fs.lstat;
    let visits = 0;
    let abortSeen = false;
    let nextVisitedAfterAbort = false;
    fs.lstat = async (file, ...args) => {
      if (file === next && abortSeen) nextVisitedAfterAbort = true;
      const result = await original(file, ...args);
      if (file === first && ++visits === gateIndex) {
        abortSeen = true;
        controller.abort();
      }
      return result;
    };
    syncBuiltinESMExports();
    try {
      await assert.rejects(reviewGuestSavedWork(current, manifest, controller.signal), {
        code: "download_cancelled",
      });
      assert.equal(abortSeen, true);
      assert.equal(nextVisitedAfterAbort, false);
    } finally {
      fs.lstat = original;
      syncBuiltinESMExports();
    }
  });
}
