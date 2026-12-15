import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { cleanup, publicationFixture, temporaryRoot } from "./helpers.mjs";
import { inspectWp6PublishedPrefabSlots as inspect } from "../src/wp6-signed-scene-source.mjs";

import { sceneGuid, guid, scenePath, source, meta, preamble, ordinary, instance, a, b, stage, prefab, assets }
  from "./wp6-prefab-fixture.mjs";
async function run(t, changes = {}) {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const publication = await publicationFixture(root, { assetFiles: { ...assets, ...changes } });
  const expectedBaseline = Object.fromEntries(["projectId", "projectUuid", "baselineRevision", "manifestHash",
    "descriptorHash", "ownerKeyId"].map(k => [k, publication.descriptor[k]]));
  return { publication, expectedBaseline, scenePath, sceneGuid };
}

test("WP6 resolves repeated signed Prefab sources against absolute slots, not file order or workspace", async t => {
  const input = await run(t);
  await writeFile(path.join(input.publication.projectRoot, source), "not the signed Prefab");
  const { manifestHash } = input.expectedBaseline;
  const pending = inspect(input);
  input.expectedBaseline.manifestHash = "0".repeat(64);
  input.publication.manifest.files.length = 0;
  const result = await pending;
  assert.equal(result.status, "signed_saved_prefab_slots_only");
  assert.equal(result.manifestHash, manifestHash);
  assert.deepEqual(result.slots.map(s => [s.instance, s.slot, s.parentOwner, s.sourceOwner, s.path]),
    [[a, 2, "1", "5", source], [b, 0, "1", "5", source]]);
  assert.equal(result.slots[0].fileHash, createHash("sha256").update(prefab).digest("hex"));
  assert.ok(Object.isFrozen(result) && Object.isFrozen(result.slots) && result.slots.every(Object.isFrozen));
  assert.deepEqual(result.ordinarySlots, [
    { parent: "2", parentOwner: "1", slot: 1, ordinaryTransform: "4", ordinaryOwner: "3" },
  ]);
  assert.ok(Object.isFrozen(result.ordinarySlots) && Object.isFrozen(result.ordinarySlots[0]));

  const renamedIds = stage.replace(ordinary(3, 4, 2), ordinary(53, 54, 2))
    .replace("  - {fileID: 4}\n", "  - {fileID: 54}\n");
  const swapped = await inspect(await run(t, { [scenePath]: renamedIds }));
  assert.deepEqual(swapped.slots, result.slots, "Prefab tuples alone cannot distinguish replaced ordinary siblings");
  assert.deepEqual(swapped.ordinarySlots, [
    { parent: "2", parentOwner: "1", slot: 1, ordinaryTransform: "54", ordinaryOwner: "53" },
  ]);
});

test("WP6 signed slots refuse mismatched source, weak pin, ambiguous and unsupported metadata", async t => {
  const bad = await run(t);
  bad.expectedBaseline.descriptorHash = "f".repeat(64);
  await assert.rejects(inspect(bad), { code: "wp6_scene_baseline_mismatch" });
  const duplicate = await run(t, { "Assets/Other.mat.meta": meta(guid) });
  await assert.rejects(inspect(duplicate), { code: "wp6_prefab_guid_ambiguous" });
  const missing = await run(t, { [source + ".meta"]: meta("c".repeat(32)) });
  await assert.rejects(inspect(missing), { code: "wp6_prefab_source_missing" });
  const wrong = await run(t, { [source]: preamble + ordinary(5, 7, 0) });
  await assert.rejects(inspect(wrong), { code: "wp6_prefab_root_mismatch" });
  const large = await run(t, { [scenePath]: stage + " ".repeat(1024 * 1024) });
  await assert.rejects(inspect(large), { code: "wp6_scene_source_limit" });
  const corrupt = await run(t);
  const file = corrupt.publication.manifest.files.find(f => f.path === source);
  await writeFile(corrupt.publication.store.pathForHash(file.chunks[0].hash), Buffer.alloc(file.size));
  await assert.rejects(inspect(corrupt), e => e.code.includes("chunk"));
});

