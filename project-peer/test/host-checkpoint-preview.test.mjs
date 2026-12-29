import assert from "node:assert/strict";
import fs from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { once } from "node:events";
import { execFile, spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { cp, mkdir, readFile, readdir, rename, unlink, writeFile } from "node:fs/promises";
import path from "node:path";
import { promisify } from "node:util";
import { fileURLToPath, pathToFileURL } from "node:url";
import test from "node:test";
import { previewHostCheckpoint } from "../src/host-checkpoint-preview.mjs";
import { prepareWindowsHostCheckpointInSlot, reviewWindowsHostCheckpointInSlot, createWindowsHostReadinessRoundInSlot, reviewWindowsHostReadinessInSlot, exportWindowsHostCheckpointInSlot } from "../src/host-private-checkpoint.mjs";
import { loadLaunchSettings } from "../src/launch-settings.mjs";
import { buildManifest } from "../src/manifest.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { sha256 } from "../src/hash.mjs";
import { generateIdentity, signText } from "../src/identity.mjs";
import { unityProjectDescriptorFromBaseline } from "../src/unity-project-descriptor.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const cliPath = fileURLToPath(new URL("../src/host-checkpoint-preview-cli.mjs", import.meta.url));
const runProcess = promisify(execFile);

async function fixture(t, extraAssets = {}, dependencies = {}) {
  const root = await temporaryRoot("teamforge-host-preview-");
  t.after(() => cleanup(root));
  const source = path.join(root, "Source");
  const managedRoot = path.join(root, "Managed");
  const projectUuid = randomUUID();
  const projectId = "fixture-host-preview";
  await createUnityProject(source, {
    assetFiles: { "Assets/Change.txt": "before", "Assets/Remove.txt": "old", "Assets/Stable.txt": "keep", ...extraAssets }, dependencies,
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

async function runCli(options, env = {}) {
  const { stdout, stderr } = await runProcess(process.execPath, [cliPath, ...options], {
    env: { ...process.env, PRIVATE_TEST_CODE: "SYNTHETIC_PRIVATE_TEST_CODE", PRIVATE_TEST_KEY: "missing-private-fixture-key", ...env },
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

test("Host preview accepts long file lists and refuses one that cannot be published", { timeout: 30_000 }, async t => {
  const d = await fixture(t);
  const managedBefore = await treeSnapshot(d.managedRoot);
  const sourceDescriptorBefore = await readFile(d.sourcePath);
  const fileCount = 5_632;
  const assets = path.join(d.source, "Assets");
  for (let offset = 0; offset < fileCount; offset += 64) {
    await Promise.all(Array.from({ length: 64 }, (_, index) =>
      writeFile(path.join(assets, "Open_" + String(offset + index).padStart(4, "0") + "x".repeat(176) + ".txt"), "")));
  }
  // More than Guests from before the compact list can read.
  const fitting = await runCli(cliOptions(d.input));
  assert.equal(fitting.state, "preview_ready");
  assert.equal(fitting.review.added, fileCount);
  assert.equal(fitting.review.requiresCompactGuest, true);
  assert.deepEqual(await treeSnapshot(d.managedRoot), managedBefore);
  assert.deepEqual(await readFile(d.sourcePath), sourceDescriptorBefore);

  // Model an asset whose parts alone overfill the list, without reserving disk space.
  const model = path.join(d.root, "model-size.mjs");
  await writeFile(model, `import fs from "node:fs/promises"; import { syncBuiltinESMExports } from "node:module";
    const lstat = fs.lstat;
    fs.lstat = async (file, ...args) => {
      const info = await lstat(file, ...args);
      if (file === ${JSON.stringify(path.join(assets, "Change.txt"))} && args[0]?.bigint) info.size = 256n * 1024n * 1024n * 1024n;
      return info;
    };
    syncBuiltinESMExports();`);
  const reply = await runCli(cliOptions(d.input), { NODE_OPTIONS: `--import=${pathToFileURL(model)}` });
  assert.equal(reply.state, "needs_action");
  assert.equal(reply.failure.rawCode, "metadata_too_large");
  assert.match(reply.failure.message, /file list/iu);
  assert(!Object.hasOwn(reply, "review"));
  assert(!JSON.stringify(reply).includes(assets));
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

test("Host private checkpoint stores the next signed revision without changing live Host files", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  const prepare = (extra = {}) => preparePrivateHostCheckpoint(d.input,
    { directory, maxChunkBytes: 256 * 1024, ...extra });
  await assert.rejects(prepare(), { code: "checkpoint_no_saved_changes" });
  assert.deepEqual(await readdir(directory), []);
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "locally saved changes");
  const snapshot = await treeSnapshot(d.root);
  await assert.rejects(prepare({ maxChunkBytes: 1 }), { code: "checkpoint_storage_budget" });
  assert.deepEqual(await treeSnapshot(d.root), snapshot);
  await assert.rejects(prepare({ directory: d.source }), { code: "invalid_checkpoint_directory" });
  const attempts = await Promise.allSettled([prepare(), prepare()]);
  const accepted = attempts.filter(result => result.status === "fulfilled");
  assert.equal(accepted.length, 1);
  assert.equal(attempts.find(result => result.status === "rejected").reason.code, "checkpoint_slot_occupied");
  const result = accepted[0].value;
  assert.equal(result.shared, false);
  assert.equal(result.revision, 2);
  const record = JSON.parse(await readFile(path.join(directory, "candidate.json"), "utf8"));
  assert.equal(record.descriptor.ownerKeyId, d.approved.ownerKeyId);
  assert.equal(record.descriptor.manifestHash, result.manifestHash);
  assert.deepEqual((await treeSnapshot(d.root)).filter(([name]) => !name.startsWith("Private/")), snapshot);
  await assert.rejects(prepare(), { code: "checkpoint_slot_occupied" });
});

test("Host private checkpoint cannot sign without the existing owner key or exact approved pin", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  const options = { directory, maxChunkBytes: 256 * 1024 };
  await assert.rejects(preparePrivateHostCheckpoint({ ...d.input, revision: 2 }, options),
    { code: "host_checkpoint_stale" });
  await unlink(d.ownerPath);
  await assert.rejects(preparePrivateHostCheckpoint(d.input, options), { code: "identity_load_failed" });
  assert.deepEqual(await readdir(directory), []);
});

test("Private checkpoint exact readback is read-only and rejects stale authority and chunk damage", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, readPrivateHostCheckpoint, recoverPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const { ChunkStore } = await import("../src/content-store.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "next local revision");
  const prepared = await preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: 1_000_000 });
  const opts = { directory, expectedManifestHash: prepared.manifestHash, expectedDescriptorHash: prepared.descriptorHash };
  const recordPath = path.join(directory, "candidate.json");
  const record = JSON.parse(await readFile(recordPath, "utf8"));
  const good = await treeSnapshot(d.root);
  assert.deepEqual(await readPrivateHostCheckpoint(d.input, opts), prepared);
  assert.deepEqual(await treeSnapshot(d.root), good);
  await assert.rejects(readPrivateHostCheckpoint(d.input, { ...opts, expectedDescriptorHash: "0".repeat(64) }),
    { code: "invalid_checkpoint_record" });
  const link = path.join(d.root, "Link");
  await fs.symlink(directory, link);
  await assert.rejects(readPrivateHostCheckpoint(d.input, { ...opts, directory: link }));
  await unlink(link);
  await writeFile(d.approvedPath, JSON.stringify({ ...d.approved, baselineRevision: 2 }));
  const stale = await treeSnapshot(d.root);
  await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "host_checkpoint_stale" });
  await assert.rejects(recoverPrivateHostCheckpoint(d.input, { directory }), { code: "host_checkpoint_stale" });
  assert.deepEqual(await treeSnapshot(d.root), stale);
  await writeFile(d.approvedPath, JSON.stringify(d.approved));
  const chunk = record.manifest.files.find(file => file.path === "Assets/Change.txt").chunks[0];
  const store = new ChunkStore(path.join(directory,"chunks"));
  await writeFile(store.pathForHash(chunk.hash), Buffer.alloc(chunk.size, 0x41));
  const damaged = await treeSnapshot(d.root);
  await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "invalid_stored_chunk" });
  await assert.rejects(recoverPrivateHostCheckpoint(d.input, { directory }), { code: "invalid_stored_chunk" });
  assert.deepEqual(await treeSnapshot(d.root), damaged);
  assert.deepEqual(damaged.filter(([name]) => !name.startsWith("Private/")), good.filter(([name]) => !name.startsWith("Private/")));
});

test("private read and recovery reject a hardlinked candidate without modifying either name", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, readPrivateHostCheckpoint, recoverPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "exact B");
  const prepared = await preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: 1_000_000 });
  const opts = { directory, expectedManifestHash: prepared.manifestHash, expectedDescriptorHash: prepared.descriptorHash };
  const record = path.join(directory, "candidate.json");
  const alias = path.join(d.root, "candidate-alias.json");
  const bytes = await readFile(record);
  await fs.link(record, alias);
  assert.equal((await fs.lstat(record)).nlink, 2);
  await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "invalid_checkpoint_record" });
  await assert.rejects(recoverPrivateHostCheckpoint(d.input, { directory }), { code: "invalid_checkpoint_record" });
  assert.deepEqual(await readFile(record), bytes);
  assert.deepEqual(await readFile(alias), bytes);
  assert.equal((await fs.lstat(record)).nlink, 2);
  await unlink(alias);
  assert.deepEqual(await readPrivateHostCheckpoint(d.input, opts), prepared);
});

