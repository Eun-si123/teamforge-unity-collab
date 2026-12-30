import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { readFile, readdir, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { createDescriptor } from "../src/descriptor.mjs";
import { createTransferToken, DirectTransferServer } from "../src/direct-transfer-server.mjs";
import { sha256 } from "../src/hash.mjs";
import { generateIdentity } from "../src/identity.mjs";
import { summarizeCheckpointReview } from "../src/host-checkpoint-preview.mjs";
import { calculateManifestHash, validateManifest } from "../src/manifest.mjs";
import { LEGACY_TRANSFER_DEFAULTS } from "../src/policy-profile.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { assertPublicationManifestFits, writePublicationMetadata } from "../src/publication-metadata.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

async function draftFixture(t) {
  const root = await temporaryRoot("teamforge-draft-metadata-");
  t.after(() => cleanup(root));
  const projectRoot = path.join(root, "source");
  const managedRoot = path.join(root, "managed");
  const projectId = "interrupted-draft";
  await createUnityProject(projectRoot, { assetFiles: { "Assets/Work.txt": "recorded work\n" } });
  const engine = new ProjectPeerEngine({ managedRoot });
  const prepare = (baselineRevision = 1) => engine.preparePublication({ projectRoot, projectId, baselineRevision });
  const draft = await prepare();
  const metadataRoot = engine.metadataRoot(draft.project.projectUuid);
  return { root, projectRoot, managedRoot, projectId, engine, prepare, draft,
    manifestPath: path.join(metadataRoot, "manifests", `${draft.manifest.manifestHash}.json`),
    descriptorPath: path.join(metadataRoot, "descriptors", `${draft.descriptor.descriptorHash}.json`) };
}

test("same-hash draft retries accept equivalent JSON and preserve a conflicting record (#660)", async (t) => {
  const f = await draftFixture(t);
  const compact = JSON.stringify(f.draft.manifest);
  await writeFile(f.manifestPath, compact);
  const reversed = JSON.stringify(Object.fromEntries(Object.entries(f.draft.descriptor).reverse()));
  await writeFile(f.descriptorPath, reversed);
  await f.prepare();
  assert.equal(await readFile(f.manifestPath, "utf8"), compact);
  assert.equal(await readFile(f.descriptorPath, "utf8"), reversed);

  const conflicting = JSON.stringify({ ...f.draft.manifest, totalBytes: f.draft.manifest.totalBytes + 1 });
  await writeFile(f.manifestPath, conflicting);
  await assert.rejects(f.prepare(), { code: "metadata_hash_collision" });
  assert.equal(await readFile(f.manifestPath, "utf8"), conflicting);
});

test("Seed and Guest refuse a signed Baseline that exceeds the saved metadata limit (#674)", async (t) => {
  const f = await draftFixture(t);
  const emptyHash = sha256(Buffer.alloc(0));
  const extraFiles = Array.from({ length: 56_000 }, (_, i) => ({
    path: `Assets/Budget-${String(i).padStart(5, "0")}-${"한".repeat(20)}.txt`,
    kind: "asset",
    size: 0,
    fileHash: emptyHash,
    executable: false,
    script: false,
    chunks: [],
  }));
  const files = [...extraFiles, ...f.draft.manifest.files];
  const manifest = { ...f.draft.manifest, files, totalFiles: files.length };
  const limit = LEGACY_TRANSFER_DEFAULTS.maxJsonBytes;
  // A compact wire response omits the saved newline. Fit the wire exactly,
  // with bounded multibyte filenames, so refusal must occur on the Guest
  // before trust review, not as an HTTP response-size failure.
  const remaining = limit - Buffer.byteLength(JSON.stringify(manifest));
  assert.ok(remaining > 0 && Math.ceil(remaining / extraFiles.length) < 100);
  for (const [i, file] of extraFiles.entries()) {
    const padding = Math.floor(remaining / extraFiles.length) + (i < remaining % extraFiles.length ? 1 : 0);
    file.path += "x".repeat(padding);
  }
  manifest.manifestHash = calculateManifestHash(manifest);
  validateManifest(manifest);

  // The one-byte smaller, still-valid revision is publishable and immutable.
  const fittingFiles = files.map((file, i) => i === 0 ? { ...file, path: file.path.slice(0, -1) } : file);
  const fitting = { ...manifest, files: fittingFiles };
  fitting.manifestHash = calculateManifestHash(fitting);
  validateManifest(fitting);
  // A unchanged at the exact saved-byte limit can be reused at revision 9.
  // A changed B would need one extra byte to encode revision 10.
  const ninth = { ...fitting, baselineRevision: 9 };
  ninth.manifestHash = calculateManifestHash(ninth);
  assert.equal(summarizeCheckpointReview(f.engine, ninth, ninth, 10).review.requiresCompactGuest, true);
  assert.throws(() => summarizeCheckpointReview(f.engine, f.draft.manifest, ninth, 10), { code: "metadata_too_large" });
  assert.equal(assertPublicationManifestFits(fitting), true);
  assert.equal(assertPublicationManifestFits(f.draft.manifest), false);
  const target = path.join(f.root, "exact-fit-manifest.json");
  // A lookalike record must not silently opt a generic writer into compact storage.
  await assert.rejects(writePublicationMetadata(target, fitting), { code: "metadata_too_large" });
  await writePublicationMetadata(target, fitting, { isManifest: true });
  const written = await readFile(target, "utf8");
  assert.equal(Buffer.byteLength(written), limit);
  assert.equal(written, JSON.stringify(fitting) + "\n");
  validateManifest(JSON.parse(written), { expectedManifestHash: fitting.manifestHash });
  await assert.rejects(writePublicationMetadata(target, manifest, { isManifest: true }), { code: "metadata_too_large" });
  assert.equal(await readFile(target, "utf8"), written);

  const descriptor = createDescriptor({
    ...f.draft.descriptor, manifestHash: manifest.manifestHash, ownerIdentity: f.draft.ownerIdentity,
  });
  assert.equal(Buffer.byteLength(JSON.stringify(manifest)), limit, "fits on the wire");
  assert.equal(Buffer.byteLength(JSON.stringify(manifest) + "\n"), limit + 1);
  assert.ok(Buffer.byteLength(JSON.stringify(manifest, null, 2) + "\n") > limit, "too large when saved");

  await t.test("before starting a Seed", async () => {
    let seed;
    try {
      await assert.rejects(async () => {
        seed = await f.engine.startSeed({ publication: { ...f.draft, manifest, descriptor }, sessionId: "budget" });
      }, { code: "metadata_too_large" });
      assert.equal(await f.engine.publishedBaseline(f.draft.project.projectUuid), null);
    } finally {
      await seed?.stop();
    }
  });

  await t.test("before saving metadata from a compatible older Seed", async () => {
    const sessionId = "budget";
    const transferToken = createTransferToken();
    const projectUuid = f.draft.project.projectUuid;
    const seed = new DirectTransferServer({
      sessionId, projectUuid, manifest, descriptor, store: f.draft.store, transferToken,
    });
    const guest = new ProjectPeerEngine({ managedRoot: path.join(f.root, "guest") });
    try {
      const { endpoint } = await seed.start();
      const snapshot = {
        baseline: descriptor,
        peers: [{ ...descriptor, connectionId: "seed", seedRank: 0, endpoint, transferToken }],
      };
      await assert.rejects(guest.syncFromSnapshot({
        projectId: f.projectId, snapshot, sessionId,
        trustApproval: async () => assert.fail("oversized metadata cannot reach trust review"),
      }), { code: "metadata_too_large" });
      assert.equal(await guest.publishedBaseline(projectUuid), null);
      await assert.rejects(readFile(path.join(guest.metadataRoot(projectUuid), "current.json")), { code: "ENOENT" });
    } finally {
      await seed.stop();
    }
  });
});

test("Publication metadata accepts the exact UTF-8 limit and preserves an oversized existing file (#674)", async (t) => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const destination = path.join(root, "manifest.json");
  const limit = LEGACY_TRANSFER_DEFAULTS.maxJsonBytes;
  const available = limit - Buffer.byteLength(JSON.stringify({ label: "" }, null, 2) + "\n");
  const value = { label: "한".repeat(Math.floor(available / 3)) + "x".repeat(available % 3) };
  await writePublicationMetadata(destination, value);
  const exact = await readFile(destination, "utf8");
  assert.equal(Buffer.byteLength(exact), limit);
  await assert.rejects(writePublicationMetadata(destination, { label: value.label + "x" }), { code: "metadata_too_large" });
  const oversized = exact + " ";
  await writeFile(destination, oversized);
  await assert.rejects(writePublicationMetadata(destination, value), { code: "metadata_too_large" });
  assert.equal(await readFile(destination, "utf8"), oversized);
});

