import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { randomUUID } from "node:crypto";
import { cp, mkdir, readFile, readdir, stat, writeFile } from "node:fs/promises";
import filesystem from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import path from "node:path";
import test from "node:test";
import { generateIdentity } from "../src/identity.mjs";
import { ChunkStore } from "../src/content-store.mjs";
import { DEFAULT_CHUNK_SIZE } from "../src/constants.mjs";
import { DirectTransferServer, createTransferToken } from "../src/direct-transfer-server.mjs";
import { createInvite, saveInvite } from "../src/invite.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { SwarmDownloader } from "../src/swarm-downloader.mjs";
import { uniqueManifestChunks } from "../src/manifest.mjs";
import { materializeProjectFiles } from "../src/managed-project.mjs";
import { prepareMatchingCopyCache, previewMatchingProjectCopy } from "../src/matching-copy-preview.mjs";
import { UNITY_DESCRIPTOR_RELATIVE_PATH, unityProjectDescriptorFromBaseline } from "../src/unity-project-descriptor.mjs";
import { cleanup, createUnityProject, publicationFixture, temporaryRoot } from "./helpers.mjs";

const CHUNK = 65_536;
const ASSET = "Assets/Mesh.bin";
const VERSION = "ProjectSettings/ProjectVersion.txt";

async function fixture(t, tail = Buffer.alloc(0)) {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const original = Buffer.concat([Buffer.alloc(CHUNK, 1), Buffer.alloc(CHUNK, 2), tail]);
  const f = await publicationFixture(root, {
    baselineRevision: 7,
    assetFiles: { [ASSET]: original, "Assets/SameChunk.bin": original.subarray(0, CHUNK) },
  });
  const selectedProjectRoot = path.join(root, "selected");
  await cp(f.projectRoot, selectedProjectRoot, { recursive: true });
  const descriptorPath = path.join(selectedProjectRoot, UNITY_DESCRIPTOR_RELATIVE_PATH);
  const local = unityProjectDescriptorFromBaseline(f.descriptor);
  await writeFile(descriptorPath, JSON.stringify(local));
  const { projectUuid, baselineRevision, manifestHash, descriptorHash, unityVersion } = local;
  return {
    options: {
      selectedProjectRoot,
      trustedOwnerKeyId: f.owner.keyId,
      expectedBaseline: { projectUuid, baselineRevision, manifestHash, descriptorHash, unityVersion },
      descriptor: f.descriptor,
      manifest: f.manifest,
      maximumScanBytes: 256 * 1024,
    },
    descriptorPath, local, original, root, hostStore: f.store,
  };
}

async function snapshot(root) {
  const entries = (await readdir(root, { recursive: true, withFileTypes: true })).filter(entry => entry.isFile());
  const pairs = await Promise.all(entries.map(async entry => {
    const file = path.join(entry.parentPath, entry.name);
    return [path.relative(root, file), { content: await readFile(file), mtimeMs: (await stat(file)).mtimeMs }];
  }));
  return new Map(pairs.sort(([a], [b]) => a.localeCompare(b)));
}

test("matching copy preview counts verified unique content and does not change folder bytes, names or mtimes", async t => {
  const { options, root } = await fixture(t);
  const before = await snapshot(root);
  const chunks = uniqueManifestChunks(options.manifest);
  assert.ok(chunks.length > 2);
  const actual = await previewMatchingProjectCopy(options);
  assert.deepEqual(actual, {
    state: "matching_copy_preview",
    matchingFileCount: options.manifest.totalFiles, missingOrChangedFileCount: 0,
    matchingChunkCount: chunks.length, matchingChunkBytes: chunks.reduce((a, b) => a + b.size, 0),
    missingChunkCount: 0, missingChunkBytes: 0,
  });
  assert.deepEqual(await snapshot(root), before);
});

test("one changed chunk reduces reuse, despite equal file size and unchanged pinned descriptor", async t => {
  const { options, original } = await fixture(t);
  const changed = Buffer.from(original);
  changed[CHUNK] = 99;
  await writeFile(path.join(options.selectedProjectRoot, ASSET), changed);
  const actual = await previewMatchingProjectCopy(options);
  assert.equal(actual.missingOrChangedFileCount, 1);
  assert.equal(actual.matchingFileCount, options.manifest.totalFiles - 1);
  assert.equal(actual.missingChunkCount, 1);
  assert.equal(actual.missingChunkBytes, CHUNK);
  const chunks = uniqueManifestChunks(options.manifest);
  assert.equal(actual.matchingChunkCount, chunks.length - 1);
  assert.equal(actual.matchingChunkBytes, chunks.reduce((a, b) => a + b.size, 0) - CHUNK);
});