test("private metadata read rejects a hardlink introduced after open", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, readPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "exact B");
  const prepared = await preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: 1_000_000 });
  const opts = { directory, expectedManifestHash: prepared.manifestHash, expectedDescriptorHash: prepared.descriptorHash };
  const record = path.join(directory, "candidate.json");
  const alias = path.join(d.root, "late-alias.json");
  const bytes = await readFile(record);
  let linked = false;
  const realOpen = fs.open;
  fs.open = async (...args) => {
    const handle = await realOpen(...args);
    if (!linked && args[0] === record) {
      linked = true;
      await fs.link(record, alias);
    }
    return handle;
  };
  syncBuiltinESMExports();
  try {
    await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "invalid_checkpoint_record" });
  } finally {
    fs.open = realOpen;
    syncBuiltinESMExports();
  }
  assert.equal(linked, true);
  assert.deepEqual(await readFile(alias), bytes);
  assert.deepEqual(await readFile(record), bytes);
  await unlink(alias);
  assert.deepEqual(await readPrivateHostCheckpoint(d.input, opts), prepared);
});

test("private candidate refuses a linked or non-private chunk despite its correct hash", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, readPrivateHostCheckpoint, recoverPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "exact candidate B bytes");
  const prepared = await preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: 1_000_000 });
  const opts = { directory, expectedManifestHash: prepared.manifestHash, expectedDescriptorHash: prepared.descriptorHash };
  const record = JSON.parse(await readFile(path.join(directory, "candidate.json"), "utf8"));
  const chunk = record.manifest.files.find(file => file.path === "Assets/Change.txt").chunks[0];
  const filename = path.join(directory, "chunks", chunk.hash.slice(0, 2), chunk.hash);
  const bytes = await readFile(filename);
  const alias = path.join(d.root, "aliased-chunk");
  await fs.link(filename, alias);
  await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "invalid_stored_chunk" });
  await assert.rejects(recoverPrivateHostCheckpoint(d.input, { directory }), { code: "invalid_stored_chunk" });
  assert.deepEqual(await readFile(filename), bytes);
  assert.deepEqual(await readFile(alias), bytes);
  await unlink(alias);
  await fs.chmod(filename, 0o640);
  await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "invalid_stored_chunk" });
  await fs.chmod(filename, 0o600);
  await fs.chmod(path.dirname(filename), 0o750);
  await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "invalid_stored_chunk" });
  await fs.chmod(path.dirname(filename), 0o700);
  // Introduce an alias after the pathname check but before the handle
  // is examined. The private policy must check the opened inode as well.
  let linked = false;
  const realOpen = fs.open;
  fs.open = async (...args) => {
    const handle = await realOpen(...args);
    if (!linked && args[0] === filename) {
      linked = true;
      await fs.link(filename, alias);
    }
    return handle;
  };
  syncBuiltinESMExports();
  try {
    await assert.rejects(readPrivateHostCheckpoint(d.input, opts), { code: "invalid_stored_chunk" });
  } finally {
    fs.open = realOpen;
    syncBuiltinESMExports();
  }
  assert.equal(linked, true);
  assert.deepEqual(await readFile(alias), bytes);
  await unlink(alias);
  assert.deepEqual(await readPrivateHostCheckpoint(d.input, opts), prepared);
});

test("Unconfirmed commit surfaces its expected hashes for exact readback", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, readPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  await writeFile(path.join(d.source,"Assets","Change.txt"), "next local revision");
  const originalRename = fs.rename;
  let recovery;
  try {
    fs.rename = async (...args) => {
      await originalRename(...args);
      if (args[1] === path.join(directory, "candidate.json")) throw new Error("synthetic post-rename acknowledgment failure");
    };
    syncBuiltinESMExports();
    await assert.rejects(preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: 1_000_000 }), error => {
      assert.equal(error.code, "checkpoint_commit_unconfirmed");
      recovery = error.recovery;
      return true;
    });
  } finally {
    fs.rename = originalRename;
    syncBuiltinESMExports();
  }
  const before = await treeSnapshot(d.root);
  const recovered = await readPrivateHostCheckpoint(d.input, { directory, ...recovery });
  assert.equal(recovered.manifestHash, recovery.expectedManifestHash);
  assert.equal(recovered.descriptorHash, recovery.expectedDescriptorHash);
  assert.equal(recovered.shared, false);
  assert.deepEqual(await treeSnapshot(d.root), before);
});

test("private CLI reports bounded counts against the candidate, not the approved baseline", { skip: process.platform !== "linux" }, async t => {
  const d = await fixture(t);
  const home = path.join(d.root, "IsolatedHome");
  await mkdir(home, { mode: 0o700 });
  const args = cliOptions(d.input);
  const run = options => runCli(options, { HOME: home });
  const asset = name => path.join(d.source, "Assets", name);
  await writeFile(asset("edited-sentinel.txt"), "same-size FIRST");
  await writeFile(asset("removed-sentinel.txt"), "candidate only");
  const candidate = await run(["prepare-private", ...args, "--max-chunk-bytes", "262144"]);
  assert.equal(candidate.state, "prepared_locally");

  await writeFile(asset("edited-sentinel.txt"), "same-size LATER");
  await fs.unlink(asset("removed-sentinel.txt"));
  await writeFile(asset("added-sentinel.txt"), "current only");
  await writeFile(asset("another-sentinel.txt"), "current only again");
  const beforeCheck = await treeSnapshot(d.root);
  const pins = [...args, "--candidate-manifest-hash", candidate.manifestHash,
    "--candidate-descriptor-hash", candidate.descriptorHash];
  const result = await run(["check-private-current", ...pins]);
  assert.equal(result.state, "needs_action");
  assert.equal(result.failure.rawCode, "checkpoint_source_differs");
  assert.deepEqual(result.failure.fileDelta, { added: 2, changed: 1, deleted: 1 });
  assert.doesNotMatch(JSON.stringify(result), /-sentinel\.txt|same-size|current only|candidate only/u);
  assert.deepEqual(await run(["read-private", ...pins]), candidate);
  assert.deepEqual(await treeSnapshot(d.root), beforeCheck);
  const wrongPin = [...pins.slice(0, -1), "f".repeat(64)];
  const unverified = await run(["check-private-current", ...wrongPin]);
  assert.equal(unverified.failure.rawCode, "invalid_checkpoint_record");
  assert.equal(Object.hasOwn(unverified.failure, "fileDelta"), false);
});

test("explicit private CLI verifies exact candidate in a separate process without changing Host files", { skip: process.platform !== "linux" }, async t => {
  const d = await fixture(t);
  const home = path.join(d.root, "IsolatedHome");
  await mkdir(home, { mode: 0o700 });
  const args = cliOptions(d.input);
  const run = options => runCli(options, { HOME: home });
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "new saved version");
  const original = await treeSnapshot(d.root);
  const preview = await run(args);
  assert.equal(preview.state, "preview_ready");
  assert.deepEqual(await treeSnapshot(d.root), original);
  const wrong = await run(["prepare-private", ...args, "--private-directory", d.source, "--max-chunk-bytes", "8192"]);
  assert.equal(wrong.state, "needs_action");
  assert.deepEqual(await treeSnapshot(d.root), original);
  const oversized = await run(["prepare-private", ...args, "--max-chunk-bytes", "1073741825"]);
  assert.equal(oversized.state, "needs_action");
  assert.deepEqual(await treeSnapshot(d.root), original);
  const uuidIndex = args.indexOf("--project-uuid") + 1;
  const noncanonical = [...args];
  noncanonical[uuidIndex] = "not-a-canonical-uuid";
  const invalid = await run(["prepare-private", ...noncanonical, "--max-chunk-bytes", "262144"]);
  assert.equal(invalid.failure.rawCode, "invalid_host_checkpoint_request");
  assert.deepEqual(await treeSnapshot(d.root), original);
  const beforePrepare = await run(["check-private-current", ...args,
    "--candidate-manifest-hash", "a".repeat(64), "--candidate-descriptor-hash", "b".repeat(64)]);
  assert.equal(beforePrepare.state, "needs_action");
  assert.deepEqual(await treeSnapshot(d.root), original); // A check does not create the private slot.
  const prepare = ["prepare-private", ...args, "--max-chunk-bytes", "262144"];
  const candidate = await run(prepare);
  assert.equal(candidate.state, "prepared_locally");
  assert.equal(candidate.shared, false);
  assert.equal(candidate.revision, 2);
  const read = ["read-private", ...args, "--candidate-manifest-hash", candidate.manifestHash,
    "--candidate-descriptor-hash", candidate.descriptorHash];
  const complete = await treeSnapshot(d.root);
  assert.deepEqual(await run(read), candidate);
  assert.deepEqual(await run(["recover-private", ...args]), { ...candidate, state: "recovered_locally" });
  assert.equal((await run(["recover-private", ...read.slice(1)])).state, "needs_action");
  const check = ["check-private-current", ...read.slice(1)];
  assert.deepEqual(await run(check), { ...candidate, state: "source_matches_candidate" });
  assert.equal((await run(["check-private-current", ...args])).state, "needs_action");
  const wrongHash = [...check];
  wrongHash[wrongHash.indexOf("--candidate-descriptor-hash") + 1] = "a".repeat(64);
  assert.equal((await run(wrongHash)).failure.rawCode, "invalid_checkpoint_record");
  const file = path.join(d.source, "Assets", "Change.txt");
  await writeFile(file, "new saved VERSION");  // Same length, changed bytes, unchanged r1 descriptor.
  const laterSave = await treeSnapshot(d.root);
  assert.deepEqual(await run(read), candidate);  // Historical receipt remains readable.
  assert.equal((await run(check)).failure.rawCode, "checkpoint_source_differs");
  assert.deepEqual(await treeSnapshot(d.root), laterSave);
  await writeFile(file, "new saved version");
  assert.deepEqual(await treeSnapshot(d.root), complete);
  assert.equal((await run(prepare)).failure.rawCode, "checkpoint_slot_occupied");
  assert.deepEqual(complete.filter(([name]) => !name.startsWith("IsolatedHome/")), original);
  const privateRoot = path.join(home, ".local", "state", "teamforge-private-checkpoints");
  assert.equal((await fs.stat(privateRoot)).mode & 0o077, 0);
  assert.equal((await fs.stat(path.join(privateRoot, d.baseline.projectUuid))).mode & 0o077, 0);
  await fs.chmod(privateRoot, 0o755);
  assert.equal((await run(read)).failure.rawCode, "invalid_checkpoint_directory");
  await fs.chmod(privateRoot, 0o700);
  assert.deepEqual(await treeSnapshot(d.root), complete);
});

