import assert from "node:assert/strict";
import { mkdirSync, readdirSync, unlinkSync } from "node:fs";
import test from "node:test";
import { access, mkdir, readFile, writeFile, unlink } from "node:fs/promises";
import path from "node:path";
import { ManagedProjectStore } from "../src/managed-project.mjs";
import { calculateManifestHash } from "../src/manifest.mjs";
import { createDescriptor } from "../src/descriptor.mjs";
import { generateIdentity } from "../src/identity.mjs";
import { cleanup, publicationFixture, temporaryRoot } from "./helpers.mjs";

function withoutFile(fixture, relativePath, revision) {
  const manifest = structuredClone(fixture.manifest);
  manifest.baselineRevision = revision;
  manifest.files = manifest.files.filter((file) => file.path !== relativePath);
  manifest.totalFiles = manifest.files.length;
  manifest.totalBytes = manifest.files.reduce((total, file) => total + file.size, 0);
  manifest.totalChunks = manifest.files.reduce((total, file) => total + file.chunks.length, 0);
  manifest.manifestHash = calculateManifestHash(manifest);
  const descriptor = createDescriptor({
    projectId: fixture.projectId,
    projectUuid: fixture.projectUuid,
    baselineRevision: revision,
    manifestHash: manifest.manifestHash,
    unityVersion: fixture.descriptor.unityVersion,
    ownerIdentity: fixture.owner,
  });
  return { manifest, descriptor };
}

test("cancelled activation preserves prior Active and can resume after materialization or trust", async (t) => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const next = withoutFile(fixture, "Assets/Test.txt", 2);
    for (const phase of ["materializing", "trust"]) {
      await t.test(phase, async () => {
        const managedRoot = path.join(root, phase);
        const controller = new AbortController();
        let reads = 0;
        let cancelReads = false;
        let trustCalls = 0;
        const managed = new ManagedProjectStore({
          managedRoot, projectUuid: fixture.projectUuid,
          chunkStore: {
            read: async (...args) => {
              const bytes = await fixture.store.read(...args);
              if (cancelReads && phase === "materializing" && ++reads === 1) controller.abort();
              return bytes;
            },
          },
        });
        const first = await managed.activate({ ...fixture, trustApproval: async () => true });
        const pointerBefore = await readFile(managed.currentPath);
        cancelReads = true;
        let failure;
        await assert.rejects(managed.activate({
          ...next, signal: controller.signal,
          trustApproval: async () => {
            trustCalls += 1;
            if (phase === "trust") controller.abort();
            return true;
          },
        }).catch(error => { failure = error; throw error; }), { code: "download_cancelled" });
        assert.equal((await managed.current()).activePath, first.activePath);
        assert.deepEqual(await readFile(managed.currentPath), pointerBefore);
        assert.equal(trustCalls, phase === "trust" ? 1 : 0);
        if (phase === "materializing") assert.equal(reads, 1, "stop reading after cancellation");
        const status = JSON.parse(await readFile(path.join(failure.details.stagingPath, "status.json"), "utf8"));
        assert.equal(status.code, "download_cancelled");
        const nextActivePath = path.join(managed.activeRoot, `2-${next.manifest.manifestHash.slice(0, 12)}`);
        await assert.rejects(access(nextActivePath), { code: "ENOENT" });
        cancelReads = false;
        const resumed = await managed.activate({ ...next, trustApproval: async () => true });
        assert.equal(resumed.state, "Complete");
        assert.equal((await managed.current()).baselineRevision, 2);
      });
    }
  } finally {
    await cleanup(root);
  }
});

test("an already cancelled activation does not create managed directories or prompt for trust", async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const managed = new ManagedProjectStore({
      managedRoot: path.join(root, "cancel-before-start"),
      projectUuid: fixture.projectUuid, chunkStore: fixture.store,
    });
    const controller = new AbortController();
    controller.abort();
    await assert.rejects(managed.activate({
      ...fixture, signal: controller.signal,
      trustApproval: async () => { assert.fail("cancelled work cannot ask for trust"); },
    }), { code: "download_cancelled" });
    await assert.rejects(access(managed.root), { code: "ENOENT" });
  } finally {
    await cleanup(root);
  }
});