test("WP6 signed slots refuse alias and ownership ambiguity, legacy hints and nested Prefabs", async t => {
  for (const stageBytes of [
    stage.replace("  - {fileID: 11}", "  - {fileID: 10}"),
    stage.replace("m_TransformParent: {fileID: 2}", "m_TransformParent: {fileID: 4}"),
    stage.replace("m_Father: {fileID: 2}", "m_Father: {fileID: 10}"),
    stage.replace("component: {fileID: 4}", "component: {fileID: 3}"),
    stage.replace("m_Modification:", "m_Modification:\n      propertyPath: m_RootOrder"),
    stage.replaceAll(b, "-9223372036854775809"),
    stage.replace("  m_SourcePrefab:", "  ignored:"),
    stage.replace("m_CorrespondingSourceObject: {fileID: 6, guid: " + guid, "m_CorrespondingSourceObject: {fileID: 6, guid: " + sceneGuid),
    stage + instance("-99", 13),
  ]) {
    await assert.rejects(inspect(await run(t, { [scenePath]: stageBytes })), { code: "wp6_prefab_shape" });
  }
  await assert.rejects(inspect(await run(t, { [source]: prefab + instance(a, 10) })), { code: "wp6_prefab_shape" });
});

test("WP6 child-only Prefab placements need an unambiguous ordinary sibling in both directions", async t => {
  const inspectStage = async bytes => inspect(await run(t, { [scenePath]: bytes }));
  const namedTwice = ordinary(3, 4, 2).replace("--- !u!4", "  - component: {fileID: 8}\n--- !u!4") +
    "--- !u!4" + ordinary(3, 8, 2).split("--- !u!4")[1];
  const unlisted = stage.replace("  - {fileID: 4}\n", "");
  for (const malformed of [
    unlisted,
    unlisted.replace("!u!4 &4\nTransform:", "!u!224 &4\nRectTransform:"),
    stage.replace(ordinary(3, 4, 2), namedTwice).replace("  - {fileID: 4}", "  - {fileID: 4}\n  - {fileID: 8}"),
  ]) await assert.rejects(inspectStage(malformed), { code: "wp6_prefab_shape" });

  // An ordinary child may itself be a parent in a second observed group.
  const nested = stage.replace(ordinary(3, 4, 2), ordinary(3, 4, 2, [14])) +
    instance("-101", 14).replace("m_TransformParent: {fileID: 2}", "m_TransformParent: {fileID: 4}");
  const report = await inspectStage(nested);
  assert.equal(report.ordinarySlots[0].ordinaryOwner, "3");
  assert.equal(report.slots.at(-1).parentOwner, "3");

  // A reverse link into another group must not inflate the observed slots.
  const elsewhere = stage + ordinary(7, 8, 0, [12]) + ordinary(9, 12, 8);
  assert.deepEqual((await inspectStage(elsewhere)).ordinarySlots, [
    { parent: "2", parentOwner: "1", slot: 1, ordinaryTransform: "4", ordinaryOwner: "3" },
  ]);
});

test("WP6 caps all siblings of an observed Prefab parent, not just Prefab instances", async t => {
  function withOrdinary(count) {
    const ids = Array.from({ length: count }, (_, i) => 100 + i * 2);
    return preamble + ordinary(1, 2, 0, [10, ...ids]) + instance(a, 10) +
      ids.map(id => ordinary(id + 1, id, 2)).join("");
  }
  const full = await inspect(await run(t, { [scenePath]: withOrdinary(511) }));
  assert.equal(full.ordinarySlots.length, 511);
  assert.equal(full.ordinarySlots.at(-1).slot, 511);
  await assert.rejects(inspect(await run(t, { [scenePath]: withOrdinary(512) })), { code: "wp6_prefab_shape" });
});