test("wrong UUID, revision, either digest or descriptor Editor version is rejected before a tiny scan budget", async t => {
  const { options, descriptorPath, local } = await fixture(t);
  const overrides = [
    { projectUuid: randomUUID() },
    { baselineRevision: 8 },
    { descriptorHash: "a".repeat(64) },
    { manifestHash: "b".repeat(64) },
    { unityVersion: "6000.0.1f1" },
  ];
  for (const override of overrides) {
    await writeFile(descriptorPath, JSON.stringify({ ...local, ...override }));
    await assert.rejects(previewMatchingProjectCopy({ ...options, maximumScanBytes: 1 }),
      { code: "matching_copy_identity_mismatch" });
  }
});

test("no fallback search, and the trusted signer is mandatory", async t => {
  const { options, root } = await fixture(t);
  const notAProject = path.join(root, "no-project");
  await mkdir(path.join(notAProject, "ProjectSettings"), { recursive: true });
  await assert.rejects(previewMatchingProjectCopy({ ...options, selectedProjectRoot: notAProject }),
    { code: "matching_copy_descriptor_unavailable" });
  await assert.rejects(previewMatchingProjectCopy({ ...options, selectedProjectRoot: notAProject,
    trustedOwnerKeyId: generateIdentity("Unrelated signer").keyId }), { code: "untrusted_owner" });
});

test("actual Editor version must still agree after local descriptor identification", async t => {
  const { options } = await fixture(t);
  await writeFile(path.join(options.selectedProjectRoot, VERSION), "m_EditorVersion: 6000.0.1f1\n");
  await assert.rejects(previewMatchingProjectCopy(options), { code: "matching_copy_version_mismatch" });
});

test("unrelated file bytes are not part of the signed path preview budget", async t => {
  const { options } = await fixture(t);
  const originalResult = await previewMatchingProjectCopy(options);
  const added = path.join(options.selectedProjectRoot, "Assets", "Unrelated.bin");
  await writeFile(added, Buffer.alloc(512 * 1024, 3));
  // Ordinary discovery can inspect unrelated JSON; it is not hashed or counted.
  await writeFile(path.join(options.selectedProjectRoot, "Assets", "Unrelated.json"),
    JSON.stringify({ note: "x".repeat(512 * 1024) }));
  assert.deepEqual(await previewMatchingProjectCopy(options), originalResult);
  await assert.rejects(previewMatchingProjectCopy({ ...options, maximumScanBytes: 1 }),
    { code: "matching_copy_scan_limit" });
});

test("published Manifest and signed descriptor must match the independent pin", async t => {
  const { options } = await fixture(t);
  const alteredManifest = { ...options.manifest, manifestHash: "a".repeat(64) };
  await assert.rejects(previewMatchingProjectCopy({ ...options, manifest: alteredManifest }),
    { code: "manifest_hash_mismatch" });
  await assert.rejects(previewMatchingProjectCopy({ ...options, expectedBaseline: {
    ...options.expectedBaseline, descriptorHash: "b".repeat(64),
  } }), { code: "matching_copy_baseline_mismatch" });
});

test("cancelled preview never reports partial results and does not change the source", async t => {
  const { options } = await fixture(t);
  const before = await snapshot(options.selectedProjectRoot);
  const preAborted = AbortSignal.abort();
  await assert.rejects(previewMatchingProjectCopy({
    ...options, selectedProjectRoot: path.join(options.selectedProjectRoot, "missing"), signal: preAborted,
  }), { code: "download_cancelled" });

  const stop = new AbortController();
  const mesh = path.join(options.selectedProjectRoot, ASSET);
  const open = filesystem.open;
  let reads = 0;
  filesystem.open = async function(filename, ...args) {
    const handle = await open(filename, ...args);
    if (filename !== mesh) return handle;
    const read = handle.read.bind(handle);
    handle.read = async (...parameters) => {
      const output = await read(...parameters);
      reads += 1;
      stop.abort();
      return output;
    };
    return handle;
  };
  syncBuiltinESMExports();
  try {
    await assert.rejects(previewMatchingProjectCopy({ ...options, signal: stop.signal }), { code: "download_cancelled" });
    assert.equal(reads, 1);
  } finally {
    filesystem.open = open;
    syncBuiltinESMExports();
  }
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
});

