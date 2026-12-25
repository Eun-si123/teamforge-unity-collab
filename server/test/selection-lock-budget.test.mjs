import assert from "node:assert/strict";
import { once } from "node:events";
import { setTimeout as delay } from "node:timers/promises";
import { test } from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS as DEFAULTS } from "../src/policy-profile.mjs";
import { REALTIME_BATCH_ITEMS_PER_RATE_UNIT, realtimeBatchRateWeight } from "../src/realtime-batch.mjs";

// How far one Editor's multi-object move reaches (#1143). A move of N
// selected objects is: lock N objects, move them, then on deselect send a
// final pose and a release for each (2N items). The Editor sends each step of
// one tick as realtime_batch frames; the server charges one rate unit per
// started group of REALTIME_BATCH_ITEMS_PER_RATE_UNIT items and closes the
// connection past rateLimitPerSecond units in one second. The Editor refuses
// to share a selection larger than the lock budget the server advertises.

const silentLogger = { info() {}, warn() {}, error() {} };
const objectId = index => `GlobalObjectId_V1-2-scene-guid-${10_000 + index}-0`;
const range = count => Array.from({ length: count }, (_, index) => index);

async function withServer(options, run) {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger, ...options });
  const address = await server.start();
  try {
    await run(`ws://127.0.0.1:${address.port}${address.wsPath}`);
  } finally {
    await server.stop();
  }
}

async function connect(url) {
  const socket = new WebSocket(url);
  await once(socket, "open");
  const received = [];
  const waiters = [];
  socket.on("message", data => {
    received.push(JSON.parse(data.toString("utf8")));
    for (const waiter of waiters.splice(0)) waiter();
  });
  const closed = new Promise(resolve => socket.once("close", (code, reason) => resolve({ code, reason: reason.toString() })));
  const next = predicate => new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("Timed out waiting for a message.")), 5_000);
    const look = () => {
      const index = received.findIndex(predicate);
      if (index < 0) { waiters.push(look); return; }
      clearTimeout(timer);
      resolve(received.splice(index, 1)[0]);
    };
    look();
  });
  const send = message => socket.send(JSON.stringify(message));
  send({
    type: "hello", protocolVersion: 1, requestId: "hello", userName: "editor-a", projectId: "budget-project",
    sessionId: "budget", userId: "editor-a", userColor: "#64B5F6", supportsPresence: true,
    supportsTransformSync: true, supportsRealtimeBatch: true,
  });
  const ack = await next(message => message.type === "hello_ack" || message.type === "error");
  assert.equal(ack.type, "hello_ack");
  return { socket, send, next, ack, closed };
}

const lock = index => ({ type: "lock_request", protocolVersion: 1, requestId: `lock-${index}`, userId: "editor-a",
  sceneId: "scene-guid", objectId: objectId(index) });
const release = index => ({ type: "lock_release", protocolVersion: 1, requestId: `release-${index}`, userId: "editor-a",
  sceneId: "scene-guid", objectId: objectId(index) });
