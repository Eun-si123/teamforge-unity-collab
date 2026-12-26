import assert from "node:assert/strict";
import { test } from "node:test";
import { WebSocket } from "ws";
import { commitAssetPackages, validateAssetPackages } from "../src/asset-packages.mjs";
import { DEFAULTS } from "../src/config.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const item = (name, version = "1.2.3") => ({ name, version });
const message = packages => ({ type: "asset_packages", protocolVersion: 1, requestId: "r", userId: "a", packages });

test("a shared package is a name and a registry version, never an address (#1143)", () => {
  assert.equal(validateAssetPackages(message([item("com.unity.cinemachine", "3.1.2"), item("com.unity.modules.terrain", "1.0.0"),
    item("com.a_b.c-d", "1.0.0-pre.1"), item("com.unity.timeline", "")])), null);
  for (const packages of [undefined, {}, [], [null], [{}], [item("cinemachine")], [item("com.unity.A")], [item("com.unity.x@1.0.0")], [item("../com.unity.x")],
    [item(`com.${"a".repeat(214)}`)], [item("com.unity.x", null)], [item("com.unity.x", "1.0")], [item("com.unity.x", "latest")],
    [item("com.unity.x", "https://example.com/a.git")], [item("com.unity.x", "file:../a")], [item("com.unity.x", "1.0.0 --a")],
    [item("com.unity.x"), item("com.unity.x", "2.0.0")], Array.from({ length: 51 }, (_, index) => item(`com.a.p${index}`))])
    assert.match(validateAssetPackages(message(packages)), /1-50 different packages/, JSON.stringify(packages));
});

test("a Session keeps the last version of each package, within limits and over a restart", () => {
  const session = createSessionState();
  assert.deepEqual(commitAssetPackages(session, [item("com.a.x"), item("com.a.y")], "Mina"), [{ ...item("com.a.x"), by: "Mina" }, { ...item("com.a.y"), by: "Mina" }]);
  assert.deepEqual(commitAssetPackages(session, [item("com.a.x"), item("com.a.y", "")], "Jun"), [{ ...item("com.a.y", ""), by: "Jun" }], "who took it is not who brought it");
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  assert.deepEqual([...restoreRealtimeCheckpoint(stored, DEFAULTS).assetPackages], [...session.assetPackages]);
  assert.equal("assetPackages" in captureRealtimeCheckpoint(createSessionState()), false);
  for (const assetPackages of [{}, [null], [item("com.a.x")], [{ ...item("com.a.x", "file:a"), by: "a" }], [{ ...item("com.a.x"), by: "a" }, { ...item("com.a.x"), by: "a" }]])
    assert.throws(() => restoreRealtimeCheckpoint({ ...stored, assetPackages }, DEFAULTS), /invalid packages/);

  const many = createSessionState();
  assert.equal(commitAssetPackages(many, Array.from({ length: 256 }, (_, index) => item(`com.a.p${index}`)), "a").length, 256);
  assert.equal(commitAssetPackages(many, [item("com.a.more"), item("com.a.p1", "2.0.0")], "a"), null);
  assert.equal(many.assetPackages.get("com.a.p1").version, "1.2.3", "all or nothing");
  assert.equal(commitAssetPackages(many, [item("com.a.p1", "2.0.0")], "a").length, 1);
});

test("teammates hear who installed or removed a package, also later", async t => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const endpoint = await server.start();
  t.after(() => server.stop());
  const connect = async (userId, supportsAssetPackages = true) => {
    const socket = new WebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
    const received = [];
    socket.on("message", data => received.push(JSON.parse(data)));
    t.after(() => socket.terminate());
    await new Promise((resolve, reject) => socket.once("open", resolve).once("error", reject));
    const send = sent => socket.send(JSON.stringify({ ...sent, userId }));
    // Whatever was sent before a pong has arrived with it.
    const settle = async () => {
      const requestId = `ping-${userId}-${Math.random()}`;
      send({ type: "ping", protocolVersion: 1, requestId, clientTimestampUnixMs: 1 });
      for (let tries = 0; !received.some(reply => reply.type === "pong" && reply.requestId === requestId); tries++) {
        assert.ok(tries < 500, JSON.stringify(received));
        await new Promise(resolve => setTimeout(resolve, 10));
      }
      return received.splice(0).filter(reply => /^(?:asset_packages|error|hello_ack)/.test(reply.type));
    };
    send({ type: "hello", protocolVersion: 1, requestId: "hello", userName: `Name of ${userId}`, userColor: "#12ABEF", projectId: "p", sessionId: "s",
      supportsPresence: true, supportsAssetEdits: true, supportsAssetFiles: true, supportsAssetPackages });
    const [ack, ...joined] = await settle();
    return { send, settle, ack, joined };
  };
  const a = await connect("a");
  const b = await connect("b");
  const older = await connect("older", false);
  assert.deepEqual([a.ack.assetPackagesEnabled, older.ack.assetPackagesEnabled], [true, undefined]);
  a.send(message([{ ...item("com.unity.cinemachine"), by: "Someone else" }]));
  const [mine] = await a.settle();
  assert.deepEqual(await b.settle(), [mine]);
  assert.deepEqual([mine.outcome, mine.packages], ["changed", [{ ...item("com.unity.cinemachine"), by: "Name of a" }]]);
  b.send(message([item("com.unity.cinemachine")]));
  assert.deepEqual((await b.settle()).map(reply => [reply.outcome, reply.packages]), [["kept", []]]);
  assert.deepEqual([await a.settle(), await older.settle()], [[], []]);
  older.send(message([item("com.unity.cinemachine")]));
  assert.equal((await older.settle())[0].code, "asset_packages_not_negotiated");
  a.send(message([item("com.unity.cinemachine", "https://example.com/a.git")]));
  assert.equal((await a.settle())[0].code, "invalid_asset_packages");
  assert.deepEqual((await connect("late")).joined.map(reply => [reply.type, reply.packages]), [["asset_packages_snapshot", mine.packages]]);
});