test("retry rebuilds a torn draft and retains the earlier bytes without approving it (#660)", async (t) => {
  const f = await draftFixture(t);
  const torn = '{"unfinished":';
  for (const destination of [f.manifestPath, f.descriptorPath]) await writeFile(destination, torn);

  const rebuilt = await f.prepare();
  assert.equal(rebuilt.descriptor.descriptorHash, f.draft.descriptor.descriptorHash);
  for (const [destination, expected] of [[f.manifestPath, f.draft.manifest], [f.descriptorPath, f.draft.descriptor]]) {
    assert.deepEqual(JSON.parse(await readFile(destination, "utf8")), expected);
    const entry = (await readdir(path.dirname(destination))).find((name) => name.endsWith(".interrupted"));
    assert.ok(entry);
    assert.equal(await readFile(path.join(path.dirname(destination), entry), "utf8"), torn);
  }
  assert.equal(await f.engine.publishedBaseline(f.draft.project.projectUuid), null);
});

test("unverified draft evidence without an Owner key prevents creating a replacement Owner (#660)", async (t) => {
  const f = await draftFixture(t);
  await writeFile(f.descriptorPath, '{"unfinished":');
  const keyPath = f.engine.ownerKeyPath(f.draft.project.projectUuid);
  await rm(keyPath);
  await assert.rejects(f.prepare(), { code: "owner_key_missing" });
  await assert.rejects(readFile(keyPath), { code: "ENOENT" });
  await rm(f.descriptorPath);
  await assert.rejects(f.prepare(), { code: "owner_key_missing" });
  await assert.rejects(readFile(keyPath), { code: "ENOENT" });
});

