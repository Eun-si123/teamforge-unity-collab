import assert from "node:assert/strict";
import { test } from "node:test";
import { WebSocket } from "ws";
import { assetEditLists, commitAssetEdit, validateAssetEdit } from "../src/asset-edits.mjs";
import { DEFAULTS } from "../src/config.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const assetType = "UnityEngine.Material, UnityEngine.CoreModule";
const asset = index => `${index.toString(16).padStart(32, "0")}:2100000`;
const value = (path, text, kind = "number") => ({ path, kind, value: text });
const edit = (index, ...values) => ({ type: "asset_edit", protocolVersion: 1, requestId: "r", userId: "a", asset: asset(index), assetType, values });

test("an edit names a Project asset and values that no Scene is needed for (#1143)", () => {
  const errorOf = changes => validateAssetEdit({ ...edit(1, value("float:_Metallic", "0.5")), ...changes });
  assert.equal(errorOf({}), null);
  assert.equal(errorOf({ values: [value("texture:_BaseMap", `asset:${asset(2)}`, "reference"), value("shader", "", "reference"),
    value("color:_BaseColor.r", "", "gone"), value("keywords", "A B", "text")] }), null);
  for (const [changes, expected] of [[{ asset: "Assets/Red.mat" }, /GUID/], [{ assetType: "Material" }, /assetType/], [{ values: [] }, /empty/],
    [{ values: [value("a", "1"), value("a", "2")] }, /twice/], [{ values: [value("a", "object:tf:1", "reference")] }, /other assets/],
    [{ values: [value("a", "x", "gone")] }, /other assets/], [{ values: [value("a", "x", "code")] }, /kind/],
    [{ values: Array.from({ length: 33 }, (_, index) => value(`v${index}`, "x".repeat(16_000), "text")) }, /524288/]])
    assert.match(errorOf(changes), expected);
  assert.equal(errorOf({ values: Array.from({ length: 5_000 }, (_, index) => value(`items.Array.data[${index}].price`, "12.5")) }), null, "a large list");
});

test("a Session keeps the last value of each property and comes back from disk with them", () => {
  const session = createSessionState();
  assert.equal(commitAssetEdit(session, edit(1, value("a", "1"), value("b", "1"))), null);
  assert.equal(commitAssetEdit(session, edit(1, value("b", "2"), value("c", "", "gone"))), null);
  assert.equal(commitAssetEdit(session, { ...edit(1, value("a", "1")), assetType: "Game.Item, Assembly-CSharp" }), "asset_type_changed");
  assert.deepEqual(session.assetEdits.get(asset(1)).values, [value("a", "1"), value("b", "2"), value("c", "", "gone")]);
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  const restored = restoreRealtimeCheckpoint(stored, DEFAULTS);
  assert.deepEqual([...restored.assetEdits], [...session.assetEdits]);
  assert.equal(restored.assetEditBytes, session.assetEditBytes);
  assert.throws(() => restoreRealtimeCheckpoint({ ...stored, assetEdits: [{ asset: "x" }] }, DEFAULTS), /asset values/);
  assert.equal("assetEdits" in captureRealtimeCheckpoint(createSessionState()), false);
});

test("what is meant for a list as it was before a teammate's change is not taken (#1143)", () => {
  const session = createSessionState();
  const size = (count, path = "items.Array.size") => value(path, String(count), "integer");
  const add = (from, price) => ({ ...edit(1, size(from + 1), value(`items.Array.data[${from}].price`, price)), listSizes: [size(from)] });
  assert.equal(validateAssetEdit(add(2, "5")), null);
  assert.equal(commitAssetEdit(session, add(2, "5")), null, "nobody changed the list in this Session");
  assert.equal(commitAssetEdit(session, add(2, "7")), "asset_list_outdated");
  assert.equal(commitAssetEdit(session, { ...edit(1, value("items.Array.data[2].price", "7")), listSizes: [size(2)] }), "asset_list_outdated");
  assert.equal(commitAssetEdit(session, add(3, "7")), null);
  assert.deepEqual(session.assetEdits.get(asset(1)).values, [size(4), value("items.Array.data[2].price", "5"), value("items.Array.data[3].price", "7")]);
  assert.equal(commitAssetEdit(session, { ...edit(1, value("name", "1")), listSizes: [size(9, "others.Array.size")] }), null);
  assert.equal(commitAssetEdit(session, edit(1, size(1))), null, "from an Editor that does not say");
  assert.equal(validateAssetEdit({ ...add(2, "5"), listSizes: [] }), null);
  for (const listSizes of [null, {}, [null], [value("items.Array.data[0]", "1", "integer")], [value("items.Array.size", "1", "text")], [size(1), size(1)],
    Array.from({ length: 8_193 }, (_, at) => size(1, `l${at}.Array.size`))])
    assert.match(validateAssetEdit({ ...add(2, "5"), listSizes }), /listSizes/);
});

