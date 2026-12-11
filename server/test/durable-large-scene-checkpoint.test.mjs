import assert from "node:assert/strict";
import { mkdtemp, rm } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { openDurableSessionStore } from "../src/durable-session-store.mjs";
import { hierarchyRecordForTransform, prepareHierarchySeed } from "../src/hierarchy-model.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS as defaults } from "../src/policy-profile.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";

// A Session at the default object and moved-object counts has to fit a
// durable checkpoint: a refused checkpoint stops realtime editing for every
// Editor until the Coordinator restarts (#1143).

const scope = Object.freeze({
  projectId: "large-scene-project",
  sessionId: "large-scene-session",
  projectUuid: "11111111-1111-4111-8111-111111111111",
});
const epoch = "22222222-2222-4222-8222-222222222222";
const sceneId = "d".repeat(32);
const objectId = (index) => `GlobalObjectId_V1-2-${sceneId}-${9_223_372_036_854_770_000n + BigInt(index)}-0`;

function largeSession() {
  const session = createSessionState();
  const objects = Array.from({ length: defaults.maxHierarchyObjects }, (_, index) => ({
    objectId: objectId(index),
    name: `GameObject ${index}`,
    parentObjectId: index ? objectId(index >> 3) : "",
    siblingIndex: index ? (index - 1) % 8 : 0,
    localPosition: { x: index * 0.25, y: -1.5, z: 3.125 },
    localRotation: { x: 0, y: 0.7071067811865476, z: 0, w: 0.7071067811865476 },
    localScale: { x: 1, y: 1, z: 1 },
  }));
  const seeded = prepareHierarchySeed(session,
    { requestId: "seed", userId: "editor-a", sceneId, baseRevision: 0, objects }, defaults);
  assert.equal(seeded.error, undefined, seeded.reason);
  session.hierarchyObjects = seeded.nextObjects;
  session.hierarchySceneIds.add(sceneId);
  session.revision = 2;
  // Every object was moved once, up to the retained Transform count.
  let moved = 0;
  for (const [key, record] of session.hierarchyObjects) {
    if (moved++ >= defaults.maxRetainedTransforms) break;
    session.transforms.set(key, hierarchyRecordForTransform(record, `move-${moved}`, "editor-a", 1, 2, 1_700_000_000_000));
  }
  return session;
}

function valueCount(value) {
  if (value === null || typeof value !== "object") return 1;
  let count = 1;
  for (const child of Object.values(value)) count += valueCount(child);
  return count;
}

test("a durable checkpoint holds a Session at the default object and moved-object counts (#1143)", async (t) => {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-large-scene-"));
  const filePath = path.join(root, "session.sqlite");
  let store = openDurableSessionStore({ filePath });
  t.after(async () => {
    store.close();
    await rm(root, { recursive: true, force: true });
  });

  const session = largeSession();
  const checkpoint = { version: 1, realtime: captureRealtimeCheckpoint(session) };
  // Far more values than the former fixed 250,000, still within the byte limit.
  assert.ok(valueCount(checkpoint) > 350_000, `${valueCount(checkpoint)} values`);
  assert.equal(store.commit({ scope, epoch, baseRevision: 0, revision: 1, checkpoint }).revision, 1);

  // A fresh owner reads, verifies and restores the same Session.
  store.close();
  store = openDurableSessionStore({ filePath });
  const loaded = store.load(scope);
  assert.deepEqual(loaded.checkpoint, checkpoint);
  const restored = restoreRealtimeCheckpoint(loaded.checkpoint.realtime, defaults);
  assert.equal(restored.hierarchyObjects.size, defaults.maxHierarchyObjects);
  assert.equal(restored.transforms.size, defaults.maxRetainedTransforms);
});