test("WP6 Unity CI fixture compares full signed placement and file identity across reorder", async t => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const cwd = path.join(root, "unity-project");
  const folder = "Assets/__TeamForgeRepeatedPrefab_" + "9".repeat(32);
  const files = ["Repeated.unity", "Repeated.unity.meta", "Decoration.prefab", "Decoration.prefab.meta"];
  const location = name => path.join(cwd, folder, name);
  await mkdir(path.join(cwd, folder), { recursive: true });
  const values = [stage, meta(sceneGuid), prefab, meta(guid)];
  const script = fileURLToPath(new URL("../scripts/ci-wp6-repeated-prefab.mjs", import.meta.url));
  const runFixture = async (...args) => (await promisify(execFile)(process.execPath, [script, folder, ...args],
    { cwd, timeout: 15_000 })).stdout.trimEnd().split("\n");
  const inspectFile = () => runFixture(sceneGuid);
  const hash = source => createHash("sha256").update(source).digest("hex");
  await writeFile(location(files[2]), prefab);
  await writeFile(location(files[3]), meta(guid));
  assert.deepEqual(await runFixture(guid, "asset"), [[hash(prefab), hash(meta(guid)), guid, "5", "6"].join("|")]);
  await assert.rejects(runFixture(sceneGuid, "asset"), error => error.stderr.includes("wp6_prefab_source_missing"));
  await writeFile(location(files[0]), stage);
  await writeFile(location(files[1]), meta(sceneGuid));
  const expected = [
    values.map(hash).join("|"),
    "0|2|1|" + b + "|" + guid + "|6|5||", "1|2|1|||||4|3", "2|2|1|" + a + "|" + guid + "|6|5||",
  ];
  assert.deepEqual(await inspectFile(), expected);
  const reordered = stage.replace("fileID: 11}", "fileID: TEMP}").replace("fileID: 10}", "fileID: 11}")
    .replace("fileID: TEMP}", "fileID: 10}");
  await writeFile(location(files[0]), reordered);
  assert.deepEqual(await inspectFile(), [expected[0].replace(hash(stage), hash(reordered)),
    expected[1].replace(b, a), expected[2], expected[3].replace(a, b)]);
  const rootInstance = n => instance(n, 11).split("--- !u!4")[0].replace("m_TransformParent: {fileID: 2}",
    "m_TransformParent: {fileID: 0}");
  for (const [first, last] of [[b, a], [a, b]]) {
    const direct = preamble + rootInstance(a) + ordinary(3, 4, 0) + rootInstance(b) +
      "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n  m_ObjectHideFlags: 0\n  m_Roots:\n" +
      [first, 4, last].map(n => "  - {fileID: " + n + "}\n").join("");
    await writeFile(location(files[0]), direct);
    assert.deepEqual(await inspectFile(), [
      expected[0].replace(hash(stage), hash(direct)),
      "0|0||" + first + "|" + guid + "|6|5||", "1|0||||||4|3", "2|0||" + last + "|" + guid + "|6|5||",
    ]);
  }
  await writeFile(location(files[3]), meta("c".repeat(32)));
  await assert.rejects(inspectFile(), error => error.code !== 0 && error.stderr.includes("wp6_prefab_source_missing"));
});

