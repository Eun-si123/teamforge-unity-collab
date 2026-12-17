import assert from "node:assert/strict";
import fs from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { execFile } from "node:child_process";
import { randomUUID } from "node:crypto";
import { cp, mkdir, readFile, readdir, rename, unlink, writeFile } from "node:fs/promises";
import path from "node:path";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { previewHostCheckpoint } from "../src/host-checkpoint-preview.mjs";
import { loadLaunchSettings } from "../src/launch-settings.mjs";
import { buildManifest } from "../src/manifest.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { sha256 } from "../src/hash.mjs";
import { unityProjectDescriptorFromBaseline } from "../src/unity-project-descriptor.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const cliPath = fileURLToPath(new URL("../src/host-checkpoint-preview-cli.mjs", import.meta.url));
const runProcess = promisify(execFile);

async function fixture(t, extraAssets = {}) {
  const root = await temporaryRoot("teamforge-host-preview-");
  t.after(() => cleanup(root));
  const source = path.join(root, "Source");
  const managedRoot = path.join(root, "Managed");
  const projectUuid = randomUUID();
  const projectId = "fixture-host-preview";
  await createUnityProject(source, {
    assetFiles: { "Assets/Change.txt": "before", "Assets/Remove.txt": "old", "Assets/Stable.txt": "keep", ...extraAssets },
  });
  const engine = new ProjectPeerEngine({ managedRoot });
  const initial = await engine.preparePublication({ projectRoot: source, projectId, projectUuid, baselineRevision: 1 });
  const sourcePath = path.join(source, "ProjectSettings", "TeamForgeProject.json");
  const approvedPath = engine.publishedPointerPath(projectUuid);
  const sourceDescriptor = unityProjectDescriptorFromBaseline(initial.descriptor);
  const approved = {
    schemaVersion: 1,
    projectUuid,
    baselineRevision: 1,
    manifestHash: initial.manifest.manifestHash,
    descriptorHash: initial.descriptor.descriptorHash,
    ownerKeyId: initial.descriptor.ownerKeyId,
    approvedAtUnixMs: 1000,
  };
  await writeFile(sourcePath, JSON.stringify(sourceDescriptor));
  await writeFile(approvedPath, JSON.stringify(approved));
  const launchSettingsPath = path.join(root, "launch-PRIVATE_LOCAL_FIXTURE.json");
  const launch = {
    schemaVersion: 1,
    serverAddress: "http://127.0.0.1:1",
    realtimePath: "ws",
    projectId,
    sessionId: "preview-only",
    projectUuid,
    sourceProjectRelativePath: "Source",
    projectDescriptorRelativePath: "Source/ProjectSettings/TeamForgeProject.json",
    managedProjectsRelativePath: "Managed",
    realtimeProtocolVersion: 1,
    transferProtocolVersion: 1,
    manifestSchemaVersion: 1,
    authenticationTokenEnvironmentVariable: "PRIVATE_TEST_CODE",
    ownerKeyEnvironmentVariable: "PRIVATE_TEST_KEY",
    allowCurrentProjectAsSeedSource: true,
  };
  const launchBytes = JSON.stringify(launch);
  await writeFile(launchSettingsPath, launchBytes);
  const baseline = { projectUuid, revision: 1, manifestHash: approved.manifestHash, descriptorHash: approved.descriptorHash };
  return { root, source, managedRoot, sourcePath, sourceDescriptor, approvedPath, approved, launch, baseline,
    ownerPath: engine.ownerKeyPath(projectUuid), input: { launchSettingsPath, launchSettingsDigest: sha256(launchBytes), ...baseline } };
}

async function treeSnapshot(root) {
  const entries = await readdir(root, { recursive: true, withFileTypes: true });
  return (await Promise.all(entries.map(async entry => {
    const filename = path.join(entry.parentPath, entry.name);
    return [path.relative(root, filename), entry.isDirectory() ? "directory" : sha256(await readFile(filename))];
  }))).sort(([left], [right]) => left.localeCompare(right));
}

function cliOptions({ launchSettingsPath, launchSettingsDigest, projectUuid, revision, manifestHash, descriptorHash }) {
  return ["--launch-settings", launchSettingsPath, "--launch-digest", launchSettingsDigest, "--project-uuid", projectUuid, "--baseline-revision", String(revision),
    "--manifest-hash", manifestHash, "--descriptor-hash", descriptorHash];
}

