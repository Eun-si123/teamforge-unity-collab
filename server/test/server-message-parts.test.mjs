import assert from "node:assert/strict";
import { once } from "node:events";
import { after, before, test } from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { MessagePartAssembler, splitIntoParts } from "../src/message-parts.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS, UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES } from "../src/policy-profile.mjs";

// A Scene whose Hierarchy is larger than one WebSocket message travels in
// parts between Editors that negotiated them (#1143). Older Editors keep the
// single-message limit and are told to update instead of desynchronizing.

const silentLogger = { info() {}, warn() {}, error() {} };
const ASSEMBLED = LEGACY_SERVER_CONNECTION_DEFAULTS.maxHierarchyAssembledBytes;
let server;
let url;

before(async () => {
  server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  const address = await server.start();
  url = `ws://127.0.0.1:${address.port}${address.wsPath}`;
});

after(async () => {
  await server.stop();
});

// An Editor stand-in that joins parts back into messages like the Unity client
// does, and records the size of every frame it received.
async function connect({ userId, sessionId, parts }) {
  const socket = new WebSocket(url);
  await once(socket, "open");
  const frames = [];
  const queued = [];
  const waiters = [];
  const assembler = new MessagePartAssembler(64 * 1024 * 1024);
  socket.on("message", data => {
    frames.push(data.length);
    let message = JSON.parse(data.toString("utf8"));
    if (message.type === "message_part") {
      const result = assembler.accept(message);
      assert.equal(result.error, undefined);
      if (result.complete === undefined) return;
      message = { ...JSON.parse(result.complete), arrivedInParts: message.partCount };
    }
    const waiter = waiters.shift();
    if (waiter) waiter(message); else queued.push(message);
  });
  const next = () => queued.length > 0 ? Promise.resolve(queued.shift()) : new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("Timed out waiting for a message.")), 5_000);
    waiters.push(value => { clearTimeout(timer); resolve(value); });
  });
  socket.send(JSON.stringify({
    type: "hello", protocolVersion: 1, requestId: `hello-${userId}`, userName: userId, projectId: "parts-project",
    sessionId, userId, userColor: "#64B5F6", supportsPresence: true, supportsTransformSync: true,
    supportsHierarchySync: true, ...(parts === undefined ? {} : { supportsMessageParts: parts }),
  }));
  const ack = await next();
  assert.equal(ack.type, "hello_ack", JSON.stringify(ack));
  return { socket, frames, next, ack };
}

async function joined(editor) {
  const messages = {};
  for (let index = 0; index < 3; index += 1) {
    const message = await editor.next();
    messages[message.type] = message;
  }
  return messages;
}

function largeSeed(userId, count = 6_000) {
  return {
    type: "hierarchy_seed", protocolVersion: 1, requestId: "large-seed", userId, sceneId: "scene-guid", baseRevision: 0,
    objects: Array.from({ length: count }, (_, siblingIndex) => ({
      objectId: `GlobalObjectId_V1-2-scene-guid-${100_000 + siblingIndex}-0`,
      name: `Large Scene Object ${siblingIndex} 한글 이름`,
      parentObjectId: "",
      siblingIndex,
      localPosition: { x: siblingIndex, y: 0, z: 0 },
      localRotation: { x: 0, y: 0, z: 0, w: 1 },
      localScale: { x: 1, y: 1, z: 1 },
    })),
  };
}

function sendInParts(editor, message) {
  const frames = splitIntoParts(JSON.stringify(message), editor.ack.maxInboundMessageBytes);
  assert.ok(frames && frames.length >= 2, "The seed should need several parts.");
  for (const frame of frames) editor.socket.send(frame);
}

async function closed(socket) {
  if (socket.readyState === WebSocket.CLOSED) return null;
  const [code] = await once(socket, "close");
  return code;
}

