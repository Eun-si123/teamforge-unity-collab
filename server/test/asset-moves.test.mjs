import assert from "node:assert/strict";
import { test } from "node:test";
import { gzipSync } from "node:zlib";
import { WebSocket } from "ws";
import { commitAssetMoves, isMovedPath, validateAssetMoves } from "../src/asset-moves.mjs";
import { DEFAULTS } from "../src/config.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const guid = index => index.toString(16).padStart(32, "0");
const move = (index, path = `Assets/New/${index}.mat`) => ({ asset: guid(index), path });
const message = (moves, changes = {}) => ({ type: "asset_moves", protocolVersion: 1, requestId: "r", userId: "a", moves, ...changes });

test("an asset is only moved to a place under Assets that every computer has (#1143)", () => {
  assert.equal(validateAssetMoves(message([move(1), move(2, "Assets/\uC18C\uB9AC/a.PNG"), move(3, "")])), null);
  for (const path of ["Assets/a.fbx", "Assets/a.prefab", "Assets/a.shadergraph", "Assets/a b/c.txt", "Assets/a.spriteatlasv2", "Assets/a.shader", "Assets/a.hlsl", "Assets/a.cs", "Assets/a.asmdef"])
    assert.equal(isMovedPath(path), true, path);
  for (const path of ["Assets", "Assets/a", "Assets/a.dll", "Assets/a.rsp", "Assets/a.unity",
    "Assets/a.mat.meta", "Assets/../a.mat", "Assets/./a.mat", "Assets//a.mat", "/Assets/a.mat", "C:/Assets/a.mat", "Assets/a\\..\\b.mat", "Packages/a.mat",
    "ProjectSettings/a.asset", "assets/a.mat", "Assets/.git/a.mat", "Assets/a~/a.mat", "Assets/con/a.mat", "Assets/nul.mat", "Assets/a /b.mat", "Assets/a./b.mat",
    "Assets/e\u0301.mat", "Assets/secrets/a.mat", "Assets/a\0.mat", `Assets/${"x".repeat(200)}.mat`, null, 1])
    assert.equal(isMovedPath(path), false, String(path));
  for (const moves of [undefined, {}, [], [null], [{}], [move(1, "Assets/a.dll")], [{ path: "Assets/a.mat" }], [{ asset: guid(0), path: "Assets/a.mat" }],
    [{ asset: "../../x", path: "" }], [{ asset: guid(1).toUpperCase().replace("0", "G"), path: "" }], [move(1), move(1, "Assets/b.mat")],
    Array.from({ length: 51 }, (_, index) => move(index + 1))])
    assert.match(validateAssetMoves(message(moves)), /1-50 different assets/);
});

test("a Session keeps the last place of each asset, within limits and over a restart", () => {
  const session = createSessionState();
  assert.equal(commitAssetMoves(session, [move(1), move(2)]), "moved");
  assert.equal(commitAssetMoves(session, [move(1)]), "kept");
  assert.equal(commitAssetMoves(session, [move(1, "Assets/b.mat"), move(2)]), "moved");
  assert.equal(commitAssetMoves(session, [move(3, "")]), "kept");
  assert.equal(commitAssetMoves(session, [move(2, "")]), "moved");
  assert.deepEqual([...session.assetMoves.values()], [move(1, "Assets/b.mat")]);
  assert.equal(session.assetMoveBytes, Buffer.byteLength(JSON.stringify(move(1, "Assets/b.mat"))));
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  const restored = restoreRealtimeCheckpoint(stored, DEFAULTS);
  assert.deepEqual([[...restored.assetMoves], restored.assetMoveBytes], [[...session.assetMoves], session.assetMoveBytes]);
  for (const assetMoves of [{}, [move(1, "Assets/../a.mat")], [move(1, "")], [move(1), move(1)], [null]])
    assert.throws(() => restoreRealtimeCheckpoint({ ...stored, assetMoves }, DEFAULTS), /asset moves/);

  const many = createSessionState();
  assert.equal(commitAssetMoves(many, Array.from({ length: 4_096 }, (_, index) => move(index + 1))), "moved");
  const before = many.assetMoveBytes;
  assert.equal(commitAssetMoves(many, [move(1, "Assets/b.mat"), move(5_000)]), "asset_moves_limit");
  assert.deepEqual([many.assetMoves.get(guid(1)).path, many.assetMoveBytes], [move(1).path, before], "nothing of it is taken");
  assert.equal(commitAssetMoves(many, [move(1, ""), move(5_000)]), "moved");
  const long = createSessionState();
  assert.equal(commitAssetMoves(long, Array.from({ length: 2_500 }, (_, index) => move(index + 1, `Assets/${"\uAC00".repeat(180)}.mat`))), "asset_moves_limit");
});