async function runCli(options) {
  const { stdout, stderr } = await runProcess(process.execPath, [cliPath, ...options], {
    env: { ...process.env, PRIVATE_TEST_CODE: "SYNTHETIC_PRIVATE_TEST_CODE", PRIVATE_TEST_KEY: "missing-private-fixture-key" },
    maxBuffer: 131_072,
    timeout: 20_000,
  });
  assert.equal(stderr, "");
  assert.equal(stdout.trim().split("\n").length, 1);
  assert.ok(Buffer.byteLength(stdout, "utf8") <= 65_536);
  assert.doesNotMatch(stdout, /PRIVATE_LOCAL_FIXTURE|SYNTHETIC_PRIVATE_TEST_CODE|missing-private-fixture-key|PRIVATE_TEST_KEY/u);
  return JSON.parse(stdout);
}

test("Host previews saved changes and exact no-op without credentials, listeners or writes", async t => {
  const d = await fixture(t);
  await unlink(d.ownerPath);
  const start = await treeSnapshot(d.root);
  const noOp = await runCli(cliOptions(d.input));
  assert.equal(noOp.state, "preview_ready");
  assert.deepEqual(noOp.baseline, d.baseline);
  assert.equal(noOp.review.reuseExistingBaseline, true);
  assert.deepEqual([noOp.review.added, noOp.review.changed, noOp.review.deleted], [0, 0, 0]);
  assert.deepEqual(await treeSnapshot(d.root), start);

  await writeFile(path.join(d.source, "Assets", "Change.txt"), "new saved content");
  await writeFile(path.join(d.source, "Assets", "Extra.txt"), "new");
  await unlink(path.join(d.source, "Assets", "Remove.txt"));
  const saved = await treeSnapshot(d.root);
  const changed = await runCli(cliOptions(d.input));
  assert.equal(changed.state, "preview_ready");
  assert.deepEqual(changed.baseline, d.baseline);
  assert.equal(changed.review.firstPublish, false);
  assert.equal(changed.review.reuseExistingBaseline, false);
  assert.deepEqual([changed.review.added, changed.review.changed, changed.review.deleted], [1, 1, 1]);
  assert.deepEqual(changed.review.addedPreview, ["Assets/Extra.txt"]);
  assert.deepEqual(changed.review.changedPreview, ["Assets/Change.txt"]);
  assert.deepEqual(changed.review.deletedPreview, ["Assets/Remove.txt"]);
  assert.deepEqual(await treeSnapshot(d.root), saved);
});

test("Host preview identifies missing, malformed and BOM-prefixed package JSON without modifying it", async t => {
  const d = await fixture(t);
  for (const [file, invalid, missing] of [
    ["manifest.json", "invalid_packages_manifest", "required_packages_manifest_missing"],
    ["packages-lock.json", "invalid_packages_lock", "required_packages_lock_missing"],
  ]) {
    const target = path.join(d.source, "Packages", file);
    const original = await readFile(target);
    for (const [bytes, code, bom] of [
      [null, missing, false],
      ['{"PRIVATE_LOCAL_FIXTURE":', invalid, false],
      ["\uFEFF[]", invalid, false],
      ["\uFEFF" + original, invalid, true],
    ]) {
      if (bytes === null) await unlink(target);
      else await writeFile(target, bytes);
      const before = await treeSnapshot(d.root);
      const result = await runCli(cliOptions(d.input));
      assert.equal(result.state, "needs_action");
      assert.equal(result.failure.rawCode, code);
      assert.ok(result.failure.message.includes("Packages/" + file));
      assert.equal(result.failure.message.includes("UTF-8 without BOM"), bom);
      assert.equal(result.failure.reason, bom ? "utf8_bom" : undefined);
      assert.equal(result.review, undefined);
      assert.deepEqual(await treeSnapshot(d.root), before);
    }
    await writeFile(target, original);
    const retry = await runCli(cliOptions(d.input));
    assert.equal(retry.state, "preview_ready");
    assert.deepEqual(retry.baseline, d.baseline);
    assert.equal(retry.review.reuseExistingBaseline, true);
  }
});

