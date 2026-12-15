import assert from "node:assert/strict";
import test from "node:test";
import filesystem from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import path from "node:path";
import { buildManifest } from "../src/manifest.mjs";
import { ChunkStore } from "../src/content-store.mjs";
import { sha256 } from "../src/hash.mjs";
import { discoverProjectContent } from "../src/path-policy.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const PROJECT_UUID = "12345678-1234-4234-8234-123456789abc";
const EDITOR_VERSION_BYTES = "m_EditorVersion: 6000.3.21f1\n";

async function fixture(assetFiles = { "Assets/Target.txt": "initial Asset bytes" }) {
  const root = await temporaryRoot("teamforge-capture-boundary-");
  const project = path.join(root, "project");
  await createUnityProject(project, { assetFiles });
  return { root, project };
}

function publish(f, store = { put: async () => {} }) {
  return buildManifest({
    projectRoot: f.project, projectUuid: PROJECT_UUID, baselineRevision: 1, store,
  });
}

// Count the filesystem work one capture really performs. The capture boundary
// is a bounded claim: discovery, hashing, one verification rescan and no
// repeated byte reads. Keep that claim falsifiable instead of trusting the
// implementation shape.
async function withScanCounters(operation) {
  const counts = { readdir: 0, lstat: 0, opens: new Map() };
  const originals = {
    readdir: filesystem.readdir,
    lstat: filesystem.lstat,
    open: filesystem.open,
  };
  filesystem.readdir = (...args) => {
    counts.readdir += 1;
    return originals.readdir(...args);
  };
  filesystem.lstat = (...args) => {
    counts.lstat += 1;
    return originals.lstat(...args);
  };
  filesystem.open = (...args) => {
    const target = String(args[0]);
    counts.opens.set(target, (counts.opens.get(target) ?? 0) + 1);
    return originals.open(...args);
  };
  syncBuiltinESMExports();
  try {
    return { result: await operation(), counts };
  } finally {
    Object.assign(filesystem, originals);
    syncBuiltinESMExports();
  }
}

function openCount(f, counts, relativePath) {
  return counts.opens.get(path.join(f.project, ...relativePath.split("/"))) ?? 0;
}

function rejectsSourceChange(f) {
  return (error) => {
    assert.equal(error.code, "source_changed");
    assert.equal(error.message.includes(f.root), false, "Diagnostics must not reveal the absolute source path.");
    assert.equal(error.details, undefined);
    return true;
  };
}

// Mutate the saved source once while a later file's chunk is being stored, so
// the change lands after the affected file was already hashed (#659).
function driftDuringStore(f, change) {
  const state = { changed: false };
  const attempt = publish(f, {
    put: async (bytes) => {
      if (!state.changed && bytes.toString("utf8") === EDITOR_VERSION_BYTES) {
        state.changed = true;
        await change();
      }
    },
  });
  return { attempt, state };
}

test("built-in and wrapped stores produce identical Manifest and cached bytes", async () => {
  const bytes = Buffer.alloc(2_100_000, 0x61);
  bytes[bytes.length - 1] = 0x62;
  const f = await fixture({ "Assets/Target.bin": bytes });
  try {
    const direct = new ChunkStore(path.join(f.root, "direct"));
    const wrapped = new ChunkStore(path.join(f.root, "wrapped"));
    const put = wrapped.put.bind(wrapped);
    const seen = [];
    wrapped.put = async (buffer, expectedHash) => {
      assert.equal(expectedHash, sha256(buffer));
      seen.push(expectedHash);
      await put(buffer, expectedHash);
      // A custom store does not have to return a digest.
    };
    const primary = await publish(f, direct);
    const fallback = await publish(f, wrapped);
    assert.deepEqual(primary.manifest, fallback.manifest);
    assert.equal(primary.manifestHash, fallback.manifestHash);
    assert.equal(seen.length, primary.manifest.totalChunks);
    const entry = primary.manifest.files.find(file => file.path === "Assets/Target.bin");
    for (const store of [direct, wrapped]) {
      const chunks = await Promise.all(entry.chunks.map(({ hash, size }) => store.read(hash, size)));
      assert.deepEqual(Buffer.concat(chunks), bytes);
    }
    assert.deepEqual((await publish(f, direct)).manifest, primary.manifest, "Verified cache hits preserve hashes");
  } finally {
    await cleanup(f.root);
  }
});

test("custom stores retain the expected digest and their original write failure", async () => {
  const f = await fixture();
  try {
    const baseline = await publish(f);
    const seen = [];
    const custom = {
      get put() {
        return function (buffer, expectedHash) {
          assert.equal(this, custom, "Continue to bind the native store receiver");
          assert.equal(expectedHash, sha256(buffer));
          seen.push(expectedHash);
          return "unused custom result";
        };
      },
    };
    const result = await publish(f, custom);
    assert.equal(seen.length, baseline.manifest.totalChunks);
    assert.deepEqual(result.manifest, baseline.manifest);

    const failure = new Error("synthetic chunk write failure");
    let writes = 0;
    await assert.rejects(publish(f, {
      put() { writes += 1; throw failure; },
    }), error => error === failure);
    assert.equal(writes, 1, "Do not attempt a later chunk after a failed write");
  } finally {
    await cleanup(f.root);
  }
});