test("native destination name limits preserve Active and allow a signed retry (#674)", {
  skip: process.platform !== "linux",
}, async (t) => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const fixture = await publicationFixture(root);
  const managed = new ManagedProjectStore({ managedRoot: path.join(root, "managed"),
    projectUuid: fixture.projectUuid, chunkStore: fixture.store });
  const oldActive = await managed.activate({ ...fixture, trustApproval: async () => true });
  const pointerBefore = await readFile(managed.currentPath);
  const oldLocal = path.join(oldActive.activePath, "Assets", "Local.txt");
  await writeFile(oldLocal, "local work\n");

  function renameAsset(relativePath) {
    const manifest = structuredClone(fixture.manifest);
    manifest.baselineRevision = 2;
    manifest.files.find(file => file.path === "Assets/Test.txt").path = relativePath;
    manifest.manifestHash = calculateManifestHash(manifest);
    return { manifest, descriptor: createDescriptor({ projectId: fixture.projectId, projectUuid: fixture.projectUuid,
      baselineRevision: 2, manifestHash: manifest.manifestHash, unityVersion: fixture.descriptor.unityVersion,
      ownerIdentity: fixture.owner }) };
  }

  const longSegment = "가".repeat(86);
  for (const relativePath of [`Assets/${longSegment}`, `Assets/${longSegment}/Nested.txt`]) {
    const reported = [];
    let stagingPath;
    await assert.rejects(managed.activate({ ...renameAsset(relativePath),
      onActivationProgress: progress => reported.push(progress),
      trustApproval: async () => assert.fail("An unwritable path must stop before activation approval."),
    }), error => {
      assert.equal(error.code, "project_destination_name_too_long");
      assert.doesNotMatch(error.message, /가/u);
      stagingPath = error.details.stagingPath;
      return true;
    });
    const status = JSON.parse(await readFile(path.join(stagingPath, "status.json"), "utf8"));
    assert.equal(status.code, "project_destination_name_too_long");
    assert.doesNotMatch(status.message, /가/u);
    assert.deepEqual(reported.map(event => [event.state, event.completedFiles]), [["Materializing", 0]]);
    assert.deepEqual(await readFile(managed.currentPath), pointerBefore);
    assert.equal(await readFile(oldLocal, "utf8"), "local work\n");
  }

  const supportedPath = `Assets/${"가".repeat(85)}`;
  const retry = await managed.activate({ ...renameAsset(supportedPath), trustApproval: async () => true });
  assert.equal(retry.baselineRevision, 2);
  await access(path.join(retry.activePath, supportedPath));
  assert.equal(await readFile(oldLocal, "utf8"), "local work\n");
});

test("managed activation retains AwaitingTrust, then atomically activates with a secret-free Unity descriptor", async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const managedRoot = path.join(root, "managed");
    const managed = new ManagedProjectStore({
      managedRoot, projectUuid: fixture.projectUuid, chunkStore: fixture.store,
    });
    const awaiting = await managed.activate({
      descriptor: fixture.descriptor,
      manifest: fixture.manifest,
      trustApproval: async () => false,
      sourcePeers: ["seed-a"],
    });
    assert.equal(awaiting.state, "AwaitingTrust");
    assert.equal((await managed.current()), null);
    assert.equal(JSON.parse(await readFile(path.join(awaiting.stagingPath, "status.json"), "utf8")).state, "AwaitingTrust");

    const activated = await managed.activate({
      descriptor: fixture.descriptor,
      manifest: fixture.manifest,
      trustApproval: async () => true,
      sourcePeers: ["seed-a"],
    });
    assert.equal(activated.state, "Complete");
    const current = await managed.current();
    assert.equal(current.manifestHash, fixture.manifest.manifestHash);
    assert.equal(current.activePath, activated.activePath);
    const unityDescriptor = JSON.parse(await readFile(
      path.join(activated.activePath, "ProjectSettings", "TeamForgeProject.json"), "utf8",
    ));
    assert.deepEqual(Object.keys(unityDescriptor).sort(), [
      "baselineRevision", "descriptorHash", "manifestHash", "manifestSchemaVersion", "projectUuid",
      "realtimeProtocolVersion", "schemaVersion", "teamForgePackageVersion", "transferProtocolVersion",
      "unityVersion",
    ]);
    assert.equal(unityDescriptor.projectUuid, fixture.projectUuid);
    assert.equal(unityDescriptor.baselineRevision, 1);
    const serialized = JSON.stringify(unityDescriptor).toLowerCase();
    for (const forbidden of ["private", "token", "authorization", "activepath", root.toLowerCase()]) {
      assert.equal(serialized.includes(forbidden), false);
    }

    const repeated = await managed.activate({
      descriptor: fixture.descriptor,
      manifest: fixture.manifest,
      trustApproval: async () => { throw new Error("should not prompt"); },
      onActivationProgress: () => assert.fail("An already Active baseline must not report fresh staging."),
    });
    assert.equal(repeated.alreadyActive, true);
  } finally {
    await cleanup(root);
  }
});