test("Host preview explains a Windows path collision without echoing names and recovers after a rename", async t => {
  const d = await fixture(t);
  const assets = path.join(d.source, "Assets");
  const upper = path.join(assets, "PrivateProject");
  const lower = path.join(assets, "privateproject");
  await mkdir(upper);
  try {
    await mkdir(lower);
  } catch (error) {
    if (error.code === "EEXIST") return t.skip("This volume folds directory casing.");
    throw error;
  }
  await writeFile(path.join(upper, "One.txt"), "one");
  await writeFile(path.join(lower, "Two.txt"), "two");

  const before = await treeSnapshot(d.root);
  const result = await runCli(cliOptions(d.input));
  assert.equal(result.state, "needs_action");
  assert.equal(result.failure.rawCode, "case_collision");
  assert.match(result.failure.message, /Windows/);
  assert.match(result.failure.message, /rename/i);
  assert.doesNotMatch(JSON.stringify(result), /PrivateProject/i);
  assert.ok(!JSON.stringify(result).includes(d.root));
  assert.equal(result.review, undefined);
  assert.deepEqual(await treeSnapshot(d.root), before);

  await rename(lower, path.join(assets, "Other"));
  const retry = await runCli(cliOptions(d.input));
  assert.equal(retry.state, "preview_ready");
  assert.deepEqual(retry.baseline, d.baseline);
  assert.deepEqual(retry.review.addedPreview, ["Assets/Other/Two.txt", "Assets/PrivateProject/One.txt"]);
});

test("Host checkpoint preview refuses a saved file list that cannot be published", { timeout: 30_000 }, async t => {
  const d = await fixture(t);
  const managedBefore = await treeSnapshot(d.managedRoot);
  const sourceDescriptorBefore = await readFile(d.sourcePath);
  // Keep the lower-bound estimate below the 2 MiB cap; only the real saved
  // Manifest shape (including nested indentation) exceeds it.
  const fileCount = 5_900;
  const assets = path.join(d.source, "Assets");
  for (let offset = 0; offset < fileCount; offset += 64) {
    await Promise.all(Array.from({ length: Math.min(64, fileCount - offset) }, (_, index) =>
      writeFile(path.join(assets, "Open_" + String(offset + index).padStart(4, "0") + "x".repeat(137) + ".txt"), "")));
  }
  const oldBaseline = await loadLaunchSettings(d.input.launchSettingsPath);
  assert.equal(oldBaseline.digest, d.input.launchSettingsDigest);
  const reply = await runCli(cliOptions(d.input));
  assert.equal(reply.state, "needs_action");
  assert.equal(reply.failure.rawCode, "metadata_too_large");
  assert.match(reply.failure.message, /file list/iu);
  assert(!Object.hasOwn(reply, "review"));
  assert(!JSON.stringify(reply).includes(assets));
  await assert.rejects(previewHostCheckpoint(d.input), error =>
    error.code === "metadata_too_large" && /Manifest needs [0-9]+ UTF-8 bytes/u.test(error.message));
  assert.deepEqual(await treeSnapshot(d.managedRoot), managedBefore);
  assert.deepEqual(await readFile(d.sourcePath), sourceDescriptorBefore);
});

test("Host checkpoint preview skips hashing when the file list cannot fit even its lower bound", async t => {
  const d = await fixture(t);
  const target = path.join(d.source, "Assets", "Change.txt");
  const saved = await treeSnapshot(d.root);
  const originalLstat = fs.lstat;
  const originalOpen = fs.open;
  let opened = 0;
  try {
    // Model the size of a large regular asset without reserving disk space.
    fs.lstat = async (file, ...args) => {
      const info = await originalLstat(file, ...args);
      if (file === target && args[0]?.bigint) info.size = 256n * 1024n * 1024n * 1024n;
      return info;
    };
    fs.open = async (file, ...args) => {
      if (file === target) {
        opened++;
        throw new Error("A size-only rejection should not read the asset.");
      }
      return originalOpen(file, ...args);
    };
    syncBuiltinESMExports();
    await assert.rejects(previewHostCheckpoint(d.input), error =>
      error.code === "metadata_too_large" && /Manifest needs at least/u.test(error.message));
  } finally {
    fs.lstat = originalLstat;
    fs.open = originalOpen;
    syncBuiltinESMExports();
  }
  assert.equal(opened, 0);
  assert.deepEqual(await treeSnapshot(d.root), saved);
});

test("Host preview rejects wrong pins and requires the approved Host pointer", async t => {
  const d = await fixture(t);
  for (const mismatch of [{ projectUuid: randomUUID() }, { revision: 2 }, { manifestHash: "a".repeat(64) }, { descriptorHash: "b".repeat(64) }]) {
    await assert.rejects(previewHostCheckpoint({ ...d.input, ...mismatch }), { code: "host_preview_baseline_changed" });
  }
  const wrong = await runCli([...cliOptions(d.input), "--auth-token", "SYNTHETIC_PRIVATE_TEST_CODE"]);
  assert.equal(wrong.failure.rawCode, "invalid_host_preview_request");
  await unlink(d.approvedPath);
  await assert.rejects(previewHostCheckpoint(d.input), { code: "host_preview_baseline_changed" });
});

