import assert from "node:assert/strict";
import { test } from "node:test";
import { gzipSync } from "node:zlib";
import { WebSocket } from "ws";
import { commitAssetDeletes, forgetAssetDelete, isDeletedPath, validateAssetDeletes } from "../src/asset-deletes.mjs";
import { DEFAULTS } from "../src/config.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const guid = index => index.toString(16).padStart(32, "0");
const file = (index, path = `Assets/Old/${index}.mat`) => ({ asset: guid(index), path });
const message = (deletes, changes = {}) => ({ type: "asset_deletes", protocolVersion: 1, requestId: "r", userId: "a", deletes, ...changes });

test("a deleted file is one under Assets that every computer can have, and no Scene (#1143)", () => {
  assert.equal(validateAssetDeletes(message([file(1), file(2, "Assets/가/Player.cs"), file(3, "")])), null);
  for (const path of ["Assets/a.fbx", "Assets/a.cs", "Assets/a.asmdef", "Assets/a.json", "Assets/a.prefab"]) assert.equal(isDeletedPath(path), true, path);
  for (const path of ["Assets", "Assets/a.unity", "Assets/a.dll", "Assets/../a.cs", "Packages/a.cs", "Assets/a.cs.meta", null, 1]) assert.equal(isDeletedPath(path), false, String(path));
  for (const deletes of [undefined, {}, [], [null], [{}], [file(0)], [file(1, "Assets/a.unity")], [file(1), file(1, "Assets/b.mat")],
    Array.from({ length: 51 }, (_, index) => file(index + 1))])
    assert.match(validateAssetDeletes(message(deletes)), /1-50 different assets/);
});

test("a Session keeps who deleted what until it is back, within limits and over a restart", () => {
  const session = createSessionState();
  assert.deepEqual(commitAssetDeletes(session, [file(1), file(2)], "Mina"), [{ ...file(1), by: "Mina" }, { ...file(2), by: "Mina" }]);
  assert.deepEqual(commitAssetDeletes(session, [file(1), file(3, "")], "Jun"), [], "the first to delete it stays named");
  assert.deepEqual(commitAssetDeletes(session, [file(2, "")], "Jun"), [{ ...file(2, ""), by: "" }]);
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  const restored = restoreRealtimeCheckpoint(stored, DEFAULTS);
  assert.deepEqual([[...restored.assetDeletes], restored.assetDeleteBytes], [[...session.assetDeletes], session.assetDeleteBytes]);
  for (const assetDeletes of [{}, [file(1)], [{ ...file(1), by: "" }], [{ ...file(1, "Assets/../a.mat"), by: "a" }], [null],
    [{ ...file(1), by: "a" }, { ...file(1), by: "a" }]])
    assert.throws(() => restoreRealtimeCheckpoint({ ...stored, assetDeletes }, DEFAULTS), /deleted assets/);
  forgetAssetDelete(session, guid(1));
  forgetAssetDelete(session, guid(1));
  assert.deepEqual([session.assetDeletes.size, session.assetDeleteBytes], [0, 0]);
  assert.equal("assetDeletes" in captureRealtimeCheckpoint(session), false);

  const many = createSessionState();
  assert.equal(commitAssetDeletes(many, Array.from({ length: 4_096 }, (_, index) => file(index + 1)), "a").length, 4_096);
  const before = many.assetDeleteBytes;
  assert.equal(commitAssetDeletes(many, [file(5_000)], "a"), null);
  assert.deepEqual([many.assetDeletes.size, many.assetDeleteBytes], [4_096, before]);
  assert.equal(commitAssetDeletes(many, [file(1, ""), file(5_000)], "a").length, 2);
});

test("teammates hear who deleted a file, also later, until someone shares it again", async t => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const endpoint = await server.start();
  t.after(() => server.stop());
  const connect = async (userId, supportsAssetDeletes = true) => {
    const socket = new WebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
    const received = [];
    socket.on("message", data => received.push(JSON.parse(data)));
    t.after(() => socket.terminate());
    await new Promise((resolve, reject) => socket.once("open", resolve).once("error", reject));
    const send = sent => socket.send(JSON.stringify({ ...sent, userId }));
    // Whatever was sent before a pong has arrived with it.
    const settle = async (types = /^(?:asset_deletes|error|hello_ack)/) => {
      const requestId = `ping-${userId}-${Math.random()}`;
      send({ type: "ping", protocolVersion: 1, requestId, clientTimestampUnixMs: 1 });
      for (let tries = 0; !received.some(reply => reply.type === "pong" && reply.requestId === requestId); tries++) {
        assert.ok(tries < 500, JSON.stringify(received));
        await new Promise(resolve => setTimeout(resolve, 10));
      }
      return received.splice(0).filter(reply => types.test(reply.type));
    };
    send({ type: "hello", protocolVersion: 1, requestId: "hello", userName: `Name of ${userId}`, userColor: "#12ABEF", projectId: "p", sessionId: "s",
      supportsPresence: true, supportsAssetEdits: true, supportsAssetFiles: true, supportsAssetDeletes });
    const [ack, ...joined] = await settle();
    return { send, settle, ack, joined };
  };
  const a = await connect("a");
  const b = await connect("b");
  const older = await connect("older", false);
  assert.deepEqual([a.ack.assetDeletesEnabled, older.ack.assetDeletesEnabled], [true, undefined]);
  a.send(message([{ ...file(1), by: "Someone else" }, file(2, "Assets/Player.cs")]));
  const [mine] = await a.settle();
  const [theirs] = await b.settle();
  assert.deepEqual(theirs, mine);
  assert.deepEqual([mine.outcome, mine.deletes], ["deleted", [{ ...file(1), by: "Name of a" }, { ...file(2, "Assets/Player.cs"), by: "Name of a" }]]);
  b.send(message([file(1)]));
  assert.deepEqual((await b.settle()).map(reply => [reply.outcome, reply.deletes]), [["kept", []]]);
  assert.deepEqual([await a.settle(), await older.settle()], [[], []]);
  older.send(message([file(1)]));
  assert.equal((await older.settle())[0].code, "asset_deletes_not_negotiated");
  a.send(message([file(3, "Assets/a.unity")]));
  assert.equal((await a.settle())[0].code, "invalid_asset_deletes");
  assert.deepEqual((await connect("late")).joined.map(reply => [reply.type, reply.deletes]), [["asset_deletes_snapshot", mine.deletes]]);

  const again = { type: "asset_file", protocolVersion: 1, requestId: "f", asset: `${guid(1)}:2100000`, path: "Assets/Old/1.mat",
    data: gzipSync("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n").toString("base64") };
  b.send(again);
  assert.deepEqual(await b.settle(), []);
  assert.deepEqual((await connect("later")).joined[0].deletes, [mine.deletes[1]]);

  // The Session still has it when it is deleted once more. Whoever goes on to use it brings it back for the other.
  await a.settle();
  const answers = async () => (await a.settle(/^asset_file_applied/)).map(reply => [reply.connectionId, reply.path, reply.data, reply.outcome]);
  b.send(again);
  await b.settle();
  assert.deepEqual(await answers(), [], "nobody deleted it");
  a.send(message([file(1)]));
  await a.settle();
  b.send(again);
  await b.settle();
  assert.deepEqual(await answers(), [[b.ack.connectionId, again.path, again.data, "added"]]);
  assert.deepEqual((await connect("last")).joined[0].deletes, [mine.deletes[1]]);
});