test("conflicting signed draft Owners cannot become authority by filename order (#660)", async (t) => {
  const f = await draftFixture(t);
  const other = createDescriptor({
    ...f.draft.descriptor,
    ownerIdentity: generateIdentity("Conflicting test draft Owner"),
  });
  const otherPath = path.join(path.dirname(f.descriptorPath), `${other.descriptorHash}.json`);
  await writeFile(otherPath, JSON.stringify(other));
  const keyPath = f.engine.ownerKeyPath(f.draft.project.projectUuid);
  const priorKey = await readFile(keyPath);
  await assert.rejects(f.prepare(), { code: "owner_key_conflict" });
  assert.deepEqual(await readFile(keyPath), priorKey);
});

test("approved Owner evidence isolates an unrelated torn draft and protects the approved record (#660)", async (t) => {
  const f = await draftFixture(t);
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  t.after(() => server.stop());
  const address = await server.start();
  const running = await f.engine.startSeed({ publication: f.draft, publish: true, coordinatorOptions: {
    serverAddress: `http://127.0.0.1:${address.port}`, realtimePath: address.wsPath,
    projectId: f.projectId, sessionId: "editor-session", userId: "owner", userName: "Owner",
  } });
  await running.stop();
  const unrelated = path.join(path.dirname(f.descriptorPath), `${"0".repeat(64)}.json`);
  const torn = '{"unrelated":';
  await writeFile(unrelated, torn, { flag: "wx" });
  await writeFile(path.join(f.projectRoot, "Assets", "Work.txt"), "next local edit\n");
  const next = await f.prepare(2);
  assert.equal(next.descriptor.ownerKeyId, f.draft.descriptor.ownerKeyId);
  assert.equal(await readFile(unrelated, "utf8"), torn);
  assert.equal((await f.engine.publishedBaseline(f.draft.project.projectUuid)).baselineRevision, 1);

  await writeFile(path.join(f.projectRoot, "Assets", "Work.txt"), "recorded work\n");
  await writeFile(f.manifestPath, torn);
  await assert.rejects(f.prepare(), { code: "metadata_hash_collision" });
  assert.equal(await readFile(f.manifestPath, "utf8"), torn);
});

