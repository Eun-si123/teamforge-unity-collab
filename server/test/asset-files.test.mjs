import assert from "node:assert/strict";
import { createHash, randomBytes } from "node:crypto";
import { once } from "node:events";
import { test } from "node:test";
import { gzipSync } from "node:zlib";
import { WebSocket } from "ws";
import { assetFileHash, commitAssetFile, isNewAssetPath, validateAssetFile } from "../src/asset-files.mjs";
import { commitAssetEdit } from "../src/asset-edits.mjs";
import { DEFAULTS } from "../src/config.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const guid = index => index.toString(16).padStart(32, "0");
const header = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n";
const packed = text => gzipSync(text).toString("base64");
const material = name => `${header}--- !u!21 &2100000\nMaterial:\n  m_Name: ${name}\n`;
const file = (index, changes = {}) => ({ type: "asset_file", protocolVersion: 1, requestId: "r", userId: "a",
  asset: `${guid(index)}:2100000`, path: `Assets/Paint/Red ${index}.mat`, data: packed(material("Red")), ...changes });

test("a new asset file is a small data asset of Unity's own, at a path every computer takes (#1143)", () => {
  assert.equal(validateAssetFile(file(1)), null);
  assert.equal(validateAssetFile(file(1, { path: "", data: "" })), null, "taking it back needs no path");
  assert.equal(validateAssetFile(file(1, { path: "Assets/Lamp.prefab",
    data: packed(`${header}--- !u!1 &1\nGameObject:\n--- !u!4 &2 stripped\nTransform:\n--- !u!1001 &3\nPrefabInstance:\n`) })), null);
  assert.equal(validateAssetFile(file(1, { path: "Assets/Walk.anim", changedFrom: guid(1), data: packed(`${header}--- !u!74 &7400000\nAnimationClip:\n`) })), null);
  const scene = { path: "Assets/Cave.unity", data: packed(`${header}--- !u!29 &1\nOcclusionCullingSettings:\n--- !u!1 &3\nGameObject:\n`) };
  assert.equal(validateAssetFile(file(1, scene)), null);
  assert.match(validateAssetFile(file(1, { ...scene, changedFrom: guid(1) })), /replace/, "Its objects are what changes in it.");
  assert.match(validateAssetFile(file(1, { ...scene, data: packed(`${header}--- !u!115 &2\nMonoScript:\n`) })), /type/);
  for (const path of ["Assets/A.controller", "Assets/A.overrideController", "Assets/A.playable", "Assets/A.mask", "Assets/A.mixer", "Assets/A.renderTexture", "Assets/A.preset", "Assets/A.shadervariants", "Assets/A.signal", "Assets/A.guiskin", "Assets/A.mat", "Assets/재질/빨강 (1).mat", "Assets/_x/y.z.asset", "Assets/a/b.physicsMaterial2D", "Assets/a-1/b.terrainlayer", "Assets/Lamp.prefab", "Assets/Cave.unity"])
    assert.equal(isNewAssetPath(path), true, path);
  for (const path of ["A.mat", "Assets/../A.mat", "Assets//A.mat", "Assets/.git/A.mat", "Assets/A.cs", "Assets/A.mat.meta", "Assets/Hidden~/A.mat",
    "Assets/A\\..\\B.mat", "Assets/C:/A.mat", "Assets/CON/A.mat", "Assets/nul.mat", "Assets/dir /A.mat", "Assets/dir./A.mat", "/Assets/A.mat",
    "Packages/x/A.mat", "assets/A.mat", "Assets/A\u0000.mat", `Assets/${"x".repeat(200)}.mat`, "Assets/.mat"])
    assert.equal(isNewAssetPath(path), false, path);
  for (const [changes, expected] of [[{ asset: "x" }, /GUID/], [{ data: "binary" }, /text asset/], [{ data: packed("binary") }, /text asset/],
    [{ data: packed(`${header}--- !u!1 &1\nGameObject:\n`) }, /type/], [{ data: packed(`${material("Red")}--- !u!115 &2\nMonoScript:\n`) }, /type/],
    [{ path: "Assets/Run.prefab", data: packed(`${header}--- !u!115 &2\nMonoScript:\n`) }, /type/], [{ data: "A".repeat(50_000) }, /49152/],
    [{ data: packed(material("x".repeat(8_400_000))) }, /text asset/]])
    assert.match(validateAssetFile(file(1, changes)), expected);
});