for (const stopAfter of [1, 2]) {
  test(`cancel interrupts matching-copy directory traversal in pass ${stopAfter}`, async t => {
    const { options } = await fixture(t);
    const before = await snapshot(options.selectedProjectRoot);
    const assets = path.join(options.selectedProjectRoot, "Assets");
    const stop = new AbortController();
    const readdirOriginal = filesystem.readdir;
    const statOriginal = filesystem.lstat;
    let passes = 0;
    let visitsAfterAbort = 0;
    filesystem.readdir = async (filename, ...args) => {
      const result = await readdirOriginal(filename, ...args);
      if (filename === assets && ++passes === stopAfter) stop.abort();
      return result;
    };
    filesystem.lstat = async (filename, ...args) => {
      if (stop.signal.aborted && typeof filename === "string" &&
          filename.startsWith(assets + path.sep)) visitsAfterAbort++;
      return statOriginal(filename, ...args);
    };
    syncBuiltinESMExports();
    try {
      await assert.rejects(previewMatchingProjectCopy({ ...options, signal: stop.signal }),
        { code: "download_cancelled" });
      assert.equal(passes, stopAfter);
      assert.equal(visitsAfterAbort, 0, "do not inspect the next asset once cancellation is observed");
    } finally {
      filesystem.readdir = readdirOriginal;
      filesystem.lstat = statOriginal;
      syncBuiltinESMExports();
    }
    assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
  });
}

test("explicit matching-copy preparation writes only signed target chunks to a separate managed cache", async t => {
  const { options, root } = await fixture(t);
  const managedRoot = path.join(root, "Guest");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  await writeFile(path.join(options.selectedProjectRoot, ASSET), Buffer.alloc(CHUNK * 2, 4));
  const before = await snapshot(options.selectedProjectRoot);
  const args = { ...options, managedRoot, cache, maximumBufferedBytes: options.maximumScanBytes };
  let checks = 0;
  await assert.rejects(prepareMatchingCopyCache({
    ...args, isSelectedBaselineCurrent: () => ++checks === 1,
  }), { code: "matching_copy_baseline_stale" });
  assert.deepEqual(await readdir(cache.root), []);
  await assert.rejects(prepareMatchingCopyCache({
    ...args, managedRoot: root, isSelectedBaselineCurrent: () => true,
  }), { code: "matching_copy_path_unavailable" });
  await assert.rejects(prepareMatchingCopyCache({
    ...args, maximumScanBytes: Number.MAX_SAFE_INTEGER, maximumBufferedBytes: Number.MAX_SAFE_INTEGER,
    isSelectedBaselineCurrent: () => true,
  }), { code: "invalid_matching_copy_request" });
  const report = await prepareMatchingCopyCache({ ...args, isSelectedBaselineCurrent: () => true });
  const target = uniqueManifestChunks(options.manifest);
  assert.equal(report.missingChunkCount, 1);
  assert.equal(report.copiedChunkCount, target.length - 1);
  const buckets = await readdir(cache.root);
  const keys = (await Promise.all(buckets.map(bucket => readdir(path.join(cache.root, bucket))))).flat();
  assert.equal(keys.length, report.copiedChunkCount);
  assert(keys.every(hash => target.some(chunk => chunk.hash === hash)));
  for (const hash of keys) assert.equal(await cache.has(hash, target.find(chunk => chunk.hash === hash).size, true), true);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
});

test("prepared signed chunks reduce actual Guest HTTP downloads without modifying the selected copy", async t => {
  const { options, root, hostStore, original } = await fixture(t);
  const { descriptor, manifest } = options;
  const sessionId = "matching-copy-guest";
  const transferToken = createTransferToken();
  const server = new DirectTransferServer({
    host: "127.0.0.1", port: 0, projectUuid: descriptor.projectUuid,
    sessionId, descriptor, manifest, store: hostStore, transferToken,
  });
  const { endpoint } = await server.start();
  t.after(() => server.stop());
  const seeds = [{ id: "test-seed", endpoint, transferToken }];
  const targetChunks = uniqueManifestChunks(manifest).length;
  for (const mode of ["fresh", "identical", "edited"]) {
    if (mode === "edited") {
      await writeFile(path.join(options.selectedProjectRoot, ASSET), Buffer.concat([
        original.subarray(0, CHUNK), Buffer.alloc(CHUNK, 5),
      ]));
    }
    const before = await snapshot(options.selectedProjectRoot);
    const managedRoot = path.join(root, "Guest-" + mode);
    const cache = new ChunkStore(path.join(managedRoot, "chunks"));
    await mkdir(cache.root, { recursive: true });
    const downloader = new SwarmDownloader({ store: cache });
    const discovered = await downloader.discover({
      seeds, projectId: descriptor.projectId, projectUuid: descriptor.projectUuid,
      manifestHash: descriptor.manifestHash, trustedOwnerKeyId: options.trustedOwnerKeyId, sessionId,
    });
    assert.equal(discovered.descriptor.descriptorHash, descriptor.descriptorHash);
    if (mode !== "fresh") {
      await prepareMatchingCopyCache({
        ...options, ...discovered, managedRoot, cache,
        maximumBufferedBytes: options.maximumScanBytes,
        isSelectedBaselineCurrent: () => discovered.descriptor.descriptorHash === descriptor.descriptorHash,
      });
    }
    const received = await downloader.download({ seeds, manifest: discovered.manifest, sessionId });
    const expectedRequests = mode === "fresh" ? targetChunks : mode === "edited" ? 1 : 0;
    assert.equal(received.transferredChunks, expectedRequests);
    assert.equal(received.peers[0].chunkAttempts, expectedRequests);
    assert.equal(received.resumedChunks, targetChunks - expectedRequests);
    if (mode === "edited") assert.equal(received.transferredBytes, CHUNK);
    assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
  }
});