test("failed verification retains staging and preserves the prior Active pointer", async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const managed = new ManagedProjectStore({
      managedRoot: path.join(root, "managed"), projectUuid: fixture.projectUuid, chunkStore: fixture.store,
    });
    const first = await managed.activate({
      descriptor: fixture.descriptor,
      manifest: fixture.manifest,
      trustApproval: async () => true,
    });
    const invalid = withoutFile(fixture, "Packages/manifest.json", 2);
    let failure;
    await assert.rejects(async () => {
      try {
        await managed.activate({ ...invalid, trustApproval: async () => true });
      } catch (error) {
        failure = error;
        throw error;
      }
    }, { code: "invalid_unity_project" });
    assert(failure.details.stagingPath);
    assert.equal(JSON.parse(await readFile(
      path.join(failure.details.stagingPath, "status.json"), "utf8",
    )).state, "Rejected");
    const current = await managed.current();
    assert.equal(current.activePath, first.activePath);
    assert.equal(current.baselineRevision, 1);

    const missingLock = withoutFile(fixture, "Packages/packages-lock.json", 3);
    let lockFailure;
    await assert.rejects(async () => {
      try {
        await managed.activate({ ...missingLock, trustApproval: async () => true });
      } catch (error) {
        lockFailure = error;
        throw error;
      }
    }, { code: "invalid_unity_project" });
    assert(lockFailure.details.stagingPath);
    assert.equal((await managed.current()).activePath, first.activePath);
  } finally {
    await cleanup(root);
  }
});

test("activation never overwrites a pre-existing Active revision directory", async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const managedRoot = path.join(root, "managed");
    const activeName = `1-${fixture.manifest.manifestHash.slice(0, 12)}`;
    const preexisting = path.join(managedRoot, fixture.projectUuid, "active", activeName);
    await mkdir(preexisting, { recursive: true });
    const managed = new ManagedProjectStore({ managedRoot, projectUuid: fixture.projectUuid, chunkStore: fixture.store });
    await assert.rejects(() => managed.activate({
      descriptor: fixture.descriptor,
      manifest: fixture.manifest,
      trustApproval: async () => true,
    }), { code: "active_revision_exists" });
    assert.equal(await managed.current(), null);
  } finally {
    await cleanup(root);
  }
});

test("unreviewed activation is a monotonic compare-and-swap: a paused older revision cannot replace a newer one (#651)", async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const managed = new ManagedProjectStore({
      managedRoot: path.join(root, "managed"), projectUuid: fixture.projectUuid, chunkStore: fixture.store,
    });
    await managed.activate({ ...fixture, trustApproval: async () => true });
    const two = withoutFile(fixture, "Assets/Test.txt", 2);
    const three = withoutFile(fixture, "Assets/Test.txt", 3);
    let release;
    const paused = new Promise((resolve) => { release = resolve; });
    let reachedTrust;
    const atTrust = new Promise((resolve) => { reachedTrust = resolve; });
    // Revision 2 pauses at its trust callback without any expectedCurrent.
    const late = managed.activate({ ...two, trustApproval: async () => { reachedTrust(); await paused; return true; } });
    await atTrust;
    const newer = await managed.activate({ ...three, trustApproval: async () => true });
    assert.equal(newer.state, "Complete");
    release();
    await assert.rejects(late, (error) => error.code === "project_update_stale");
    const current = JSON.parse(await readFile(managed.currentPath, "utf8"));
    assert.equal(current.baselineRevision, 3);

    // A direct older or same-revision-different-content activation is refused too.
    await assert.rejects(managed.activate({ ...two, trustApproval: async () => true }),
      (error) => error.code === "project_update_stale");
    const otherThree = withoutFile(fixture, "Packages/manifest.json", 3);
    if (otherThree.manifest.manifestHash !== three.manifest.manifestHash) {
      await assert.rejects(managed.activate({ ...otherThree, trustApproval: async () => true }),
        (error) => error.code === "project_update_stale");
    }
    // The exact same revision stays idempotent.
    const again = await managed.activate({ ...three, trustApproval: async () => true });
    assert.equal(again.alreadyActive, true);
  } finally {
    await cleanup(root);
  }
});