for (const afterCommit of [false, true]) test(
  afterCommit ? "A real interruption after private commit preserves a readable candidate" :
    "A real interrupted private prepare safely retries without claiming unmarked data", { skip: process.platform !== "linux" }, async t => {
  const peerModule = new URL("../src/host-private-checkpoint.mjs", import.meta.url).href;
  const { preparePrivateHostCheckpoint, readPrivateHostCheckpoint } = await import(peerModule);
  const d = await fixture(t);
  const home = path.join(d.root, "Private");
  const directory = afterCommit ? path.join(home, ".local", "state",
    "teamforge-private-checkpoints", d.baseline.projectUuid) : home;
  await mkdir(directory, { mode: 0o700, recursive: true });
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "saved version after initial baseline");
  const options = { directory, maxChunkBytes: 1_000_000 };
  const chunkPath = path.join(directory, "chunks");
  await mkdir(chunkPath, { mode: 0o700 });
  await writeFile(path.join(chunkPath, "unrelated.txt"), "do not claim");
  const unmarked = await treeSnapshot(d.root);
  await assert.rejects(preparePrivateHostCheckpoint(d.input, options), { code: "checkpoint_slot_occupied" });
  assert.deepEqual(await treeSnapshot(d.root), unmarked);
  await fs.rm(chunkPath, { recursive: true });
  const before = await treeSnapshot(d.root);
  const controlled = `
    import fs from "node:fs/promises";
    import { syncBuiltinESMExports } from "node:module";
    const [moduleName, raw, opts, stage] = process.argv.slice(1);
    const options = JSON.parse(opts);
    const rename = fs.rename;
    fs.rename = async (from, to) => {
      await rename(from, to);
      if (stage === "committed" ? to === options.directory + "/candidate.json" :
          to.startsWith(options.directory + "/chunks/")) {
        process.stdout.write("checkpoint stage reached\\n");
        await new Promise(resolve => setTimeout(resolve, 15000));
      }
    };
    syncBuiltinESMExports();
    const { preparePrivateHostCheckpoint } = await import(moduleName);
    await preparePrivateHostCheckpoint(JSON.parse(raw), options);
  `;
  const child = spawn(process.execPath, ["--input-type=module", "-e", controlled, peerModule,
    JSON.stringify(d.input), JSON.stringify(options), afterCommit ? "committed" : "staging"], { stdio: ["ignore", "pipe", "pipe"] });
  t.after(() => child.kill("SIGKILL"));
  const closed = once(child, "close");
  let diagnostics = "";
  child.stderr.on("data", bytes => { diagnostics += String(bytes); });
  let timer;
  try {
    await new Promise((resolve, reject) => {
      let seen = "";
      child.stdout.on("data", bytes => {
        seen += String(bytes);
        if (seen.includes("checkpoint stage reached\n")) resolve();
      });
      closed.then(() => reject(new Error("Child stopped early: " + diagnostics)), reject);
      timer = setTimeout(() => reject(new Error("Child did not reach the expected checkpoint stage")), 8_000);
    });
  } finally { clearTimeout(timer); }
  await assert.rejects(preparePrivateHostCheckpoint(d.input, options), { code: "checkpoint_slot_occupied" });
  assert.equal(await fs.stat(path.join(directory, ".prepare-chunks.json")).then(x => x.isFile()), true);
  const candidatePath = path.join(directory, "candidate.json");
  if (!afterCommit) await assert.rejects(readFile(candidatePath), { code: "ENOENT" });
  child.kill("SIGKILL");
  const [exitCode, signalName] = await closed;
  assert.equal(exitCode, null);
  assert.equal(signalName, "SIGKILL");
  if (afterCommit) {
    const snapshot = await treeSnapshot(d.root);
    const recovered = await runCli(["recover-private", ...cliOptions(d.input)], { HOME: home });
    assert.equal(recovered.state, "recovered_locally");
    assert.equal(recovered.shared, false);
    assert.equal(recovered.revision, 2);
    const { manifestHash: expectedManifestHash, descriptorHash: expectedDescriptorHash } = recovered;
    assert.deepEqual(await readPrivateHostCheckpoint(d.input, { directory, expectedManifestHash,
      expectedDescriptorHash }), { state: "prepared_locally", shared: false, revision: 2,
      manifestHash: expectedManifestHash, descriptorHash: expectedDescriptorHash });
    assert.deepEqual(await treeSnapshot(d.root), snapshot);
    await assert.rejects(preparePrivateHostCheckpoint(d.input, options), { code: "checkpoint_slot_occupied" });
    // Retry may reclaim the stale outer lock, but not the candidate or chunks.
    const lockRelative = path.relative(d.root, path.join(directory, ".prepare.lock")).split(path.sep).join("/");
    assert.deepEqual(await treeSnapshot(d.root), snapshot.filter(([name]) => name !== lockRelative));
    assert.deepEqual(snapshot.filter(([name]) => !name.startsWith("Private/")),
      before.filter(([name]) => !name.startsWith("Private/")));
    return;
  }
  const unexpected = path.join(chunkPath, "unexpected.txt");
  await writeFile(unexpected, "unrelated data in an interrupted staging slot");
  const interrupted = await treeSnapshot(d.root);
  await assert.rejects(preparePrivateHostCheckpoint(d.input, options), { code: "checkpoint_slot_occupied" });
  assert.deepEqual(await treeSnapshot(d.root), interrupted.filter(([name]) => name !== "Private/.prepare.lock"));
  await fs.unlink(unexpected);
  const result = await preparePrivateHostCheckpoint(d.input, options);
  assert.equal(result.shared, false);
  assert.equal(result.revision, 2);
  const readback = await readPrivateHostCheckpoint(d.input, { directory, expectedManifestHash: result.manifestHash,
    expectedDescriptorHash: result.descriptorHash });
  assert.deepEqual(readback, result);
  await assert.rejects(preparePrivateHostCheckpoint(d.input, options), { code: "checkpoint_slot_occupied" });
  assert.deepEqual((await treeSnapshot(d.root)).filter(([name]) => !name.startsWith("Private/")), before);
});