test("Host rechecks the same bytes and approved pointer once the source scan finishes", async t => {
  const d = await fixture(t);
  const launch = await loadLaunchSettings(d.input.launchSettingsPath);
  assert.equal(launch.digest, sha256(await readFile(launch.filePath)));
  const mutations = [
    [d.input.launchSettingsPath, JSON.stringify(d.launch, null, 2)],
    [d.sourcePath, JSON.stringify(d.sourceDescriptor, null, 2)],
    [d.approvedPath, JSON.stringify({ ...d.approved, baselineRevision: 2 })],
  ];
  for (const [file, next] of mutations) {
    const before = await readFile(file);
    await assert.rejects(previewHostCheckpoint(d.input, async options => {
      const observed = await buildManifest(options);
      await writeFile(file, next);
      return observed;
    }), { code: "host_preview_baseline_changed" });
    await writeFile(file, before);
  }
});

test("Host refuses a saved Asset change made after the scan but before preview returns", async t => {
  const d = await fixture(t);
  const asset = path.join(d.source, "Assets", "Change.txt");
  const managedBefore = await treeSnapshot(d.managedRoot);
  await assert.rejects(previewHostCheckpoint(d.input, async options => {
    const observed = await buildManifest(options);
    await writeFile(asset, "normal new Unity save after the scan");
    return observed;
  }), { code: "source_changed" });
  const fresh = await previewHostCheckpoint(d.input);
  assert.equal(fresh.review.reuseExistingBaseline, false);
  assert.deepEqual(fresh.review.changedPreview, ["Assets/Change.txt"]);
  assert.deepEqual(await treeSnapshot(d.managedRoot), managedBefore);
});

test("Host preview refuses a replacement launch file even if a clone has the same signed identity", async t => {
  const d = await fixture(t);
  await cp(d.source, path.join(d.root, "Clone"), { recursive: true });
  await writeFile(d.input.launchSettingsPath, JSON.stringify({ ...d.launch,
    sourceProjectRelativePath: "Clone", projectDescriptorRelativePath: "Clone/ProjectSettings/TeamForgeProject.json",
  }));
  let started = false;
  await assert.rejects(previewHostCheckpoint(d.input, async () => { started = true; }), { code: "host_preview_baseline_changed" });
  assert.equal(started, false);
});

test("Host review bounds previews without hiding the exact number of changed files", async t => {
  const d = await fixture(t);
  const deep = path.join(d.source, "Assets", ...Array(5).fill("d".repeat(140)));
  // Windows without a long-path test runner can still verify the count and
  // list boundary using regular-length filenames.
  const includeLongPath = process.platform !== "win32";
  if (includeLongPath) {
    await mkdir(deep, { recursive: true });
    await writeFile(path.join(deep, "too-long-to-display.txt"), "new");
  }
  for (let index = 0; index < 25; index++) {
    await writeFile(path.join(d.source, "Assets", `file-${index}.txt`), "new");
  }
  const { state, review } = await runCli(cliOptions(d.input));
  assert.equal(state, "preview_ready");
  assert.equal(review.added, includeLongPath ? 26 : 25);
  assert.ok(review.addedPreview.length <= 20);
  assert.equal(review.previewTruncated, true);
  assert.ok(review.addedPreview.every(value => Buffer.byteLength(value, "utf8") <= 640));
  assert.ok(!review.addedPreview.some(value => value.includes("too-long-to-display")));
});

test("Host review fills preview rows from eligible paths beyond earlier long entries", {
  skip: process.platform === "win32" && "Fixture requires long paths",
}, async t => {
  const d = await fixture(t);
  const deep = path.join(d.source, "Assets", ...Array(5).fill("a".repeat(140)));
  await mkdir(deep, { recursive: true });
  for (let index = 0; index < 22; index++) {
    await writeFile(path.join(deep, `long-${index}.txt`), "new");
  }
  for (const filename of ["z-second.txt", "z-first.txt"]) {
    await writeFile(path.join(d.source, "Assets", filename), "new");
  }

  const before = await treeSnapshot(d.root);
  const { state, baseline, review } = await runCli(cliOptions(d.input));
  assert.equal(state, "preview_ready");
  assert.deepEqual(baseline, d.baseline);
  assert.equal(review.added, 24);
  assert.equal(review.previewTruncated, true);
  assert.deepEqual(review.addedPreview, ["Assets/z-first.txt", "Assets/z-second.txt"]);
  assert.deepEqual(await treeSnapshot(d.root), before);
});