test("a joining Editor gets everything in lists that fit a message, and a Session has a limit", () => {
  const session = createSessionState();
  const long = value("text", "x".repeat(16_000), "text");
  let count = 0;
  while (commitAssetEdit(session, edit(count + 1, long)) === null) count++;
  assert.ok(count > 250 && count < 270, String(count));
  const lists = assetEditLists(session);
  assert.deepEqual(lists.flat(), [...session.assetEdits.values()]);
  assert.ok(lists.every(list => Buffer.byteLength(JSON.stringify(list)) < 50_000));
  const large = createSessionState();
  for (const index of [1, 2, 3]) commitAssetEdit(large, edit(index, ...(index === 2 ? Array.from({ length: 5_000 }, (_, at) => value(`v${at}`, "1")) : [value("a", "1")])));
  assert.deepEqual(assetEditLists(large).map(list => list.length), [1, 1, 1], "a large asset travels by itself");
  assert.equal(commitAssetEdit(session, edit(1, value("text", "", "text"))), null, "a value that shrinks makes room");
  assert.equal(commitAssetEdit(session, edit(count + 1, long)), null);
});

test("Editors hear of an edit in the same order, the sender too, and one that joins later gets the result", async t => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const endpoint = await server.start();
  t.after(() => server.stop());
  const connect = async (userId, supportsAssetEdits) => {
    const socket = new WebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
    const received = [];
    const waiting = [];
    socket.on("message", data => { received.push(JSON.parse(data)); for (const check of [...waiting]) check(); });
    t.after(() => socket.terminate());
    await new Promise((resolve, reject) => socket.once("open", resolve).once("error", reject));
    const next = type => new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`no ${type}: ${JSON.stringify(received)}`)), 5_000);
      const check = () => {
        const index = received.findIndex(message => message.type === type);
        if (index < 0) return;
        clearTimeout(timer);
        if (waiting.includes(check)) waiting.splice(waiting.indexOf(check), 1);
        resolve(received.splice(index, 1)[0]);
      };
      waiting.push(check);
      check();
    });
    const send = message => socket.send(JSON.stringify(message));
    send({ type: "hello", protocolVersion: 1, requestId: "hello", userName: userId, userId, userColor: "#12ABEF", projectId: "p", sessionId: "s",
      supportsPresence: true, supportsAssetEdits });
    assert.equal((await next("hello_ack")).assetEditsEnabled, supportsAssetEdits);
    return { next, send, received };
  };
  const a = await connect("a", true);
  assert.deepEqual((await a.next("asset_edits_snapshot")).assets, []);
  const b = await connect("b", true);
  const older = await connect("older", undefined);
  a.send(edit(1, value("float:_Metallic", "0.5")));
  b.send({ ...edit(1, value("float:_Metallic", "1")), userId: "b" });
  const heard = [await a.next("asset_edit_applied"), await a.next("asset_edit_applied")];
  assert.deepEqual([await b.next("asset_edit_applied"), await b.next("asset_edit_applied")], heard);
  assert.deepEqual(heard.map(message => message.userId).toSorted(), ["a", "b"]);
  const late = await connect("late", true);
  const snapshot = await late.next("asset_edits_snapshot");
  assert.deepEqual(snapshot.assets, [{ asset: asset(1), assetType, values: heard[1].values }]);
  assert.equal(snapshot.more, false);

  a.send({ ...edit(1, value("float:_Metallic", "0")), userId: "b" });
  assert.equal((await a.next("error")).code, "asset_edit_identity_mismatch");
  older.send({ ...edit(1, value("float:_Metallic", "0")), userId: "older" });
  assert.equal((await older.next("error")).code, "asset_edits_not_negotiated");
  assert.equal(older.received.some(message => message.type.startsWith("asset_edit")), false);
});