// Logical Host preparation test adapter. Real Windows helper/ACL/lock
// qualification is separately in the packaged Windows Launcher test.
function windowsIntentFixture() {
  const records=new Map(),stages=new Map(),chunks=new Map();
  let writes=0,failChunk=false,failSeal=false,afterWrite,afterSeal;
  function client() {return {
    async acquirePrepareLease(){},
    async readCheckpointRecord(kind){return records.has(kind)?Buffer.from(records.get(kind)):null;},
    async writePrepareIntent(stage,bytes){stages.set(stage,Buffer.from(bytes));},
    async sealPrepareIntent(stage,bytes){assert.deepEqual(stages.get(stage),bytes);assert.equal(records.has("intent"),false);records.set("intent",Buffer.from(bytes));},
    async read(stage){return Buffer.from(stages.get(stage));},
    async putChunk(hash,bytes){writes++;assert.equal(sha256(bytes),hash);chunks.set(hash,Buffer.from(bytes));if(afterWrite){const mutate=afterWrite;afterWrite=undefined;await mutate();}if(failChunk){failChunk=false;throw Error("simulated interrupted write");}},
    async readChunk(hash,size){const bytes=chunks.get(hash);assert.equal(bytes.length,size);return Buffer.from(bytes);},
    async writeStage(stage,bytes){stages.set(stage,Buffer.from(bytes));},
    async seal(stage,bytes){assert.deepEqual(stages.get(stage),bytes);assert.equal(records.has("candidate"),false);records.set("candidate",Buffer.from(bytes));if(afterSeal){const mutate=afterSeal;afterSeal=undefined;await mutate();}if(failSeal){failSeal=false;throw Error("simulated lost acknowledgement");}},
  };}
  return {client,records,chunks,writes:()=>writes,interruptChunk(){failChunk=true;},loseSeal(){failSeal=true;},afterNextWrite(mutate){afterWrite=mutate;},afterNextSeal(mutate){afterSeal=mutate;}};
}
test("Windows Host preparation pins exact saved B before chunks, refuses changed source and resumes identical B",async t=>{
  const d=await fixture(t);const f=windowsIntentFixture();
  const changed=path.join(d.source,"Assets","Change.txt");
  await writeFile(changed,"candidate B");
  const original=await treeSnapshot(d.root);
  const prepare=()=>prepareWindowsHostCheckpointInSlot(d.input,{client:f.client(),maxChunkBytes:8*1024*1024});
  f.interruptChunk();
  await assert.rejects(prepare(),/simulated interrupted write/);
  assert.ok(f.records.has("intent"));assert.equal(f.records.has("candidate"),false);
  const intended=Buffer.from(f.records.get("intent"));const writes=f.writes();
  await writeFile(changed,"different saved content");
  await assert.rejects(prepare(),{code:"checkpoint_slot_occupied"});
  assert.equal(f.writes(),writes);assert.deepEqual(f.records.get("intent"),intended);
  await writeFile(changed,"candidate B");
  const result=await prepare();
  assert.equal(result.state,"prepared_locally");assert.equal(result.shared,false);assert.equal(result.revision,2);
  assert.deepEqual(f.records.get("candidate"),intended);assert.deepEqual(await treeSnapshot(d.root),original);
  const before=f.writes();const recovered=await prepare();
  assert.deepEqual(recovered,{...result,state:"recovered_locally"});assert.equal(f.writes(),before);
});
test("Windows Host preparation reconciles only exact committed B after a lost seal reply",async t=>{
  const d=await fixture(t);const f=windowsIntentFixture();
  await writeFile(path.join(d.source,"Assets","Change.txt"),"B");
  const before=await treeSnapshot(d.root);
  const prepare=()=>prepareWindowsHostCheckpointInSlot(d.input,{client:f.client(),maxChunkBytes:8*1024*1024});
  f.loseSeal();
  let expected;
  await assert.rejects(prepare(),error=>{assert.equal(error.code,"checkpoint_commit_unconfirmed");expected=error.recovery;return true;});
  const recovered=await prepare();
  assert.equal(recovered.state,"recovered_locally");
  assert.equal(recovered.manifestHash,expected.expectedManifestHash);
  assert.equal(recovered.descriptorHash,expected.expectedDescriptorHash);
  assert.deepEqual(await treeSnapshot(d.root),before);
  const corrupt=Buffer.from(f.records.get("candidate"));corrupt[0]^=1;f.records.set("candidate",corrupt);
  const writes=f.writes();
  await assert.rejects(prepare(),{code:"checkpoint_slot_occupied"});assert.equal(f.writes(),writes);
});

test("Windows prepare cannot add a chunk introduced after the immutable intent",async t=>{
  const d=await fixture(t);const f=windowsIntentFixture();
  const changed=path.join(d.source,"Assets","Stable.txt");
  await writeFile(path.join(d.source,"Assets","Change.txt"),"B");
  // The first content write is on another file; replace a later saved file.
  f.afterNextWrite(()=>writeFile(changed,"late unexpected source bytes"));
  await assert.rejects(prepareWindowsHostCheckpointInSlot(d.input,{client:f.client(),maxChunkBytes:8*1024*1024}));
  const intent=JSON.parse(f.records.get("intent"));
  const allowed=new Set(intent.manifest.files.flatMap(file=>file.chunks.map(chunk=>chunk.hash)));
  assert.ok(f.chunks.size>0);
  assert.ok([...f.chunks.keys()].every(hash=>allowed.has(hash)));
  assert.equal(f.records.has("candidate"),false);
  assert.equal(await readFile(changed,"utf8"),"late unexpected source bytes");
});

test("Windows candidate remains private but is not recovered after published A changes at the seal boundary",async t=>{
  const d=await fixture(t);const f=windowsIntentFixture();
  await writeFile(path.join(d.source,"Assets","Change.txt"),"B");
  const prepare=()=>prepareWindowsHostCheckpointInSlot(d.input,{client:f.client(),maxChunkBytes:8*1024*1024});
  f.afterNextSeal(()=>writeFile(d.approvedPath,JSON.stringify({...d.approved,baselineRevision:2})));
  await assert.rejects(prepare(),{code:"checkpoint_commit_unconfirmed"});
  assert.ok(f.records.has("candidate"));const record=Buffer.from(f.records.get("candidate"));
  const writes=f.writes();
  await assert.rejects(prepare(),{code:"host_checkpoint_stale"});
  assert.equal(f.writes(),writes);assert.deepEqual(f.records.get("candidate"),record);
  assert.equal(JSON.parse(await readFile(d.approvedPath,"utf8")).baselineRevision,2);
});

test("exact private candidate review is bound to B and rejects a later C save", { skip: process.platform !== "linux" }, async t => {
  const d = await fixture(t);
  const home = path.join(d.root, "IsolatedHome");
  await mkdir(home, { mode: 0o700 });
  const run = options => runCli(options, { HOME: home });
  const args = cliOptions(d.input);
  await writeFile(path.join(d.source, "Assets", "New.cs"), "class New {}");
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "reviewed B");
  await unlink(path.join(d.source, "Assets", "Remove.txt"));
  const prepared = await run(["prepare-private", ...args, "--max-chunk-bytes", "262144"]);
  assert.equal(prepared.state, "prepared_locally");
  const pins = [...args, "--candidate-manifest-hash", prepared.manifestHash,
    "--candidate-descriptor-hash", prepared.descriptorHash];
  const snapshot = await treeSnapshot(d.root);
  const review = await run(["review-private", ...pins]);
  assert.equal(review.state, "private_review_ready");
  assert.equal(review.shared, false);
  assert.deepEqual(review.baseline, d.baseline);
  assert.deepEqual(review.candidate, { revision: 2, manifestHash: prepared.manifestHash, descriptorHash: prepared.descriptorHash });
  assert.equal(review.review.added, 1);
  assert.equal(review.review.changed, 1);
  assert.equal(review.review.deleted, 1);
  assert.deepEqual(review.review.addedPreview, ["Assets/New.cs"]);
  assert.equal(review.assetReview.codeFiles, 1);
  assert.deepEqual(await treeSnapshot(d.root), snapshot);
  const wrong = await run(["review-private", ...pins.slice(0, -1), "f".repeat(64)]);
  assert.equal(wrong.failure.rawCode, "invalid_checkpoint_record");
  assert.equal(wrong.review, undefined);
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "later C");
  const staleSnapshot = await treeSnapshot(d.root);
  const stale = await run(["review-private", ...pins]);
  assert.equal(stale.failure.rawCode, "checkpoint_source_differs");
  assert.deepEqual(stale.failure.fileDelta, { added: 0, changed: 1, deleted: 0 });
  assert.equal(stale.review, undefined);
  assert.deepEqual(await run(["read-private", ...pins]), prepared);
  assert.deepEqual(await treeSnapshot(d.root), staleSnapshot);
  // Review must not expose a report if the signed candidate is damaged.
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "reviewed B");
  const directory = path.join(home, ".local", "state", "teamforge-private-checkpoints", d.input.projectUuid);
  const record = JSON.parse(await readFile(path.join(directory, "candidate.json"), "utf8"));
  const chunk = record.manifest.files.find(file => file.path === "Assets/New.cs").chunks[0];
  await writeFile(path.join(directory, "chunks", chunk.hash.slice(0, 2), chunk.hash), Buffer.alloc(chunk.size, 0x41));
  const damagedSnapshot = await treeSnapshot(d.root);
  const damaged = await run(["review-private", ...pins]);
  assert.equal(damaged.failure.rawCode, "invalid_stored_chunk");
  assert.equal(damaged.review, undefined);
  assert.deepEqual(await treeSnapshot(d.root), damagedSnapshot);
});

test("private checkpoint chunk budget counts stored content once across identical files", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const { uniqueManifestChunks } = await import("../src/manifest.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  await mkdir(directory, { mode: 0o700 });
  const bytes = Buffer.alloc(128 * 1024, 0x5a);
  await writeFile(path.join(d.source, "Assets", "Twin1.bin"), bytes);
  await writeFile(path.join(d.source, "Assets", "Twin2.bin"), bytes);
  const approved = await new ProjectPeerEngine({ managedRoot: d.managedRoot }).loadPublication({
    projectId: d.launch.projectId, manifestHash: d.baseline.manifestHash, descriptorHash: d.baseline.descriptorHash,
    requireApproved: true,
  });
  const { manifest } = await buildManifest({ projectRoot: d.source, projectUuid: d.input.projectUuid,
    baselineRevision: 2, chunkSize: approved.manifest.chunkSize, store: { put() {} } });
  const unique = [...uniqueManifestChunks(manifest)];
  const budget = unique.reduce((sum, chunk) => sum + chunk.size, 0);
  assert.ok(budget < manifest.totalBytes);
  await assert.rejects(preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: budget - 1 }),
    { code: "checkpoint_storage_budget" });
  assert.deepEqual(await readdir(directory), []);
  const result = await preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: budget });
  assert.equal(result.state, "prepared_locally");
  assert.equal(result.manifestHash, manifest.manifestHash);
  const stored = (await treeSnapshot(directory)).filter(([name]) => /^chunks\/[a-f0-9]{2}\/[a-f0-9]{64}$/u.test(name));
  assert.equal(stored.length, unique.length);
});