test("Host checkpoint fills rows after more than twenty earlier 641-byte Unicode names", {
  skip: process.platform === "win32" && "Fixture requires long paths",
}, async t => {
  const d = await fixture(t);
  const early = ["Assets", ...Array(3).fill("가".repeat(60))].join("/");
  const later = ["Assets", ...Array(3).fill("힣".repeat(60))].join("/");
  const omitted = Array.from({ length: 21 }, (_, i) =>
    early + "/" + String(i).padStart(2, "0") + "글".repeat(28) + "a.txt");
  const eligible = later + "/" + "글".repeat(28) + "é.txt";
  assert.ok(omitted.every(name => Buffer.byteLength(name) === 641));
  assert.equal(Buffer.byteLength(eligible), 640);
  for (const directory of [early, later]) {
    await mkdir(path.join(d.source, directory), { recursive: true });
  }
  for (const name of [...omitted, eligible]) {
    await writeFile(path.join(d.source, name), "new");
  }

  const before = await treeSnapshot(d.root);
  const { state, baseline, review } = await runCli(cliOptions(d.input));
  assert.equal(state, "preview_ready");
  assert.deepEqual(baseline, d.baseline);
  assert.equal(review.added, 22);
  assert.deepEqual(review.addedPreview, [eligible]);
  assert.equal(review.previewTruncated, true);
  assert.deepEqual(await treeSnapshot(d.root), before);
});

test("Host checkpoint keeps Scene and Prefab examples in bulk changes alongside visible moves", async t => {
  const names = kind => [
    ...Array.from({ length: 20 }, (_, index) => `Assets/A-${kind}-${index}.txt`),
    `Assets/0-${kind}.unity.meta`, `Assets/0-${kind}.prefab.meta`, `Assets/0-${kind}-hidden\u200f.prefab`,
    `Assets/Z-${kind}-Main.UNITY`, `Assets/Z-${kind}-Player.Prefab`,
  ];
  const changed = names("changed"), deleted = names("deleted");
  const d = await fixture(t, {
    ...Object.fromEntries([...changed, ...deleted].map(name => [name, "old"])),
    "Assets/B-old.prefab": "moved",
    "Assets/B-old.prefab.meta": "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\n",
  });
  for (const name of [...names("added"), ...changed]) await writeFile(path.join(d.source, name), "new");
  for (const name of deleted) await unlink(path.join(d.source, name));
  for (const suffix of ["", ".meta"]) {
    await rename(path.join(d.source, "Assets/B-old.prefab" + suffix), path.join(d.source, "Assets/B-new.prefab" + suffix));
  }
  const before = await treeSnapshot(d.root);
  const { state, baseline, review, assetReview } = await runCli(cliOptions(d.input));
  assert.equal(state, "preview_ready");
  assert.deepEqual(baseline, d.baseline);
  assert.deepEqual([review.added, review.changed, review.deleted], [27, 25, 27]);
  assert.deepEqual(assetReview.moves, [{ from: "Assets/B-old.prefab", to: "Assets/B-new.prefab" }]);
  assert.equal(review.previewTruncated, true);
  for (const kind of ["added", "changed", "deleted"]) {
    const examples = review[kind + "Preview"];
    assert.equal(examples.length, 20);
    assert.deepEqual(examples, [...new Set(examples)].sort());
    assert.ok(examples.every(name => !name.includes("\u200f")));
    assert.ok(examples.includes(`Assets/Z-${kind}-Main.UNITY`), kind + " Scene");
    assert.ok(examples.includes(`Assets/Z-${kind}-Player.Prefab`), kind + " Prefab");
  }
  assert.deepEqual(await treeSnapshot(d.root), before);
});