test("a changed signed revision stops copy reuse after the last verified write", async t => {
  const { options, root } = await fixture(t);
  const before = await snapshot(options.selectedProjectRoot);
  const managedRoot = path.join(root, "Guest");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  await assert.rejects(prepareMatchingCopyCache({
    ...options, managedRoot, cache,
    maximumBufferedBytes: options.maximumScanBytes,
    isSelectedBaselineCurrent: async () => (await readdir(cache.root)).length === 0,
  }), { code: "matching_copy_baseline_stale" });
  const buckets = await readdir(cache.root);
  assert.equal(buckets.length, 1);
  const keys = await readdir(path.join(cache.root, buckets[0]));
  assert.equal(keys.length, 1);
  const known = uniqueManifestChunks(options.manifest).find(chunk => chunk.hash === keys[0]);
  assert(known);
  assert.equal(await cache.has(known.hash, known.size, true), true);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
});

test("matching-copy receive refuses a static Baseline before creating managed storage", async t => {
  const { options, root } = await fixture(t);
  const managedRoot = path.join(root, "no-live-destination");
  const peer = new ProjectPeerEngine({ managedRoot });
  await assert.rejects(peer.syncFromSnapshot({
    projectId: options.descriptor.projectId,
    snapshot: { baseline: options.descriptor, peers: [] },
    selectedMatchingCopy: options.selectedProjectRoot,
  }), { code: "matching_copy_live_required" });
  await assert.rejects(stat(managedRoot), { code: "ENOENT" });
});

test("the real CLI reuses a separately selected signed copy over a live Coordinator without granting Publisher trust", { timeout: 25_000 }, t =>
  assertMatchingCopyCli(t, false));

test("the real CLI reuses an 80 MiB matching copy and downloads only the changed chunk", { timeout: 40_000 }, t =>
  assertMatchingCopyCli(t, true));

test("the real CLI reuses a completely matching 80 MiB project without content downloads", { timeout: 40_000 }, t =>
  assertMatchingCopyCli(t, true, undefined, false));
test("a signed BOM-prefixed Unity version survives real CLI matching-copy reuse and activation", { timeout: 25_000 }, t =>
  assertMatchingCopyCli(t, false, "\uFEFFm_EditorVersion: 6000.3.21f1 \t\r\nm_EditorVersionWithRevision: 6000.3.21f1 (fixture)\r\n"));

test("the live CLI completes from a longer donor without transferring its suffix or granting implicit trust", { timeout: 25_000 }, t =>
  assertMatchingCopyCli(t, false, undefined, false, true));

