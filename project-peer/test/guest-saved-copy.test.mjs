import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import filesystem, { access, mkdir, readFile, readdir, realpath, rename, unlink, writeFile } from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { PassThrough } from "node:stream";
import path from "node:path";
import { promisify } from "node:util";
import test from "node:test";
import { copyGuestSavedProject, inspectLocalActive, recoverGuestSavedWork } from "../src/guest-recovery-action.mjs";
import { runGuestBridge } from "../src/guest-orchestrator-cli.mjs";
import { cleanup, temporaryRoot } from "./helpers.mjs";

async function bridgeCopy(frame, cancel = false) {
  const input = new PassThrough(), output = new PassThrough();
  let pending = "";
  const frames = [];
  output.on("data", chunk => {
    pending += chunk.toString("utf8");
    for (let newline; (newline = pending.indexOf("\n")) >= 0;) {
      const item = JSON.parse(pending.slice(0, newline));
      pending = pending.slice(newline + 1);
      frames.push(item);
      if (item.id === "copy" && ["complete", "error"].includes(item.event)) input.end();
    }
  });
  const deadline = setTimeout(() => input.end(), 60000);
  try {
    const run = runGuestBridge({ input, output });
    input.write([
      { id: "copy", type: "copy_saved_project", ...frame },
      { id: "receive", type: "start", managedRoot: frame.managedRoot, stateRoot: frame.stateRoot, invite: "{}" },
      { id: "health", type: "health" },
      ...(cancel ? [{ id: "cancel", type: "cancel_saved_work_recovery" }] : []),
    ].map(item => JSON.stringify(item) + "\n").join(""));
    await run;
  } finally { clearTimeout(deadline); input.end(); }
  assert.equal(frames.find(row => row.id === "receive")?.error?.code, "guest_operation_busy");
  assert.equal(frames.find(row => row.id === "health")?.result?.ready, true);
  if (cancel) assert.equal(frames.find(row => row.id === "cancel")?.result?.accepted, true);
  const terminal = frames.find(row => row.id === "copy" && ["complete", "error"].includes(row.event));
  assert.ok(terminal, "the actual bridge must correlate the copy request to a terminal result");
  return terminal;
}

