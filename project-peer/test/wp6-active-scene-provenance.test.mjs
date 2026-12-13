import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { lstat, mkdir, readFile, rename, symlink, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { ManagedProjectStore } from "../src/managed-project.mjs";
import {
  inspectWp6ActiveSceneProvenance, inspectWp6ActivePrefabSource, inspectWp6ActivePrefabAsset,
} from "../src/wp6-active-scene-provenance.mjs";
import { inspectWp6PublishedPrefabAsset } from "../src/wp6-signed-scene-source.mjs";
import { cleanup, publicationFixture, temporaryRoot } from "./helpers.mjs";
import * as fixtureData from "./wp6-prefab-fixture.mjs";

const scenePath = "Assets/Scenes/Proof.unity";
const sceneGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const scene = Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &123\nGameObject:\n  m_Name: Active\n");
const meta = Buffer.from("fileFormatVersion: 2\nguid: " + sceneGuid + "\nDefaultImporter:\n  externalObjects: {}\n");
const sha256 = data => createHash("sha256").update(data).digest("hex");

async function fixture(assetFiles = { [scenePath]: scene, [scenePath + ".meta"]: meta }) {
  const root = await temporaryRoot("teamforge-wp6-active-");
  const publication = await publicationFixture(root, { assetFiles: {
    ...assetFiles,
    "Packages/com.eunsung.teamforge/package.json": JSON.stringify({
      name: "com.eunsung.teamforge", version: "0.5.1",
    }),
  } });
  const managedRoot = path.join(root, "managed");
  const managed = new ManagedProjectStore({
    managedRoot, projectUuid: publication.projectUuid,
    chunkStore: publication.store,
  });
  await managed.activate({ ...publication, trustApproval: async () => true });
  // The real Project Peer engine persists independently signed, content-
  // addressed Descriptor/Manifest metadata before activating a project;
  // the bare ManagedProjectStore test fixture does not do so by itself.
  const descriptorDir = path.join(managed.metadataRoot, "descriptors");
  const manifestDir = path.join(managed.metadataRoot, "manifests");
  await mkdir(descriptorDir, { recursive: true });
  await mkdir(manifestDir, { recursive: true });
  await writeFile(path.join(descriptorDir, publication.descriptor.descriptorHash + ".json"),
    JSON.stringify(publication.descriptor));
  await writeFile(path.join(manifestDir, publication.manifest.manifestHash + ".json"),
    JSON.stringify(publication.manifest));
  return { root, managedRoot, managed, publication };
}
function summary(f) {
  return inspectWp6ActiveSceneProvenance({
    managed: f.managed, scenePath, sceneGuid,
  });
}

test("WP6 Active source reads actual complete signed Project Peer Scene and .meta without editing", async () => {
  const f = await fixture();
  try {
    const active = await f.managed.validatedCurrent();
    const oldScene = await readFile(path.join(active.activePath, scenePath));
    const oldMeta = await readFile(path.join(active.activePath, scenePath + ".meta"));
    const result = await summary(f);
    assert(Object.isFrozen(result));
    assert.equal(result.status, "signed_active_scene_file_bytes_verified_local");
    assert.equal(result.projectUuid, f.publication.projectUuid);
    assert.equal(result.baselineRevision, 1);
    assert.equal(result.manifestHash, f.publication.manifest.manifestHash);
    assert.equal(result.descriptorHash, f.publication.descriptor.descriptorHash);
    assert.equal(result.ownerKeyId, f.publication.descriptor.ownerKeyId);
    assert.equal(result.publisherKeyId, f.publication.descriptor.publisherKeyId);
    assert.equal(result.scenePath, scenePath);
    assert.equal(result.sceneFileSha256, sha256(scene));
    assert.equal(result.sceneMetaSha256, sha256(meta));
    assert.equal(result.sceneFileBytes, scene.length);
    assert.equal(result.manifestMembershipVerified, true);
    assert.equal(result.signedActiveFileBytesVerified, true);
    for (const key of ["inspectorValuesVerified", "currentServerSessionVerified",
      "editorApplyVerified", "networkWriteAuthorized"])
      assert.equal(result[key], false);
    assert.deepEqual(await readFile(path.join(active.activePath, scenePath)), oldScene);
    assert.deepEqual(await readFile(path.join(active.activePath, scenePath + ".meta")), oldMeta);
    assert.equal((await lstat(active.activePath)).isDirectory(), true);
  } finally { await cleanup(f.root); }
});

test("WP6 real CLI prints only local read-only source summary and no client identity", async () => {
  const f = await fixture();
  try {
    const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
    const result = spawnSync(process.execPath, [
      cli, "wp6-scene-source", "--managed-root", f.managedRoot,
      "--project-uuid", f.publication.projectUuid,
      "--scene-path", scenePath, "--scene-guid", sceneGuid,
    ], { encoding: "utf8", timeout: 20_000 });
    assert.equal(result.status, 0, result.stderr);
    const output = JSON.parse(result.stdout);
    assert.equal(output.status, "signed_active_scene_file_bytes_verified_local");
    assert.equal(output.sceneFileSha256, sha256(scene));
    assert.equal(output.networkWriteAuthorized, false);
    const identity = path.join(f.managedRoot, "peer-client.json");
    await assert.rejects(readFile(identity), { code: "ENOENT" });
    assert(!result.stdout.includes("privateKey"));
    assert(!result.stdout.includes(f.managedRoot));
  } finally { await cleanup(f.root); }
});

test("WP6 changed Active Scene bytes or metadata cannot receive a valid source summary", async () => {
  for (const file of [scenePath, scenePath + ".meta"]) {
    const f = await fixture();
    try {
      const active = await f.managed.validatedCurrent();
      const target = path.join(active.activePath, file);
      await writeFile(target, Buffer.from("spoofed bytes\n"));
      await assert.rejects(summary(f), { code: "wp6_active_scene_source_invalid" });
    } finally { await cleanup(f.root); }
  }
});

test("WP6 Scene path, GUID, absent signed Meta or an unpublished Active Project fail closed", async () => {
  const f = await fixture();
  try {
    for (const invalid of [
      "../Assets/Scenes/Proof.unity", "/etc/passwd", "Assets/../Scenes/Proof.unity",
      "Assets/Scenes/Proof.unity.meta", "Assets\\Scenes\\Proof.unity",
      "Assets/Scenes/Other.unity",
    ]) {
      await assert.rejects(
        inspectWp6ActiveSceneProvenance({
          managed: f.managed, scenePath: invalid, sceneGuid,
        }), { code: "wp6_active_scene_source_invalid" });
    }
    for (const invalid of [sceneGuid.toUpperCase(), "00000000000000000000000000000000", "z".repeat(32)]) {
      await assert.rejects(
        inspectWp6ActiveSceneProvenance({
          managed: f.managed, scenePath, sceneGuid: invalid,
        }), { code: "wp6_active_scene_source_invalid" });
    }
  } finally { await cleanup(f.root); }
  const root = await temporaryRoot();
  try {
    const pub = await publicationFixture(root);
    const managed = new ManagedProjectStore({
      managedRoot: path.join(root, "managed"), projectUuid: pub.projectUuid,
      chunkStore: pub.store,
    });
    await assert.rejects(inspectWp6ActiveSceneProvenance({
      managed, scenePath, sceneGuid,
    }), { code: "wp6_active_scene_source_invalid" });
  } finally { await cleanup(root); }
});

test("WP6 signed but missing, forged or duplicate Unity .meta GUID is rejected", async () => {
  for (const invalidMeta of [
    "fileFormatVersion: 2\n",
    "guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\n",
    "guid: " + sceneGuid + "\nguid: " + sceneGuid + "\n",
    "guid: " + sceneGuid + "\n  guid: " + sceneGuid + "\n",
    "guid: " + sceneGuid.toUpperCase() + "\n",
  ]) {
    const f = await fixture({
      [scenePath]: scene,
      [scenePath + ".meta"]: Buffer.from(invalidMeta),
    });
    try {
      await assert.rejects(summary(f), { code: "wp6_active_scene_source_invalid" });
    } finally { await cleanup(f.root); }
  }
});

test("WP6 Active Scene symlink replacement cannot escape Active Project", async () => {
  const f = await fixture();
  try {
    const active = await f.managed.validatedCurrent();
    const target = path.join(active.activePath, scenePath);
    await rename(target, target + ".saved");
    await symlink(path.join(f.root, "source-project", scenePath), target);
    await assert.rejects(summary(f), { code: "wp6_active_scene_source_invalid" });
  } finally { await cleanup(f.root); }
});

test("WP6 signed but binary or unsupported Unity Scene bytes do not become source proof", async () => {
  for (const bad of [Buffer.from("not a Unity Scene"), Buffer.from([0, 255, 0, 65])]) {
    const f = await fixture({ [scenePath]: bad, [scenePath + ".meta"]: meta });
    try { await assert.rejects(summary(f), { code: "wp6_active_scene_source_invalid" }); }
    finally { await cleanup(f.root); }
  }
});

test("WP6 changed signed Descriptor metadata invalidates active source provenance", async () => {
  const f = await fixture();
  try {
    const metadata = path.join(f.managed.metadataRoot, "descriptors",
      f.publication.descriptor.descriptorHash + ".json");
    const tampered = { ...f.publication.descriptor, manifestHash: "f".repeat(64) };
    await writeFile(metadata, JSON.stringify(tampered));
    await assert.rejects(summary(f), { code: "wp6_active_scene_source_invalid" });
  } finally { await cleanup(f.root); }
});

test("WP6 Active pointer rotation between reads refuses stale signed file hashes", async () => {
  const f = await fixture();
  try {
    const original = f.managed.validatedCurrent.bind(f.managed);
    let calls = 0;
    f.managed.validatedCurrent = async () => {
      const current = await original();
      if (++calls === 2) return {
        ...current, baselineRevision: current.baselineRevision + 1,
      };
      return current;
    };
    await assert.rejects(summary(f), { code: "wp6_active_scene_source_invalid" });
  } finally { await cleanup(f.root); }
});

test("WP6 Guest CLI distinguishes referenced Prefab edits despite unchanged signed Scene and no cache", async t => {
  const { assets, source, prefab, meta, guid, scenePath, sceneGuid } = fixtureData;
  const named = prefab.replace("  m_Component:", "  m_Name: PostA\n  m_Component:");
  const f = await fixture({ ...assets, [source]: named });
  t.after(() => cleanup(f.root));
  const active = await f.managed.validatedCurrent();
  const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
  const run = (command = "wp6-prefab-source", extra = []) => spawnSync(process.execPath, [
    cli, command, "--managed-root", f.managedRoot, "--project-uuid", f.publication.projectUuid,
    "--scene-path", scenePath, "--scene-guid", sceneGuid, ...extra,
  ], { encoding: "utf8", timeout: 20_000 });
  const help = run("wp6-prefab-source", ["--help"]);
  assert.equal(help.status, 0, help.stderr);
  assert.match(help.stdout, /wp6-prefab-source --project-uuid/u);
  for (const command of ["wp6-prefab-source", "wp6-scene-source"]) {
    for (const [extra, code] of [[["unexpected"], "invalid_cli_argument"],
      [["--launch-settings", "not-a-settings-file.json"], "invalid_launch_settings_command"]]) {
      const rejected = run(command, extra);
      assert.equal(rejected.status, 1);
      assert.equal(rejected.stdout, "");
      assert(rejected.stderr.includes(code));
    }
  }
  const seen = run();
  assert.equal(seen.status, 0, seen.stderr);
  const report = JSON.parse(seen.stdout);
  assert.equal(report.status, "signed_active_direct_prefab_files_verified_local");
  assert.equal(report.manifestHash, active.manifestHash);
  assert.equal(report.directPrefabInstances, 2);
  assert.equal(report.distinctPrefabFiles, 1);
  assert.equal(report.ordinarySiblings, 1);
  for (const key of ["currentServerSessionVerified", "editorApplyVerified", "networkWriteAuthorized"])
    assert.equal(report[key], false);
  assert(!seen.stdout.includes(source) && !seen.stdout.includes(f.managedRoot));
  for (const [file, old, changed] of [[source, named, named.replace("PostA", "PostB")],
    [source + ".meta", meta(guid), meta("c".repeat(32))]]) {
    const target = path.join(active.activePath, file);
    assert.equal(Buffer.byteLength(changed), Buffer.byteLength(old));
    await writeFile(target, changed);
    assert.equal(run("wp6-scene-source").status, 0);
    const rejected = run();
    assert.equal(rejected.status, 1);
    assert.equal(rejected.stdout, "");
    assert.match(rejected.stderr, /wp6_active_prefab_files_changed/u);
    assert(!rejected.stderr.includes(source) && !rejected.stderr.includes(f.managedRoot));
    assert.equal(await readFile(target, "utf8"), changed);
    await writeFile(target, old);
    assert.deepEqual(JSON.parse(run().stdout), report);
  }
  await assert.rejects(readFile(path.join(f.managedRoot, "peer-client.json")), { code: "ENOENT" });
});

test("Guest direct Prefab diagnostics reject changed second source during read and a changed final pointer", async t => {
  const { assets, scenePath, sceneGuid, guid, stage, instance, meta, b, prefab } = fixtureData;
  const other = "Assets/Other.prefab", nextGuid = "d".repeat(32);
  const f = await fixture({ ...assets,
    [scenePath]: stage.replace(instance(b, 11), instance(b, 11).replaceAll(guid, nextGuid)),
    [other]: prefab, [other + ".meta"]: meta(nextGuid),
  });
  t.after(() => cleanup(f.root));
  const inspect = () => inspectWp6ActivePrefabSource({ managed: f.managed, scenePath, sceneGuid });
  assert.equal((await inspect()).distinctPrefabFiles, 2);
  const original = f.managed.validatedCurrent.bind(f.managed);
  const target = path.join((await original()).activePath, other);
  let calls = 0;
  f.managed.validatedCurrent = async () => {
    const current = await original();
    if (++calls === 2) await writeFile(target, prefab.replaceAll("fileID: 5", "fileID: 7"));
    return current;
  };
  await assert.rejects(inspect(), { code: "wp6_active_prefab_files_changed" });
  await writeFile(target, prefab);
  calls = 0;
  f.managed.validatedCurrent = async () => ++calls === 3 ? null : original();
  await assert.rejects(inspect(), e => e.code === "wp6_active_scene_source_invalid" && e.message.includes("final Prefab"));
});

test("Guest CLI refuses a signed Scene missing a sibling from its Prefab parent's child list", async t => {
  const { assets, scenePath, sceneGuid, stage } = fixtureData;
  const f = await fixture({ ...assets, [scenePath]: stage.replace("  - {fileID: 4}\n", "") });
  t.after(() => cleanup(f.root));
  const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
  const result = spawnSync(process.execPath, [
    cli, "wp6-prefab-source", "--managed-root", f.managedRoot, "--project-uuid", f.publication.projectUuid,
    "--scene-path", scenePath, "--scene-guid", sceneGuid,
  ], { encoding: "utf8", timeout: 20_000 });
  assert.equal(result.status, 1, result.stdout);
  assert.equal(result.stdout, "");
  assert.match(result.stderr, /wp6_prefab_shape/u);
});

test("Guest Prefab check does not downgrade to a Scene-only report on unsupported input", async t => {
  const { assets, scenePath, sceneGuid, meta, guid, stage, prefab, source, instance } = fixtureData;
  for (const [changes, code] of [
    [{ "Assets/Other.asset.meta": meta(guid) }, "wp6_prefab_guid_ambiguous"],
    [{ [scenePath]: stage.replaceAll("m_SourcePrefab", "unused") }, "wp6_prefab_shape"],
    [{ [source]: prefab + instance("-222", 999) }, "wp6_prefab_shape"],
  ]) {
    const f = await fixture({ ...assets, ...changes });
    t.after(() => cleanup(f.root));
    const input = { managed: f.managed, scenePath, sceneGuid };
    assert.equal((await inspectWp6ActiveSceneProvenance(input)).signedActiveFileBytesVerified, true);
    await assert.rejects(inspectWp6ActivePrefabSource(input), { code });
  }
});
test("Guest Prefab diagnostics reject a saved change in the last Active validation", async t => {
  const { assets, scenePath, sceneGuid, stage, source, prefab, guid, meta } = fixtureData;
  const otherMeta = "Assets/Other.asset.meta";
  const originalOtherMeta = meta("d".repeat(32));
  const f = await fixture({ ...assets, [otherMeta]: originalOtherMeta });
  t.after(() => cleanup(f.root));
  const original = f.managed.validatedCurrent.bind(f.managed);
  const active = await original();
  const inspect = () => inspectWp6ActivePrefabSource({
    managed: f.managed, scenePath, sceneGuid,
  });
  for (const [file, signed, changed] of [
    [scenePath, stage, stage.replace("  m_Father: {fileID: 0}", "  m_Father: {fileID: 9}")],
    [source, prefab, prefab.replace("fileID: 5", "fileID: 7")],
    [source + ".meta", meta(guid), meta("e".repeat(32))],
    [otherMeta, originalOtherMeta, meta(guid)],
  ]) {
    assert.notEqual(changed, signed);
    assert.equal(Buffer.byteLength(changed), Buffer.byteLength(signed));
    const target = path.join(active.activePath, file);
    let calls = 0;
    f.managed.validatedCurrent = async () => {
      if (++calls === 3) await writeFile(target, changed);
      return original();
    };
    await assert.rejects(inspect(), {
      code: "wp6_active_scene_source_invalid",
      message: /changed during final validation/u,
    });
    assert.equal(await readFile(target, "utf8"), changed);
    await writeFile(target, signed);
    f.managed.validatedCurrent = original;
    assert.equal((await inspect()).distinctPrefabFiles, 1);
  }
});

test("Guest diagnostic follows signed direct root Prefab placements", async t => {
  const { assets, a, guid, scenePath, sceneGuid, meta, source, preamble, ordinary } = fixtureData;
  const rootScene = preamble + ordinary(1, 2, 0) +
    "--- !u!1001 &" + a + "\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {fileID: 0}\n" +
    "  m_SourcePrefab: {fileID: 100100000, guid: " + guid + ", type: 3}\n" +
    "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n  m_ObjectHideFlags: 0\n  m_Roots:\n" +
    "  - {fileID: " + a + "}\n  - {fileID: 2}\n";
  const f = await fixture({ ...assets, [scenePath]: rootScene });
  t.after(() => cleanup(f.root));
  const current = await f.managed.validatedCurrent();
  const inspect = () => inspectWp6ActivePrefabSource({ managed: f.managed, scenePath, sceneGuid });
  const confirmed = await inspect();
  assert.equal(confirmed.manifestHash, current.manifestHash);
  assert.equal(confirmed.directPrefabInstances, 1);
  assert.equal(confirmed.distinctPrefabFiles, 1);
  assert.equal(confirmed.ordinarySiblings, 1);
  const sourceMeta = path.join(current.activePath, source + ".meta");
  const edited = meta("c".repeat(32));
  await writeFile(sourceMeta, edited);
  assert.equal((await inspectWp6ActiveSceneProvenance({ managed: f.managed, scenePath, sceneGuid }))
    .signedActiveFileBytesVerified, true);
  await assert.rejects(inspect(), { code: "wp6_active_prefab_files_changed" });
  assert.equal(await readFile(sourceMeta, "utf8"), edited);
  await writeFile(sourceMeta, meta(guid));
  assert.deepEqual(await inspect(), confirmed);
});

function assetProbe({ publication, managed }, prefabGuid) {
  const expectedBaseline = Object.fromEntries(["projectId", "projectUuid", "baselineRevision", "manifestHash",
    "descriptorHash", "ownerKeyId"].map(k => [k, publication.descriptor[k]]));
  return {
    expectedBaseline,
    published: () => inspectWp6PublishedPrefabAsset({ publication, expectedBaseline, prefabGuid }),
    active: () => inspectWp6ActivePrefabAsset({ managed, prefabGuid }),
  };
}

test("Prefab source IDs match signed chunks and Active bytes before the first placement", async t => {
  const { source, guid, preamble, ordinary, meta, a, b } = fixtureData;
  const bytes = preamble + ordinary(a, b, 0);
  const f = await fixture({ [source]: bytes, [source + ".meta"]: meta(guid) });
  t.after(() => cleanup(f.root));
  const probe = assetProbe(f, guid);
  const shared = {
    projectUuid: f.publication.projectUuid, baselineRevision: 1, manifestHash: f.publication.manifest.manifestHash,
    descriptorHash: f.publication.descriptor.descriptorHash, prefabGuid: guid,
    sourceOwner: a, sourceTransform: b, fileHash: sha256(bytes), metaHash: sha256(meta(guid)),
    placementVerified: false, editorApplyVerified: false, networkWriteAuthorized: false,
  };
  assert(!f.publication.manifest.files.some(file => file.path.endsWith(".unity")));
  const published = await probe.published(), active = await probe.active();
  assert(Object.isFrozen(published) && Object.isFrozen(active));
  assert.deepEqual(published, { ...shared, status: "signed_published_prefab_asset_only" });
  assert.deepEqual(active, { ...shared, status: "signed_active_prefab_asset_only", currentServerSessionVerified: false });
  const expected = probe.published();
  probe.expectedBaseline.manifestHash = "0".repeat(64);
  f.publication.manifest.files.length = 0;
  assert.deepEqual(await expected, published);
  await assert.rejects(readFile(path.join(f.managedRoot, "peer-client.json")), { code: "ENOENT" });
});

test("Source probe never substitutes for Scene placement, nor signed cache for changed Guest bytes", async t => {
  const { source, guid, preamble, ordinary, prefab, assets, scenePath, sceneGuid, stage, meta } = fixtureData;
  const f = await fixture({ ...assets, [scenePath]: preamble + ordinary(1, 2, 0) });
  t.after(() => cleanup(f.root));
  const probe = assetProbe(f, guid);
  const root = (await f.managed.validatedCurrent()).activePath;
  const slots = () => inspectWp6ActivePrefabSource({ managed: f.managed, scenePath, sceneGuid });
  await assert.rejects(slots(), { code: "wp6_prefab_shape" });
  const before = await probe.active();
  await writeFile(path.join(root, scenePath), stage);
  await assert.rejects(slots(), { code: "wp6_active_scene_source_invalid" });
  assert.deepEqual(await probe.active(), before);
  for (const [file, original, change] of [
    [source, prefab, prefab.replace("fileID: 5", "fileID: 7")],
    [source + ".meta", meta(guid), meta("e".repeat(32))],
  ]) {
    const target = path.join(root, file);
    assert.equal(Buffer.byteLength(original), Buffer.byteLength(change));
    await writeFile(target, change);
    await assert.rejects(probe.active(), { code: "wp6_active_prefab_files_changed" });
    assert.equal((await probe.published()).fileHash, before.fileHash);
    assert.equal(await readFile(target, "utf8"), change);
    await writeFile(target, original);
  }
  probe.expectedBaseline.baselineRevision++;
  await assert.rejects(probe.published(), { code: "wp6_scene_baseline_mismatch" });
});

test("First-placement probe refuses ambiguous GUIDs, extra Components, children and bad IDs on both sides", async t => {
  const { source, guid, prefab, meta, ordinary, assets } = fixtureData;
  for (const [requested, changes, code] of [
    [guid, { "Assets/Other.asset.meta": meta(guid) }, "wp6_prefab_guid_ambiguous"],
    [guid, { [source + ".meta"]: meta("e".repeat(32)) }, "wp6_prefab_source_missing"],
    [guid, { [source]: prefab + ordinary(7, 8, 6) }, "wp6_prefab_shape"],
    [guid, { [source]: prefab.replace("m_Children: []", "m_Children:\n  - {fileID: 8}") }, "wp6_prefab_shape"],
    [guid, { [source]: prefab.replace("m_Children: []", "m_Children: []\n  - {fileID: 8}") }, "wp6_prefab_shape"],
    [guid, { [source]: prefab.replace("--- !u!4", "\n  - component: {fileID: 9, type: 3}\n--- !u!4") }, "wp6_prefab_shape"],
    [guid, { [source]: prefab + "--- !u!114 &9\nMonoBehaviour:\n  m_GameObject: {fileID: 5}\n" }, "wp6_prefab_shape"],
    [guid, { [source]: prefab.replace("--- !u!4", "  - component: {fileID: 9}\n--- !u!4") }, "wp6_prefab_shape"],
    [guid, { [source]: prefab.replace("fileID: 6", "fileID: 7") }, "wp6_prefab_shape"],
    ["0".repeat(32), {}, "wp6_prefab_identity_invalid"], [guid.toUpperCase(), {}, "wp6_prefab_identity_invalid"],
  ]) {
    const f = await fixture({ ...assets, ...changes });
    t.after(() => cleanup(f.root));
    const probe = assetProbe(f, requested);
    await assert.rejects(probe.published(), { code });
    await assert.rejects(probe.active(), { code });
  }
});

test("First-placement Active source rejects pointer rotation and metadata replacement during final check", async t => {
  const { guid, assets, meta } = fixtureData;
  const other = "Assets/Other.asset.meta";
  const f = await fixture({ ...assets, [other]: meta("e".repeat(32)) });
  t.after(() => cleanup(f.root));
  const original = f.managed.validatedCurrent.bind(f.managed);
  const probe = assetProbe(f, guid);
  for (const rotate of [2, 3, null]) {
    let calls = 0;
    f.managed.validatedCurrent = async () => {
      const state = await original();
      if (++calls === rotate) return { ...state, baselineRevision: state.baselineRevision + 1 };
      if (calls === 3) await writeFile(path.join(state.activePath, other), meta(guid));
      return state;
    };
    await assert.rejects(probe.active(), { code: "wp6_active_scene_source_invalid" });
  }
});