async function assertMatchingCopyCli(t, large, marker, edit = true, append = false) {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
  const run = (args) => promisify(execFile)(process.execPath, [cli, ...args], { timeout: 15_000 });
  const source = path.join(root, "host-source");
  const donor = path.join(root, "chosen copy");
  // Exercise the real publication chunk size with distinct large-file chunks.
  // Keep the small fixture at the minimum.
  const chunkSize = large ? DEFAULT_CHUNK_SIZE : CHUNK;
  const original = Buffer.concat([Buffer.alloc(chunkSize, 4), Buffer.alloc(chunkSize, 5)]);
  const oversizedPath = "Assets/A-Large.bin";
  const oversized = large ? Buffer.concat(Array.from({ length: 80 * 1024 * 1024 / chunkSize }, (_, i) => Buffer.alloc(chunkSize, 20 + i))) : undefined;
  await createUnityProject(source, { assetFiles: { [ASSET]: original, ...(large ? { [oversizedPath]: oversized } : {}) } });
  if (marker) await writeFile(path.join(source, VERSION), marker);
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0,
    logger: { info() {}, warn() {}, error() {} } });
  const listening = await server.start();
  t.after(() => server.stop());
  const serverAddress = "http://127.0.0.1:" + listening.port;
  const projectId = "matching-copy-cli";
  const sessionId = "matching-copy-guest";
  const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host-state") });
  const publication = await host.preparePublication({
    projectRoot: source, projectId, chunkSize, baselineRevision: 1,
  });
  const seed = await host.startSeed({ publication, port: 0, sessionId, publish: true,
    coordinatorOptions: { serverAddress, realtimePath: listening.wsPath, projectId, sessionId,
      userId: "matching-copy-host", userName: "Matching Copy Host" } });
  t.after(() => seed.stop());
  await cp(source, donor, { recursive: true });
  await writeFile(path.join(donor, UNITY_DESCRIPTOR_RELATIVE_PATH),
    JSON.stringify(unityProjectDescriptorFromBaseline(publication.descriptor)));
  const changed = Buffer.from(original);
  changed[chunkSize] = 23;
  if (edit) await writeFile(path.join(donor, ASSET), changed);
  if (append) await filesystem.truncate(path.join(donor, ASSET), original.length + 1024 * 1024);
  const donorBefore = await snapshot(donor);
  const invitePath = path.join(root, "invite.json");
  await saveInvite(invitePath, createInvite({
    serverAddress, realtimePath: listening.wsPath, projectId, sessionId,
    projectUuid: publication.descriptor.projectUuid, ownerIdentity: publication.ownerIdentity,
  }));
  const prefix = ["sync", "--invite", invitePath, "--port", "0", "--reuse-matching-copy", donor];
  const unsafeRoot = path.join(donor, "future-managed");
  await assert.rejects(run([...prefix, "--managed-root", unsafeRoot]), error =>
    error.stderr.includes("matching_copy_path_unavailable"));
  await assert.rejects(stat(unsafeRoot), { code: "ENOENT" });
  const asJson = stdout => JSON.parse(stdout.slice(stdout.indexOf("{")));
  await assert.rejects(run([...prefix, "--managed-root", path.join(root, "awaiting-trust")]), error => {
    assert.equal(error.stderr.includes("matching_copy_version_mismatch"), false, "Guest refused the signed copy with matching_copy_version_mismatch");
    const result = asJson(error.stdout);
    assert.equal(result.transferredBytes, edit ? chunkSize : 0, "network bytes for changed content only");
    assert.equal(result.matchingCopy.missingChunkCount, edit ? 1 : 0);
    assert.equal(result.matchingCopy.state, "matching_copy_preview");
    assert.equal(result.matchingCopy.unscannedFileCount, undefined);
    if (append) {
      assert.equal(result.matchingCopy.matchingFileCount, publication.manifest.totalFiles - 1);
      assert.equal(result.matchingCopy.missingOrChangedFileCount, 1);
    }
    if (large) assert.ok(result.matchingCopy.copiedChunkBytes >= oversized.length);
    return error.code === 3 && result.state === "AwaitingTrust" && !result.activePath &&
      result.matchingCopy.copiedChunkCount > 0 && !error.stdout.includes(donor);
  });
  const retryRoot = path.join(root, "awaiting-trust");
  await assert.rejects(run([...prefix, "--managed-root", retryRoot]), error =>
    error.stderr.includes("matching_copy_destination_exists"));
  const { stdout } = await run(["sync", "--invite", invitePath, "--port", "0",
    "--managed-root", retryRoot, "--approve-publisher", publication.descriptor.publisherKeyId]);
  const received = asJson(stdout);
  assert.equal(received.state, "Complete");
  assert.equal(received.transferredBytes, 0);
  assert.ok(received.resumedBytes >= original.length);
  assert.equal("matchingCopy" in received, false);
  const absentRoot = path.join(root, "no-signed-invite");
  await assert.rejects(run(["sync", "--invite", path.join(root, "absent.json"),
    "--managed-root", absentRoot, "--reuse-matching-copy", donor]));
  await assert.rejects(stat(absentRoot), { code: "ENOENT" });
  assert.equal(stdout.includes(donor), false);
  assert.deepEqual(await readFile(path.join(received.activePath, ASSET)), original);
  if (large) assert.deepEqual(await readFile(path.join(received.activePath, oversizedPath)), oversized);
  if (marker) assert.deepEqual(await readFile(path.join(received.activePath, VERSION)), Buffer.from(marker));
  assert.deepEqual(await snapshot(donor), donorBefore);
}

test("cancel after first real donor cache commit stops further writes and permits a verified retry", async t => {
  const { options, root } = await fixture(t);
  const before = await snapshot(options.selectedProjectRoot);
  const managedRoot = path.join(root, "Guest");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  const signalOwner = new AbortController();
  const writes = [];
  const originalPut = cache.put.bind(cache);
  cache.put = async (bytes, hash) => {
    const result = await originalPut(bytes, hash);
    writes.push(hash);
    if (writes.length === 1) signalOwner.abort();
    return result;
  };
  const request = { ...options, managedRoot, cache, maximumBufferedBytes: options.maximumScanBytes,
    isSelectedBaselineCurrent: () => true };
  await assert.rejects(prepareMatchingCopyCache({ ...request, signal: signalOwner.signal }),
    { code: "download_cancelled" });
  assert.equal(writes.length, 1);
  const signed = uniqueManifestChunks(options.manifest);
  const stored = signed.find(chunk => chunk.hash === writes[0]);
  assert.ok(stored);
  assert.equal(await cache.has(stored.hash, stored.size, true), true);
  const actualAfterCancel = [];
  for (const bucket of await readdir(cache.root)) actualAfterCancel.push(...await readdir(path.join(cache.root, bucket)));
  assert.deepEqual(actualAfterCancel, [stored.hash]);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
  const retry = await prepareMatchingCopyCache(request);
  assert.equal(retry.copiedChunkCount, signed.length - 1);
  assert.equal(writes.length, signed.length);
  for (const chunk of signed) assert.equal(await cache.has(chunk.hash, chunk.size, true), true);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
});