test("competing first activations cannot both become current (#651)", async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const managed = new ManagedProjectStore({
      managedRoot: path.join(root, "managed"), projectUuid: fixture.projectUuid, chunkStore: fixture.store,
    });
    const two = withoutFile(fixture, "Assets/Test.txt", 2);
    let release;
    const paused = new Promise((resolve) => { release = resolve; });
    let reachedTrust;
    const atTrust = new Promise((resolve) => { reachedTrust = resolve; });
    const first = managed.activate({ ...fixture, trustApproval: async () => { reachedTrust(); await paused; return true; } });
    await atTrust;
    assert.equal((await managed.activate({ ...two, trustApproval: async () => true })).baselineRevision, 2);
    release();
    await assert.rejects(first, (error) => error.code === "project_update_stale");
    assert.equal(JSON.parse(await readFile(managed.currentPath, "utf8")).baselineRevision, 2);
  } finally {
    await cleanup(root);
  }
});

test("an incompatible embedded TeamForge Package is refused before it replaces a working Active (#651)", async () => {
  const root = await temporaryRoot();
  try {
    const embedded = (version) => JSON.stringify({ name: "com.eunsung.teamforge", version });
    const { PRODUCT_VERSION } = await import("../src/constants.mjs");
    const first = await publicationFixture(path.join(root, "one"), {
      assetFiles: { "Assets/Test.txt": "one\n", "Packages/com.eunsung.teamforge/package.json": embedded(PRODUCT_VERSION) },
    });
    const second = await publicationFixture(path.join(root, "two"), {
      projectUuid: first.projectUuid, baselineRevision: 2,
      assetFiles: { "Assets/Test.txt": "two\n", "Packages/com.eunsung.teamforge/package.json": embedded("0.5.0") },
    });
    second.descriptor = createDescriptor({ projectId: first.projectId, projectUuid: first.projectUuid, baselineRevision: 2,
      manifestHash: second.manifest.manifestHash, unityVersion: first.descriptor.unityVersion, ownerIdentity: first.owner });
    const chunkStore = { read: (hash, size) => first.store.read(hash, size).catch(() => second.store.read(hash, size)) };
    const managed = new ManagedProjectStore({ managedRoot: path.join(root, "managed"), projectUuid: first.projectUuid, chunkStore });
    await managed.activate({ ...first, trustApproval: async () => true });
    const pointerBefore = await readFile(managed.currentPath);
    const activeBefore = JSON.parse(pointerBefore.toString("utf8")).activeRelativePath;
    let trustPrompted = false;
    await assert.rejects(managed.activate({ ...second, trustApproval: async () => { trustPrompted = true; return true; } }),
      (error) => error.code === "active_teamforge_package_incompatible");
    assert.equal(trustPrompted, false, "an incompatible revision is refused before trust review");
    assert.deepEqual(await readFile(managed.currentPath), pointerBefore);
    await access(path.join(managed.root, ...activeBefore.split("/"))); // previous Active is retained
  } finally {
    await cleanup(root);
  }
});

