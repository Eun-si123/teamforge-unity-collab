import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import test from "node:test";
import { inspectRecoveryAssetIdentities, duplicateAssetGuids } from "../src/recovery-asset-identity.mjs";

const hash = bytes => createHash("sha256").update(bytes).digest("hex");
const guid = "abcdef0123456789".repeat(2);
function fixture(entries) {
  const chunks = new Map();
  const files = Object.entries(entries).map(([path, parts]) => {
    const bytes = parts.map(part => Buffer.from(part));
    let offset = 0;
    const rows = bytes.map(value => {
      const digest = hash(value);
      chunks.set(digest, value);
      const row = { hash: digest, size: value.length, offset };
      offset += value.length;
      return row;
    });
    return { path, size: offset, fileHash: hash(Buffer.concat(bytes)), chunks: rows };
  });
  return { files, store: { async read(digest) { return chunks.get(digest); } } };
}

test("canonical GUID reader streams long importer lines and split UTF-8/header bytes without guessing nested GUIDs", async () => {
  const f = fixture({
    "Assets/A.mat.meta": ["\uFEFFfileFormatVersion: 2\r\n gu", "id: nested\r\ng", "uid: " + guid.slice(0, 7),
      guid.slice(7).toUpperCase() + "\r\nNativeFormatImporter:\n  userData: ", "x".repeat(150_000), "\n"],
    "Packages/com.example/B.asset.meta": ["fileFormatVersion: 2\nguid: " + guid + "\n"],
    "Assets/C.meta": ["fileFormatVersion: 2\nguid: " + guid + "\nguid: " + guid + "\n"],
    "Assets/D.meta": ["fileFormatVersion: 2\nguid: " + "0".repeat(32)],
    "Assets/E.meta": ["fileFormatVersion: 2\nguid: " + guid, Buffer.from([0xff])],
    "Assets/F.meta": ["fileFormatVersion: 2\n  guid: " + guid],
  });
  const { snapshots } = await inspectRecoveryAssetIdentities({ host: f }, f.store);
  assert.deepEqual([...snapshots.host.identities], [["Assets/A.mat.meta", guid], ["Packages/com.example/B.asset.meta", guid]]);
  assert.equal(snapshots.host.unidentified.length, 4);
  assert.deepEqual(duplicateAssetGuids(snapshots.host.identities), [
    { guid, paths: ["Assets/A.mat.meta", "Packages/com.example/B.asset.meta"] },
  ]);
});

test("missing historical metadata is explicitly unknown; cancellation and reconstructed hash errors are not swallowed", async () => {
  const f = fixture({ "Assets/A.meta": ["fileFormatVersion: 2\nguid: " + guid + "\n"] });
  const missing = { async read() { throw Object.assign(new Error("not retained"), { code: "chunk_unavailable" }); } };
  const { snapshots } = await inspectRecoveryAssetIdentities({ base: f }, missing);
  assert.deepEqual(snapshots.base.unidentified, [{ path: "Assets/A.meta", reason: "metadata_bytes_unavailable" }]);
  const controller = new AbortController();
  controller.abort();
  await assert.rejects(inspectRecoveryAssetIdentities({ base: f }, f.store, controller.signal), { code: "download_cancelled" });
  await assert.rejects(inspectRecoveryAssetIdentities({ base: f }, { async read() { return Buffer.from("wrong"); } }),
    { code: "file_verification_failed" });
});

test("model source hints require one canonical top-level ModelImporter in verified metadata", async () => {
  const hdr = "fileFormatVersion: 2\nguid: "+guid+"\n";
  const f = fixture({
    "Assets/A.obj.meta":[hdr+"ModelImp", "orter:\r\n  serializedVersion: 23\r\n"],
    "Assets/B.obj.meta":[hdr+"DefaultImporter:\n  ModelImporter:\n"],
    "Assets/C.obj.meta":[hdr+"ModelImporter:\nDefaultImporter:\n"],
    "Assets/D.obj.meta":[hdr+"ModelImporter: no\n"],
    "Assets/E.obj.meta":[hdr+"ModelImporter:\nModelImporter:\n"],
  });
  const {snapshots} = await inspectRecoveryAssetIdentities({host:f}, f.store);
  assert.equal(snapshots.host.identities.size,5);
  assert.deepEqual([...snapshots.host.modelSources],["Assets/A.obj.meta"]);
});