test("a Scene or Prefab of thousands of objects fits, and values that change one by one stay small (#1143)", () => {
  // What does not repeat in an object is mostly its file ids.
  const id = index => BigInt(`0x${createHash("sha256").update(`${index}`).digest("hex").slice(0, 15)}`);
  const objects = count => header + Array.from({ length: count }, (_, index) =>
    `--- !u!1 &${id(index)}\nGameObject:\n  m_Component:\n  - component: {fileID: ${id(-1 - index)}}\n  m_Name: Rock ${index}\n`).join("");
  for (const path of ["Assets/Level.unity", "Assets/Village.prefab"]) {
    const large = file(1, { path, data: packed(objects(6_000)) });
    assert.ok(large.data.length > 150_000, `${large.data.length}`);
    assert.equal(validateAssetFile(large), null);
    assert.match(validateAssetFile({ ...large, data: packed(objects(20_000)) }), /524288/);
  }
  assert.match(validateAssetFile(file(1, { data: packed(objects(6_000).replace("!u!1 ", "!u!21 ")) })), /49152/);
});

test("a Session keeps the first file of a GUID, forgets one taken back and survives a restart", () => {
  const session = createSessionState();
  assert.equal(commitAssetFile(session, file(1)), "added");
  assert.equal(commitAssetFile(session, file(1, { path: "Assets/Other.mat" })), "kept");
  assert.equal(commitAssetFile(session, file(2)), "added");
  assert.equal(commitAssetFile(session, file(1, { path: "", data: "" })), "removed");
  assert.equal(commitAssetFile(session, file(1, { path: "", data: "" })), "kept");
  const { asset, path, data } = file(2);
  assert.deepEqual([...session.assetFiles.values()], [{ asset, path, data }]);
  const stored = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  const restored = restoreRealtimeCheckpoint(stored, DEFAULTS);
  assert.deepEqual([...restored.assetFiles], [...session.assetFiles]);
  assert.equal(restored.assetFileBytes, session.assetFileBytes);
  assert.throws(() => restoreRealtimeCheckpoint({ ...stored, assetFiles: [{ asset, path: "Assets/A.cs", data }] }, DEFAULTS), /asset files/);
  const big = packed(material(randomBytes(28_000).toString("hex")));
  let count = 1;
  while (commitAssetFile(session, file(count + 10, { data: big })) === "added") count++;
  assert.ok(count > 95 && count < 110, String(count));
});