test("Editors that negotiated parts share a Hierarchy larger than one message", async () => {
  const sessionId = "large-scene";
  const editorA = await connect({ userId: "editor-a", sessionId, parts: true });
  assert.equal(editorA.ack.messagePartsEnabled, true);
  assert.equal(editorA.ack.maxAssembledMessageBytes, ASSEMBLED);
  await joined(editorA);

  const seed = largeSeed("editor-a");
  assert.ok(Buffer.byteLength(JSON.stringify(seed)) > UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES);
  sendInParts(editorA, seed);
  const accepted = await editorA.next();
  assert.equal(accepted.type, "hierarchy_seed_accepted", JSON.stringify(accepted).slice(0, 500));

  const editorB = await connect({ userId: "editor-b", sessionId, parts: true });
  const { hierarchy_snapshot: snapshot } = await joined(editorB);
  assert.ok(snapshot.arrivedInParts >= 2, "The late joiner receives the snapshot in parts.");
  assert.equal(snapshot.objects.length, seed.objects.length);
  assert.deepEqual(snapshot.objects.map(row => row.objectId), seed.objects.map(row => row.objectId));
  assert.ok(editorB.frames.every(bytes => bytes <= editorB.ack.maxOutboundMessageBytes), editorB.frames.join(","));

  // An Editor that cannot take parts is told to update, not sent a frame it
  // cannot read.
  const legacy = await connect({ userId: "editor-c", sessionId });
  assert.equal(legacy.ack.messagePartsEnabled, undefined, "The legacy hello_ack shape is unchanged.");
  let refusal;
  do refusal = await legacy.next(); while (refusal.type !== "error");
  assert.equal(refusal.code, "hierarchy_snapshot_too_large");
  assert.match(refusal.message, /Update TeamForge/u);
  assert.equal(await closed(legacy.socket), 1009);
  assert.ok(legacy.frames.every(bytes => bytes <= UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES));

  editorA.socket.close();
  editorB.socket.close();
});

test("an older Editor in the Session keeps the Hierarchy to one message", async () => {
  const sessionId = "mixed-scene";
  const legacy = await connect({ userId: "editor-old", sessionId, parts: false });
  assert.equal(legacy.ack.messagePartsEnabled, undefined);
  await joined(legacy);
  const editor = await connect({ userId: "editor-new", sessionId, parts: true });
  await joined(editor);

  sendInParts(editor, largeSeed("editor-new"));
  let refused;
  do refused = await editor.next(); while (refused.type === "hierarchy_snapshot");
  assert.equal(refused.reason, "hierarchy_snapshot_size_limit", JSON.stringify(refused).slice(0, 500));
  assert.match(refused.detail, /update TeamForge there/u);
  assert.equal(editor.socket.readyState, WebSocket.OPEN, "A refused seed keeps the connection usable.");

  legacy.socket.close();
  editor.socket.close();
});

test("parts are refused without negotiation, out of order, or for another message type", async () => {
  const frames = splitIntoParts(JSON.stringify(largeSeed("editor-a")), 256 * 1024);

  const legacy = await connect({ userId: "editor-a", sessionId: "refusals-1" });
  legacy.socket.send(frames[0]);
  let error;
  do error = await legacy.next(); while (error.type !== "error");
  assert.equal(error.code, "message_parts_not_negotiated");
  assert.equal(await closed(legacy.socket), 1002);

  const skipped = await connect({ userId: "editor-a", sessionId: "refusals-2", parts: true });
  skipped.socket.send(frames[0]);
  skipped.socket.send(frames[2]);
  do error = await skipped.next(); while (error.type !== "error");
  assert.equal(error.code, "invalid_message_part");
  assert.equal(await closed(skipped.socket), 1002);

  // Only a Hierarchy seed may be assembled; a hello or any other message may not.
  const other = await connect({ userId: "editor-a", sessionId: "refusals-3", parts: true });
  for (const frame of splitIntoParts(JSON.stringify({ ...largeSeed("editor-a"), type: "hierarchy_operation" }), 256 * 1024))
    other.socket.send(frame);
  do error = await other.next(); while (error.type !== "error");
  assert.equal(error.code, "invalid_envelope");
  assert.match(error.message, /cannot be sent in parts/u);
  assert.equal(await closed(other.socket), 1002);
});

test("a server whose assembled budget is one message says parts are off", async () => {
  const single = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger,
    maxHierarchyAssembledBytes: UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES });
  const address = await single.start();
  try {
    const socket = new WebSocket(`ws://127.0.0.1:${address.port}${address.wsPath}`);
    await once(socket, "open");
    socket.send(JSON.stringify({
      type: "hello", protocolVersion: 1, requestId: "hello", userName: "A", projectId: "p", sessionId: "s",
      userId: "editor-a", userColor: "#64B5F6", supportsPresence: true, supportsTransformSync: true,
      supportsHierarchySync: true, supportsMessageParts: true,
    }));
    const [data] = await once(socket, "message");
    const ack = JSON.parse(data.toString("utf8"));
    assert.equal(ack.type, "hello_ack");
    assert.equal(ack.messagePartsEnabled, false);
    assert.equal(ack.maxAssembledMessageBytes, undefined);
    socket.close();
  } finally {
    await single.stop();
  }
});
