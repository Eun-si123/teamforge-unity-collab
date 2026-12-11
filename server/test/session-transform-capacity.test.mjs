import assert from "node:assert/strict";
import test from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { MessagePartAssembler } from "../src/message-parts.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS, UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES } from "../src/policy-profile.mjs";

// A Session keeps one confirmed Transform row for every object anyone moved.
// Rows are sized like a real Unity Editor's: 19-digit Scene file IDs, 32-char
// operation IDs and full-precision float values (#1143).
const sceneId = "dddddddddddddddddddddddddddddddd";
const objectId = index => `GlobalObjectId_V1-2-${sceneId}-${9_223_372_036_854_770_000n + BigInt(index)}-0`;
const userId = "editor-0b6f1c2e-5a9d-4e3b-8c7f-1d2e3f4a5b6c";
let sequence = 0;
const envelope = (type, fields = {}) => ({ type, protocolVersion: 1, requestId: `move-${++sequence}`, ...fields });

async function openClient(url) {
  const socket = new WebSocket(url, { maxPayload: UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES });
  const queue = [], waiters = [];
  // Joins message parts back into one message, as a Unity Editor does (#1143).
  const assembler = new MessagePartAssembler(LEGACY_SERVER_CONNECTION_DEFAULTS.maxHierarchyAssembledBytes);
  let largestFrame = 0;
  socket.on("message", data => {
    largestFrame = Math.max(largestFrame, data.length);
    let value = JSON.parse(data.toString("utf8"));
    if (value.type === "message_part") {
      const result = assembler.accept(value);
      assert.equal(result.error, undefined);
      if (result.complete === undefined) return;
      value = { ...JSON.parse(result.complete), arrivedInParts: value.partCount };
    }
    value.frameBytes = Math.max(data.length, largestFrame);
    const index = waiters.findIndex(waiter => waiter.predicate(value));
    if (index < 0) queue.push(value);
    else waiters.splice(index, 1)[0].resolve(value);
  });
  await new Promise((resolve, reject) => {
    socket.once("open", resolve);
    socket.once("error", reject);
  });
  const client = {
    next(predicate) {
      const index = queue.findIndex(predicate);
      if (index >= 0) return Promise.resolve(queue.splice(index, 1)[0]);
      return new Promise((resolve, reject) => {
        const waiter = { predicate, resolve };
        waiters.push(waiter);
        setTimeout(() => {
          const at = waiters.indexOf(waiter);
          if (at >= 0) { waiters.splice(at, 1); reject(new Error("Timed out; queued: " + queue.map(value => JSON.stringify(value).slice(0, 300)).join(", "))); }
        }, 10_000);
      });
    },
    request(value) {
      const result = client.next(reply => reply.requestId === value.requestId);
      socket.send(JSON.stringify(value));
      return result;
    },
    close: () => new Promise(resolve => {
      if (socket.readyState === WebSocket.CLOSED) resolve();
      else { socket.once("close", resolve); socket.terminate(); }
    }),
  };
  return client;
}

// Shipped capacity defaults on purpose: the capacity has to be what users get.
// Only the per-connection message rate is raised, so that a test does not have
// to spend minutes doing at Editor pace what a day of editing does.
async function session(t) {
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, rateLimitPerSecond: 100_000, logger: { info() {}, warn() {}, error() {} },
  });
  const address = await server.start();
  const clients = [];
  t.after(async () => {
    await Promise.all(clients.map(client => client.close()));
    await server.stop();
  });
  // `parts`: a current Editor, which takes Hierarchy Sync and message parts.
  return async (user, { parts = false } = {}) => {
    const client = await openClient(`ws://127.0.0.1:${address.port}${address.wsPath}`);
    clients.push(client);
    const hello = envelope("hello", {
      projectId: "transform-capacity", sessionId: "transform-capacity-session", userId: user,
      userName: user, userColor: "#AABBCC", supportsPresence: true, supportsTransformSync: true,
      ...(parts ? { supportsHierarchySync: true, supportsMessageParts: true } : {}),
    });
    const snapshot = client.next(value => value.type === "transform_snapshot" ||
      (value.type === "error" && value.code === "snapshot_too_large"));
    const ack = await client.request(hello);
    assert.equal(ack.type, "hello_ack");
    assert.equal(ack.messagePartsEnabled, parts ? true : undefined);
    client.snapshot = await snapshot;
    return client;
  };
}