test("a changed Prefab replaces the file it was made from, and no other (#1143)", () => {
  const prefab = (name, changes = {}) => file(1, { path: "Assets/Lamp.prefab", data: packed(`${header}--- !u!1 &1\nGameObject:\n  m_Name: ${name}\n`), ...changes });
  const hash = name => assetFileHash(prefab(name).data);
  assert.equal(assetFileHash(packed("a\r\nb\n")), assetFileHash(packed("a\nb\n")));
  assert.equal(validateAssetFile(prefab("B", { changedFrom: hash("A") })), null);
  for (const changes of [{ changedFrom: "x" }, { changedFrom: hash("A"), path: "Assets/Lamp.mat", data: packed(material("Red")) }, { replaces: [hash("A")] }])
    assert.match(validateAssetFile(prefab("B", changes)), /replace/);
  const session = createSessionState();
  // The Project Baseline has the first one.
  assert.equal(commitAssetFile(session, prefab("B", { changedFrom: hash("A") })), "added");
  assert.equal(commitAssetFile(session, prefab("C", { changedFrom: hash("A") })), "asset_file_outdated");
  assert.equal(commitAssetFile(session, prefab("C")), "kept");
  assert.equal(commitAssetFile(session, prefab("B", { changedFrom: hash("A") })), "kept");
  assert.equal(commitAssetFile(session, prefab("C", { changedFrom: hash("B") })), "changed");
  assert.deepEqual(session.assetFiles.get(guid(1)).replaces, [hash("A"), hash("B")]);
  for (let count = 0, last = "C"; count < 50; last = `N${count++}`)
    assert.equal(commitAssetFile(session, prefab(`N${count}`, { changedFrom: hash(last) })), "changed");
  const { replaces } = session.assetFiles.get(guid(1));
  assert.deepEqual([replaces.length, replaces[0], replaces.at(-1)], [32, hash("A"), hash("N48")]);
  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))), DEFAULTS);
  assert.deepEqual([[...restored.assetFiles], restored.assetFileBytes], [[...session.assetFiles], session.assetFileBytes]);
  assert.equal(commitAssetFile(session, prefab("", { path: "", data: "", changedFrom: hash("N48") })), "asset_file_outdated", "a teammate changed it before it was deleted");
  assert.equal(commitAssetFile(session, prefab("", { path: "", data: "", changedFrom: hash("N49") })), "removed");
  // A teammate who still has it brings it back. Who joins later has the first one, and did not change it.
  assert.equal(commitAssetFile(session, prefab("O", { changedFrom: hash("N49") })), "added");
  const { replaces: back } = session.assetFiles.get(guid(1));
  assert.deepEqual([back.length, back[0], back.at(-1)], [32, hash("A"), hash("N49")]);
  assert.equal(commitAssetFile(session, file(2)), "added");
  assert.equal(commitAssetFile(session, file(2, { path: "", data: "" })), "removed");
  assert.equal(commitAssetFile(session, file(2)), "added");
  assert.equal(session.assetFiles.get(guid(2)).replaces, undefined, "values that change one by one replace nothing");
});

async function assetSession(t, supportsHierarchySync = false, additionalCapabilities = {}) {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const endpoint = await server.start();
  t.after(() => server.stop());
  const connect = async (userId, supportsAssetFiles = true) => {
    const socket = new WebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
    const received = [];
    socket.on("message", data => received.push(JSON.parse(data)));
    t.after(() => socket.terminate());
    await new Promise((resolve, reject) => socket.once("open", resolve).once("error", reject));
    const send = message => socket.send(JSON.stringify({ ...message, userId }));
    // Whatever was sent before a pong has arrived with it.
    const settle = async () => {
      const requestId = `ping-${received.length}`;
      send({ type: "ping", protocolVersion: 1, requestId, clientTimestampUnixMs: 1 });
      for (let tries = 0; !received.some(message => message.type === "pong" && message.requestId === requestId); tries++) {
        assert.ok(tries < 500, JSON.stringify(received));
        await new Promise(resolve => setTimeout(resolve, 10));
      }
      return received.splice(0).filter(message => message.type.startsWith("asset_") ||
        message.type.startsWith("hierarchy_") || message.type === "error");
    };
    send({ type: "hello", protocolVersion: 1, requestId: "hello", userName: userId, userColor: "#12ABEF", projectId: "p", sessionId: "s",
      supportsPresence: true, supportsAssetEdits: true, supportsAssetFiles, supportsTransformSync: supportsHierarchySync, supportsHierarchySync, ...additionalCapabilities });
    return { socket, send, settle, initial: await settle() };
  };
  return { connect, endpoint };
}