test("the bounded donor skips verified cache hits, repairs corrupt bytes and allows a later Seed fallback", async t => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const chunk = 4 * 1024 * 1024;
  const first = Buffer.alloc(chunk, 1);
  const second = Buffer.alloc(chunk, 2);
  const later = Buffer.alloc(chunk, 3);
  const tail = Buffer.alloc(65_536, 4);
  const f = await publicationFixture(root, { chunkSize: chunk, assetFiles: {
    "Assets/A-duplicate.bin": first,
    "Assets/A.bin": first,
    "Assets/B.bin": second,
    "Assets/C.bin": later,
    "Assets/D.bin": tail,
  } });
  const selectedProjectRoot = path.join(root, "donor");
  await cp(f.projectRoot, selectedProjectRoot, { recursive: true });
  const pin = unityProjectDescriptorFromBaseline(f.descriptor);
  await writeFile(path.join(selectedProjectRoot, UNITY_DESCRIPTOR_RELATIVE_PATH), JSON.stringify(pin));
  const { hash: firstHash } = f.manifest.files.find(file => file.path === "Assets/A.bin").chunks[0];
  const { hash: secondHash } = f.manifest.files.find(file => file.path === "Assets/B.bin").chunks[0];
  const { hash: laterHash } = f.manifest.files.find(file => file.path === "Assets/C.bin").chunks[0];
  const sessionId = "bounded-warm-donor";
  const transferToken = createTransferToken();
  const server = new DirectTransferServer({
    host: "127.0.0.1", port: 0, projectUuid: pin.projectUuid,
    sessionId, descriptor: f.descriptor, manifest: f.manifest, store: f.store, transferToken,
  });
  const { endpoint } = await server.start();
  t.after(() => server.stop());
  const seeds = [{ id: "warm-donor-seed", endpoint, transferToken }];
  for (const mode of ["cold", "warm", "corrupt", "lost-after-probe"]) {
    const managedRoot = path.join(root, "Guest-" + mode);
    const cache = new ChunkStore(path.join(managedRoot, "chunks"));
    await mkdir(cache.root, { recursive: true });
    if (mode !== "cold") {
      await cache.put(first, firstHash);
      await cache.put(second, secondHash);
    }
    if (mode === "corrupt") {
      await writeFile(cache.pathForHash(secondHash), later); // same size, different digest
      assert.equal(await cache.has(secondHash, chunk, false), true);
      assert.equal(await cache.has(secondHash, chunk, true), false);
    }
    let committing = false;
    const probes = [];
    const has = cache.has.bind(cache);
    const put = cache.put.bind(cache);
    cache.has = (hash, size, verify) => {
      if (!committing) probes.push({ hash, verify });
      return has(hash, size, verify);
    };
    cache.put = (bytes, hash) => {
      committing = true;
      return put(bytes, hash);
    };
    // The explicit pre-commit duplicate has() is recorded just before first put().
    const result = await prepareMatchingCopyCache({
      selectedProjectRoot, expectedBaseline: pin, trustedOwnerKeyId: f.owner.keyId,
      descriptor: f.descriptor, manifest: f.manifest, managedRoot, cache,
      maximumScanBytes: 16 * chunk, maximumBufferedBytes: 2 * chunk,
      isSelectedBaselineCurrent: () => true,
    });
    assert.equal(result.missingChunkCount, 0);
    assert.ok(result.copiedChunkBytes <= 2 * chunk);
    assert.equal(await has(secondHash, chunk, true), true);
    assert.ok(probes.every(probe => probe.verify === true));
    if (mode === "cold") {
      assert.deepEqual(new Set(probes.map(probe => probe.hash)), new Set([firstHash, secondHash]));
      assert.equal(result.copiedChunkBytes, 2 * chunk);
      continue;
    }
    assert.equal(await has(laterHash, chunk, true), true);
    assert.equal(probes.filter(probe => probe.hash === firstHash).length, 1);
    if (mode === "corrupt") {
      assert.equal(result.copiedChunkBytes, 2 * chunk);
      continue;
    }
    assert.ok(result.copiedChunkBytes >= chunk + tail.length);
    if (mode === "lost-after-probe") {
      await writeFile(cache.pathForHash(firstHash), later);
      assert.equal(await has(firstHash, chunk, true), false);
    }
    const received = await new SwarmDownloader({ store: cache }).download({ seeds, manifest: f.manifest, sessionId });
    assert.equal(received.transferredBytes, mode === "warm" ? 0 : chunk);
    assert.equal(received.peers[0]?.chunkAttempts ?? 0, mode === "warm" ? 0 : 1);
    assert.equal(await has(firstHash, chunk, true), true);
  }
});