test("explicit private attempt slots keep stale B while C is prepared and separately reviewed", { skip: process.platform !== "linux" }, async t => {
  const d = await fixture(t);
  const home = path.join(d.root, "IsolatedHome");
  await mkdir(home, { mode: 0o700 });
  const run = options => runCli(options, { HOME: home });
  const base = cliOptions(d.input);
  const source = path.join(d.source, "Assets", "Change.txt");
  await writeFile(source, "B saved");
  const b = await run(["prepare-private", ...base, "--max-chunk-bytes", "262144"]);
  assert.equal(b.state, "prepared_locally");
  const bPins = [...base, "--candidate-manifest-hash", b.manifestHash, "--candidate-descriptor-hash", b.descriptorHash];
  const slot = randomUUID();
  await writeFile(source, "C saved");
  const c = await run(["prepare-private", ...base, "--candidate-slot", slot, "--max-chunk-bytes", "262144"]);
  assert.equal(c.state, "prepared_locally");
  assert.equal(c.slotId, slot);
  assert.equal(c.revision, 2);
  assert.notEqual(c.descriptorHash, b.descriptorHash);
  const cPins = [...base, "--candidate-slot", slot, "--candidate-manifest-hash", c.manifestHash, "--candidate-descriptor-hash", c.descriptorHash];
  const snapshot = await treeSnapshot(d.root);
  assert.deepEqual(await run(["read-private", ...bPins]), b);
  assert.equal((await run(["review-private", ...bPins])).failure.rawCode, "checkpoint_source_differs");
  const review = await run(["review-private", ...cPins]);
  assert.equal(review.state, "private_review_ready");
  assert.equal(review.slotId, slot);
  assert.equal(review.candidate.descriptorHash, c.descriptorHash);
  assert.deepEqual(await run(["recover-private", ...base, "--candidate-slot", slot]), { ...c, state: "recovered_locally" });
  assert.equal((await run(["read-private", ...cPins.filter((_, index) => index !== base.length && index !== base.length + 1)])).failure.rawCode, "invalid_checkpoint_record");
  assert.equal((await run(["prepare-private", ...base, "--candidate-slot", slot, "--max-chunk-bytes", "262144"])).failure.rawCode, "checkpoint_slot_occupied");
  assert.equal((await run(["prepare-private", ...base, "--candidate-slot", "../escape", "--max-chunk-bytes", "262144"])).state, "needs_action");
  assert.deepEqual(await treeSnapshot(d.root), snapshot);
});

test("private attempt slots refuse redirected ancestors and never write outside the managed private home", { skip: process.platform !== "linux" }, async t => {
  const d = await fixture(t);
  const home = path.join(d.root, "IsolatedHome");
  await mkdir(home, { mode: 0o700 });
  const run = options => runCli(options, { HOME: home });
  const args = cliOptions(d.input);
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "B");
  assert.equal((await run(["prepare-private", ...args, "--max-chunk-bytes", "262144"])).state, "prepared_locally");
  const projectSlot = path.join(home, ".local", "state", "teamforge-private-checkpoints", d.input.projectUuid);
  const outside = path.join(d.root, "Outside");
  await mkdir(outside, { mode: 0o700 });
  await writeFile(path.join(outside, "sentinel"), "keep");
  await fs.symlink(outside, path.join(projectSlot, "attempts"));
  const result = await run(["prepare-private", ...args, "--candidate-slot", randomUUID(), "--max-chunk-bytes", "262144"]);
  assert.equal(result.state, "needs_action");
  assert.deepEqual(await readdir(outside), ["sentinel"]);
  assert.equal(await readFile(path.join(outside, "sentinel"), "utf8"), "keep");
});

test("reviewed private B exports an exact inactive bundle without changing A, and rejects stale or unsafe export", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, exportPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const { validateDescriptor } = await import("../src/descriptor.mjs");
  const { validateManifest, uniqueManifestChunks } = await import("../src/manifest.mjs");
  const { ChunkStore } = await import("../src/content-store.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root, "Private");
  const outputParent = path.join(d.root, "Bundles");
  await mkdir(directory, { mode: 0o700 });
  await mkdir(outputParent, { mode: 0o700 });
  await writeFile(path.join(d.source, "Assets", "Change.txt"), "reviewed B");
  const prepared = await preparePrivateHostCheckpoint(d.input, { directory, maxChunkBytes: 1_000_000 });
  const options = { directory, expectedManifestHash: prepared.manifestHash, expectedDescriptorHash: prepared.descriptorHash };
  const output = path.join(outputParent, "B");
  const unchanged = await treeSnapshot(d.root);
  await assert.rejects(exportPrivateHostCheckpoint(d.input, { ...options, bundleRoot: path.join(directory,"nested") }),
    { code: "invalid_checkpoint_directory" });
  await assert.rejects(exportPrivateHostCheckpoint(d.input, { ...options, bundleRoot: path.join(d.source,"nested") }),
    { code: "invalid_checkpoint_directory" });
  await assert.rejects(exportPrivateHostCheckpoint(d.input, { ...options, bundleRoot: output, expectedDescriptorHash: "f".repeat(64) }),
    { code: "invalid_checkpoint_record" });
  assert.deepEqual(await treeSnapshot(d.root), unchanged);
  const exported = await exportPrivateHostCheckpoint(d.input, { ...options, bundleRoot: output });
  assert.equal(exported.state, "private_candidate_exported");
  assert.equal(exported.shared, false);
  assert.equal(exported.editorResumePermitted, false);
  const record = JSON.parse(await readFile(path.join(directory,"candidate.json"), "utf8"));
  const descriptor = JSON.parse(await readFile(path.join(output,"descriptor.json"), "utf8"));
  const manifest = JSON.parse(await readFile(path.join(output,"manifest.json"), "utf8"));
  assert.deepEqual(descriptor, record.descriptor);
  assert.deepEqual(manifest, record.manifest);
  validateDescriptor(descriptor, { trustedOwnerKeyId: d.approved.ownerKeyId, expectedManifestHash: prepared.manifestHash });
  validateManifest(manifest, { expectedProjectUuid: d.input.projectUuid, expectedManifestHash: prepared.manifestHash });
  const store = new ChunkStore(path.join(output, "chunks"));
  const source = new ChunkStore(path.join(directory, "chunks"));
  for (const {hash, size} of uniqueManifestChunks(manifest)) assert.deepEqual(await store.read(hash,size), await source.read(hash,size));
  assert.deepEqual((await readdir(output)).sort(), ["chunks","descriptor.json","manifest.json"]);
  assert.deepEqual((await treeSnapshot(d.root)).filter(([name]) => !name.startsWith("Bundles/B")), unchanged);
  const complete = await treeSnapshot(d.root);
  await assert.rejects(exportPrivateHostCheckpoint(d.input, { ...options, bundleRoot: output }), { code: "checkpoint_bundle_occupied" });
  assert.deepEqual(await treeSnapshot(d.root), complete);
  await writeFile(path.join(d.source,"Assets","Change.txt"), "saved C");
  const stale = await treeSnapshot(d.root);
  await assert.rejects(exportPrivateHostCheckpoint(d.input, { ...options, bundleRoot: path.join(outputParent,"stale") }), { code:"checkpoint_source_differs" });
  assert.deepEqual(await treeSnapshot(d.root), stale);
  await writeFile(path.join(d.source,"Assets","Change.txt"), "reviewed B");
  const chunk = manifest.files.find(file => file.path === "Assets/Change.txt").chunks[0];
  await writeFile(source.pathForHash(chunk.hash), Buffer.alloc(chunk.size, 0x42));
  const damaged = await treeSnapshot(d.root);
  await assert.rejects(exportPrivateHostCheckpoint(d.input, { ...options, bundleRoot: path.join(outputParent,"damaged") }), { code:"invalid_stored_chunk" });
  assert.deepEqual(await treeSnapshot(d.root), damaged);
});

