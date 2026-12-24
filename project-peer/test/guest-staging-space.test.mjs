import assert from "node:assert/strict";
import { mkdir, readdir, readFile, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { describeGuestStagingSpace, inspectGuestStagingSpace } from "../src/guest-staging-space.mjs";
import { validateManifest } from "../src/manifest.mjs";
import { cleanup, publicationFixture, temporaryRoot } from "./helpers.mjs";

test("counts space available to the Guest, not privileged free blocks", () => {
  const volume = { bavail: 2n, bfree: 900n, bsize: 4096n };
  assert.deepEqual(describeGuestStagingSpace(8193, volume),
    { logicalFileBytes: 8193, availableBytes: "8192", comparison: "below_payload" });
  assert.equal(describeGuestStagingSpace(8192, volume).comparison, "at_or_above_payload");
  assert.equal(describeGuestStagingSpace(1, { ...volume, bavail: 0n }).availableBytes, "0");
  const huge = 2n ** 54n + 1n;
  assert.equal(describeGuestStagingSpace(1, { bavail: huge, bsize: 3n }).availableBytes, String(huge * 3n));
  for (const invalid of [undefined, { bavail: -1n, bsize: 4096n }, { bavail: 0n, bsize: 0n }])
    assert.deepEqual(describeGuestStagingSpace(100, invalid),
      { logicalFileBytes: 100, availableBytes: null, comparison: "unknown" });
  assert.throws(() => describeGuestStagingSpace(-1, volume), RangeError);
});

test("measures staging volume without touching active work or counting shared chunks as one output file", async t => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const content = "same content".repeat(900);
  const fixture = await publicationFixture(root, { assetFiles: { "Assets/A.txt": content, "Assets/B.txt": content } });
  const { totalBytes } = validateManifest(fixture.manifest, { expectedProjectUuid: fixture.projectUuid,
    expectedManifestHash: fixture.descriptor.manifestHash });
  const duplicateFiles = fixture.manifest.files.filter(f => f.path === "Assets/A.txt" || f.path === "Assets/B.txt");
  assert.equal(duplicateFiles.length, 2);
  assert.deepEqual(duplicateFiles[0].chunks, duplicateFiles[1].chunks);
  const otherBytes = fixture.manifest.files.filter(f => !duplicateFiles.includes(f)).reduce((sum, f) => sum + f.size, 0);
  const staging = path.join(root, "staging"), active = path.join(root, "Active");
  await mkdir(staging);
  await mkdir(active);
  const dirty = path.join(active, "unsaved.txt");
  await writeFile(dirty, "unpublished");
  const result = await inspectGuestStagingSpace(staging, totalBytes);
  assert.equal(result.logicalFileBytes, 2 * Buffer.byteLength(content) + otherBytes);
  if (["linux", "win32"].includes(process.platform)) assert.match(result.availableBytes, /^\d+$/);
  assert.deepEqual(await readdir(staging), []);
  assert.equal(await readFile(dirty, "utf8"), "unpublished");
  assert.equal((await inspectGuestStagingSpace(path.join(root, "missing"), totalBytes)).comparison, "unknown");
  assert.equal((await inspectGuestStagingSpace(dirty, totalBytes)).comparison, "unknown");
});