test("everyone gets a new file once, and who joins later before its values", async t => {
  const { connect, endpoint } = await assetSession(t);
  const a = await connect("a");
  const b = await connect("b");
  const older = await connect("older", false);
  a.send(file(1, { data: packed(material(randomBytes(28_000).toString("hex"))) }));
  assert.deepEqual((await a.settle()).map(message => message.outcome), ["added"]);
  a.send(file(1));
  assert.deepEqual((await a.settle()).map(message => message.outcome), ["kept"]);
  const heard = await b.settle();
  assert.deepEqual(heard.map(message => [message.type, message.asset, message.path, message.connectionId.length > 0]),
    [["asset_file_applied", file(1).asset, file(1).path, true]]);
  assert.deepEqual(await older.settle(), []);
  older.send(file(3));
  assert.equal((await older.settle())[0].code, "asset_files_not_negotiated");
  a.send(file(4, { path: "Assets/Run.cs" }));
  assert.equal((await a.settle())[0].code, "invalid_asset_file");

  const lamp = (name, changes) => file(5, { path: "Assets/Lamp.prefab", data: packed(`${header}--- !u!1 &1\nGameObject:\n  m_Name: ${name}\n`), ...changes });
  const base = assetFileHash(lamp("A").data);
  b.send(lamp("B", { changedFrom: base }));
  a.send(lamp("C", { changedFrom: base }));
  const [first, second] = [(await b.settle()).filter(message => message.asset === file(5).asset || message.code), (await a.settle()).filter(message => message.asset === file(5).asset || message.code)];
  const winner = first.some(message => message.code) ? second : first;
  assert.deepEqual([...first, ...second].filter(message => message.code).map(message => message.code), ["asset_file_outdated"]);
  assert.deepEqual(winner[0].replaces, [base]);
  a.send(lamp("", { path: "", data: "" }));
  await a.settle();

  a.send(file(2));
  await a.settle();
  a.send(file(1, { path: "", data: "" }));
  assert.deepEqual((await a.settle()).map(message => message.outcome), ["removed"]);
  const socket = new WebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  t.after(() => socket.terminate());
  await new Promise((resolve, reject) => socket.once("open", resolve).once("error", reject));
  const joined = new Promise(resolve => {
    const types = [];
    socket.on("message", data => {
      const message = JSON.parse(data);
      if (message.type.startsWith("asset_")) types.push(message);
      if (message.type === "asset_edits_snapshot") resolve(types);
    });
  });
  socket.send(JSON.stringify({ type: "hello", protocolVersion: 1, requestId: "hello", userName: "late", userId: "late", userColor: "#12ABEF", projectId: "p",
    sessionId: "s", supportsPresence: true, supportsAssetEdits: true, supportsAssetFiles: true }));
  const [files, edits] = await joined;
  const { asset, path, data } = file(2);
  assert.deepEqual([files.type, files.files, edits.type], ["asset_files_snapshot", [{ asset, path, data }], "asset_edits_snapshot"]);
});