// Real Guest storage fixture; do not conflate staging with activation.
test("offline candidate stages on an established Guest while preserving A and refuses mismatched trust", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, exportPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const { stagePrivateGuestCandidate } = await import("../src/private-transition-bundle.mjs");
  const { prepareGuestDestination } = await import("../src/guest-destination.mjs");
  const { prepareGuestStateRoot } = await import("../src/guest-state.mjs");
  const { writeGuestTrustPin } = await import("../src/guest-trust.mjs");
  const { ManagedProjectStore } = await import("../src/managed-project.mjs");
  const { ChunkStore } = await import("../src/content-store.mjs");
  const { loadStoredPublication } = await import("../src/stored-publication.mjs");
  const { writePublicationMetadata } = await import("../src/publication-metadata.mjs");
  const d = await fixture(t, {}, { "com.eunsung.teamforge": "0.5.1" });
  const projectId = d.launch.projectId, projectUuid = d.input.projectUuid;
  const hostA = await loadStoredPublication({ managedRoot: d.managedRoot, projectId, projectUuid, requireApproved: true });
  const guestRoot = path.join(d.root, "Guest");
  const stateRoot = path.join(d.root, "Launcher");
  await prepareGuestDestination({ destinationRoot: guestRoot, expectedProject: { projectId, projectUuid } });
  const guestEngine = new ProjectPeerEngine({ managedRoot: guestRoot });
  await guestEngine.ensureProject({ projectId, projectUuid });
  const state = await prepareGuestStateRoot({ stateRoot, destinationRoot: guestRoot });
  const managed = new ManagedProjectStore({ managedRoot: guestRoot, projectUuid, chunkStore: hostA.store });
  const active = await managed.activate({ descriptor: hostA.descriptor, manifest: hostA.manifest,
    requireLaunchableProject: true, trustApproval: async () => true });
  await writePublicationMetadata(path.join(managed.metadataRoot,"descriptors",hostA.descriptor.descriptorHash+".json"),hostA.descriptor);
  await writePublicationMetadata(path.join(managed.metadataRoot,"manifests",hostA.manifest.manifestHash+".json"),hostA.manifest);
  await writeFile(path.join(active.activePath,"Assets","Change.txt"), "Guest unpublished A edit");
  await writeFile(path.join(d.source,"Assets","Change.txt"), "Host B");
  const directory = path.join(d.root,"Private");
  const bundleRoot = path.join(d.root,"Bundle");
  await mkdir(directory,{mode:0o700});
  const prepared = await preparePrivateHostCheckpoint(d.input,{directory,maxChunkBytes:1_000_000});
  await exportPrivateHostCheckpoint(d.input,{directory,expectedManifestHash:prepared.manifestHash,expectedDescriptorHash:prepared.descriptorHash,bundleRoot});
  const request = { managedRoot:guestRoot,stateRoot,bundleRoot,previousDescriptorHash:hostA.descriptor.descriptorHash,
    candidateDescriptorHash:prepared.descriptorHash,candidateManifestHash:prepared.manifestHash };
  const noTrust = await treeSnapshot(guestRoot);
  await assert.rejects(stagePrivateGuestCandidate(request), {code:"checkpoint_guest_conflict"});
  assert.deepEqual(await treeSnapshot(guestRoot),noTrust);
  await writeGuestTrustPin(state.guestRoot,hostA.descriptor);
  const stateBefore = await treeSnapshot(stateRoot);
  await assert.rejects(stagePrivateGuestCandidate({...request,previousDescriptorHash:"0".repeat(64)}),{code:"checkpoint_guest_conflict"});
  await assert.rejects(stagePrivateGuestCandidate({...request,candidateDescriptorHash:"f".repeat(64)}),{code:"invalid_checkpoint_record"});
  assert.deepEqual(await treeSnapshot(guestRoot),noTrust);
  const staged = await stagePrivateGuestCandidate(request);
  assert.equal(staged.state,"private_candidate_staged");
  assert.equal(staged.editorResumePermitted,false);
  assert.equal(staged.shared,false);
  assert.equal(await readFile(path.join(staged.stagingPath,"project","Assets","Change.txt"),"utf8"),"Host B");
  assert.equal(await readFile(path.join(active.activePath,"Assets","Change.txt"),"utf8"),"Guest unpublished A edit");
  assert.equal((await managed.validatedCurrent()).descriptorHash,hostA.descriptor.descriptorHash);
  const unchangedGuest = (await treeSnapshot(guestRoot)).filter(([name]) => !name.startsWith(path.relative(guestRoot,staged.stagingPath)));
  assert.deepEqual(unchangedGuest,noTrust);
  assert.deepEqual(await treeSnapshot(stateRoot),stateBefore);
  await assert.rejects(loadStoredPublication({managedRoot:guestRoot,projectId,projectUuid,
    manifestHash:prepared.manifestHash,descriptorHash:prepared.descriptorHash,requireApproved:true}), {code:"baseline_not_approved"});
  const bundleManifest = JSON.parse(await readFile(path.join(bundleRoot,"manifest.json"),"utf8"));
  // Windows native transport uses a single canonical envelope and the same
  // content-addressed chunks. A synthetic portable transport here exercises
  // the actual Guest materializer without claiming Windows ACL evidence.
  const envelopeRoot=path.join(d.root,"PortableEnvelope");
  await mkdir(envelopeRoot,{mode:0o700});
  await cp(path.join(bundleRoot,"chunks"),path.join(envelopeRoot,"chunks"),{recursive:true});
  const envelopePath=path.join(envelopeRoot,"candidate.json");
  const envelope={descriptor:JSON.parse(await readFile(path.join(bundleRoot,"descriptor.json"),"utf8")),manifest:bundleManifest};
  await writeFile(envelopePath,JSON.stringify({...envelope,privateHostPin:"not-transportable"}),{mode:0o600});
  const envelopeRequest={...request,bundleRoot:envelopeRoot,bundleFormat:"envelope-v1",projectId,projectUuid};
  await assert.rejects(stagePrivateGuestCandidate(envelopeRequest),{code:"invalid_checkpoint_record"});
  await writeFile(envelopePath,JSON.stringify(envelope));
  await assert.rejects(stagePrivateGuestCandidate({...envelopeRequest,projectId:"different"}),{code:"invalid_checkpoint_record"});
  await assert.rejects(stagePrivateGuestCandidate({...envelopeRequest,projectUuid:randomUUID()}),{code:"invalid_checkpoint_record"});
  await assert.rejects(stagePrivateGuestCandidate({...envelopeRequest,bundleFormat:"unsupported"}),{code:"invalid_checkpoint_record"});
  // Never guess the format or accept the envelope via a split-mode fallback.
  await assert.rejects(stagePrivateGuestCandidate({...envelopeRequest,bundleFormat:"split"}));
  const fromEnvelope=await stagePrivateGuestCandidate(envelopeRequest);
  assert.equal(fromEnvelope.editorResumePermitted,false);
  assert.equal(fromEnvelope.manifestHash,prepared.manifestHash);
  assert.equal(await readFile(path.join(fromEnvelope.stagingPath,"project","Assets","Change.txt"),"utf8"),"Host B");
  const {inspectPrivateGuestCandidate}=await import("../src/private-transition-bundle.mjs");
  const reread=await inspectPrivateGuestCandidate({...envelopeRequest,stageId:fromEnvelope.stageId});
  assert.deepEqual([reread.savedCandidateMatches,reread.commitPermitted],[true,false]);
  assert.equal((await managed.validatedCurrent()).descriptorHash,hostA.descriptor.descriptorHash);
  assert.equal(await readFile(path.join(active.activePath,"Assets","Change.txt"),"utf8"),"Guest unpublished A edit");
  assert.deepEqual(await treeSnapshot(stateRoot),stateBefore);
  const chunk = bundleManifest.files.find(file=>file.path==="Assets/Change.txt").chunks[0];
  const bundleStore = new ChunkStore(path.join(bundleRoot,"chunks"));
  await writeFile(bundleStore.pathForHash(chunk.hash), Buffer.alloc(chunk.size,0x41));
  await assert.rejects(stagePrivateGuestCandidate(request),{code:"invalid_stored_chunk"});
  assert.equal((await managed.validatedCurrent()).descriptorHash,hostA.descriptor.descriptorHash);
  assert.equal(await readFile(path.join(active.activePath,"Assets","Change.txt"),"utf8"),"Guest unpublished A edit");
  assert.equal(await readFile(path.join(staged.stagingPath,"project","Assets","Change.txt"),"utf8"),"Host B");
});


test("development export CLI emits only pinned bundle identity, not local path or signing material", { skip: process.platform !== "linux" }, async t => {
  const d = await fixture(t);
  const home = path.join(d.root,"IsolatedHome");
  await mkdir(home,{mode:0o700});
  const run = options => runCli(options,{HOME:home});
  const args = cliOptions(d.input);
  const output = path.join(d.root,"PRIVATE_LOCAL_FIXTURE_bundle");
  await writeFile(path.join(d.source,"Assets","Change.txt"),"reviewed B");
  const prepared = await run(["prepare-private",...args,"--max-chunk-bytes","262144"]);
  const pins = [...args,"--candidate-manifest-hash",prepared.manifestHash,"--candidate-descriptor-hash",prepared.descriptorHash];
  const exported = await run(["export-private",...pins,"--bundle-root",output]);
  assert.deepEqual(exported,{state:"private_candidate_exported",shared:false,editorResumePermitted:false,revision:2,
    manifestHash:prepared.manifestHash,descriptorHash:prepared.descriptorHash});
  assert.deepEqual((await readdir(output)).sort(),["chunks","descriptor.json","manifest.json"]);
  const occupied = await run(["export-private",...pins,"--bundle-root",output]);
  assert.equal(occupied.failure.rawCode,"checkpoint_bundle_occupied");
});


test("export interrupted by a later Host save leaves no complete bundle descriptor", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, exportPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const { ChunkStore } = await import("../src/content-store.mjs");
  const d = await fixture(t);
  const directory = path.join(d.root,"Private");
  const bundleRoot = path.join(d.root,"Interrupted");
  await mkdir(directory,{mode:0o700});
  await writeFile(path.join(d.source,"Assets","Change.txt"),"candidate B");
  const prepared = await preparePrivateHostCheckpoint(d.input,{directory,maxChunkBytes:1_000_000});
  const opts = {directory,bundleRoot,expectedManifestHash:prepared.manifestHash,expectedDescriptorHash:prepared.descriptorHash};
  const originalPut = ChunkStore.prototype.put;
  let modified = false;
  ChunkStore.prototype.put = async function(...args) {
    const value = await originalPut.apply(this,args);
    if (!modified && this.root === path.join(bundleRoot,"chunks")) {
      modified = true;
      await writeFile(path.join(d.source,"Assets","Change.txt"),"new C written during export");
    }
    return value;
  };
  try {
    await assert.rejects(exportPrivateHostCheckpoint(d.input,opts),{code:"checkpoint_source_differs"});
  } finally { ChunkStore.prototype.put = originalPut; }
  assert.equal(modified,true);
  assert.equal((await readdir(bundleRoot)).includes("descriptor.json"),false);
  assert.equal(JSON.parse(await readFile(d.approvedPath,"utf8")).descriptorHash,d.approved.descriptorHash);
  assert.equal(JSON.parse(await readFile(path.join(directory,"candidate.json"),"utf8")).descriptor.descriptorHash,prepared.descriptorHash);
  // A new correctly reviewed bundle has no permission to overwrite a prior
  // interrupted directory, even if the source is reverted to exact B.
  await writeFile(path.join(d.source,"Assets","Change.txt"),"candidate B");
  await assert.rejects(exportPrivateHostCheckpoint(d.input,opts),{code:"checkpoint_bundle_occupied"});
});