const move = (index, baseRevision, tag) => ({
  type: "transform_update", protocolVersion: 1, requestId: `${tag}-${index}`, operationId: `${tag}-${index}`,
  userId: "editor-a", sceneId: "scene-guid", objectId: objectId(index), baseRevision,
  localPosition: { x: index, y: 1, z: 2 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
});
const batch = (messages, requestId) => ({ type: "realtime_batch", protocolVersion: 1, requestId, messages });
const forRequest = requestId => message => message.requestId === requestId;

// Rate units one whole selection cycle costs in a single second, as the
// Editor sends it: the hello frame, one lock batch, one move batch and one
// deselect batch (a final pose and a release per object).
const cycleUnits = count =>
  1 + realtimeBatchRateWeight(count) + realtimeBatchRateWeight(count) + realtimeBatchRateWeight(2 * count);

async function moveSelection(editor, count) {
  editor.send(batch(range(count).map(lock), "lock-all"));
  for (const index of range(count)) assert.equal((await editor.next(forRequest(`lock-${index}`))).type, "lock_granted");
  editor.send(batch(range(count).map(index => move(index, index, "move")), "move-all"));
  for (const index of range(count)) assert.equal((await editor.next(forRequest(`move-${index}`))).type, "transform_applied");
  editor.send(batch(range(count).flatMap(index => [move(index, count + index, "final"), release(index)]), "deselect"));
  for (const index of range(count)) assert.equal((await editor.next(forRequest(`release-${index}`))).type, "lock_released");
}

test("the default budget lets one Editor move 128 selected objects within one second", async () => {
  assert.equal(DEFAULTS.maxLocksPerConnection, 128);
  assert.equal(DEFAULTS.rateLimitPerSecond, 60);
  assert.equal(REALTIME_BATCH_ITEMS_PER_RATE_UNIT, 16);
  assert.equal(cycleUnits(128), 33, "a whole 128-object cycle fits one second with room to spare");
  await withServer({}, async url => {
    const editor = await connect(url);
    assert.equal(editor.ack.maxLocksPerConnection, 128, "the Editor tracks up to this many selected objects");
    assert.equal(editor.ack.maxRealtimeBatchItems, 256, "the 256-item deselect batch is accepted");
    await moveSelection(editor, 128);
    assert.equal(editor.socket.readyState, WebSocket.OPEN);
    editor.socket.close();
  });
});

test("the 129th lock is refused for the connection's limit", async () => {
  await withServer({}, async url => {
    const editor = await connect(url);
    editor.send(batch(range(129).map(lock), "lock-all"));
    for (const index of range(128)) assert.equal((await editor.next(forRequest(`lock-${index}`))).type, "lock_granted");
    // The Editor never asks for it: it refuses to track a selection larger
    // than the advertised limit, so the whole move stays local.
    const refused = await editor.next(forRequest("lock-128"));
    assert.equal(refused.type, "error");
    assert.equal(refused.code, "connection_lock_limit");
    editor.socket.close();
  });
});

test("a selection of 64, the former default, still costs no more than before", () => {
  // 64 objects at 8 items per unit cost 33 units; now they cost 17.
  assert.equal(cycleUnits(64), 17);
});

test("raising the lock budget to 512 alone closes the connection when the selection is released", async () => {
  // A deselect of 512 objects is 1024 items in one frame: 64 units, more than
  // the 60 a whole second allows, even in a fresh window.
  assert.equal(realtimeBatchRateWeight(1024), 64);
  await withServer({ maxLocksPerConnection: 512, maxLocksPerSession: 512 }, async url => {
    const editor = await connect(url);
    assert.equal(editor.ack.maxRealtimeBatchItems, 1024);
    editor.send(batch(range(512).map(lock), "lock-all"));
    for (const index of range(512)) assert.equal((await editor.next(forRequest(`lock-${index}`))).type, "lock_granted");
    await delay(1_100);
    editor.send(batch(range(512).flatMap(index => [move(index, index, "final"), release(index)]), "deselect"));
    const closed = await editor.closed;
    assert.equal(closed.code, 1008);
    assert.equal(closed.reason, "rate_limited");
  });
});

test("the largest selection whose deselect fits one second is 480 objects, and only in a fresh window", async () => {
  const largest = REALTIME_BATCH_ITEMS_PER_RATE_UNIT * DEFAULTS.rateLimitPerSecond / 2;
  assert.equal(largest, 480);
  assert.equal(realtimeBatchRateWeight(2 * largest), DEFAULTS.rateLimitPerSecond);
  assert.ok(cycleUnits(largest) > DEFAULTS.rateLimitPerSecond, "lock, move and release in one second cannot fit");
  await withServer({ maxLocksPerConnection: largest, maxLocksPerSession: largest }, async url => {
    const editor = await connect(url);
    editor.send(batch(range(largest).map(lock), "lock-all"));
    for (const index of range(largest)) assert.equal((await editor.next(forRequest(`lock-${index}`))).type, "lock_granted");
    await delay(1_100);
    editor.send(batch(range(largest).flatMap(index => [move(index, index, "final"), release(index)]), "deselect"));
    for (const index of range(largest)) assert.equal((await editor.next(forRequest(`release-${index}`))).type, "lock_released");
    assert.equal(editor.socket.readyState, WebSocket.OPEN);
    editor.socket.close();
  });
});

test("the largest selection that locks, moves and releases within one second is 232 objects", () => {
  let largest = 0;
  for (let count = 1; count <= 2_000; count += 1) if (cycleUnits(count) <= DEFAULTS.rateLimitPerSecond) largest = count;
  assert.equal(largest, 232);
  assert.equal(cycleUnits(232), 60);
  assert.equal(cycleUnits(233), 61);
});