test("a local deletion cannot strand a shared Scene's Hierarchy on late join (#1143)", async t => {
  const { connect } = await assetSession(t, true);
  const a = await connect("a"), b = await connect("b");
  const sceneId = guid(7), objectId = `GlobalObjectId_V1-2-${sceneId}-1234-0`;
  const scene = { asset: `${sceneId}:102900000`, path: "Assets/Cave.unity",
    data: packed(`${header}--- !u!1 &1234\nGameObject:\n  m_Name: Rock\n`) };
  a.send({ type: "hierarchy_seed", protocolVersion: 1, requestId: "seed", sceneId, baseRevision: 0,
    objects: [{ objectId, name: "Rock", parentObjectId: "", siblingIndex: 0, localPosition: { x: 0, y: 0, z: 0 },
      localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } }] });
  assert.equal((await a.settle())[0].type, "hierarchy_seed_accepted");
  a.send(file(7, scene));
  assert.equal((await a.settle())[0].outcome, "added");
  assert.equal((await b.settle()).find(m => m.type === "asset_file_applied").data, scene.data);

  // A Scene without a shared Hierarchy retains ordinary withdrawal semantics.
  const other = file(8, { ...scene, asset: `${guid(8)}:102900000`, path: "Assets/Other.unity" });
  b.send(other);
  assert.equal((await b.settle())[0].outcome, "added");
  assert.equal((await a.settle())[0].asset, other.asset);
  b.send({ ...other, path: "", data: "" });
  assert.equal((await b.settle())[0].outcome, "removed");

  // The Editor taking its copy out of Assets sends only the reference.
  b.send(file(7, { asset: scene.asset, path: "", data: "" }));
  const receipt = await b.settle();
  const late = await connect("late");
  const hierarchy = late.initial.find(m => m.type === "hierarchy_snapshot");
  assert.deepEqual(hierarchy.sceneIds, [sceneId]);
  assert.equal(hierarchy.objects[0].objectId, objectId);
  assert.deepEqual(late.initial.filter(m => m.type === "asset_files_snapshot").flatMap(m => m.files), [scene]);
  assert.equal(receipt[0].outcome, "kept");

  late.send({ type: "hierarchy_operation", protocolVersion: 1, requestId: "edit", operationId: "rename",
    kind: "rename_object", sceneId, objectId, baseRevision: hierarchy.serverRevision, name: "Boulder" });
  for (const editor of [late, a, b]) {
    const [edit] = await editor.settle();
    assert.equal(edit.type, "hierarchy_applied");
    assert.equal(edit.sceneId, sceneId);
    assert.deepEqual(edit.changedObjects.map(row => [row.objectId, row.name]), [[objectId, "Boulder"]]);
    assert.equal(edit.serverRevision, hierarchy.serverRevision + 1);
  }

  const closed = once(b.socket, "close");
  b.socket.close();
  await closed;
  const { initial } = await connect("b");
  assert.deepEqual(initial.filter(m => m.type === "asset_files_snapshot").flatMap(m => m.files), [scene]);
  const current = initial.find(m => m.type === "hierarchy_snapshot");
  assert.equal(current.serverRevision, hierarchy.serverRevision + 1);
  assert.deepEqual(current.objects.map(row => [row.objectId, row.name]), [[objectId, "Boulder"]]);
});

// A Git checkout or removing a local copy is not an instruction to break another shared asset.
const objectRef = id => `{fileID: 100100000, guid: ${guid(id)}, type: 3}`;
const unitySource = (id, path, refs = []) => file(id, { asset: `${guid(id)}:100100000`, path,
  data: packed(`${header}--- !u!1 &1\nGameObject:\n  m_Name: Root\n${refs.map((ref, i) => `--- !u!1001 &${i + 2}\nPrefabInstance:\n  m_SourcePrefab: ${objectRef(ref)}\n`).join("")}`) });
const withdraw = original => ({ ...original, path: "", data: "" });

test("a live Prefab placement pins its source independently of a Scene file", async t => {
  const { connect } = await assetSession(t, true, { supportsRectTransformLayout: true, supportsPrefabInstanceCreate: true });
  const author = await connect("live"), peer = await connect("peer");
  const prefab = unitySource(22, "Assets/Placed.prefab"), sceneId = guid(25), objectId = "tf:" + "a".repeat(32);
  author.send(prefab);
  assert.equal((await author.settle())[0].outcome, "added");
  await peer.settle();
  author.send({ type: "hierarchy_seed", protocolVersion: 1, requestId: "seed", sceneId, baseRevision: 0, objects: [] });
  const seeded = (await author.settle())[0];
  assert.equal(seeded.type, "hierarchy_seed_accepted");
  author.send({ type: "hierarchy_operation", protocolVersion: 1, requestId: "place", operationId: "place", kind: "create_object",
    sceneId, objectId, name: "Placed", parentObjectId: "", siblingIndex: 0, baseRevision: seeded.serverRevision,
    localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
    prefabAssetGuid: guid(22), prefabParts: [] });
  const placed = (await author.settle())[0];
  assert.equal(placed.type, "hierarchy_applied", JSON.stringify(placed));
  await peer.settle();
  peer.send(withdraw(prefab));
  assert.equal((await peer.settle())[0].outcome, "kept");
  const late = await connect("late");
  assert.equal(late.initial.find(m => m.type === "asset_files_snapshot").files[0].data, prefab.data);
  assert.equal(late.initial.find(m => m.type === "hierarchy_snapshot").objects[0].prefabAssetGuid, guid(22));
  author.send({ type: "hierarchy_operation", protocolVersion: 1, requestId: "remove", operationId: "remove", kind: "delete_object",
    sceneId, objectId, baseRevision: placed.serverRevision });
  assert.equal((await author.settle())[0].type, "hierarchy_applied");
  await peer.settle();
  peer.send(withdraw(prefab));
  assert.equal((await peer.settle())[0].outcome, "removed", "after deliberate shared removal, the source is reclaimable");
});