test("receiving may reuse small verified files beyond the full-copy scan budget without calling skipped bytes missing", async t => {
  const { options, root } = await fixture(t);
  const selectedBefore = await snapshot(options.selectedProjectRoot);
  const managedRoot = path.join(root, "guest-bounded");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  const maximumScanBytes = CHUNK + 4096;
  await assert.rejects(previewMatchingProjectCopy({ ...options, maximumScanBytes }), { code: "matching_copy_scan_limit" });
  const report = await prepareMatchingCopyCache({
    ...options, maximumScanBytes, managedRoot, cache, maximumBufferedBytes: maximumScanBytes,
    isSelectedBaselineCurrent: () => true,
  });
  const big = options.manifest.files.find(file => file.path === ASSET);
  assert.equal(report.state, "matching_copy_partial_preview");
  assert.equal(report.unscannedFileCount, 1);
  assert.equal(report.unverifiedChunkCount, 1);
  assert.equal(report.unverifiedChunkBytes, CHUNK);
  assert.equal(report.missingChunkCount, 0);
  assert.equal(report.missingOrChangedFileCount, 0);
  assert.equal(report.matchingFileCount + report.unscannedFileCount, options.manifest.totalFiles);
  assert.equal(await cache.has(big.chunks[0].hash, CHUNK, true), true);
  assert.equal(await cache.has(big.chunks[1].hash, CHUNK, true), false);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), selectedBefore);
});

test("streamed matching-copy cache writes stop on cancellation, preserving exact signed chunks and donor files", async t => {
  const { options, root } = await fixture(t);
  const before = await snapshot(options.selectedProjectRoot);
  const managedRoot = path.join(root, "stream-guest");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  const controller = new AbortController();
  const put = cache.put.bind(cache);
  const writes = [];
  cache.put = async (bytes, hash) => {
    const result = await put(bytes, hash);
    writes.push(hash);
    if (writes.length === 2) controller.abort();
    return result;
  };
  const args = { ...options, managedRoot, cache, maximumBufferedBytes: CHUNK,
    streamRemaining: true, isSelectedBaselineCurrent: () => true };
  await assert.rejects(prepareMatchingCopyCache({ ...args, signal: controller.signal }), { code: "download_cancelled" });
  assert.equal(writes.length, 2);
  const target = uniqueManifestChunks(options.manifest);
  for (const hash of writes) assert.equal(await cache.has(hash, target.find(chunk => chunk.hash === hash).size, true), true);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
  const result = await prepareMatchingCopyCache(args);
  assert.equal(result.copiedChunkCount + 2, target.length);
  assert.equal(writes.length, target.length);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
});

test("streaming cannot proceed after the live Baseline changes during additional cache writes", async t => {
  const { options, root } = await fixture(t);
  const before = await snapshot(options.selectedProjectRoot);
  const managedRoot = path.join(root, "stream-guest");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  let writes = 0;
  const put = cache.put.bind(cache);
  cache.put = async (bytes, hash) => { const result = await put(bytes, hash); writes++; return result; };
  await assert.rejects(prepareMatchingCopyCache({ ...options, managedRoot, cache,
    maximumBufferedBytes: CHUNK, streamRemaining: true,
    isSelectedBaselineCurrent: () => writes < 2,
  }), { code: "matching_copy_baseline_stale" });
  assert.equal(writes, 2);
  assert.deepEqual(await snapshot(options.selectedProjectRoot), before);
});

test("streamed reuse rechecks the exact donor descriptor before copying the second pass", async t => {
  const { options, root, descriptorPath, local } = await fixture(t);
  const managedRoot = path.join(root, "stream-guest");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  const put = cache.put.bind(cache);
  let writes = 0;
  cache.put = async (bytes, hash) => {
    const result = await put(bytes, hash);
    if (++writes === 1) await writeFile(descriptorPath, JSON.stringify({ ...local, baselineRevision: local.baselineRevision + 1 }));
    return result;
  };
  await assert.rejects(prepareMatchingCopyCache({ ...options, managedRoot, cache,
    maximumBufferedBytes: CHUNK, streamRemaining: true, isSelectedBaselineCurrent: () => true,
  }), { code: "matching_copy_identity_mismatch" });
  assert.equal(writes, 1);
  assert.equal(JSON.parse(await readFile(descriptorPath, "utf8")).baselineRevision, local.baselineRevision + 1);
});

