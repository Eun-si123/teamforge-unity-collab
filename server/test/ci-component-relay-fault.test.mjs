import assert from "node:assert/strict";
import { once } from "node:events";
import { mkdtemp, readFile, rename, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import test from "node:test";
import { WebSocket, WebSocketServer } from "ws";
import { createOwnedRelayFault, runOwnedRelayFaultPhase } from "../scripts/ci-component-relay-fault.mjs";

async function listener(t) {
  const server = new WebSocketServer({ host: "127.0.0.1", port: 0 });
  t.after(async () => {
    for (const socket of server.clients) socket.terminate();
    await new Promise(resolve => server.close(resolve));
  });
  await once(server, "listening", { signal: t.signal });
  return { server, url: `ws://127.0.0.1:${server.address().port}` };
}

async function connect(url, t) {
  const client = new WebSocket(url);
  await once(client, "open", { signal: t.signal });
  return client;
}

test("owned Unity relay interruption blocks only its sockets and releases replacement", { timeout: 5000 }, async t => {
  const work = await mkdtemp(join(tmpdir(), "teamforge-relay-phase-"));
  t.after(() => rm(work, { recursive: true, force: true }));
  async function output(name, value) {
    const file = join(work, name);
    await writeFile(file + ".tmp", JSON.stringify(value));
    await rename(file + ".tmp", file);
  }
  async function waitJson(name, predicate = () => true) {
    while (true) {
      try {
        const value = JSON.parse(await readFile(join(work, name), "utf8"));
        if (predicate(value)) return value;
      } catch (error) {
        if (error.code !== "ENOENT") throw error;
      }
      await delay(5, undefined, { signal: t.signal });
    }
  }
  const direct = await listener(t);
  const relay = await listener(t);
  const fault = createOwnedRelayFault();
  const phase = runOwnedRelayFaultPhase({ fault, waitJson, output });
  // A broken phase should reject the test rather than escape as an unhandled rejection.
  phase.catch(() => {});
  let upstreamCount = 0;
  const upstreamOpened = new Map();
  relay.server.on("connection", downstream => {
    const upstream = fault.admit(downstream, () => new WebSocket(direct.url));
    if (!upstream) return;
    downstream.once("close", () => upstream.terminate());
    upstream.once("close", () => downstream.terminate());
    upstreamOpened.set(++upstreamCount, { socket: upstream, opened: once(upstream, "open", { signal: t.signal }) });
  });
  direct.server.on("connection", socket => socket.on("message", message => socket.send(message)));
  const observer = await connect(direct.url, t);
  const first = await connect(relay.url, t);
  const [firstDownstream] = relay.server.clients;
  await upstreamOpened.get(1).opened;
  const extra = await connect(relay.url, t);
  const extraUpstream = upstreamOpened.get(2);
  await extraUpstream.opened;
  assert.throws(() => fault.interrupt(), /exactly one/u);
  const extraClosed = [
    once(extra, "close", { signal: t.signal }),
    once(extraUpstream.socket, "close", { signal: t.signal }),
  ];
  extra.close();
  await Promise.all(extraClosed);
  const firstClosed = once(first, "close", { signal: t.signal });
  const firstUpstream = upstreamOpened.get(1).socket;
  const upstreamClosed = once(firstUpstream, "close", { signal: t.signal });
  await output("phase.json", { phase: "interrupt_owned_relay" });
  assert.deepEqual(await Promise.race([waitJson("relay-interrupted.json"), phase]), { closed: true });
  assert.equal(firstUpstream.readyState, WebSocket.CLOSED, "receipt must follow the owned upstream close");
  assert.equal(firstDownstream.readyState, WebSocket.CLOSED, "receipt must follow the owned downstream close");
  await Promise.all([firstClosed, upstreamClosed]);
  const denied = new WebSocket(relay.url);
  await once(denied, "close", { signal: t.signal });
  assert.equal(fault.blockedAttempts(), 1);
  assert.equal(upstreamCount, 2);
  assert.equal(observer.readyState, WebSocket.OPEN);
  const reply = once(observer, "message", { signal: t.signal });
  observer.send("still connected");
  assert.equal(String((await reply)[0]), "still connected");
  await assert.rejects(readFile(join(work, "relay-released.json")), { code: "ENOENT" });
  await output("phase.json", { phase: "release_owned_relay" });
  await phase;
  assert.deepEqual(await waitJson("relay-released.json"), { released: true, blockedAttempts: 1 });
  const replacement = await connect(relay.url, t);
  await upstreamOpened.get(3).opened;
  assert.equal(replacement.readyState, WebSocket.OPEN);
});