const itemAsset = index => file(index, { asset: `${guid(index)}:11400000`, path: `Assets/Items/Item ${index}.asset`,
  data: packed(`${header}--- !u!114 &11400000\nMonoBehaviour:\n  material: {fileID: 0}\n`) });
const liveReference = (owner, target, kind = "reference", field = "material") => ({
  type: "asset_edit", protocolVersion: 1, requestId: "edit-ref", userId: "a",
  asset: owner.asset, assetType: "Game.Item, Assembly-CSharp",
  values: [{ path: field, kind, value: target ? "asset:" + target.asset : "" }]
});

test("a current live asset reference retains the source until the reference is cleared", async t => {
  const { connect } = await assetSession(t);
  const maker = await connect("maker"), peer = await connect("peer");
  const parent = itemAsset(10), target = file(11), spare = file(12);
  for (const item of [parent, target, spare]) {
    maker.send(item);
    assert.equal((await maker.settle())[0].outcome, "added");
    assert.equal((await peer.settle())[0].data, item.data);
  }
  maker.send(liveReference(parent, target));
  assert.equal((await maker.settle())[0].type, "asset_edit_applied");
  assert.equal((await peer.settle())[0].type, "asset_edit_applied");
  peer.send(withdraw(target));
  const kept = (await peer.settle())[0];
  peer.send(withdraw(spare));
  assert.equal((await peer.settle())[0].outcome, "removed");
  const late = await connect("late");
  assert.deepEqual(late.initial.find(m => m.type === "asset_files_snapshot").files.map(x => [x.asset,x.data]), [parent,target].map(x=>[x.asset,x.data]));
  assert.equal(kept.outcome, "kept");
  assert.equal(late.initial.find(m=>m.type==="asset_edits_snapshot").assets[0].values[0].value,"asset:"+target.asset);
  maker.send(liveReference(parent, null));
  assert.equal((await maker.settle())[0].type,"asset_edit_applied");
  await peer.settle();
  peer.send(withdraw(target));
  assert.equal((await peer.settle())[0].outcome,"removed");
  const later = await connect("later");
  assert.deepEqual(later.initial.find(m=>m.type==="asset_files_snapshot").files.map(x=>x.asset),[parent.asset]);
  assert.equal(later.initial.find(m=>m.type==="asset_edits_snapshot").assets[0].values[0].value,"");
});

test("restored live reference holds only its current external target", () => {
  const session = createSessionState();
  const parent = itemAsset(10), target = file(11), second = file(12), textOnly = itemAsset(13);
  for(const item of [parent,target,second,textOnly]) assert.equal(commitAssetFile(session,item),"added");
  assert.equal(commitAssetEdit(session,liveReference(parent,target)),null);
  assert.equal(commitAssetEdit(session,liveReference(textOnly,target,"text","note")),null);
  const restored=restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session))),DEFAULTS);
  const bytes=restored.assetFileBytes;
  assert.equal(commitAssetFile(restored,withdraw(target)),"kept");
  assert.equal(restored.assetFileBytes,bytes);
  assert.equal(commitAssetEdit(restored,liveReference(parent,second)),null);
  assert.equal(commitAssetEdit(restored,liveReference(textOnly,second)),null);
  assert.equal(commitAssetFile(restored,withdraw(target)),"removed");
  assert.equal(commitAssetFile(restored,withdraw(second)),"kept");
  assert.equal(commitAssetEdit(restored,liveReference(parent,parent)),null);
  assert.equal(commitAssetFile(restored,withdraw(parent)),"removed","same-GUID self-reference is not a dependency");
  assert.equal(commitAssetFile(restored,withdraw(second)),"kept","another live source still references it");
  assert.equal(commitAssetEdit(restored,liveReference(textOnly,null)),null);
  assert.equal(commitAssetFile(restored,withdraw(textOnly)),"removed","ordinary text is not a reference");
  assert.equal(commitAssetFile(restored,withdraw(second)),"removed");
});