// The handed-off copy requires a new exact readback, not the previous green
// status or a stale stage identifier.
test("inactive stage readiness checks every saved byte and rejects stale metadata or missing empty folders", { skip: process.platform !== "linux" }, async t => {
  const { preparePrivateHostCheckpoint, exportPrivateHostCheckpoint } = await import("../src/host-private-checkpoint.mjs");
  const { stagePrivateGuestCandidate, inspectPrivateGuestCandidate } = await import("../src/private-transition-bundle.mjs");
  const { prepareGuestDestination } = await import("../src/guest-destination.mjs");
  const { prepareGuestStateRoot } = await import("../src/guest-state.mjs");
  const { writeGuestTrustPin } = await import("../src/guest-trust.mjs");
  const { ManagedProjectStore } = await import("../src/managed-project.mjs");
  const { loadStoredPublication } = await import("../src/stored-publication.mjs");
  const { writePublicationMetadata } = await import("../src/publication-metadata.mjs");
  const d=await fixture(t,{},{"com.eunsung.teamforge":"0.5.1"});
  const projectId=d.launch.projectId, projectUuid=d.input.projectUuid;
  const hostA=await loadStoredPublication({managedRoot:d.managedRoot,projectId,projectUuid,requireApproved:true});
  const guestRoot=path.join(d.root,"Guest"), stateRoot=path.join(d.root,"Launcher");
  await prepareGuestDestination({destinationRoot:guestRoot,expectedProject:{projectId,projectUuid}});
  await new ProjectPeerEngine({managedRoot:guestRoot}).ensureProject({projectId,projectUuid});
  const state=await prepareGuestStateRoot({stateRoot,destinationRoot:guestRoot});
  const managed=new ManagedProjectStore({managedRoot:guestRoot,projectUuid,chunkStore:hostA.store});
  const active=await managed.activate({descriptor:hostA.descriptor,manifest:hostA.manifest,requireLaunchableProject:true,trustApproval:async()=>true});
  await writePublicationMetadata(path.join(managed.metadataRoot,"descriptors",hostA.descriptor.descriptorHash+".json"),hostA.descriptor);
  await writePublicationMetadata(path.join(managed.metadataRoot,"manifests",hostA.manifest.manifestHash+".json"),hostA.manifest);
  await writeGuestTrustPin(state.guestRoot,hostA.descriptor);
  await writeFile(path.join(active.activePath,"Assets","Change.txt"),"A dirty");
  await writeFile(path.join(d.source,"Assets","Change.txt"),"B new");
  await writeFile(path.join(d.source,"Assets","Empty.meta"),"fileFormatVersion: 2\nguid: 06060606060606060606060606060606\nfolderAsset: yes\n");
  const directory=path.join(d.root,"Private"),bundleRoot=path.join(d.root,"Bundle");
  await mkdir(directory,{mode:0o700});
  const candidate=await preparePrivateHostCheckpoint(d.input,{directory,maxChunkBytes:1000000});
  await exportPrivateHostCheckpoint(d.input,{directory,bundleRoot,expectedManifestHash:candidate.manifestHash,expectedDescriptorHash:candidate.descriptorHash});
  const request={managedRoot:guestRoot,stateRoot,bundleRoot,previousDescriptorHash:hostA.descriptor.descriptorHash,
    candidateManifestHash:candidate.manifestHash,candidateDescriptorHash:candidate.descriptorHash};
  const staged=await stagePrivateGuestCandidate(request);
  const exact={...request,projectId,projectUuid,stageId:staged.stageId};
  await rename(bundleRoot,path.join(d.root,"RemovedTransport"));
  const allBefore=await treeSnapshot(guestRoot);
  const ready=await inspectPrivateGuestCandidate(exact);
  assert.equal(ready.savedCandidateMatches,true);
  assert.equal(ready.editorResumePermitted,false);
  assert.equal(ready.commitPermitted,false);
  assert.deepEqual(await treeSnapshot(guestRoot),allBefore);
  await assert.rejects(inspectPrivateGuestCandidate({...exact,stageId:"../outside"}),{code:"invalid_checkpoint_record"});
  const stagedRoot=path.join(staged.stagingPath,"project");
  const empty=path.join(stagedRoot,"Assets","Empty");
  await fs.rmdir(empty);
  await assert.rejects(inspectPrivateGuestCandidate(exact),{code:"active_revision_exists"});
  await mkdir(empty);
  const changed=path.join(stagedRoot,"Assets","Change.txt");
  await writeFile(changed,"Changed B");
  await assert.rejects(inspectPrivateGuestCandidate(exact),{code:"active_revision_exists"});
  await writeFile(changed,"B new");
  const statusPath=path.join(staged.stagingPath,"status.json");
  const status=JSON.parse(await readFile(statusPath,"utf8"));
  await writeFile(statusPath,JSON.stringify({...status,manifestHash:"0".repeat(64)}));
  await assert.rejects(inspectPrivateGuestCandidate(exact),{code:"checkpoint_guest_conflict"});
  await writeFile(statusPath,JSON.stringify(status));
  assert.equal((await inspectPrivateGuestCandidate(exact)).savedCandidateMatches,true);
  assert.equal((await managed.validatedCurrent()).descriptorHash,hostA.descriptor.descriptorHash);
  assert.equal(await readFile(path.join(active.activePath,"Assets","Change.txt"),"utf8"),"A dirty");
});

test("Windows read-only review rejects absent, corrupt, stale or wrongly selected candidate",async t=>{
  const d=await fixture(t),f=windowsIntentFixture();
  const changed=path.join(d.source,"Assets","Change.txt");
  await writeFile(changed,"B");
  const prepare=()=>prepareWindowsHostCheckpointInSlot(d.input,{client:f.client(),maxChunkBytes:8*1024*1024});
  const candidate=await prepare();
  const options={expectedManifestHash:candidate.manifestHash,expectedDescriptorHash:candidate.descriptorHash};
  const review=(overrides={})=>reviewWindowsHostCheckpointInSlot(d.input,{client:f.client(),...options,...overrides});
  const before=await treeSnapshot(d.root),writes=f.writes();
  const read=await review();
  assert.equal(read.state,"private_review_ready");
  assert.equal(read.commitPermitted,false);assert.equal(read.editorResumePermitted,false);
  assert.deepEqual(read.candidate,{revision:2,manifestHash:candidate.manifestHash,descriptorHash:candidate.descriptorHash});
  assert.deepEqual(read.fileDelta,{added:0,changed:1,deleted:0});
  await assert.rejects(review({expectedDescriptorHash:"a".repeat(64)}),{code:"invalid_checkpoint_record"});
  const original=f.records.get("candidate");
  f.records.delete("candidate");
  await assert.rejects(review(),{code:"invalid_checkpoint_record"});
  f.records.set("candidate",original);
  const forged=JSON.parse(original);
  forged.descriptor.baselineSignature="A".repeat(88);
  const corrupt=Buffer.from(JSON.stringify(forged));
  f.records.set("candidate",corrupt);f.records.set("intent",corrupt);
  await assert.rejects(review(),{code:"invalid_baseline_signature"});
  f.records.set("candidate",original);f.records.set("intent",original);
  const [hash,bytes]=[...f.chunks][0];
  const invalid=Buffer.from(bytes);invalid[0]^=1;f.chunks.set(hash,invalid);
  await assert.rejects(review(),{code:"checkpoint_content_changed"});
  f.chunks.set(hash,bytes);
  await writeFile(changed,"C");
  await assert.rejects(review(),{code:"checkpoint_source_differs"});
  await writeFile(changed,"B");
  assert.deepEqual(await review(),read);
  assert.deepEqual(await treeSnapshot(d.root),before);assert.equal(f.writes(),writes);
  assert.deepEqual(f.records.get("candidate"),original);
  await writeFile(d.approvedPath,JSON.stringify({...d.approved,baselineRevision:2}));
  await assert.rejects(review(),{code:"host_checkpoint_stale"});
  assert.equal(f.writes(),writes);
});