test("everyone hears of a move in the same order, and who joins later before any file", async t => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const endpoint = await server.start();
  t.after(() => server.stop());
  const connect = async (userId, supportsAssetMoves = true) => {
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
      return received.splice(0).filter(reply => /^(?:asset_|error|hello_ack)/.test(reply.type));
    };
    send({ type: "hello", protocolVersion: 1, requestId: "hello", userName: userId, userColor: "#12ABEF", projectId: "p", sessionId: "s",
      supportsPresence: true, supportsAssetEdits: true, supportsAssetFiles: true, supportsAssetMoves });
    const [ack, ...joined] = await settle();
    return { send, settle, ack, joined };
  };
  const a = await connect("a");
  const b = await connect("b");
  const older = await connect("older", false);
  assert.deepEqual([a.ack.assetMovesEnabled, older.ack.assetMovesEnabled], [true, undefined]);
  a.send(message([move(1)]));
  b.send(message([move(1, "Assets/Theirs.mat"), move(2)]));
  await a.settle().then(replies => a.replies = replies);
  await b.settle().then(replies => b.replies = replies);
  a.replies.push(...await a.settle());
  const places = replies => replies.map(reply => [reply.type, reply.connectionId, reply.outcome, reply.moves]);
  assert.equal(a.replies.length, 2);
  assert.deepEqual(places(a.replies), places(b.replies));
  a.send(message([a.replies.at(-1).moves.find(({ asset }) => asset === guid(1))]));
  assert.deepEqual((await a.settle()).map(reply => reply.outcome), ["kept"]);
  assert.deepEqual(await b.settle(), []);
  a.send(message([move(1, "Assets/Editor/a.dll")]));
  a.send(message([move(1), move(3, "Assets/a.cs")]));
  a.send(message([move(3, "Assets/a.cs")]));
  assert.deepEqual((await a.settle()).map(reply => reply.code), ["invalid_asset_moves", "invalid_asset_moves", "asset_scripts_not_negotiated"]);
  a.send(message([move(1)], { userId: "b" }));
  await a.settle();
  assert.deepEqual(await older.settle(), []);
  older.send(message([move(1)]));
  assert.equal((await older.settle())[0].code, "asset_moves_not_negotiated");
  a.send({ type: "asset_file", protocolVersion: 1, requestId: "f", asset: `${guid(2)}:2100000`, path: "Assets/Old.mat",
    data: gzipSync("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n").toString("base64") });
  await a.settle();
  const late = await connect("late");
  assert.deepEqual(late.joined.map(reply => reply.type), ["asset_moves_snapshot", "asset_files_snapshot", "asset_edits_snapshot"]);
  assert.deepEqual(late.joined[0].moves.map(({ asset }) => asset).sort(), [guid(1), guid(2)]);
  assert.deepEqual((await connect("older-late", false)).joined.map(reply => reply.type), ["asset_files_snapshot", "asset_edits_snapshot"]);
});

test("a moved script is told only to Editors that ask first, also later", async t => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const endpoint = await server.start();
  t.after(() => server.stop());
  const connect = async (userId, supportsAssetScripts) => {
    const socket = new WebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
    const received = [];
    socket.on("message", data => received.push(JSON.parse(data)));
    t.after(() => socket.terminate());
    await new Promise((resolve, reject) => socket.once("open", resolve).once("error", reject));
    const send = sent => socket.send(JSON.stringify({ ...sent, userId }));
    const settle = async () => {
      const requestId = `ping-${userId}-${Math.random()}`;
      send({ type: "ping", protocolVersion: 1, requestId, clientTimestampUnixMs: 1 });
      for (let tries = 0; !received.some(reply => reply.requestId === requestId); tries++) {
        assert.ok(tries < 500, JSON.stringify(received));
        await new Promise(resolve => setTimeout(resolve, 10));
      }
      return received.splice(0).filter(reply => /^(?:asset_moves|error)/.test(reply.type)).map(reply => [reply.type, reply.moves]);
    };
    send({ type: "hello", protocolVersion: 1, requestId: "hello", userName: userId, userColor: "#12ABEF", projectId: "p", sessionId: "s",
      supportsPresence: true, supportsAssetEdits: true, supportsAssetFiles: true, supportsAssetMedia: true, supportsAssetScripts, supportsAssetMoves: true });
    return { send, settle, joined: await settle() };
  };
  const a = await connect("a", true);
  const b = await connect("b", true);
  const older = await connect("older", false);
  const script = move(3, "Assets/New/a.cs");
  a.send(message([script]));
  a.send(message([move(1)]));
  await a.settle();
  assert.deepEqual(await b.settle(), [["asset_moves_applied", [script]], ["asset_moves_applied", [move(1)]]]);
  assert.deepEqual(await older.settle(), [["asset_moves_applied", [move(1)]]]);
  assert.deepEqual((await connect("late", true)).joined, [["asset_moves_snapshot", [script, move(1)]]]);
  assert.deepEqual((await connect("older-late", false)).joined, [["asset_moves_snapshot", [move(1)]]]);
});