test("a different signed descriptor is never an exact Active retry (#651)", async (t) => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const fixture = await publicationFixture(root);
  const managed = new ManagedProjectStore({
    managedRoot: path.join(root, "managed"), projectUuid: fixture.projectUuid, chunkStore: fixture.store,
  });
  const first = await managed.activate({ ...fixture, trustApproval: async () => true });
  const other = createDescriptor({
    projectId: fixture.projectId, projectUuid: fixture.projectUuid, baselineRevision: first.baselineRevision,
    manifestHash: first.manifestHash, unityVersion: fixture.descriptor.unityVersion,
    ownerIdentity: generateIdentity("Other synthetic owner"),
  });
  assert.notEqual(other.descriptorHash, first.descriptorHash);
  await assert.rejects(managed.activate({ ...fixture, descriptor: other, trustApproval: async () => true }),
    { code: "project_update_stale" });
  assert.equal((await managed.current()).descriptorHash, first.descriptorHash);
  assert.equal((await managed.activate({ ...fixture })).alreadyActive, true);
});

test("diagnostic and lock cleanup failures cannot reject a committed Active (#651)", async (t) => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const fixture = await publicationFixture(root);
  const managed = new ManagedProjectStore({
    managedRoot: path.join(root, "managed"), projectUuid: fixture.projectUuid, chunkStore: fixture.store,
  });
  const first = await managed.activate({ ...fixture, trustApproval: async () => true });
  const candidate = withoutFile(fixture, "Assets/Test.txt", 2);
  const activated = await managed.activate({
    ...candidate,
    trustApproval: async () => true,
    onActivationCommitStart: () => {
      const download = readdirSync(managed.stagingRoot).find((name) => name !== path.basename(first.stagingPath));
      const statusPath = path.join(managed.stagingRoot, download, "status.json");
      for (const file of [statusPath, managed.activationLockPath]) {
        unlinkSync(file);
        mkdirSync(file);
      }
    },
  });
  assert.equal(activated.state, "Complete");
  assert.deepEqual(activated.warnings, ["activation_status_write_failed", "activation_lock_cleanup_failed"]);
  assert.equal((await managed.current()).descriptorHash, candidate.descriptor.descriptorHash);
  await access(path.join(first.activePath, "Assets", "Test.txt"));
  assert.equal((await managed.activate({ ...candidate })).alreadyActive, true);
});

test("staging advisory leaves ENOSPC and the previous Active unchanged", async (t) => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const fixture = await publicationFixture(root);
  const next = withoutFile(fixture, "Assets/Test.txt", 2);
  let full = false;
  const managed = new ManagedProjectStore({ managedRoot: path.join(root, "managed"),
    projectUuid: fixture.projectUuid, chunkStore: { read: async (...args) => {
      if (full) throw Object.assign(new Error("Simulated storage exhaustion."), { code: "ENOSPC" });
      return fixture.store.read(...args);
    } } });
  const first = await managed.activate({ ...fixture, trustApproval: async () => true });
  const before = await readFile(managed.currentPath);
  const local = path.join(first.activePath, "Assets", "ExistingWork.txt");
  await writeFile(local, "keep this edit");
  const reports = [];
  full = true;
  await assert.rejects(managed.activate({ ...next,
    onActivationProgress: event => reports.push(event),
    trustApproval: () => assert.fail("Activation cannot approve an incomplete staged project."),
  }), { code: "ENOSPC" });
  assert.equal(reports[0].stagingSpace.logicalFileBytes, next.manifest.totalBytes);
  assert.deepEqual(await readFile(managed.currentPath), before);
  assert.equal(await readFile(local, "utf8"), "keep this edit");
});

test("the next publication goes on with what Unity imported for the current one (#1143)", async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const managed = new ManagedProjectStore({ managedRoot: path.join(root, "guest"), projectUuid: fixture.projectUuid, chunkStore: fixture.store });
    const first = await managed.activate({ ...fixture, trustApproval: async () => true });
    const library = path.join(first.activePath, "Library");
    await mkdir(path.join(library, "TeamForge"), { recursive: true });
    for (const name of ["ArtifactDB", "Artifacts", "SourceAssetDB", "TeamForge/mine"]) await writeFile(path.join(library, name), name);
    const next = { ...withoutFile(fixture, "Assets/Test.txt", 2), trustApproval: async () => true };
    if (process.platform !== "win32") {
      // It is still open in Unity. Once it is closed, opening the same invitation is enough.
      await mkdir(path.join(first.activePath, "Temp"));
      await writeFile(path.join(first.activePath, "Temp", "UnityLockfile"), "");
      const open = await managed.activate(next);
      assert.equal(readdirSync(open.activePath).includes("Library"), false);
      unlinkSync(path.join(first.activePath, "Temp", "UnityLockfile"));
    }
    const second = await managed.activate(next);
    assert.deepEqual(readdirSync(path.join(second.activePath, "Library")).sort(), ["ArtifactDB", "Artifacts", "SourceAssetDB"]);
    assert.deepEqual(readdirSync(library), ["TeamForge"]);
    assert.equal((await managed.current()).activePath, second.activePath);
  } finally {
    await cleanup(root);
  }
});