test("Windows Host readiness uses verified candidate, full independent roster and exact signed round without authority",async t=>{
  const d=await fixture(t),f=windowsIntentFixture();
  const changed=path.join(d.source,"Assets","Change.txt");
  await writeFile(changed,"reviewed candidate B");
  const candidate=await prepareWindowsHostCheckpointInSlot(d.input,{client:f.client(),maxChunkBytes:8*1024*1024});
  const options={client:f.client(),expectedManifestHash:candidate.manifestHash,expectedDescriptorHash:candidate.descriptorHash};
  const ids=[generateIdentity("Test one"),generateIdentity("Test two")];
  const expectedRoster=ids.map((id,i)=>({participantId:"guest-"+i,keyId:id.keyId,publicKey:id.publicKey,stageId:randomUUID()}));
  const before=await treeSnapshot(d.root),writes=f.writes();
  const challenge=await createWindowsHostReadinessRoundInSlot(d.input,options,expectedRoster);
  assert.equal(challenge.body.candidateDescriptorHash,candidate.descriptorHash);
  assert.equal(challenge.body.previousDescriptorHash,d.input.descriptorHash);
  // Test-only independently signed receipt fixtures; not a staged Guest audit.
  const receipts=expectedRoster.map((p,i)=>{
    const body={kind:"teamforge-private-readiness-receipt-v1",roundHash:sha256(JSON.stringify(challenge.body)),
      participantId:p.participantId,keyId:p.keyId,stageId:p.stageId,savedCandidateMatches:true};
    return {...body,signature:signText(ids[i],JSON.stringify(body))};
  });
  const proof={challenge,expectedRoster,expectedRoundId:challenge.body.roundId,receipts};
  const review=(p=proof)=>reviewWindowsHostReadinessInSlot(d.input,options,p);
  const result=await review();
  assert.deepEqual(result,{state:"private_readiness_receipts_match",roundId:challenge.body.roundId,participants:2,
    commitPermitted:false,editorResumePermitted:false,hostSavedCandidateMatches:true});
  await assert.rejects(review({...proof,receipts:receipts.slice(0,1)}),{code:"private_readiness_invalid"});
  await assert.rejects(review({...proof,receipts:[receipts[0],{...receipts[1],stageId:randomUUID()}]}),{code:"private_readiness_invalid"});
  const newRound=await createWindowsHostReadinessRoundInSlot(d.input,options,expectedRoster);
  await assert.rejects(review({...proof,challenge:newRound,expectedRoundId:newRound.body.roundId}),{code:"private_readiness_invalid"});
  await writeFile(changed,"late saved C");
  await assert.rejects(review(),{code:"checkpoint_source_differs"});
  await assert.rejects(createWindowsHostReadinessRoundInSlot(d.input,options,expectedRoster),{code:"checkpoint_source_differs"});
  await writeFile(changed,"reviewed candidate B");
  assert.deepEqual(await review(),result);
  const summary=await reviewWindowsHostCheckpointInSlot(d.input,options);
  assert.equal(summary.review.changed,1);
  assert.ok(summary.assetReview);
  assert.deepEqual(await treeSnapshot(d.root),before);assert.equal(f.writes(),writes);
});

test("Windows explicit transport contains only signed metadata and verified chunks, retries exact B and refuses stale source",async t=>{
  const d=await fixture(t),f=windowsIntentFixture(),dest=windowsIntentFixture(),staleDest=windowsIntentFixture();
  const changed=path.join(d.source,"Assets","Change.txt");
  await writeFile(changed,"exported B");
  const a=await treeSnapshot(d.root);
  const prepared=await prepareWindowsHostCheckpointInSlot(d.input,{client:f.client(),maxChunkBytes:8*1024*1024});
  const source={client:f.client(),expectedManifestHash:prepared.manifestHash,expectedDescriptorHash:prepared.descriptorHash};
  const bundleId=randomUUID();
  const exportB=(target=dest,budget=8*1024*1024)=>exportWindowsHostCheckpointInSlot(d.input,source,{client:target.client(),bundleId,maxChunkBytes:budget});
  await assert.rejects(exportB(dest,1),{code:"checkpoint_storage_budget"});
  const intent=Buffer.from(dest.records.get("intent"));
  assert.equal(dest.records.has("candidate"),false);
  const ready=await exportB();
  assert.deepEqual([ready.state,ready.shared,ready.commitPermitted,ready.editorResumePermitted],["private_candidate_exported",false,false,false]);
  const record=JSON.parse(dest.records.get("candidate"));
  assert.deepEqual(Object.keys(record).sort(),["descriptor","manifest"]);
  assert.equal(record.descriptor.descriptorHash,prepared.descriptorHash);
  assert.equal(record.manifest.manifestHash,prepared.manifestHash);
  assert.deepEqual(dest.records.get("candidate"),intent);
  assert.equal(Object.hasOwn(record,"launchSettingsDigest"),false);
  const writes=dest.writes();
  assert.deepEqual(await exportB(),ready);assert.equal(dest.writes(),writes);
  // The copy may retain incomplete private data after an external save,
  // but cannot expose a complete envelope for those stale inputs.
  staleDest.afterNextWrite(()=>writeFile(changed,"source changed while copying"));
  await assert.rejects(exportB(staleDest));
  assert.equal(staleDest.records.has("candidate"),false);
  await assert.rejects(exportB(),{code:"checkpoint_source_differs"});
  await writeFile(changed,"exported B");
  const [hash,data]=[...dest.chunks][0],wrong=Buffer.from(data);wrong[0]^=1;dest.chunks.set(hash,wrong);
  await assert.rejects(exportB(),{code:"checkpoint_content_changed"});
  dest.chunks.set(hash,data);
  assert.deepEqual(await exportB(),ready);
  const late=windowsIntentFixture();
  late.afterNextSeal(()=>writeFile(changed,"late save after bundle seal"));
  await assert.rejects(exportB(late),error=>{
    assert.equal(error.code,"checkpoint_bundle_commit_unconfirmed");
    assert.deepEqual(error.recovery,{bundleId,expectedManifestHash:prepared.manifestHash,expectedDescriptorHash:prepared.descriptorHash});
    return true;
  });
  assert.deepEqual(late.records.get("candidate"),intent);
  await assert.rejects(exportB(late),{code:"checkpoint_source_differs"});
  await writeFile(changed,"exported B");
  assert.deepEqual(await exportB(late),ready);
  assert.deepEqual(await treeSnapshot(d.root),a);
});


test("Windows close receipt refuses unconfirmed, forced or nongraceful A shutdown before storage access",async()=>{
  const {persistWindowsPrivateClosedA}=await import("../src/host-private-checkpoint.mjs");
  const exact={stopped:true,owned:true,graceful:true,forced:false,method:"private_pause_stop",exitCode:0,signal:null};
  for(const stop of [null,{...exact,stopped:false},{...exact,owned:false},{...exact,graceful:false},
    {...exact,forced:true},{...exact,method:"other"},{...exact,exitCode:1},{...exact,signal:"SIGTERM"}])
    assert.throws(()=>persistWindowsPrivateClosedA({}, {}, [],stop),{code:"private_closed_a_conflict"});
});

test("reviewed private CLI refuses same-count/same-name changed bytes and prepares only freshly reviewed B", { skip: process.platform !== "linux" }, async t => {
  const d = await fixture(t);
  const home = path.join(d.root, "Home");
  await mkdir(home, { mode: 0o700 });
  const args = cliOptions(d.input);
  const run = opts => runCli(opts, { HOME: home });
  const asset = path.join(d.source, "Assets", "Change.txt");
  const originalManaged = await treeSnapshot(d.managedRoot);
  assert.equal((await run(args)).reviewedManifestHash, undefined);
  await writeFile(asset, "B one");
  const first = await run(args);
  await writeFile(asset, "B two");
  const next = await run(args);
  assert.deepEqual(first.review, next.review);
  assert.match(first.reviewedManifestHash, /^[a-f0-9]{64}$/u);
  assert.notEqual(first.reviewedManifestHash, next.reviewedManifestHash);
  const cmd = ["prepare-reviewed-private", ...args, "--max-chunk-bytes", "262144"];
  for (const more of [[], ["--reviewed-manifest-hash", "bad"]])
    assert.equal((await run([...cmd, ...more])).state, "needs_action");
  assert.deepEqual(await readdir(home), []);
  const prepare = pin => run([...cmd, "--reviewed-manifest-hash", pin]);
  assert.equal((await prepare(first.reviewedManifestHash)).failure.rawCode, "checkpoint_review_changed");
  const slot = path.join(home, ".local/state/teamforge-private-checkpoints", d.baseline.projectUuid);
  assert.deepEqual(await readdir(slot), []);
  const prepared = await prepare(next.reviewedManifestHash);
  assert.equal(prepared.state, "prepared_locally");
  assert.equal(prepared.shared, false);
  assert.equal(prepared.manifestHash, next.reviewedManifestHash);
  const occupied = await treeSnapshot(slot);
  assert.equal((await prepare(first.reviewedManifestHash)).failure.rawCode, "checkpoint_slot_occupied");
  assert.deepEqual(await treeSnapshot(slot), occupied, "A conflicting review cannot modify the existing private candidate.");
  assert.deepEqual(await treeSnapshot(d.managedRoot), originalManaged);
  assert.deepEqual(JSON.parse(await readFile(d.sourcePath, "utf8")), d.sourceDescriptor);
});

test("Windows slot algorithm refuses a stale review before writing a private intent or chunks", async t => {
  const d = await fixture(t), f = windowsIntentFixture();
  const asset = path.join(d.source, "Assets", "Change.txt");
  await writeFile(asset, "reviewed B");
  const preview = await previewHostCheckpoint(d.input);
  const prepare = () => prepareWindowsHostCheckpointInSlot(
    { ...d.input, reviewedManifestHash: preview.reviewedManifestHash },
    { client: f.client(), maxChunkBytes: 262144 });
  await writeFile(asset, "modified B");
  await assert.rejects(prepare(), { code: "checkpoint_review_changed" });
  assert.equal(f.records.size, 0);
  assert.equal(f.writes(), 0);
  await writeFile(asset, "reviewed B");
  const prepared = await prepare();
  assert.equal(prepared.shared, false);
  assert.equal(prepared.manifestHash, preview.reviewedManifestHash);
  const occupied = new Map([...f.records].map(([name, bytes]) => [name, Buffer.from(bytes)]));
  const writes = f.writes();
  await writeFile(asset, "modified B");
  await assert.rejects(prepare(), { code: "checkpoint_review_changed" });
  assert.deepEqual(f.records, occupied, "Stale review cannot modify an occupied Windows candidate or intent.");
  assert.equal(f.writes(), writes);
});