// Use normal signed loopback A/B receives, not a synthetic descriptor or trust
// marker. Once received, all Seeds/Coordinator are off. Every mutation below
// is into a disposable fixture's local saved files or output parent.
test("explicit detached saved copy preserves the exact current or retained signed revision with no startup or join authority", { timeout: 120000 }, async t => {
  const parent = await temporaryRoot();
  t.after(() => cleanup(parent));
  const root = path.join(parent, "received");
  await promisify(execFile)(process.execPath, [path.resolve(import.meta.dirname, "../../launcher/tests/signed-guest-launch.mjs"), root]);
  const { approved, earlier, result: received } = JSON.parse(await readFile(path.join(root, "receipt.json")));
  const managedRoot = path.join(root, "Guest 작업"), stateRoot = path.join(root, "state");
  await mkdir(path.join(parent, "separate"));
  const outputParent = await realpath(path.join(parent, "separate"));
  const frame = { managedRoot, stateRoot, activePath: approved.activePath, outputParent };
  const current = approved.activePath;
  const meta = path.join(managedRoot, approved.projectUuid, "metadata");
  const pointer = path.join(meta, "current.json");
  const startup = path.join(meta, `startup-${path.basename(current)}.lock`);
  const currentBefore = await readFile(pointer);
  const originalMarker = "fixture uncertain startup";
  await writeFile(startup, originalMarker, { flag: "wx" });
  const handoffBefore = await readFile(received.handoffPath);
  const oldHandoffBefore = await readFile(earlier.result.handoffPath);
  const identity = path.join(current, "ProjectSettings", "TeamForgeProject.json");
  const identityBefore = await readFile(identity);
  const scene = path.join(current, "Assets", "Main.unity");
  const sceneMeta = scene + ".meta";
  const edited = Buffer.from("%YAML 1.1\nlocal saved Scene\n");
  const editedMeta = Buffer.concat([await readFile(sceneMeta), Buffer.from("# local importer setting\n")]);
  await writeFile(scene, edited); await writeFile(sceneMeta, editedMeta);
  await unlink(path.join(current, "Assets", "광장.unity"));
  await unlink(path.join(current, "Assets", "광장.unity.meta"));
  await mkdir(path.join(current, "Assets", "Local"));
  await writeFile(path.join(current, "Assets", "Local.meta"), "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\nfolderAsset: yes\n");
  await writeFile(path.join(current, "Assets", "Local", "New.txt"), "saved new asset\n");
  await writeFile(path.join(current, "Assets", "Local", "New.txt.meta"), "fileFormatVersion: 2\nguid: 22222222222222222222222222222222\n");
  await mkdir(path.join(current, "Assets", "Empty"));
  await writeFile(path.join(current, "Assets", "Empty.meta"), "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\nfolderAsset: yes\n");
  await mkdir(path.join(current, "Library")); await writeFile(path.join(current, "Library", "cache.bin"), "cache");
  await mkdir(path.join(current, "UserSettings")); await writeFile(path.join(current, "UserSettings", "Session.asset"), "local settings");
  await writeFile(path.join(current, "Assets", "credentials.json"), "{\"fixture\":true}");
  await writeFile(path.join(current, "Assets", "credentials.json.meta"), "fileFormatVersion: 2\nguid: 44444444444444444444444444444444\n");
  await writeFile(path.join(current, "outside-Unity-content.txt"), "not included in publication scope");
  const missing = file => assert.rejects(access(file), { code: "ENOENT" });
  const verifyOriginals = async () => {
    assert.deepEqual(await readFile(pointer), currentBefore);
    assert.equal(await readFile(startup, "utf8"), originalMarker);
    assert.deepEqual(await readFile(identity), identityBefore);
    assert.deepEqual(await readFile(received.handoffPath), handoffBefore);
    assert.deepEqual(await readFile(earlier.result.handoffPath), oldHandoffBefore);
    assert.deepEqual(await readFile(scene), edited); assert.deepEqual(await readFile(sceneMeta), editedMeta);
    assert.equal(await readFile(path.join(current, "Library", "cache.bin"), "utf8"), "cache");
    assert.equal(await readFile(path.join(current, "UserSettings", "Session.asset"), "utf8"), "local settings");
  };
  const results = [];
  await t.test("actual bridge current copy includes saved edits and no managed identity", async () => {
    const reply = await bridgeCopy(frame);
    assert.equal(reply.event, "complete", JSON.stringify(reply.error));
    const copy = reply.result;
    results.push(path.basename(copy.output));
    assert.deepEqual(Object.keys(copy).sort(), ["bytes", "files", "omittedImportedAssets", "output", "requiresUnityReview", "sourceDescriptorHash", "sourceRevision", "state"]);
    assert.equal(copy.state, "unvalidated_saved_copy"); assert.equal(copy.sourceRevision, 2);
    assert.equal(copy.sourceDescriptorHash, approved.descriptorHash);
    assert.equal(copy.requiresUnityReview, true);
    assert.equal(path.dirname(copy.output), outputParent);
    const candidate = path.join(copy.output, "candidate");
    const report = JSON.parse(await readFile(path.join(copy.output, "saved-copy.json")));
    assert.equal(report.sourceManifestHash, approved.manifestHash);
    assert.notEqual(report.snapshotManifestHash, approved.manifestHash);
    assert.equal(report.includesUnsavedChanges, false);
    assert.equal(report.savedUnityContentOnly, true);
    assert.equal(report.files, copy.files); assert.equal(report.bytes, copy.bytes);
    assert.ok(report.captureStorage.reusedSignedBytes > 0 && report.captureStorage.stagedBytes > 0);
    assert.ok(copy.omittedImportedAssets >= 1);
    assert.deepEqual(await readFile(path.join(candidate, "Assets", "Main.unity")), edited);
    assert.deepEqual(await readFile(path.join(candidate, "Assets", "Main.unity.meta")), editedMeta);
    for (const file of ["Assets/Local/New.txt", "Assets/Local/New.txt.meta", "Assets/Local.meta", "Assets/Empty.meta"])
      assert.deepEqual(await readFile(path.join(candidate, file)), await readFile(path.join(current, file)));
    assert.deepEqual(await readdir(path.join(candidate, "Assets", "Empty")), []);
    for (const file of ["Assets/광장.unity", "Assets/광장.unity.meta", "ProjectSettings/TeamForgeProject.json", "Library", "UserSettings", "Assets/credentials.json", "outside-Unity-content.txt"])
      await missing(path.join(candidate, file));
    await missing(path.join(copy.output, "temporary-chunks")); await missing(path.join(copy.output, "saved-copy.pending.json"));
    await verifyOriginals();
  });
  await t.test("retained A stays A; ordinary prior recovery still refuses current", async () => {
    await assert.rejects(recoverGuestSavedWork({ ...frame, previousProjectPath: current }, []), { code: "invalid_recovery_selection" });
    const stale = await copyGuestSavedProject({ ...frame, activePath: earlier.activePath }, []);
    results.push(path.basename(stale.output));
    assert.equal(stale.sourceRevision, 1); assert.equal(stale.sourceDescriptorHash, earlier.descriptorHash);
    assert.deepEqual(await readFile(path.join(stale.output, "candidate", "Assets", "Main.unity")), await readFile(earlier.saved));
    assert.deepEqual(await readFile(path.join(stale.output, "candidate", "Assets", "Main.unity.meta")), await readFile(earlier.saved + ".meta"));
    await missing(path.join(stale.output, "candidate", "Assets/Local/New.txt"));
    assert.equal((await inspectLocalActive(frame, [])).activePath, current);
    await verifyOriginals();
  });
  await t.test("invalid trust, unsigned path, swapped descriptor, destination and cancel refuse without completed output", async () => {
    const before = (await readdir(outputParent)).sort();
    await assert.rejects(copyGuestSavedProject({ ...frame, activePath: path.join(root, "host") }, []), { code: "local_open_unavailable" });
    await assert.rejects(copyGuestSavedProject({ ...frame, stateRoot: path.join(parent, "unapproved") }, []), { code: "local_open_unavailable" });
    const trust = path.join(stateRoot, "guest-core", "trust", approved.projectUuid + ".json");
    const trustBytes = await readFile(trust);
    const changed = JSON.parse(trustBytes); changed.ownerKeyId = "f".repeat(64);
    try { await writeFile(trust, JSON.stringify(changed)); await assert.rejects(copyGuestSavedProject(frame, []), { code: "local_open_unavailable" }); }
    finally { await writeFile(trust, trustBytes); }
    try { await writeFile(identity, await readFile(path.join(earlier.activePath, "ProjectSettings", "TeamForgeProject.json"))); await assert.rejects(copyGuestSavedProject(frame, [])); }
    finally { await writeFile(identity, identityBefore); }
    for (const target of [managedRoot, stateRoot, path.join(current, "Assets"), path.join(root, "host", "Assets")])
      await assert.rejects(copyGuestSavedProject({ ...frame, outputParent: target }, []), { code: "invalid_recovery_destination" });
    const cancelled = await bridgeCopy(frame, true);
    assert.equal(cancelled.event, "error"); assert.equal(cancelled.error.code, "download_cancelled");
    assert.ok(!JSON.stringify(cancelled).includes(parent));
    assert.deepEqual((await readdir(outputParent)).sort(), before);
    await verifyOriginals();
  });
  await t.test("normal Scene save during materialization refuses stale snapshot and cleans only its own staging", async () => {
    const before = (await readdir(outputParent)).sort();
    const previousOpen = filesystem.open;
    let changed = false, commits = 0;
    filesystem.open = async (file, ...args) => {
      if (!changed && typeof file === "string" && file.startsWith(outputParent + path.sep) && file.includes(path.sep + "candidate" + path.sep)) {
        changed = true;
        const replacement = path.join(current, "Assets", "new-save.tmp");
        await writeFile(replacement, "new saved Scene while copying\n");
        await rename(replacement, scene);
      }
      return previousOpen(file, ...args);
    };
    syncBuiltinESMExports();
    try {
      await assert.rejects(copyGuestSavedProject(frame, [], undefined, () => { commits++; }), { code: "saved_copy_source_changed" });
      assert.equal(changed, true); assert.equal(commits, 0);
      assert.equal(await readFile(scene, "utf8"), "new saved Scene while copying\n");
    } finally { filesystem.open = previousOpen; syncBuiltinESMExports(); await writeFile(scene, edited); }
    assert.deepEqual((await readdir(outputParent)).sort(), before);
    await verifyOriginals();
  });
  await t.test("unexpected report substitution refuses completion and does not delete replacement data", async () => {
    const before = new Set(await readdir(outputParent));
    const previousOpen = filesystem.open;
    let changed = false, commits = 0, pendingReport;
    filesystem.open = async (file, ...args) => {
      if (!changed && typeof file === "string" && file.startsWith(outputParent + path.sep) && file.endsWith("saved-copy.pending.json") && args[0] !== "wx") {
        changed = true;
        pendingReport = file;
        await writeFile(file, JSON.stringify({ fixture: "unexpected separate data" }));
      }
      return previousOpen(file, ...args);
    };
    syncBuiltinESMExports();
    try {
      await assert.rejects(copyGuestSavedProject(frame, [], undefined, () => { commits++; }), { code: "saved_copy_output_changed" });
      assert.equal(changed, true); assert.equal(commits, 0);
    } finally { filesystem.open = previousOpen; syncBuiltinESMExports(); }
    const added = (await readdir(outputParent)).filter(name => !before.has(name));
    assert.equal(added.length, 1);
    assert.equal(await readFile(pendingReport, "utf8"), JSON.stringify({ fixture: "unexpected separate data" }));
    await missing(path.join(outputParent, added[0], "saved-copy.json"));
    await verifyOriginals();
  });
  await t.test("unexpected ordinary directory or regular file ownership collision preserves the conflicting data", async () => {
    for (const kind of ["directory", "file"]) {
      const before = new Set(await readdir(outputParent));
      const previousMkdir = filesystem.mkdir, previousOpen = filesystem.open;
      let collidingFile, commits = 0;
      if (kind === "directory") {
        filesystem.mkdir = async (file, ...args) => {
          if (!collidingFile && typeof file === "string" && file.startsWith(outputParent + path.sep) && file.endsWith(path.sep + "candidate")) {
            await previousMkdir(file);
            collidingFile = path.join(file, "ordinary-user-sentinel.txt");
            await writeFile(collidingFile, "unrelated fixture data");
          }
          return previousMkdir(file, ...args);
        };
      } else {
        filesystem.open = async (file, ...args) => {
          if (!collidingFile && typeof file === "string" && file.startsWith(outputParent + path.sep) &&
              file.includes(path.sep + "candidate" + path.sep) && args[0] === "wx") {
            collidingFile = file;
            await writeFile(collidingFile, "unrelated fixture data", { flag: "wx" });
          }
          return previousOpen(file, ...args);
        };
      }
      syncBuiltinESMExports();
      try {
        await assert.rejects(copyGuestSavedProject(frame, [], undefined, () => { commits++; }), { code: "saved_copy_output_changed" });
        assert.ok(collidingFile); assert.equal(commits, 0);
      } finally { filesystem.mkdir = previousMkdir; filesystem.open = previousOpen; syncBuiltinESMExports(); }
      assert.equal(await readFile(collidingFile, "utf8"), "unrelated fixture data");
      const added = (await readdir(outputParent)).filter(name => !before.has(name));
      assert.equal(added.length, 1);
      await missing(path.join(outputParent, added[0], "saved-copy.json"));
      await verifyOriginals();
    }
  });
  await t.test("completion cannot replace an ordinary report created after the final check", async () => {
    const before = new Set(await readdir(outputParent));
    const previousLink = filesystem.link;
    let pendingReport, completedReport, commits = 0;
    const separateReport = JSON.stringify({ fixture: "independent ordinary report" });
    filesystem.link = async (from, to, ...args) => {
      if (typeof from === "string" && from.startsWith(outputParent + path.sep) && from.endsWith("saved-copy.pending.json")) {
        pendingReport = from; completedReport = to;
        assert.equal(commits, 1, "the ordinary collision must occur inside the final commit boundary");
        await writeFile(to, separateReport, { flag: "wx" });
      }
      return previousLink(from, to, ...args);
    };
    syncBuiltinESMExports();
    try {
      await assert.rejects(copyGuestSavedProject(frame, [], undefined, () => { commits++; }), { code: "saved_copy_output_changed" });
      assert.ok(pendingReport && completedReport);
    } finally { filesystem.link = previousLink; syncBuiltinESMExports(); }
    assert.equal(await readFile(completedReport, "utf8"), separateReport);
    await missing(pendingReport); // Only our verified pending report is retired.
    const added = (await readdir(outputParent)).filter(name => !before.has(name));
    assert.equal(added.length, 1);
    assert.deepEqual(await readFile(path.join(outputParent, added[0], "candidate", "Assets", "Main.unity")), edited);
    await verifyOriginals();
  });
  await t.test("storage without safe create-new report commits fails explicitly without an overwrite fallback", async () => {
    const previousLink = filesystem.link;
    let pendingReport, completedReport, commits = 0;
    filesystem.link = async (from, to, ...args) => {
      if (typeof from === "string" && from.startsWith(outputParent + path.sep) && from.endsWith("saved-copy.pending.json")) {
        pendingReport = from; completedReport = to;
        assert.equal(commits, 1);
        throw Object.assign(new Error("fixture filesystem does not support hard links"), { code: "ENOTSUP" });
      }
      return previousLink(from, to, ...args);
    };
    syncBuiltinESMExports();
    try {
      await assert.rejects(copyGuestSavedProject(frame, [], undefined, () => { commits++; }), { code: "saved_copy_commit_unavailable" });
      assert.ok(pendingReport && completedReport);
    } finally { filesystem.link = previousLink; syncBuiltinESMExports(); }
    await missing(completedReport); await missing(pendingReport);
    assert.deepEqual(await readFile(path.join(path.dirname(completedReport), "candidate", "Assets", "Main.unity")), edited);
    await verifyOriginals();
  });
  assert.equal(results.length, 2);
});