test("WP6 modern SceneRoots place direct Prefab instances by exact ID, without a stripped alias", async t => {
  const direct = n => instance(n, 11).split("--- !u!4")[0].replace("m_TransformParent: {fileID: 2}",
    "m_TransformParent: {fileID: 0}");
  const registry = ids => "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n" +
    "  m_ObjectHideFlags: 0\n  m_Roots:\n" + ids.map(n => "  - {fileID: " + n + "}\n").join("");
  const body = preamble + direct(a) + ordinary(1, 2, 0) + direct(b);
  const inspectStage = async scene => inspect(await run(t, { [scenePath]: scene }));
  for (const [first, last] of [[b, a], [a, b]]) {
    const result = await inspectStage(body + registry([first, 2, last]));
    assert.deepEqual(result.slots.map(s => [s.instance, s.slot, s.parent, s.parentOwner, s.alias,
      s.sourceTransform, s.sourceOwner, s.path]), [
      [a, first === a ? 0 : 2, "0", null, null, "6", "5", source],
      [b, first === b ? 0 : 2, "0", null, null, "6", "5", source],
    ]);
    assert.deepEqual(result.ordinarySlots, [
      { parent: "0", parentOwner: null, slot: 1, ordinaryTransform: "2", ordinaryOwner: "1" },
    ]);
  }
  const mixed = preamble + direct(a) + ordinary(1, 2, 0, [11]) + instance(b, 11) + registry([2, a]);
  const both = await inspectStage(mixed);
  assert.deepEqual(both.slots.map(s => [s.instance, s.parent, s.slot, s.alias]),
    [[a, "0", 1, null], [b, "2", 0, "11"]]);
  assert.deepEqual((await inspectStage(mixed.replace("  - {fileID: 11}",
    "\n  - {fileID: 11}"))).slots, both.slots);
  const roots = registry([a, 2, b]);
  const duplicateOwner = ordinary(1, 2, 0).replace("--- !u!4", "  - component: {fileID: 4}\n--- !u!4") +
    "--- !u!4" + ordinary(1, 4, 0).split("--- !u!4")[1];
  for (const invalid of [
    preamble + duplicateOwner + direct(a) + registry([2, a, 4]),
    body + ordinary(3, 4, 2) + roots,
    body, body + registry([a, b]), body + registry([a, 2, a]), body + registry([a, 1, b]),
    body + registry([a, 2, b, 4]), body + roots + roots.replace("9223372036854775807", "99"),
    body.replace("m_Father:", "m_RootOrder: 1\n  m_Father:") + roots,
    body.replace("m_Children: []", "m_Children:\n  - {fileID: " + a + "}") + roots,
    body.replace("component: {fileID: 2}", "component: {fileID: 1}") + roots,
    body.replace("m_Father: {fileID: 0}", "m_Father: {fileID: 4}") + roots,
    mixed.replace("m_TransformParent: {fileID: 2}", "m_TransformParent: {fileID: 0}"),
    mixed.replace("m_Roots:", "m_Roots:\n  - {fileID: 11}"),
    mixed.replace("  - {fileID: 11}", "  - {fileID: 11}\n\n  - {fileID: " + a + "}"),
  ]) await assert.rejects(inspectStage(invalid), { code: "wp6_prefab_shape" });
  await assert.rejects(inspect(await run(t, { [scenePath]: body + roots, [source + ".meta"]: meta(sceneGuid) })),
    { code: "wp6_prefab_guid_ambiguous" });
});

test("WP6 accepts a redundant root order only for the exact signed root Transform and SceneRoots slot", async t => {
  const target = "7682084060178167355";
  const hint = "    - target: {fileID: " + target + ", guid: " + guid + ",\n        type: 3}\n" +
    "      propertyPath: m_RootOrder\n      value: 1\n      objectReference: {fileID: 0}\n";
  const direct = instance(a, 10).split("--- !u!4")[0].replace("    m_TransformParent: {fileID: 2}\n",
    "    serializedVersion: 3\n    m_TransformParent: {fileID: 0}\n    m_Modifications:\n" +
    hint + "    m_RemovedComponents: []\n");
  const registry = "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n  m_ObjectHideFlags: 0\n" +
    "  m_Roots:\n  - {fileID: 2}\n  - {fileID: " + a + "}\n";
  const body = preamble + direct + ordinary(1, 2, 0) + registry;
  const check = async bytes => inspect(await run(t, {
    [scenePath]: bytes, [source]: preamble + ordinary(5, target, 0),
  }));
  for (const bytes of [body, body.replace(",\n        type: 3", ", type: 3")]) {
    const result = await check(bytes);
    assert.equal(result.slots[0].slot, 1);
    assert.equal(result.slots[0].sourceTransform, target);
    assert.equal(result.ordinarySlots[0].slot, 0);
  }
  for (const invalid of [
    body.replace("value: 1", "value: 0"), body.replace("value: 1", "value: 01"),
    body.replace(guid, sceneGuid), body.replace(hint, hint + hint), body.replace(registry, ""),
    body.replace("objectReference: {fileID: 0}", "objectReference: {fileID: 1}"),
    body.replace("    m_Modifications:", "    m_AddedComponents:"),
    body.replace(hint, hint + "      value: 0\n"),
    stage.replace("  m_SourcePrefab:", "    m_Modifications:\n" + hint + "  m_SourcePrefab:"),
  ]) await assert.rejects(check(invalid), { code: "wp6_prefab_shape" });
  await assert.rejects(check(body.replace(target, "7682084060178167356")), { code: "wp6_prefab_root_mismatch" });
});
