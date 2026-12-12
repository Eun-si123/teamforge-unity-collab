// CI fixture only. No Editor admission, external caller-supplied pin, network
// or access to an existing project store. Test keys live in memory only.
import assert from "node:assert/strict";
import { lstat, readFile } from "node:fs/promises";
import { cleanup, publicationFixture, temporaryRoot } from "../test/helpers.mjs";
import { inspectWp6PublishedPrefabSlots } from "../src/wp6-signed-scene-source.mjs";

const [folder, sceneGuid] = process.argv.slice(2);
assert.match(folder, /^Assets\/__TeamForgeRepeatedPrefab_[0-9a-f]{32}$/u);
assert.match(sceneGuid, /^[0-9a-f]{32}$/u);
const scenePath = folder + "/Repeated.unity", prefab = folder + "/Decoration.prefab";
for (const dir of ["Assets", folder]) assert.ok((await lstat(dir)).isDirectory());
const assetFiles = Object.create(null);
for (const file of [scenePath, scenePath + ".meta", prefab, prefab + ".meta"]) {
  const stat = await lstat(file);
  assert.ok(stat.isFile() && stat.size > 0 && stat.size <= 1024 * 1024);
  assetFiles[file] = await readFile(file);
}
const temp = await temporaryRoot("teamforge-repeated-prefab-");
try {
  const publication = await publicationFixture(temp, { assetFiles });
  const { projectId, projectUuid, baselineRevision, owner, manifest, descriptor } = publication;
  const expectedBaseline = {
    projectId, projectUuid, baselineRevision, ownerKeyId: owner.keyId,
    manifestHash: manifest.manifestHash, descriptorHash: descriptor.descriptorHash,
  };
  const evidence = await inspectWp6PublishedPrefabSlots({ publication, expectedBaseline, scenePath, sceneGuid });
  assert.equal(evidence.slots.length, 2);
  assert.equal(evidence.ordinarySlots.length, 1);
  assert.ok(evidence.slots.every(x => x.path === prefab));
  const first = evidence.slots[0];
  const rows = [...evidence.slots, ...evidence.ordinarySlots].sort((a, b) => a.slot - b.slot);
  assert.deepEqual(rows.map(x => x.slot), [0, 1, 2]);
  assert.equal(rows[1], evidence.ordinarySlots[0]);
  // Decimal strings, never floating point IDs. The other endpoint obtains
  // IDs from the live Editor, not from its own reading of the YAML.
  const header = [evidence.sceneFileHash, evidence.sceneMetaHash, first.fileHash, first.metaHash];
  const format = x => [x.slot, x.parent, x.parentOwner, x.instance, x.guid,
    x.sourceTransform, x.sourceOwner, x.ordinaryTransform, x.ordinaryOwner].join("|");
  console.log([header.join("|"), ...rows.map(format)].join("\n"));
} finally {
  await cleanup(temp);
}