async function killDraftWriter(f, boundary) {
  const input = path.join(f.root, "draft-child.json");
  await writeFile(input, JSON.stringify({ boundary, manifestPath: f.manifestPath, managedRoot: f.managedRoot,
    projectRoot: f.projectRoot, projectId: f.projectId }));
  const engineUrl = new URL("../src/project-peer.mjs", import.meta.url).href;
  const child = spawn(process.execPath, ["--input-type=module", "-e", `
    import fs from 'node:fs/promises';
    import { syncBuiltinESMExports } from 'node:module';
    const input = JSON.parse(await fs.readFile(process.argv[1], 'utf8'));
    const fsWrite = fs.writeFile;
    const fsRename = fs.rename;
    const waitForKill = async () => {
      process.send('at_metadata_boundary');
      await new Promise(() => setInterval(() => {}, 1000));
    };
    fs.writeFile = async (destination, bytes, options) => {
      if (input.boundary === 'temporary write' && String(destination).startsWith(input.manifestPath + '.') &&
          String(destination).endsWith('.tmp')) {
        await fsWrite(destination, bytes.slice(0, 16), options);
        return waitForKill();
      }
      return fsWrite(destination, bytes, options);
    };
    fs.rename = async (source, destination) => {
      if (input.boundary === 'legacy draft replacement' && destination === input.manifestPath) return waitForKill();
      return fsRename(source, destination);
    };
    syncBuiltinESMExports();
    const { ProjectPeerEngine } = await import(${JSON.stringify(engineUrl)});
    const engine = new ProjectPeerEngine({ managedRoot: input.managedRoot });
    await engine.preparePublication({ projectRoot: input.projectRoot, projectId: input.projectId, baselineRevision: 1 });
  `, input], { stdio: ["ignore", "ignore", "inherit", "ipc"] });
  const exited = once(child, "exit");
  try {
    const [message] = await Promise.race([
      once(child, "message", { signal: AbortSignal.timeout(12_000) }),
      exited.then(([code, signal]) => assert.fail(`Writer exited before metadata boundary (${code}, ${signal})`)),
    ]);
    assert.equal(message, "at_metadata_boundary");
    assert.equal(child.kill("SIGKILL"), true);
    assert.deepEqual(await exited, [null, "SIGKILL"]);
  } finally {
    if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
    await exited;
  }
}

test("a killed draft writer leaves canonical metadata retryable (#660)", {
  skip: !["linux", "win32"].includes(process.platform) && "no crash-released lock on this platform",
}, async (t) => {
  for (const boundary of ["temporary write", "legacy draft replacement"]) {
    await t.test(boundary, async (t) => {
      const f = await draftFixture(t);
      const torn = '{"old":';
      if (boundary === "temporary write") await rm(f.manifestPath);
      else await writeFile(f.manifestPath, torn);
      await killDraftWriter(f, boundary);
      if (boundary === "temporary write") {
        await assert.rejects(readFile(f.manifestPath), { code: "ENOENT" });
      } else {
        assert.equal(await readFile(f.manifestPath, "utf8"), torn);
        const archives = (await readdir(path.dirname(f.manifestPath))).filter((name) => name.endsWith(".interrupted"));
        assert.equal(archives.length, 1);
        assert.equal(await readFile(path.join(path.dirname(f.manifestPath), archives[0]), "utf8"), torn);
      }
      const retry = await f.prepare();
      assert.deepEqual(JSON.parse(await readFile(f.manifestPath, "utf8")), retry.manifest);
      assert.equal(await f.engine.publishedBaseline(f.draft.project.projectUuid), null);
    });
  }
});

test("concurrent same-hash metadata writers install the same immutable bytes (#660)", async (t) => {
  const f = await draftFixture(t);
  await rm(f.manifestPath);
  await rm(f.descriptorPath);
  for (const [destination, value] of [[f.manifestPath, f.draft.manifest], [f.descriptorPath, f.draft.descriptor]]) {
    await Promise.all([writePublicationMetadata(destination, value), writePublicationMetadata(destination, value)]);
    assert.deepEqual(JSON.parse(await readFile(destination, "utf8")), value);
    assert.deepEqual(await readdir(path.dirname(destination)), [path.basename(destination)]);
  }
  assert.equal((await f.prepare()).descriptor.descriptorHash, f.draft.descriptor.descriptorHash);
});