test("pending Unity startup preserves donor cache without blocking signed successor activation", async t => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const fixture = await publicationFixture(root, {assetFiles: {
    "Assets/Test.txt": "old signed data", "Assets/Test.txt.meta": "old GUID metadata",
  }});
  const managed = new ManagedProjectStore({managedRoot: path.join(root, "managed"),
    projectUuid: fixture.projectUuid, chunkStore: fixture.store});
  const first = await managed.activate({...fixture, trustApproval: async () => true});
  // Delayed Unity start: no Temp/UnityLockfile exists yet. Marker's bytes
  // deliberately are not interpretable as a live process or a stale record.
  const marker = path.join(managed.metadataRoot, `startup-${path.basename(first.activePath)}.lock`);
  const unknown = Buffer.from("startup intent, outcome not known");
  await writeFile(marker, unknown, {flag: "wx"});
  const localEdit = Buffer.from("locally edited A");
  const localMeta = Buffer.from("locally edited A metadata");
  await writeFile(path.join(first.activePath, "Assets/Test.txt"), localEdit);
  await writeFile(path.join(first.activePath, "Assets/Test.txt.meta"), localMeta);
  const cached = ["SourceAssetDB", "ArtifactDB", "Artifacts/asset"];
  for (const filename of cached) {
    const target = path.join(first.activePath, "Library", filename);
    await mkdir(path.dirname(target), {recursive: true});
    await writeFile(target, filename);
  }
  const next = withoutFile(fixture, "Assets/Test.txt", 2);
  const second = await managed.activate({...next, trustApproval: async () => true});
  assert.equal((await managed.current()).baselineRevision, 2, "B becomes current; no long activation lease");
  const checkA = async () => {
    assert.deepEqual(await readFile(path.join(first.activePath, "Assets/Test.txt")), localEdit);
    assert.deepEqual(await readFile(path.join(first.activePath, "Assets/Test.txt.meta")), localMeta);
  };
  await checkA();
  for (const filename of cached) assert.equal(await readFile(path.join(first.activePath, "Library", filename), "utf8"), filename);
  await assert.rejects(access(path.join(second.activePath, "Library")), {code: "ENOENT"});
  assert.deepEqual(await readFile(marker), unknown, "receiver must not reclaim an ambiguous startup record");
  // Retry of the same verified B must also respect the unresolved reservation.
  assert.equal((await managed.activate({...next, trustApproval: async () => true})).alreadyActive, true);
  await assert.rejects(access(path.join(second.activePath, "Library")), {code: "ENOENT"});
  assert.deepEqual(await readFile(marker), unknown);
  // Fixture owner simulates proven end of its own startup. This is not
  // receiver cleanup or a native child-lifecycle test.
  await unlink(marker);
  // Target B can also be starting without a Library yet. A is free but no
  // cache may be inserted into B until its own reservation is resolved.
  const targetMarker = path.join(managed.metadataRoot, `startup-${path.basename(second.activePath)}.lock`);
  await writeFile(targetMarker, unknown, {flag: "wx"});
  assert.equal((await managed.activate({...next, trustApproval: async () => true})).alreadyActive, true);
  await assert.rejects(access(path.join(second.activePath, "Library")), {code: "ENOENT"});
  assert.deepEqual(await readFile(targetMarker), unknown);
  for (const filename of cached) assert.equal(await readFile(path.join(first.activePath, "Library", filename), "utf8"), filename);
  await unlink(targetMarker);
  assert.equal((await managed.activate({...next, trustApproval: async () => true})).alreadyActive, true);
  for (const filename of cached) assert.equal(await readFile(path.join(second.activePath, "Library", filename), "utf8"), filename);
  await checkA();
});
