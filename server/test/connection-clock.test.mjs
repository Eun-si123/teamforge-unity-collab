import assert from "node:assert/strict";
import { once } from "node:events";
import { performance } from "node:perf_hooks";
import test from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const hello = { type: "hello", protocolVersion: 1, requestId: "hello", userName: "Editor",
  projectId: "sample-project", sessionId: "clock" };
const ping = { type: "ping", protocolVersion: 1, requestId: "ping", clientTimestampUnixMs: 1 };
async function fixture(t, { autoPong = true, rateLimitPerSecond = 60, heartbeatTimeoutMilliseconds = 500 } = {}) {
  const clock = { wall: Date.now(), elapsed: 10_000 };
  t.mock.method(Date, "now", () => clock.wall);
  t.mock.method(performance, "now", () => clock.elapsed);
  const server = createTeamForgeServer({host: "127.0.0.1", port: 0, helloTimeoutMilliseconds: 1000,
    heartbeatIntervalMilliseconds: 100, heartbeatTimeoutMilliseconds, rateLimitPerSecond,
    logger: { info() {}, warn() {}, error() {} }});
  const endpoint = await server.start();
  t.after(() => server.stop());
  const socket = new WebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`, { autoPong });
  t.after(() => socket.terminate());
  await once(socket, "open", { signal: t.signal });
  async function exchange(message) {
    const reply = once(socket, "message", { signal: t.signal });
    socket.send(JSON.stringify(message));
    return JSON.parse((await reply)[0]);
  }
  return { clock, socket, exchange, url: `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}` };
}

test("a forward clock correction keeps a healthy Editor connected and its wire timestamps in Unix time", { timeout: 3000 }, async t => {
  const { clock, socket, exchange } = await fixture(t);
  const ack = await exchange({ ...hello, maxReceivedMessageBytes: 8_192 });
  assert.equal(ack.type, "hello_ack");
  assert.equal(ack.maxOutboundMessageBytes, 8_192);
  const nextPing = once(socket, "ping", { signal: t.signal });
  clock.wall += 3_600_000;
  clock.elapsed += 100;
  await nextPing;
  const reply = await exchange(ping);
  assert.equal(reply.type, "pong");
  assert.equal(reply.serverTimestampUnixMs, clock.wall);
});

for (const accepted of [false, true]) {
  test(`a backward clock correction cannot suspend the ${accepted ? "missing pong" : "pending hello"} deadline`, { timeout: 3000 }, async t => {
    const { clock, socket, exchange } = await fixture(t, { autoPong: false });
    if (accepted) {
      assert.equal((await exchange(hello)).type, "hello_ack");
      const unansweredPing = once(socket, "ping", { signal: t.signal });
      clock.elapsed += 100;
      clock.wall += 100;
      await unansweredPing;
    }
    const closed = once(socket, "close", { signal: t.signal });
    clock.wall -= 3_600_000;
    clock.elapsed += accepted ? 400 : 1000;
    await closed;
  });
}

test("connection rate windows roll over on elapsed time after a backward correction", { timeout: 3000 }, async t => {
  const { clock, exchange } = await fixture(t, { rateLimitPerSecond: 2, heartbeatTimeoutMilliseconds: 10_000 });
  assert.equal((await exchange(hello)).type, "hello_ack");
  assert.equal((await exchange(ping)).type, "pong");
  clock.wall -= 3_600_000;
  clock.elapsed += 1000;
  assert.equal((await exchange(ping)).type, "pong");
});

test("a slow connection gets the time that a large Scene takes, and no more", { timeout: 5000 }, async t => {
  const { clock, socket, exchange, url } = await fixture(t);
  const member = { ...hello, userId: "maker", userColor: "#64B5F6", supportsPresence: true, supportsTransformSync: true,
    supportsHierarchySync: true, supportsMessageParts: true, maxReceivedMessageBytes: 65_536 };
  assert.equal((await exchange(member)).type, "hello_ack");
  const objects = Array.from({ length: 200 }, (_, index) => ({ objectId: `object-${index}`, name: "Rock".padEnd(120, "."), parentObjectId: "", siblingIndex: index,
    localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } }));
  const seeded = new Promise(resolve => socket.on("message", data => /hierarchy_seed_accepted/u.test(data) && resolve()));
  socket.send(JSON.stringify({ type: "hierarchy_seed", protocolVersion: 1, requestId: "seed", userId: "maker", sceneId: "scene", baseRevision: 0, objects }));
  await seeded;

  const slow = new WebSocket(url, { autoPong: false });
  t.after(() => slow.terminate());
  await once(slow, "open", { signal: t.signal });
  let bytes = 0;
  const arrived = new Promise(resolve => slow.on("message", data => {
    const message = JSON.parse(data);
    if (message.type !== "message_part") return;
    bytes += data.length;
    if (message.partIndex === message.partCount - 1) resolve();
  }));
  let isClosed = false;
  slow.on("close", () => isClosed = true);
  slow.send(JSON.stringify({ ...member, userId: "slow" }));
  await arrived;
  assert.ok(bytes > 65_536, `${bytes}`);
  clock.elapsed += 500 + 65_536 / 50;
  await new Promise(resolve => setTimeout(resolve, 200));
  assert.equal(isClosed, false);
  const closed = once(slow, "close", { signal: t.signal });
  clock.elapsed += bytes / 50;
  await closed;
});