test("capture keeps one discovery snapshot: two observations per file and one byte read (#659)", async () => {
  const f = await fixture({
    "Assets/Target.txt": "initial Asset bytes",
    "Assets/Second.bin": "second Asset bytes",
    "Assets/Settings.json": "{\"label\":\"stable\"}",
    "Assets/Target.txt.meta": "guid: abcdef1234567890abcdef1234567890\n",
  });
  try {
    const discovery = await withScanCounters(() => discoverProjectContent(f.project));
    const capture = await withScanCounters(() => publish(f));
    assert.equal(capture.result.manifest.totalFiles, 7);
    // One discovery walk plus one verification walk after hashing. The single
    // extra listing is the embedded-package coverage check on Packages/.
    assert.equal(capture.counts.readdir, discovery.counts.readdir * 2 + 1);
    // Hashing never re-reads a saved file: the verification rescan compares
    // recorded identities instead of bytes.
    assert.equal(openCount(f, capture.counts, "Assets/Target.txt"), 1);
    assert.equal(openCount(f, capture.counts, "Assets/Target.txt.meta"), 1);
    for (const relative of ["Assets/Settings.json", "Packages/manifest.json", "Packages/packages-lock.json"]) {
      assert.equal(openCount(f, capture.counts, relative), 2,
        `${relative} is inspected for Owner identity once and hashed once.`);
    }
    assert.ok(capture.counts.lstat >= discovery.counts.lstat * 2,
      "Discovery, hashing and the verification rescan all inspect saved identities.");
  } finally { await cleanup(f.root); }
});

test("capture stays bounded and stable on a large saved project (#659)", async () => {
  const assetFiles = {};
  for (let index = 0; index < 1200; index += 1) {
    assetFiles[`Assets/Bulk/File${String(index).padStart(4, "0")}.asset`] = `asset ${index}\n`;
  }
  const f = await fixture(assetFiles);
  try {
    const discovery = await withScanCounters(() => discoverProjectContent(f.project));
    const expectedBytes = discovery.result.files
      .reduce((total, file) => total + Number(file.sourceIdentity.size), 0);
    const started = Date.now();
    const capture = await withScanCounters(() => publish(f));
    const elapsed = Date.now() - started;
    assert.equal(capture.result.manifest.totalFiles, discovery.result.files.length);
    assert.equal(capture.result.manifest.totalBytes, expectedBytes);
    assert.equal(capture.counts.readdir, discovery.counts.readdir * 2 + 1,
      "A large saved project still gets exactly one verification pass, never a rescan loop.");
    assert.ok(elapsed < 20_000, `1200 saved files must not stall capture (${elapsed}ms).`);
    assert.deepEqual((await publish(f)).manifest, capture.result.manifest);
  } finally { await cleanup(f.root); }
});

test("capture rejects a Unity .meta change while the Asset bytes stay identical (#659)", async () => {
  const f = await fixture();
  try {
    await filesystem.writeFile(`${path.join(f.project, "Assets", "Target.txt")}.meta`,
      "guid: abcdef1234567890abcdef1234567890\n");
    const { attempt, state } = driftDuringStore(f, () => filesystem.writeFile(
      path.join(f.project, "Assets", "Target.txt.meta"),
      "guid: 11111111111111111111111111111111\n",
    ));
    await assert.rejects(attempt, rejectsSourceChange(f));
    assert.equal(state.changed, true, "Only the .meta marker moved; the Asset bytes were unchanged.");
  } finally { await cleanup(f.root); }
});

test("capture rejects package metadata drift and still rebuilds the exact earlier candidate (#659)", async () => {
  const f = await fixture();
  const lockPath = path.join(f.project, "Packages", "packages-lock.json");
  try {
    const approved = await publish(f);
    const original = await filesystem.readFile(lockPath, "utf8");
    const { attempt, state } = driftDuringStore(f, () => filesystem.writeFile(
      lockPath,
      `${JSON.stringify({ dependencies: { "com.example.late": "1.0.0" } }, null, 2)}\n`,
    ));
    await assert.rejects(attempt, rejectsSourceChange(f));
    assert.equal(state.changed, true);
    // Restoring the reviewed metadata reproduces the exact earlier candidate
    // instead of publishing the unreviewed package change or losing the work.
    await filesystem.writeFile(lockPath, original);
    const retried = await publish(f);
    assert.equal(retried.manifestHash, approved.manifestHash);
  } finally { await cleanup(f.root); }
});

test("capture treats a same-byte rewrite as a new saved source identity (#659)", async () => {
  const f = await fixture();
  try {
    const approved = await publish(f);
    const { attempt, state } = driftDuringStore(f, () => filesystem.writeFile(
      path.join(f.project, "Assets", "Target.txt"), "initial Asset bytes",
    ));
    await assert.rejects(attempt, rejectsSourceChange(f));
    assert.equal(state.changed, true);
    // The conservative rule is deliberate: a rewrite is re-reviewed even when
    // the bytes happen to match, so no unreviewed save reaches a candidate.
    assert.equal((await publish(f)).manifest.manifestHash, approved.manifest.manifestHash);
  } finally { await cleanup(f.root); }
});