test("streamed signed prefix reuse preserves edited copies and transfers only absent signed chunks", async t => {
  const tail = Buffer.alloc(19, 3);
  const { options, original, root, hostStore } = await fixture(t, tail);
  const { descriptor, manifest, selectedProjectRoot } = options;
  const sessionId = randomUUID();
  const transferToken = createTransferToken();
  const server = new DirectTransferServer({ host: "127.0.0.1", port: 0, projectUuid: descriptor.projectUuid,
    sessionId, descriptor, manifest, store: hostStore, transferToken });
  const { endpoint } = await server.start();
  t.after(() => server.stop());
  const mesh = path.join(selectedProjectRoot, ASSET);
  for (const [mode, expected] of [["one-extra-byte", 0], ["long-suffix", 0],
    ["edited-prefix", CHUNK], ["truncated-tail", tail.length]]) {
    await t.test(mode, async () => {
      const bytes = Buffer.from(original);
      if (mode === "edited-prefix") bytes[CHUNK] ^= 1;
      await writeFile(mesh, bytes);
      await filesystem.truncate(mesh, mode === "truncated-tail" ? bytes.length - 1 :
        mode === "one-extra-byte" ? bytes.length + 1 : bytes.length + 1024 * 1024);
      const before = await snapshot(selectedProjectRoot);
      const common = { ...options, maximumScanBytes: manifest.totalBytes };
      if (mode !== "truncated-tail") await assert.rejects(previewMatchingProjectCopy(common),
        { code: "matching_copy_scan_limit" }); // The pure preview is still a strict whole-file scan.
      const managedRoot = path.join(root, "guest-" + mode);
      const cache = new ChunkStore(path.join(managedRoot, "chunks"));
      await mkdir(cache.root, { recursive: true });
      const report = await prepareMatchingCopyCache({ ...common, managedRoot, cache, maximumBufferedBytes: CHUNK,
        streamRemaining: true, isSelectedBaselineCurrent: () => true });
      const result = await new SwarmDownloader({ store: cache }).download({
        seeds: [{ id: "seed", endpoint, transferToken }], manifest, sessionId });
      t.diagnostic(mode + ": transferred " + result.transferredBytes + " bytes; " +
        report.matchingFileCount + "/" + manifest.totalFiles + " exact files");
      assert.equal(result.transferredBytes, expected);
      assert.equal(result.peers[0].chunkAttempts, expected ? 1 : 0);
      assert.equal(report.matchingFileCount, manifest.totalFiles - 1);
      assert.equal(report.missingOrChangedFileCount, 1);
      assert.equal(report.missingChunkBytes, expected);
      const destination = path.join(managedRoot, "materialized");
      await materializeProjectFiles(destination, manifest, cache);
      assert.deepEqual(await readFile(path.join(destination, ASSET)), original);
      assert.deepEqual(await snapshot(selectedProjectRoot), before);
    });
  }
});

test("the signed Unity version cannot be accepted as only a prefix", async t => {
  const { options, root } = await fixture(t);
  const managedRoot = path.join(root, "guest-version");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  await filesystem.appendFile(path.join(options.selectedProjectRoot, VERSION), "\n");
  await assert.rejects(prepareMatchingCopyCache({ ...options, maximumScanBytes: options.manifest.totalBytes,
    managedRoot, cache, maximumBufferedBytes: CHUNK, streamRemaining: true, isSelectedBaselineCurrent: () => true }),
    { code: "matching_copy_version_mismatch" });
  assert.deepEqual(await readdir(cache.root), []);
});

test("both receive passes stop reading the selected asset at the signed byte boundary", async t => {
  const { options, original, root } = await fixture(t, Buffer.alloc(19, 4));
  const mesh = path.join(options.selectedProjectRoot, ASSET);
  await filesystem.truncate(mesh, original.length + 1024 * 1024);
  const managedRoot = path.join(root, "guest");
  const cache = new ChunkStore(path.join(managedRoot, "chunks"));
  await mkdir(cache.root, { recursive: true });
  const open = filesystem.open;
  const endByPass = [];
  filesystem.open = async (name, ...args) => {
    const handle = await open(name, ...args);
    if (name !== mesh) return handle;
    const index = endByPass.push(0) - 1;
    const read = handle.read.bind(handle);
    handle.read = async (buffer, offset, length, position) => {
      endByPass[index] = Math.max(endByPass[index], position + length);
      return read(buffer, offset, length, position);
    };
    return handle;
  };
  syncBuiltinESMExports();
  try {
    await prepareMatchingCopyCache({ ...options, managedRoot, cache, maximumScanBytes: options.manifest.totalBytes,
      maximumBufferedBytes: CHUNK, streamRemaining: true, isSelectedBaselineCurrent: () => true });
    assert.deepEqual(endByPass, [original.length, original.length]);
  } finally {
    filesystem.open = open;
    syncBuiltinESMExports();
  }
});