test("Host preview identifies exact asset and metadata moves, and counts changes outside the displayed paths", async t => {
  const meta = guid => `fileFormatVersion: 2\nguid: ${guid.repeat(32)}\n`;
  const d = await fixture(t, {
    "Assets/Original.prefab": "synthetic prefab bytes",
    "Assets/Original.prefab.meta": meta("a"),
    "Assets/Edited.mat": "original material",
    "Assets/Edited.mat.meta": meta("b"),
    "Assets/Old.cs": "class Old {}",
    "Assets/Old.cs.meta": meta("c"),
    "Assets/Ambiguous.txt": "same",
    "Assets/Ambiguous.txt.meta": meta("d"),
    "Assets/Other.txt": "other",
    "Assets/Other.txt.meta": meta("d"),
  });
  const asset = name => path.join(d.source, "Assets", name);
  const initial = await runCli(cliOptions(d.input));
  assert.deepEqual(initial.assetReview, { metaFiles: 0, codeFiles: 0, packageFiles: 0,
    settingsFiles: 0, moveCount: 0, moves: [] });

  for (const [from, to] of [["Original.prefab", "Renamed.prefab"], ["Edited.mat", "New.mat"],
    ["Ambiguous.txt", "Moved.txt"]]) {
    await rename(asset(from), asset(to));
    await rename(asset(from + ".meta"), asset(to + ".meta"));
  }
  // Same metadata but changed asset bytes is not an exact move.
  await writeFile(asset("New.mat"), "different bytes");
  await unlink(asset("Old.cs"));
  await unlink(asset("Old.cs.meta"));
  await writeFile(asset("New.dll"), "synthetic library");
  await writeFile(path.join(d.source, "Packages", "manifest.json"), JSON.stringify({ dependencies: { "com.unity.test-framework": "1.4.6" } }));
  await writeFile(path.join(d.source, "ProjectSettings", "TagManager.asset"), "synthetic settings");
  for (let index = 0; index < 24; index++) await writeFile(asset(`0-other-${index}.txt`), "new");
  const before = await treeSnapshot(d.root);
  const result = await runCli(cliOptions(d.input));
  assert.equal(result.state, "preview_ready");
  assert.deepEqual(result.assetReview, { metaFiles: 7, codeFiles: 2, packageFiles: 1,
    settingsFiles: 1, moveCount: 1, moves: [{ from: "Assets/Original.prefab", to: "Assets/Renamed.prefab" }] });
  assert.equal(result.review.previewTruncated, true);
  assert.ok(!result.review.addedPreview.includes("Assets/Renamed.prefab"));
  assert.deepEqual(await treeSnapshot(d.root), before);
});

test("Host preview keeps total exact move count when the move list is capped", async t => {
  const assets = {};
  for (let i = 0; i < 11; i++) {
    assets[`Assets/Old-${i}.txt`] = "same bytes";
    assets[`Assets/Old-${i}.txt.meta`] = `fileFormatVersion: 2\nguid: ${String(i + 1).padStart(32, "0")}\n`;
  }
  const d = await fixture(t, assets);
  for (let i = 0; i < 11; i++) {
    for (const suffix of ["", ".meta"]) await rename(
      path.join(d.source, "Assets", `Old-${i}.txt${suffix}`),
      path.join(d.source, "Assets", `New-${i}.txt${suffix}`));
  }
  const result = await runCli(cliOptions(d.input));
  assert.equal(result.assetReview.moveCount, 11);
  assert.equal(result.assetReview.metaFiles, 22);
  assert.equal(result.assetReview.moves.length, 8);
  for (const { from, to } of result.assetReview.moves)
    assert.equal(to, from.replace("/Old-", "/New-"));
});

test("Host preview explains a malformed local Package without exposing its identity", async t => {
  const name = "com.example.private-local-fixture";
  const relative = `Packages/${name}/package.json`;
  const good = JSON.stringify({ name, version: "1.0.0" });
  const d = await fixture(t, { [relative]: good });
  const target = path.join(d.source, relative);
  for (const bytes of ['{"PRIVATE_LOCAL_FIXTURE":', JSON.stringify({ name })]) {
    await writeFile(target, bytes);
    const before = await treeSnapshot(d.root);
    const result = await runCli(cliOptions(d.input));
    assert.equal(result.state, "needs_action");
    assert.equal(result.failure.rawCode, "invalid_embedded_package");
    assert.match(result.failure.message, /package\.json/u);
    assert.doesNotMatch(JSON.stringify(result), /private-local-fixture/iu);
    assert.equal(result.failure.reason, undefined);
    assert.equal(result.review, undefined);
    assert.deepEqual(await treeSnapshot(d.root), before);
  }

  await writeFile(target, good);
  const ready = await runCli(cliOptions(d.input));
  assert.equal(ready.state, "preview_ready");
  assert.deepEqual(ready.baseline, d.baseline);
  assert.equal(ready.review.reuseExistingBaseline, true);
});