async function move(client, index, revision, attempt = 0) {
  const id = objectId(index);
  const locked = await client.request(envelope("lock_request", { userId, sceneId, objectId: id }));
  assert.equal(locked.type, "lock_granted", JSON.stringify(locked));
  const result = await client.request(envelope("transform_update", {
    operationId: (BigInt(index + attempt * 1_000_000) * 0x9e3779b97f4a7c15n).toString(16).padStart(32, "0").slice(-32),
    userId, sceneId, objectId: id, baseRevision: revision,
    localPosition: { x: 123.456789 + index, y: -0.000123456, z: 98765.4321 },
    localRotation: { x: 0.12345679, y: -0.70710677, z: 0.23456789, w: 0.65432101 },
    localScale: { x: 1.0000001, y: 2.5, z: 0.33333334 },
  }));
  const released = await client.request(envelope("lock_release", { userId, sceneId, objectId: id }));
  assert.equal(released.type, "lock_released", JSON.stringify(released));
  return result;
}

test("a long Session keeps confirming moves after more than 512 different objects were moved (#1143)", async t => {
  const connect = await session(t);
  const a = await connect(userId);
  let revision = 0;
  for (let index = 0; index < 600; index++) {
    const applied = await move(a, index, revision);
    assert.equal(applied.type, "transform_applied", `object ${index}: ${JSON.stringify(applied)}`);
    revision = applied.serverRevision;
  }
  // A late Editor receives every confirmed value in one message it can read.
  const late = await connect("editor-late");
  assert.equal(late.snapshot.transforms.length, 600);
  assert.equal(late.snapshot.serverRevision, revision);
  assert.ok(late.snapshot.frameBytes <= UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES);
});

test("the late-join message size, not a fixed object count, ends a very long Session's growth (#1143)", async t => {
  const connect = await session(t);
  const a = await connect(userId);
  let revision = 0, moved = 0, refused;
  while (moved < LEGACY_SERVER_CONNECTION_DEFAULTS.maxRetainedTransforms) {
    const result = await move(a, moved, revision);
    if (result.type !== "transform_applied") { refused = result; break; }
    revision = result.serverRevision;
    moved++;
  }
  assert.ok(refused, "the retained Transform snapshot must stay bounded");
  // The byte budget a late Editor depends on refuses first, with the reason.
  assert.equal(refused.code, "snapshot_size_limit", JSON.stringify(refused));
  assert.match(refused.message, /maxSnapshotBytes|snapshot message/u);
  // Real rows refuse near 1,500 objects, well past the former 512 count.
  assert.ok(moved > 2 * 512, `${moved} objects`);
  // Nothing about the refused move was kept, and the full state still loads.
  const late = await connect("editor-late");
  assert.equal(late.snapshot.serverRevision, revision);
  assert.equal(late.snapshot.transforms.length, moved);
  assert.ok(late.snapshot.frameBytes <= LEGACY_SERVER_CONNECTION_DEFAULTS.maxSnapshotBytes);
  // A move of an object that already has a confirmed value still works.
  const again = await move(a, 0, revision, 1);
  assert.equal(again.type, "transform_applied", JSON.stringify(again));
});

test("Editors that take parts keep sharing moves past one message, and a late Editor receives them all (#1143)", async t => {
  const connect = await session(t);
  const a = await connect(userId, { parts: true });
  let revision = 0;
  // Real rows filled the 900 KiB single message near 1,500 objects.
  for (let index = 0; index < 2_000; index++) {
    const applied = await move(a, index, revision);
    assert.equal(applied.type, "transform_applied", `object ${index}: ${JSON.stringify(applied)}`);
    revision = applied.serverRevision;
  }
  const late = await connect("editor-late", { parts: true });
  assert.equal(late.snapshot.type, "transform_snapshot", JSON.stringify(late.snapshot).slice(0, 300));
  assert.equal(late.snapshot.transforms.length, 2_000);
  assert.equal(late.snapshot.serverRevision, revision);
  assert.ok(late.snapshot.arrivedInParts > 1, "the snapshot is larger than one message");
  assert.ok(late.snapshot.frameBytes <= UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES);

  // An older Editor cannot read it in one message and is told to update
  // instead of starting from a partial Transform state.
  const older = await connect("editor-older");
  assert.equal(older.snapshot.type, "error", JSON.stringify(older.snapshot));
  assert.match(older.snapshot.message, /Update TeamForge/u);
});

test("an older Editor in the Session holds new moves to one message and names the remedy (#1143)", async t => {
  const connect = await session(t);
  const a = await connect(userId, { parts: true });
  await connect("editor-older");
  let revision = 0, moved = 0, refused;
  while (moved < 2_000) {
    const result = await move(a, moved, revision);
    if (result.type !== "transform_applied") { refused = result; break; }
    revision = result.serverRevision;
    moved++;
  }
  assert.ok(refused, "the older Editor's one-message limit still applies");
  assert.equal(refused.code, "snapshot_size_limit", JSON.stringify(refused));
  assert.match(refused.message, /update TeamForge there/u);
  assert.ok(moved > 2 * 512, `${moved} objects`);
});