for (const kind of ["set_materials", "set_component_edits"]) {
  test("live Hierarchy " + kind + " retains a referenced asset for late joins", async t => {
    const { connect } = await assetSession(t, true, { supportsRendererMaterials: true, supportsAnyComponent: true, supportsRectTransformLayout: true });
    const a = await connect("author"), b = await connect("peer");
    const target = file(23), other = file(24), sceneId = guid(25), objectId = "tf:" + "a".repeat(32);
    for (const item of [target, other]) {
      a.send(item);
      assert.equal((await a.settle())[0].outcome, "added");
      await b.settle();
    }
    a.send({ type: "hierarchy_seed", protocolVersion: 1, requestId: "seed", sceneId, baseRevision: 0, objects: [] });
    const seeded = (await a.settle())[0];
    assert.equal(seeded.type, "hierarchy_seed_accepted");
    await b.settle();
    a.send({ type: "hierarchy_operation", protocolVersion: 1, requestId: "place", operationId: "place", kind: "create_object",
      sceneId, objectId, name: "Placed", parentObjectId: "", siblingIndex: 0, baseRevision: seeded.serverRevision,
      localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } });
    const placed = (await a.settle())[0];
    assert.equal(placed.type, "hierarchy_applied", JSON.stringify(placed));
    await b.settle();
    const fields = asset => kind === "set_materials" ? { hasMaterials: true, materials: [asset] } :
      { hasComponentEdits: true, componentEdits: [{ type: "Game.Item, Assembly-CSharp", index: 0, count: 1,
        values: [{ path: "material", kind: "reference", value: asset ? "asset:" + asset : "" },
                 { path: "note", kind: "text", value: "asset:" + other.asset }] }] };
    const set = (asset, revision, id) => a.send({ type: "hierarchy_operation", protocolVersion: 1, requestId: id, operationId: id,
      kind, sceneId, objectId, baseRevision: revision, ...fields(asset) });
    set(target.asset, placed.serverRevision, "assign");
    const assigned = (await a.settle())[0];
    assert.equal(assigned.type, "hierarchy_applied", JSON.stringify(assigned));
    await b.settle();
    b.send(withdraw(target));
    const kept = (await b.settle())[0];
    b.send(withdraw(other));
    assert.equal((await b.settle())[0].outcome, "removed");
    const late = await connect("late");
    assert.deepEqual(late.initial.filter(m => m.type === "asset_files_snapshot").flatMap(m => m.files).map(f => f.asset), [target.asset]);
    assert.equal(kept.outcome, "kept");
    const row = late.initial.find(m=>m.type === "hierarchy_snapshot").objects[0];
    if (kind === "set_materials") assert.deepEqual(row.materials, [target.asset]);
    else assert.equal(row.componentEdits[0].values[0].value, "asset:" + target.asset);
    set("", assigned.serverRevision, "clear");
    assert.equal((await a.settle())[0].type, "hierarchy_applied");
    await b.settle();
    b.send(withdraw(target));
    assert.equal((await b.settle())[0].outcome, "removed");
    const later = await connect("later");
    assert.deepEqual(later.initial.filter(m => m.type === "asset_files_snapshot").flatMap(m => m.files), []);
  });
}
