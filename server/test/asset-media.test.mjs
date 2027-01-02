import assert from "node:assert/strict";
import { createHash, randomBytes } from "node:crypto";
import { statfsSync } from "node:fs";
import { mkdir, mkdtemp, readdir, rm, symlink, utimes, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { gzipSync } from "node:zlib";
import { WebSocket } from "ws";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { publicationFixture } from "../../project-peer/test/helpers.mjs";
import { assetMediaHash, assetMediaOutcome, isCodePath, isMediaContent, isMediaPath, mediaChunkBytes, validateAssetMedia } from "../src/asset-media.mjs";
import { isMovedPath } from "../src/asset-moves.mjs";
import { DEFAULTS, configFromEnv } from "../src/config.mjs";
import { MediaStore, mediaFolderOf, removeEarlierMedia } from "../src/media-store.mjs";
import { captureRealtimeCheckpoint, createSessionState, restoreRealtimeCheckpoint } from "../src/session-authority.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

const guid = index => index.toString(16).padStart(32, "0");
const sha = bytes => createHash("sha256").update(bytes).digest("hex");
const metaText = (index, settings = "", importer = "TextureImporter") =>
  `fileFormatVersion: 2\nguid: ${guid(index)}\n${importer}:\n  internalIDToNameTable: []\n  maxTextureSize: 2048\n${settings}  userData: \n`;
const packed = text => gzipSync(text).toString("base64");
const png = (size, first = 0) => Buffer.concat([Buffer.from("\x89PNG\r\n\x1a\n", "latin1"), Buffer.from([first]), randomBytes(size - 9)]);
const media = (index, bytes, changes = {}) => ({ type: "asset_media", protocolVersion: 1, requestId: `r${index}`, userId: "a",
  asset: guid(index), path: `Assets/Art/Rock ${index}.png`, sha256: sha(bytes), size: bytes.length, meta: packed(metaText(index)), ...changes });

test("a media file is an image, sound, model or font with Unity's own import settings (#1143)", () => {
  const bytes = png(64);
  assert.equal(validateAssetMedia(media(1, bytes)), null);
  assert.equal(validateAssetMedia(media(1, bytes, { path: "", sha256: "", size: 0, meta: "" })), null, "taking it back needs no more");
  assert.equal(validateAssetMedia(media(1, bytes, { path: "Assets/a.fbx", meta: packed(metaText(1, "", "ModelImporter")) })), null);
  assert.equal(validateAssetMedia(media(1, bytes, { path: "Assets/New Terrain.asset", meta: packed(metaText(1, "", "NativeFormatImporter")) })), null);
  for (const [path, importer] of [["Assets/a.mp4", "VideoClipImporter"], ["Assets/a.dae", "ModelImporter"], ["Assets/a.spriteatlasv2", "SpriteAtlasImporter"], ["Assets/a.spriteatlas", "NativeFormatImporter"]]) {
    assert.equal(validateAssetMedia(media(1, bytes, { path, meta: packed(metaText(1, "", importer)) })), null, path);
    assert.match(validateAssetMedia(media(1, bytes, { path, meta: packed(metaText(1, "", "ScriptedImporter")) })), /meta/, path);
  }
  assert.equal(validateAssetMedia(media(1, bytes, { meta: packed(metaText(1).replaceAll("\n", "\r\n").replace("Texture", "licenseType: Free\r\nTexture")) })), null);
  for (const path of ["Assets/A.PNG", "Assets/소리/발걸음 1.wav", "Assets/a.jpeg", "Assets/a.tif", "Assets/a.exr", "Assets/a.aiff", "Assets/a.otf", "Assets/a.obj",
    "Assets/a.txt", "Assets/Data/Items.JSON", "Assets/a.bytes", "Assets/a.shadergraph", "Assets/a.uxml", "Assets/a.svg", "Assets/a.compute", "Assets/tokens.json", "Assets/server-token/a.txt",
    "Assets/credentials/a.txt", "Assets/a.cs", "Assets/a.asmdef", "Assets/Intro.MP4", "Assets/a.webm", "Assets/a.dae", "Assets/UI.spriteatlasv2", "Assets/UI.spriteatlas"])
    assert.equal(isMediaPath(path), true, path);
  for (const path of ["Assets/a.blend", "Assets/a.png.meta", "Assets/a.dll", "Assets/csc.rsp", "Packages/a.png", "Assets/../a.png", "Assets/.git/a.png",
    "Assets/secrets/a.png", "Assets/a/Node_Modules/b.png", "Assets/e\u0301.png", "Assets/con/a.png", "Assets/a.mat",
    "Assets/a.yml", "Assets/Credentials.json", "Assets/a/owner-key.old.json", "Assets/TeamForgeProject.json", "Assets/server-token.txt", "Assets/my_auth_secret.v2.json"])
    assert.equal(isMediaPath(path), false, path);
  for (const [changes, expected] of [[{ asset: guid(0) }, /GUID/], [{ sha256: "A".repeat(64) }, /sha256/], [{ size: 0 }, /size/], [{ size: 1.5 }, /size/],
    [{ meta: "" }, /meta/], [{ meta: packed(metaText(2)) }, /meta/], [{ meta: packed(metaText(1, "", "ScriptedImporter")) }, /meta/],
    [{ meta: packed(metaText(1, "", "ModelImporter")) }, /meta/], [{ meta: packed(`${metaText(1)}MonoImporter:\n`) }, /meta/],
    [{ meta: packed(metaText(1).replace("Texture", "MonoImporter:\nTexture")) }, /meta/], [{ meta: packed(`${metaText(1)}--- !u!115 &1\n`) }, /meta/],
    [{ meta: "A".repeat(50_000) }, /49152/], [{ changedFrom: "x" }, /hash/], [{ replaces: [guid(1)] }, /replaces/]])
    assert.match(validateAssetMedia(media(1, bytes, changes)), expected);
});

test("text and shaders have the importer that Unity itself has for them, and never one of the Project", () => {
  const bytes = Buffer.from("any\0thing");
  const errorOf = (path, importer, settings = "") => validateAssetMedia(media(1, bytes, { path, meta: packed(metaText(1, settings, importer)) }));
  const graph = "  script: {fileID: 11500000, guid: 625f186215c104763be7675aa2d941aa, type: 3}\n";
  const layered = script => `  script: {fileID: 11500000, guid: ${script}, type: 3}\n  textureImporterSettings:\n    alphaSource: 1\n`;
  const input = "  script: {fileID: 11500000, guid: 8404be70184654265930450def6a9037, type: 3}\n";
  for (const [path, importer, settings] of [["Assets/a.json", "TextScriptImporter"], ["Assets/a.shader", "ShaderImporter"], ["Assets/a.hlsl", "ShaderIncludeImporter"],
    ["Assets/a.compute", "ComputeShaderImporter"],
    ["Assets/a.ShaderGraph", "ScriptedImporter", graph], ["Assets/Hero.aseprite", "ScriptedImporter", layered("62a9f0aa5b59740cfbadc7e5f9823bb0")],
    ["Assets/Hero.psb", "ScriptedImporter", layered("b2a9591990af98743ba3ff7cf1000886")], ["Assets/StreamingAssets/a.json", "DefaultImporter"],
    ["Assets/Tree.glb", "ScriptedImporter", layered("715df9372183c47e389bb6e19fbc3b52")],
    ["Assets/Tree.mtl", "DefaultImporter"],
    ["Assets/Star.svg", "ScriptedImporter", "  script: {fileID: 12408, guid: 0000000000000000e000000000000000, type: 0}\n  svgType: 3\n"],
    ["Assets/StreamingAssets/a.png", "DefaultImporter"], ["Assets/a.inputactions", "ScriptedImporter", `${input}  generateWrapperCode: 0\n  wrapperCodePath: \n`],
    ...["", " ", " Assets/Editor/a.cs", " Scripts/\uC785\uB825 a.cs", " ./a.cs"].map(place =>
      ["Assets/a.inputactions", "ScriptedImporter", `${input}  generateWrapperCode: 1\n  wrapperCodePath:${place}\n`])]) {
    assert.equal(errorOf(path, importer, settings), null, path);
    assert.equal(isMediaContent(path, bytes), !/\.(?:png|psb|aseprite|glb|mtl)$/.test(path), path);
  }
  for (const [path, importer, settings] of [["Assets/a.json", "ScriptedImporter", graph], ["Assets/a.json", "DefaultImporter"], ["Assets/StreamingAssets/a.json", "TextScriptImporter"],
    ["Assets/a.psb", "TextureImporter"], ["Assets/a.glb", "ScriptedImporter", graph], ["Assets/a.svg", "ScriptedImporter", graph], ["Assets/a.psb", "ScriptedImporter", layered("62a9f0aa5b59740cfbadc7e5f9823bb0")], ["Assets/a.ase", "ScriptedImporter", graph],
    ["Assets/a.shadergraph", "ScriptedImporter"], ["Assets/a.shadergraph", "ScriptedImporter", input], ["Assets/a.shadergraph", "ScriptedImporter", graph + input],
    ["Assets/a.shadergraph", "ScriptedImporter", graph.replace("625f", "725f")], ["Assets/a.inputactions", "ScriptedImporter", input],
    ["Assets/a.inputactions", "ScriptedImporter", `${input}  generateWrapperCode: 2\n`],
    ...[" ../a.cs", " Assets/../../a.cs", " /a.cs", " C:/a.cs", " \"../a.cs\"", " Assets/a.dll", "  a.cs"].map(place =>
      ["Assets/a.inputactions", "ScriptedImporter", `${input}  generateWrapperCode: 1\n  wrapperCodePath:${place}\n`]),
    ["Assets/a.inputactions", "ScriptedImporter", `${input}  generateWrapperCode: 0\n  "generateWrapperCode": 1\n`],
    ["Assets/a.inputactions", "ScriptedImporter", `${input}  generateWrapperCode: 0\n generateWrapperCode: 1\n`],
    ["Assets/a.inputactions", "ScriptedImporter", `${input}  generateWrapperCode: 0\u2028  generateWrapperCode: 1\n`]])
    assert.match(errorOf(path, importer, settings), /meta/, `${path} ${importer} ${settings}`);
  for (const hidden of [`ScriptedImporter:\n generateWrapperCode: 1\n userData:\n${input}  generateWrapperCode: 0\n`,
    `ScriptedImporter:\n    generateWrapperCode: 1\n${input}  generateWrapperCode: 0\n`])
    assert.match(validateAssetMedia(media(1, bytes, { path: "Assets/a.inputactions", meta: packed(`fileFormatVersion: 2\nguid: ${guid(1)}\n${hidden}`) })), /meta/);
});

test("a script has its own settings (#1143)", () => {
  const bytes = Buffer.from("public class Player {}\n");
  const errorOf = (path, settings, changes = {}) => validateAssetMedia(media(1, bytes, { path, meta: packed(`fileFormatVersion: 2\nguid: ${guid(1)}\n${settings}`), ...changes }));
  const settings = "MonoImporter:\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  icon: {instanceID: 0}\n";
  for (const [path, text] of [["Assets/Player.cs", settings], ["Assets/Player.CS", ""], ["Assets/Player.cs", "\n"], ["Assets/a.asmdef", "AssemblyDefinitionImporter:\n  userData: \n"],
    ["Assets/a.asmref", "AssemblyDefinitionReferenceImporter:\n  userData: \n"]]) {
    assert.equal(errorOf(path, text), null, `${path} ${text}`);
    assert.equal(isCodePath(path), true);
    assert.equal(isMovedPath(path), true);
    assert.equal(isMediaContent(path, bytes), true);
    assert.equal(isMediaContent(path, Buffer.from("MZ\0")), false);
  }
  for (const [path, text] of [["Assets/Player.cs", "TextScriptImporter:\n"], ["Assets/Player.cs", "  executionOrder: 0\n"], ["Assets/Player.cs", `${settings}TextScriptImporter:\n`],
    ["Assets/a.asmdef", settings], ["Assets/a.txt", ""], ["Assets/a.png", ""]])
    assert.match(errorOf(path, text), /meta/, `${path} ${text}`);
  assert.equal(isCodePath("Assets/a.cs.txt"), false);
});

test("a script goes with its sender's name, and only to Editors that ask before they take one", async t => {
  const connect = await memoryServer(t);
  const scripts = { supportsAssetScripts: true };
  const a = await connect("a", { ...scripts, userName: "Mina" });
  const b = await connect("b", scripts);
  const older = await connect("older");
  assert.deepEqual([a.ack.assetScriptsEnabled, older.ack.assetScriptsEnabled], [true, undefined]);
  const bytes = Buffer.from("public class Player {}\n");
  const script = (index, changes) => media(index, bytes, { path: `Assets/Player${index}.cs`, meta: packed(`fileFormatVersion: 2\nguid: ${guid(index)}\n`), ...changes });
  assert.equal((await a.share(script(1, { by: "Someone else" }), bytes)).outcome, "added");
  const told = await b.heard(guid(1));
  assert.deepEqual([told.path, told.by], ["Assets/Player1.cs", "Mina"]);
  assert.deepEqual(await b.fetch(told), bytes);
  older.send(script(2));
  assert.equal((await older.next(message => message.type === "error")).code, "asset_scripts_not_negotiated");
  // Unity writes a script from this one.
  const actions = (index, value) => media(index, bytes, { path: `Assets/Input${index}.inputactions`, meta: packed(metaText(index,
    `  script: {fileID: 11500000, guid: 8404be70184654265930450def6a9037, type: 3}\n  generateWrapperCode: ${value}\n  wrapperCodePath: \n`, "ScriptedImporter")) });
  await a.share(actions(4, 1), bytes);
  assert.equal((await b.heard(guid(4))).by, "Mina");
  older.send(actions(5, 1));
  assert.equal((await older.next(message => message.type === "error")).code, "asset_scripts_not_negotiated");
  // Anything else still goes to everyone, without a name.
  await a.share(actions(6, 0), bytes);
  assert.equal((await older.heard(guid(6))).by, undefined);
  const picture = png(100);
  await a.share(media(3, picture), picture);
  assert.equal((await older.heard(guid(3))).by, undefined);
  assert.ok(older.received.every(message => !message.type.startsWith("asset_media")));
  const files = client => client.next(message => message.type === "asset_media_snapshot").then(({ files }) => files.map(file => [file.asset, file.by]));
  assert.deepEqual(await files(await connect("late", scripts)), [[guid(1), "Mina"], [guid(4), "Mina"], [guid(6), undefined], [guid(3), undefined]]);
  assert.deepEqual(await files(await connect("old and late")), [[guid(6), undefined], [guid(3), undefined]]);

  // A serialized reference does not extend the lifetime of code, including generated code.
  a.send({ type: "asset_edit", requestId: "tools", asset: guid(7) + ":11400000", assetType: "Game.Tools, Assembly-CSharp",
    values: [{ path: "source", kind: "reference", value: "asset:" + guid(1) + ":11500000" },
      { path: "actions", kind: "reference", value: "asset:" + guid(4) + ":11400000" }] });
  assert.equal((await a.next(m => m.requestId === "tools")).type, "asset_edit_applied");
  for (const index of [1, 4])
    assert.equal((await a.share({ type: "asset_media", requestId: "remove-" + index, asset: guid(index), sha256: "" })).outcome, "removed");
  assert.deepEqual(await files(await connect("after", scripts)), [[guid(6), undefined], [guid(3), undefined]]);
});

test("a media-only Editor cannot withdraw or replace a stored script by omitting its code path", async t => {
  const connect = await memoryServer(t);
  const scripts = { supportsAssetScripts: true };
  const owner = await connect("author", scripts);
  const mediaOnly = await connect("media-only");
  const bytes = Buffer.from("public class Player {}\n");
  const code = media(41, bytes, { path: "Assets/Player.cs", meta: packed(metaText(41, "", "MonoImporter")) });
  const generated = media(42, bytes, { path: "Assets/Input.inputactions", meta: packed(metaText(42,
    "  script: {fileID: 11500000, guid: 8404be70184654265930450def6a9037, type: 3}\n  generateWrapperCode: 1\n  wrapperCodePath: \n", "ScriptedImporter")) });
  for (const file of [code, generated]) assert.equal((await owner.share(file, bytes)).outcome, "added");
  const picture = png(100);
  const ordinary = media(43, picture);
  assert.equal((await mediaOnly.share(ordinary, picture)).outcome, "added");
  const withdraw = (file, changes = {}) => ({ type: "asset_media", requestId: "withdraw-" + file.asset, asset: file.asset, sha256: "", ...changes });
  for (const file of [code, generated]) {
    const reply = await mediaOnly.share(withdraw(file));
    assert.equal(reply.code, "asset_scripts_not_negotiated", "pathless withdrawal must use the stored classification");
    assert.equal((await mediaOnly.share(withdraw(file, { path: "Assets/NotCode.png" }))).code, "asset_scripts_not_negotiated");
    const replacement = media(Number.parseInt(file.asset, 16), picture, { changedFrom: assetMediaHash(file) });
    assert.equal((await mediaOnly.share(replacement, picture)).code, "asset_scripts_not_negotiated", "a non-code offer is not permission to replace stored code");
  }
  const late = await connect("late", scripts);
  const { files } = await late.next(message => message.type === "asset_media_snapshot");
  assert.deepEqual(files.filter(file => file.asset !== ordinary.asset).map(file => file.asset), [code.asset, generated.asset]);
  assert.deepEqual(await late.fetch(files.find(file => file.asset === code.asset)), bytes);
  assert.equal((await mediaOnly.share(withdraw(ordinary))).outcome, "removed");
  for (const file of [code, generated]) assert.equal((await owner.share(withdraw(file))).outcome, "removed");
});

test("a Session with a script comes back whatever its sender is called", () => {
  const name = "가".repeat(64);
  const session = createSessionState();
  session.mediaStore = { has: () => true, uploadingBytes: () => 0 };
  session.members.set("a", { presence: { displayName: name } });
  const bytes = Buffer.from("class A {}");
  // As large as import settings can be. Random text does not get smaller when it is packed.
  let message;
  for (let size = 38_000; !message || validateAssetMedia(message); size -= 20)
    message = media(1, bytes, { path: "Assets/A.cs", meta: packed(metaText(1, `  text: ${randomBytes(size).toString("base64")}\n`, "MonoImporter")) });
  assert.equal(assetMediaOutcome(session, message, DEFAULTS, true), "added");
  const { mediaStore, ...stored } = session;
  const restored = restoreRealtimeCheckpoint(JSON.parse(JSON.stringify(captureRealtimeCheckpoint(stored))), DEFAULTS);
  assert.equal(restored.assetMedia.get(guid(1)).by, name);
});

test("what a file begins with has to fit its extension", () => {
  const head = (text, size = 64) => Buffer.concat([Buffer.from(text, "latin1"), Buffer.alloc(size)]);
  const tga = Buffer.alloc(64);
  tga[2] = 2;
  tga[16] = 32;
  for (const [name, start] of [["a.png", png(64)], ["a.png", head("\xff\xd8\xff")], ["a.tga", tga], ["a.psd", head("8BPS")], ["a.psb", head("8BPS\0\x02")], ["a.ase", head("1234\xe0\xa5")], ["a.hdr", head("#?RADIANCE")],
    ["a.wav", head("RIFF\0\0\0\0WAVE")], ["a.aif", head("FORM\0\0\0\0AIFC")], ["a.ogg", head("OggS")], ["a.mp3", head("ID3")], ["a.mp3", head("\0\0\xff\xfb")],
    ["a.fbx", head("Kaydara FBX Binary  ")], ["a.fbx", head("; FBX 7.4.0 project file")], ["a.obj", Buffer.from("# Blender\nv 0 0 0\n")],
    ["a.asset", head(`${"\0".repeat(48)}6000.3.21f1\0`)], ["a.asset", head(`${"\0".repeat(20)}2022.3.1f1\0`)],
    ["a.asset", head("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!156 &15600000\nTerrainData:\n")],
    ["LightingData.asset", head("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1120 &112000000\nLightingDataAsset:\n")],
    ["OcclusionCullingData.asset", head("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!363 &36300000\nOcclusionCullingData:\n")],
    ["a.asset", head("%YAML 1.1\r\n%TAG !u! tag:unity3d.com,2011:\r\n--- !u!114 &11400000\r\nMonoBehaviour:\r\n")],
    ["a.mp4", head("\0\0\0\x18ftypmp42")], ["a.mov", head("\0\0\0\x08wide")], ["a.webm", head("\x1a\x45\xdf\xa3")], ["a.avi", head("RIFF\0\0\0\0AVI ")],
    ["a.glb", head("glTF\x02\0\0\0")], ["a.mtl", Buffer.from("newmtl Stone\n")], ["a.dae", Buffer.from("<?xml version=\"1.0\"?>\n<COLLADA")], ["a.spriteatlasv2", head("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\nSpriteAtlasAsset:\n")],
    ["a.spriteatlas", head("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &4343727234628468602\nSpriteAtlas:\n")],
    ["a.ttf", head("\0\x01\0\0")], ["a.otf", head("OTTO")]])
    assert.equal(isMediaContent(name, start), true, name);
  for (const [name, start] of [["a.png", head("MZ")], ["a.wav", head("RIFF\0\0\0\0AVI ")], ["a.fbx", head("BLENDER")], ["a.obj", head("MZ")], ["a.asset", head("MZ")],
    ["a.asset", head("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!115 &11500000\nMonoScript:\n")], ["a.ttf", head("PK")], ["a.tga", head("MZ")], ["a.mp3", head("PK")],
    ["a.mp4", head("MZ\0\0\0\0\0\0")], ["a.avi", head("RIFF\0\0\0\0WAVE")], ["a.dae", head("MZ\0")],
    ["a.spriteatlasv2", head("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &1\nMonoBehaviour:\n")], ["a.spriteatlas", head("MZ")],
    ["a.psb", head("8BPS\0\x01")], ["a.glb", head("glTF\x01\0\0\0")], ["a.glb", head("{\"asset\"")], ["a.mtl", head("newmtl\0")], ["a.aseprite", head("\xe0\xa5")]])
    assert.equal(isMediaContent(name, start), false, name);
  assert.deepEqual([mediaChunkBytes(1_048_576, 1_048_576), mediaChunkBytes(131_072, 1_048_576), mediaChunkBytes(16_384, 1_048_576)], [524_288, 96_768, 0]);
});

// A Session whose store has everything, so that only the rules count.
const holding = store => Object.assign(createSessionState(), { mediaStore: store ?? { has: () => true, uploadingBytes: () => 0 } });
const commit = (session, message, limits = DEFAULTS) => assetMediaOutcome(session, message, limits, true);

test("the first version made from another stays, and a restart keeps all but the contents (#1143)", () => {
  const session = holding();
  const [one, two, three] = [png(20), png(30), png(40)];
  const from = (bytes, changes) => assetMediaHash(media(1, bytes, changes));
  assert.equal(commit(session, media(1, one, { changedFrom: guid(9) })), "added", "the Project Baseline has the one before");
  assert.equal(commit(session, media(1, one)), "kept");
  assert.equal(commit(session, media(1, two)), "asset_media_outdated");
  assert.equal(commit(session, media(1, two, { changedFrom: guid(9) })), "asset_media_outdated");
  assert.equal(commit(session, media(1, two, { changedFrom: from(one) })), "changed");
  // Import settings alone are a change too.
  const settings = { meta: packed(metaText(1).replace("2048", "512")) };
  assert.notEqual(from(two, settings), from(two));
  assert.equal(from(two, { meta: packed(metaText(1).replaceAll("\n", "\r\n")) }), from(two));
  assert.equal(commit(session, media(1, two, { ...settings, changedFrom: from(two) })), "changed");
  assert.deepEqual(session.assetMedia.get(guid(1)).replaces, [guid(9), from(one), from(two)]);
  assert.equal(commit(session, media(2, three)), "added");
  const checkpoint = JSON.parse(JSON.stringify(captureRealtimeCheckpoint(session)));
  assert.ok(!JSON.stringify(checkpoint).includes(two.toString("base64").slice(0, 20)));
  const restored = restoreRealtimeCheckpoint(checkpoint, DEFAULTS);
  assert.deepEqual([[...restored.assetMedia], restored.assetMediaStateBytes], [[...session.assetMedia], session.assetMediaStateBytes]);
  for (const changes of [{ path: "Assets/a.cs" }, { asset: guid(2) }, { meta: "" }])
    assert.throws(() => restoreRealtimeCheckpoint({ ...checkpoint, assetMedia: [{ ...checkpoint.assetMedia[0], ...changes }, checkpoint.assetMedia[1]] }, DEFAULTS), /media files/);
  const gone = { path: "", sha256: "", size: 0, meta: "" };
  assert.equal(commit(session, media(2, three, { ...gone, changedFrom: "0".repeat(32) })), "asset_media_outdated", "a teammate changed it before it was deleted");
  assert.equal(commit(session, media(1, two, { ...gone, changedFrom: from(two, settings) })), "removed");
  assert.equal(commit(session, media(1, one, { changedFrom: from(two, settings) })), "added", "a teammate still had it");
  assert.deepEqual(session.assetMedia.get(guid(1)).replaces, [guid(9), from(one), from(two), from(two, settings)]);
  assert.equal(commit(session, media(2, three, { ...gone, changedFrom: assetMediaHash(session.assetMedia.get(guid(2))) })), "removed");
  assert.equal(commit(session, media(1, one, { path: "", sha256: "", size: 0, meta: "" })), "removed");
  assert.deepEqual([session.assetMedia.size, session.assetMediaStateBytes], [0, 0]);
});

test("one file, all of a Session's files and their settings have limits", () => {
  const limits = { maxAssetMediaFileBytes: 100, maxAssetMediaSessionBytes: 250 };
  const session = holding();
  const big = png(100);
  assert.equal(commit(session, media(1, png(101)), limits), "asset_media_too_large");
  assert.equal(commit(session, media(1, big), limits), "added");
  assert.equal(commit(session, media(2, big), limits), "added", "the same contents count once");
  assert.equal(commit(session, media(3, png(100)), limits), "added");
  assert.equal(commit(session, media(4, png(100)), limits), "asset_media_limit");
  const next = png(90);
  assert.equal(commit(session, media(3, next, { changedFrom: assetMediaHash(session.assetMedia.get(guid(3))) }), limits), "changed");
  session.mediaStore = { has: () => true, uploadingBytes: () => 60 };
  assert.equal(commit(session, media(4, png(20)), limits), "asset_media_limit", "what a teammate is sending counts");
  const large = index => ({ meta: packed(metaText(index, `  extraUserProperties: ${randomBytes(16_000).toString("hex")}\n`)) });
  const many = holding();
  let count = 1;
  while (commit(many, media(count, big, large(count))) === "added") count++;
  assert.ok(count > 60 && count < 110, String(count));
  assert.deepEqual([configFromEnv({}).maxAssetMediaFileBytes, configFromEnv({ TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES: "0",
    TEAMFORGE_MAX_ASSET_MEDIA_SESSION_BYTES: "1000" }).maxAssetMediaSessionBytes], [67_108_864, 1_000]);
  const folder = path.resolve("/teamforge"), onDisk = { TEAMFORGE_DURABLE_SESSION_DB: path.join(folder, "s.sqlite"), TEAMFORGE_COMPONENT_PROJECT_ROOT: folder };
  const limitsOf = env => { const { maxAssetMediaFileBytes, maxAssetMediaSessionBytes } = configFromEnv(env); return [maxAssetMediaFileBytes, maxAssetMediaSessionBytes]; };
  assert.deepEqual(limitsOf(onDisk), [268_435_456, 4_294_967_296], "a Session on disk takes no memory for them");
  assert.deepEqual(limitsOf({ ...onDisk, TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES: "0" }), [0, 4_294_967_296]);
  assert.deepEqual(limitsOf({ ...onDisk, TEAMFORGE_MAX_ASSET_MEDIA_SESSION_BYTES: "1000" }), [268_435_456, 1_000]);
  assert.throws(() => configFromEnv({ TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES: "-1" }), /TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES/);
});

test("a file is not asked for when it would fill the Host's disk", async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-media-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const { bavail, bsize } = statfsSync(root), free = bavail * bsize;
  const store = new MediaStore(path.join(root, "not", "yet"));
  assert.equal(store.hasRoomFor("a".repeat(64), free), false, "some of it stays free");
  assert.equal(new MediaStore().hasRoomFor("a".repeat(64), free), true, "nothing of it is on the disk");
  store.begin("b".repeat(64), free, 0);
  assert.equal(store.hasRoomFor("b".repeat(64), free), true, "one that is coming goes on");
  assert.equal(store.hasRoomFor("c".repeat(64), 1), false, "what is coming counts");
  const session = { ...holding(), mediaStore: { has: () => false, uploadingBytes: () => 0, hasRoomFor: () => false } };
  assert.equal(commit(session, media(1, png(100))), "asset_media_disk_full");
});

for (const kind of ["memory", "disk"])
  test(`contents in ${kind} are complete or not there`, async t => {
    const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-media-"));
    t.after(() => rm(root, { recursive: true, force: true }));
    const directory = kind === "disk" ? path.join(root, "db.media", "s") : null;
    const store = new MediaStore(directory);
    const bytes = png(10_000);
    const add = (name, offset, part, now = 0) => store.append(name, offset, part, now, head => isMediaContent("a.png", head));
    assert.equal(store.begin(sha(bytes), bytes.length, 0), 0);
    assert.equal(await add(sha(bytes), 0, bytes.subarray(0, 6_000)), 6_000);
    assert.equal(store.has(sha(bytes), bytes.length), false);
    assert.equal(store.uploadingBytes(""), 10_000);
    assert.equal(await store.read(sha(bytes), 0, 10), null);
    // Another connection goes on where this one stopped, and hears it when it does not.
    assert.equal(store.begin(sha(bytes), bytes.length, 0), 6_000);
    const both = [add(sha(bytes), 6_000, bytes.subarray(6_000)), add(sha(bytes), 6_000, bytes.subarray(6_000))];
    assert.deepEqual(await Promise.all(both), [10_000, 10_000]);
    assert.deepEqual([store.has(sha(bytes), bytes.length), store.has(sha(bytes), 5), store.uploadingBytes("")], [true, false, 0]);
    assert.deepEqual(await store.read(sha(bytes), 9_000, 5_000), bytes.subarray(9_000));
    assert.equal(await store.read(sha(bytes), 10_000, 1), null);
    // Not what it says it is, by name, type or size.
    const other = png(50);
    for (const [name, size, part] of [[sha(png(50)), 50, other], [sha(Buffer.alloc(50)), 50, Buffer.alloc(50)], [sha(other), 40, other]]) {
      store.begin(name, size, 0);
      assert.equal(await add(name, 0, part), -1);
      assert.equal(store.has(name, size), false);
    }
    store.begin(sha(other), 50, 0);
    await add(sha(other), 0, other.subarray(0, 20), 1_000);
    store.expire(100_000);
    assert.equal(store.uploadingBytes(""), 50);
    store.expire(200_000);
    assert.equal(store.uploadingBytes(""), 0);
    for (let index = 0; index < 40; index++) store.begin(sha(Buffer.from([index])), 1, index);
    assert.equal(store.uploadingBytes(""), 32);
    // Dropped while a chunk is written, and begun again at once with what the file really is.
    const sent = png(9_000);
    store.begin(sha(sent), 9_000, 0);
    const wrong = add(sha(sent), 0, Buffer.concat([sent.subarray(0, 100), Buffer.alloc(5_000)]));
    await new Promise(setImmediate);
    store.drop(sha(sent));
    store.begin(sha(sent), 9_000, 0);
    assert.deepEqual(await Promise.all([wrong, add(sha(sent), 0, sent.subarray(0, 4_000)), add(sha(sent), 4_000, sent.subarray(4_000))]), [directory ? 0 : 5_100, 4_000, 9_000]);
    assert.deepEqual(await store.read(sha(sent), 0, 9_000), sent);
    store.begin(sha(other), 50, 0);
    const late = add(sha(other), 0, other.subarray(0, 20));
    await new Promise(setImmediate);
    store.drop(sha(other));
    assert.equal(await late, directory ? 0 : 20);
    store.keepOnly(new Set([sha(bytes)]));
    if (directory) {
      assert.deepEqual(await readdir(directory), [sha(bytes)]);
      const again = new MediaStore(directory, new Set([sha(bytes)]));
      assert.deepEqual(await again.read(sha(bytes), 0, 100), bytes.subarray(0, 100));
      await writeFile(path.join(directory, sha(other)), other);
      await writeFile(path.join(directory, `${sha(other)}.part`), other);
      await writeFile(path.join(directory, sha(bytes)), Buffer.alloc(10_000));
      const damaged = new MediaStore(directory, new Set([sha(bytes)]));
      assert.deepEqual(await readdir(directory), [sha(bytes)], "what is left over is removed");
      assert.equal(await damaged.read(sha(bytes), 0, 100), null);
      assert.equal(damaged.has(sha(bytes), 10_000), false, "it can be sent again");
      if (process.platform !== "win32") {
        await symlink(directory, path.join(root, "db.media", "link"));
        const linked = new MediaStore(path.join(root, "db.media", "link"), new Set([sha(bytes)]));
        assert.equal(linked.has(sha(bytes), 10_000), false);
        linked.begin(sha(other), 50, 0);
        await assert.rejects(linked.append(sha(other), 0, other, 0, () => true), /real directory/);
      }
    }
    store.keepOnly(new Set());
    assert.equal(store.has(sha(bytes), bytes.length), false);
    if (directory) assert.deepEqual(await readdir(directory), []);
  });

test("the contents are beside the database, but never in a Host's generation", () => {
  const generation = path.join("root", ".teamforge-coordinator", "generations", "ab".repeat(32));
  assert.equal(mediaFolderOf(path.join(generation, "durable-sessions.sqlite")), path.join("root", ".teamforge-coordinator", "media", "ab".repeat(32)));
  assert.equal(mediaFolderOf(path.join("data", "sessions.sqlite")), path.join("data", "sessions.sqlite.media"));
});

test("a Host keeps the files of its latest Session and of the one before, and no others", async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-media-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const databaseOf = name => path.join(root, "generations", name.repeat(32), "durable-sessions.sqlite");
  const media = path.join(root, "media");
  const route = (project, name) => mkdir(path.join(root, "generation-routes", project, name.repeat(32)), { recursive: true });
  removeEarlierMedia(databaseOf("dd"));
  await route("another", "ff");
  for (const [name, hoursAgo] of [["aa", 3], ["bb", 1], ["cc", 2], ["dd", 9], ["ff", 30]]) {
    const session = path.join(media, name.repeat(32), "session");
    await mkdir(session, { recursive: true });
    await writeFile(path.join(session, "file"), name);
    const at = new Date(Date.now() - hoursAgo * 3_600_000);
    for (const directory of [session, path.dirname(session)]) await utimes(directory, at, at);
  }
  await mkdir(path.join(media, "mine"));
  const outside = path.join(root, "outside");
  await mkdir(outside);
  await writeFile(path.join(outside, "file"), "kept");
  if (process.platform !== "win32") await symlink(outside, path.join(media, "ee".repeat(32)));
  removeEarlierMedia(databaseOf("dd"));
  assert.equal((await readdir(media)).length, process.platform === "win32" ? 6 : 7, "nobody said whose they are");
  for (const name of ["aa", "bb", "cc", "dd", "ee"]) await route("project", name);
  removeEarlierMedia(databaseOf("dd"));
  assert.deepEqual((await readdir(media)).filter(name => !name.startsWith("ee")).sort(), ["bb".repeat(32), "dd".repeat(32), "ff".repeat(32), "mine"], "those of another Project stay");
  assert.deepEqual(await readdir(outside), ["file"], "a link is not followed");
  // A database that is not a Host's has its files to itself.
  const other = path.join(media, "sessions.sqlite");
  removeEarlierMedia(other);
  assert.equal((await readdir(media)).includes("bb".repeat(32)), true);
});

function connector(t, url, { projectId = "p", durable = false } = {}) {
  return async (userId, hello = {}) => {
    const socket = new WebSocket(url());
    const received = [];
    const waiting = new Set();
    socket.on("message", data => {
      received.push(JSON.parse(data));
      for (const check of waiting) check();
    });
    t.after(() => socket.terminate());
    await new Promise((resolve, reject) => socket.once("open", resolve).once("error", reject));
    // Takes out the first message that matches, once it is there.
    const next = (matches, what = "a message") => new Promise((resolve, reject) => {
      const check = () => {
        const index = received.findIndex(matches);
        if (index < 0) return;
        clearTimeout(timer);
        waiting.delete(check);
        resolve(received.splice(index, 1)[0]);
      };
      const timer = setTimeout(() => { waiting.delete(check); reject(new Error(`${userId} waited for ${what}: ${JSON.stringify(received).slice(-800)}`)); }, 5_000);
      waiting.add(check);
      check();
    });
    const client = { socket, received, next, epoch: undefined };
    client.send = message => socket.send(JSON.stringify({ protocolVersion: 1, ...message, userId, ...(client.epoch && ["asset_media", "asset_moves", "asset_edit", "asset_deletes"].includes(message.type) ? { authorityEpoch: client.epoch } : {}) }));
    client.close = () => new Promise(resolve => { socket.once("close", resolve); socket.terminate(); });
    client.send({ type: "hello", requestId: "hello", userName: userId, userColor: "#12ABEF", projectId, sessionId: "s", supportsPresence: true,
      supportsAssetEdits: true, supportsAssetFiles: true, supportsAssetMedia: true,
      ...(durable ? { supportsTransformSync: true, supportsHierarchySync: true, supportsProjectTransfer: true, supportsDurableSessionRecovery: true,
        supportsAssetMoves: true } : {}), ...hello });
    client.ack = await next(message => message.type === "hello_ack", "the hello");
    client.epoch = client.ack.authorityEpoch;
    client.edits = (await next(message => message.type === "asset_edits_snapshot", "the snapshot")).assets;
    const mine = message => reply => reply.requestId === message.requestId && (reply.type.startsWith("asset_media") || reply.type === "error");
    // Sends all that is asked for, up to `stopAt`.
    client.share = async (message, bytes, { stopAt = Infinity, chunk = 100_000 } = {}) => {
      client.send(message);
      for (;;) {
        const reply = await next(mine(message), "an answer");
        if (reply.type !== "asset_media_wanted" || reply.offset >= stopAt) return reply;
        client.send({ type: "asset_media_chunk", requestId: message.requestId, sha256: message.sha256, offset: reply.offset,
          data: bytes.subarray(reply.offset, reply.offset + chunk).toString("base64") });
      }
    };
    client.fetch = async ({ sha256, size }, length = 100_000) => {
      const parts = [];
      for (let offset = 0; offset < size; offset += parts.at(-1).length) {
        const request = { type: "asset_media_get", requestId: `get-${offset}`, sha256, offset, length };
        client.send(request);
        const reply = await next(mine(request), "a chunk");
        if (reply.type === "error") return reply;
        parts.push(Buffer.from(reply.data, "base64"));
      }
      return Buffer.concat(parts);
    };
    client.heard = asset => next(message => message.type === "asset_media_applied" && message.asset === asset, "a teammate's file");
    return client;
  };
}

async function memoryServer(t, options = {}) {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} }, ...options });
  const endpoint = await server.start();
  t.after(() => server.stop());
  return connector(t, () => `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
}

test("everyone gets a new media file, also who joins later, and other edits go in between (#1143)", async t => {
  const connect = await memoryServer(t);
  const a = await connect("a");
  const b = await connect("b");
  const older = await connect("older", { supportsAssetMedia: false });
  assert.deepEqual([a.ack.assetMediaEnabled, a.ack.maxAssetMediaFileBytes, a.ack.maxAssetMediaChunkBytes], [true, 67_108_864, 524_288]);
  assert.equal(older.ack.assetMediaEnabled, undefined);
  const bytes = png(1_500_000);
  // Halfway through, an asset value still arrives at once.
  assert.equal((await a.share(media(1, bytes), bytes, { stopAt: 700_000 })).offset, 700_000);
  a.send({ type: "asset_edit", requestId: "edit", asset: `${guid(7)}:2100000`, assetType: "UnityEngine.Material, UnityEngine.CoreModule", values: [{ path: "keywords", kind: "text", value: "A" }] });
  await b.next(message => message.type === "asset_edit_applied");
  assert.ok(!b.received.some(message => message.type === "asset_media_applied"));
  assert.equal((await a.share(media(1, bytes), bytes)).outcome, "added");
  const told = await b.heard(guid(1));
  assert.deepEqual([told.path, told.sha256, told.size, told.meta, told.connectionId], ["Assets/Art/Rock 1.png", sha(bytes), bytes.length, media(1, bytes).meta, a.ack.connectionId]);
  assert.deepEqual(await b.fetch(told, 400_000), bytes);
  assert.ok(b.received.every(message => !message.type.startsWith("asset_media")));
  assert.ok(older.received.every(message => !message.type.startsWith("asset_media")));
  older.send(media(2, bytes));
  assert.equal((await older.next(message => message.type === "error")).code, "asset_media_not_negotiated");
  // The same picture under another GUID does not travel again.
  const copy = media(3, bytes);
  a.send(copy);
  assert.equal((await a.next(message => message.requestId === copy.requestId)).outcome, "added");
  await a.share(media(3, bytes, { path: "", sha256: "", size: 0, meta: "" }));
  const late = await connect("late");
  const snapshot = await late.next(message => message.type === "asset_media_snapshot");
  const { asset, path, sha256, size, meta } = media(1, bytes);
  assert.deepEqual(snapshot.files, [{ asset, path, sha256, size, meta }]);
  assert.deepEqual(await late.fetch(snapshot.files[0]), bytes);
});

test("a transfer goes on after a disconnect, and nobody gets half of it", async t => {
  const connect = await memoryServer(t);
  const b = await connect("b");
  const bytes = png(300_000);
  const a = await connect("a");
  assert.equal((await a.share(media(1, bytes), bytes, { stopAt: 200_000 })).offset, 200_000);
  b.send({ type: "asset_media_get", requestId: "early", sha256: sha(bytes), offset: 0, length: 10 });
  assert.equal((await b.next(message => message.requestId === "early")).code, "asset_media_unavailable");
  await a.close();
  const again = await connect("a");
  again.send(media(1, bytes));
  assert.equal((await again.next(message => message.type === "asset_media_wanted")).offset, 200_000);
  // Announcing it once more is harmless.
  assert.equal((await again.share(media(1, bytes), bytes)).outcome, "added");
  const told = await b.heard(guid(1));
  const half = await connect("c");
  half.send({ type: "asset_media_get", requestId: "1", sha256: told.sha256, offset: 0, length: 100_000 });
  await half.next(message => message.type === "asset_media_chunk");
  await half.close();
  assert.deepEqual(await (await connect("c")).fetch(told), bytes);
  again.send({ type: "asset_media_chunk", requestId: "r1", sha256: sha(bytes), offset: 0, data: "AAAA" });
  assert.equal((await again.next(message => message.type === "error")).code, "asset_media_not_wanted");
  // Only the chunk that was asked for is taken, however many come.
  const other = png(300_000);
  const flood = await connect("d");
  flood.send(media(4, other));
  await flood.next(message => message.type === "asset_media_wanted");
  const part = { type: "asset_media_chunk", requestId: "r4", sha256: sha(other), offset: 0, data: other.subarray(0, 100_000).toString("base64") };
  for (let count = 0; count < 5; count++) flood.send(part);
  assert.equal((await flood.next(message => message.type === "asset_media_wanted")).offset, 100_000);
  await flood.close();
  assert.equal((await again.share(media(4, other), other)).outcome, "added");
  const fake = Buffer.concat([Buffer.from("MZ"), randomBytes(200)]);
  assert.equal((await again.share(media(2, fake), fake)).code, "invalid_asset_media");
  assert.equal((await again.share(media(2, bytes, { sha256: sha(fake) }), bytes)).code, "invalid_asset_media");
});

test("of two people who change the same file, the one whose file arrives first is heard", async t => {
  const connect = await memoryServer(t, { maxAssetMediaFileBytes: 400_000, maxAssetMediaSessionBytes: 1_000_000 });
  const [a, b] = [await connect("a"), await connect("b")];
  const [slow, fast, next] = [png(300_000), png(1_000), png(2_000)];
  const mine = media(1, slow, { requestId: "slow", changedFrom: guid(9) });
  assert.equal((await a.share(mine, slow, { stopAt: 100_000 })).offset, 100_000);
  assert.equal((await b.share(media(1, fast, { changedFrom: guid(9) }), fast)).outcome, "added");
  assert.deepEqual((await a.heard(guid(1))).replaces, [guid(9)]);
  a.send({ type: "asset_media_chunk", requestId: "slow", sha256: mine.sha256, offset: 100_000, data: slow.subarray(100_000, 200_000).toString("base64") });
  assert.equal((await a.next(message => message.requestId === "slow")).code, "asset_media_outdated");
  const changed = await a.share(media(1, next, { requestId: "next", changedFrom: assetMediaHash(media(1, fast)) }), next);
  assert.deepEqual([changed.outcome, changed.replaces], ["changed", [guid(9), assetMediaHash(media(1, fast))]]);
  // Nobody can want the one before any more.
  b.send({ type: "asset_media_get", requestId: "old", sha256: sha(fast), offset: 0, length: 10 });
  assert.equal((await b.next(message => message.requestId === "old")).code, "asset_media_unavailable");
  assert.equal((await a.share(media(2, png(400_001)))).code, "asset_media_too_large");
  for (const index of [3, 4]) {
    const bytes = png(400_000);
    assert.equal((await a.share(media(index, bytes), bytes)).outcome, "added");
  }
  assert.equal((await a.share(media(5, png(400_000)))).code, "asset_media_limit");
  assert.equal((await a.share({ ...media(6, fast), path: "Assets/a.cs" })).code, "invalid_asset_media");
  const off = await (await memoryServer(t, { maxAssetMediaFileBytes: 0 }))("a");
  assert.equal(off.ack.assetMediaEnabled, undefined);
});

async function durableServer(t, assetFiles) {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-media-durable-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  const projectId = "media-project";
  const projectUuid = "11111111-1111-4111-8111-111111111111";
  const publication = await publicationFixture(root, { projectId, projectUuid, assetFiles });
  const metadataRoot = path.join(root, "managed", projectUuid, "metadata");
  const write = async (name, value) => {
    await mkdir(path.dirname(path.join(metadataRoot, name)), { recursive: true });
    await writeFile(path.join(metadataRoot, name), JSON.stringify(value));
  };
  await write("project.json", { schemaVersion: 1, productVersion: "0.5.1", projectId, projectUuid, createdAtUnixMs: Date.now() });
  const chunks = new ChunkStore(path.join(metadataRoot, "chunks"));
  for (const file of publication.manifest.files)
    for (const chunk of file.chunks) await chunks.put(await publication.store.read(chunk.hash, chunk.size), chunk.hash);
  const { manifestHash } = publication.manifest;
  const { descriptorHash, ownerKeyId } = publication.descriptor;
  await write(`manifests/${manifestHash}.json`, publication.manifest);
  await write(`descriptors/${descriptorHash}.json`, publication.descriptor);
  await write("published.json", { schemaVersion: 1, projectUuid, baselineRevision: 1, manifestHash, descriptorHash, ownerKeyId, approvedAtUnixMs: Date.now() });
  let server;
  let endpoint;
  const start = async () => {
    server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} },
      componentProjectManagedRoot: path.join(root, "managed"), durableSessionDatabasePath: path.join(root, "sessions.sqlite") });
    endpoint = await server.start();
  };
  await start();
  t.after(() => server.stop());
  const connect = connector(t, () => `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`, { projectId, durable: true });
  const a = await connect("a");
  const { descriptorSchemaVersion: _schema, projectId: _project, ...descriptor } = publication.descriptor;
  a.send({ type: "project_baseline_publish", requestId: "publish", ...descriptor });
  await a.next(message => message.type === "project_baseline_changed");
  return { root, a, connect, start, stop: () => server.stop() };
}

test("a durable Session has its media files and moved assets after a restart, and says so when one is gone", async t => {
  const { root, a, connect, start, stop } = await durableServer(t);
  const [first, second, partial] = [png(300_000), png(200_000), png(200_000)];
  assert.equal((await a.share(media(1, first), first)).outcome, "added");
  assert.equal((await a.share(media(2, first), first)).outcome, "added");
  assert.equal((await a.share(media(2, second, { changedFrom: assetMediaHash(media(2, first)) }), second)).outcome, "changed");
  assert.equal((await a.share(media(3, partial), partial, { stopAt: 100_000 })).offset, 100_000);
  a.send({ type: "asset_moves", requestId: "move", moves: [{ asset: guid(1), path: "Assets/Moved.png" }] });
  assert.equal((await a.next(message => message.requestId === "move")).outcome, "moved");
  const [folder] = await readdir(path.join(root, "sessions.sqlite.media"));
  const directory = path.join(root, "sessions.sqlite.media", folder);
  assert.deepEqual((await readdir(directory)).sort(), [sha(first), sha(second), `${sha(partial)}.part`].sort());
  await a.close();
  await stop();
  await start();
  const b = await connect("b");
  const { files } = await b.next(message => message.type === "asset_media_snapshot");
  assert.deepEqual(files.map(file => file.sha256), [sha(first), sha(second)]);
  assert.deepEqual((await b.next(message => message.type === "asset_moves_snapshot")).moves, [{ asset: guid(1), path: "Assets/Moved.png" }]);
  assert.deepEqual(await b.fetch(files[1]), second);
  assert.deepEqual((await readdir(directory)).sort(), [sha(first), sha(second)].sort());
  b.send(media(3, partial));
  assert.equal((await b.next(message => message.type === "asset_media_wanted")).offset, 0, "it starts again");
  await b.close();
  await stop();
  await rm(path.join(directory, sha(first)));
  await start();
  const c = await connect("c");
  assert.equal((await c.fetch(files[0])).code, "asset_media_unavailable");
  // Whoever still has it can give it back.
  assert.equal((await c.share(media(1, first), first)).outcome, "kept");
  assert.deepEqual(await c.fetch(files[0]), first);
});

// A 1x1 RGBA PNG.
const pixel = () => Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNwadr9HwAFEAKB5+9vJQAAAABJRU5ErkJggg==", "base64");

test("a Material keeps its assigned texture available after a local withdrawal and Coordinator restart (#1143)", async t => {
  const paint = guid(7);
  const { a, connect, start, stop } = await durableServer(t, {
    "Assets/Paint.mat": "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  m_Name: Paint\n",
    "Assets/Paint.mat.meta": `fileFormatVersion: 2\nguid: ${paint}\nNativeFormatImporter:\n  mainObjectFileID: 2100000\n`,
  });
  const peer = await connect("artist", { supportsAssetDeletes: true });
  const bytes = pixel();
  const texture = media(11, bytes);
  const reference = "asset:" + texture.asset + ":2800000";
  const assign = async (client, value) => {
    const edit = { type: "asset_edit", requestId: value ? "assign" : "clear",
      asset: paint + ":2100000", assetType: "UnityEngine.Material, UnityEngine.CoreModule",
      values: [{ path: "texture:_BaseMap", kind: "reference", value }] };
    client.send(edit);
    const reply = await client.next(m => m.requestId === edit.requestId);
    assert.equal(reply.type, "asset_edit_applied", JSON.stringify(reply));
  };
  assert.equal((await a.share(texture, bytes, { chunk: 32 })).outcome, "added");
  const imported = await peer.heard(texture.asset);
  assert.deepEqual(await peer.fetch(imported), bytes);
  await assign(a, reference);
  await peer.next(m => m.type === "asset_edit_applied");

  // Deleting a local file offers a deletion to teammates independently of withdrawing the bytes.
  peer.send({ type: "asset_deletes", requestId: "delete", deletes: [{ asset: texture.asset, path: texture.path }] });
  const deletion = await peer.next(m => m.requestId === "delete");
  assert.equal(deletion.outcome, "deleted", JSON.stringify(deletion));
  const withdrawal = { ...texture, requestId: "withdraw", path: "", sha256: "", size: 0, meta: "",
    changedFrom: assetMediaHash(imported) };
  const answer = await peer.share(withdrawal);
  const check = async client => {
    assert.equal(client.edits[0].asset, paint + ":2100000");
    assert.deepEqual(client.edits[0].values, [{ path: "texture:_BaseMap", kind: "reference", value: reference }]);
    assert.deepEqual(client.received.find(m => m.type === "asset_deletes_snapshot")?.deletes, deletion.deletes);
    const files = client.received.filter(m => m.type === "asset_media_snapshot").flatMap(m => m.files);
    // If missing, also ask by the original hash to distinguish a lost listing from lost bytes.
    const result = await client.fetch(files[0] ?? imported, 32);
    assert.deepEqual({ files: files.map(f => f.asset), transfer: result.code ?? "ok", outcome: answer.outcome },
      { files: [texture.asset], transfer: "ok", outcome: "kept" });
    assert.deepEqual(result, bytes);
    assert.equal(files[0].size, bytes.length);
    assert.equal(files[0].meta, texture.meta);
    assert.equal(files[0].sha256, sha(bytes));
    assert.equal(files[0].path, texture.path);
  };
  const late = await connect("late", { supportsAssetDeletes: true });
  await check(late);
  // A withdrawal can carry just the GUID and empty hash. A retry isn't a re-share.
  const retry = await peer.share({ type: "asset_media", requestId: "retry", asset: texture.asset, sha256: "" });
  assert.equal(retry.outcome, "kept");
  await late.close();
  await peer.close();
  await a.close();
  await stop();
  await start();
  const again = await connect("again", { supportsAssetDeletes: true });
  await check(again);
  // Only an actual re-share supersedes the deletion suggestion.
  assert.equal((await again.share(texture, bytes)).outcome, "added");
  await assign(again, "");
  assert.equal((await again.share(withdrawal)).outcome, "removed");
  const last = await connect("last", { supportsAssetDeletes: true });
  assert.ok(!last.received.some(m => m.type === "asset_deletes_snapshot"));
  assert.equal(last.edits[0].values[0].value, "");
  assert.ok(!last.received.some(m => m.type === "asset_media_snapshot"));
  assert.equal((await last.fetch(imported)).code, "asset_media_unavailable");
});

test("a Component keeps the referenced sprite source, not a copy with identical bytes named in text (#1143)", async t => {
  const connect = await memoryServer(t);
  const capabilities = { supportsTransformSync: true, supportsHierarchySync: true, supportsAnyComponent: true, supportsRectTransformLayout: true };
  const a = await connect("author", capabilities);
  const bytes = pixel();
  const spriteFile = index => media(index, bytes, { meta: packed(metaText(index, "  textureType: 8\n  spriteMode: 1\n")) });
  const image = spriteFile(1), copy = spriteFile(2);
  for (const file of [image, copy]) assert.equal((await a.share(file, bytes)).outcome, "added");
  const sceneId = guid(3), objectId = "tf:" + guid(4);
  const apply = async (message, expected = "hierarchy_applied") => {
    a.send({ type: "hierarchy_operation", sceneId, operationId: message.requestId, ...message });
    const reply = await a.next(m => m.requestId === message.requestId);
    assert.equal(reply.type, expected, JSON.stringify(reply));
    return reply.serverRevision;
  };
  const seed = await apply({ type: "hierarchy_seed", requestId: "seed", baseRevision: 0, objects: [] }, "hierarchy_seed_accepted");
  const placed = await apply({ requestId: "place", kind: "create_object", objectId, name: "Item", parentObjectId: "", siblingIndex: 0,
    baseRevision: seed, localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } });
  const sprite = "asset:" + image.asset + ":21300000";
  await apply({ requestId: "assign", kind: "set_component_edits", objectId, baseRevision: placed, hasComponentEdits: true,
    componentEdits: [{ type: "Game.Item, Assembly-CSharp", index: 0, count: 1, values: [
      { path: "icon", kind: "reference", value: sprite },
      { path: "note", kind: "text", value: "asset:" + copy.asset + ":21300000" }] }] });
  const withdraw = file => ({ ...file, path: "", sha256: "", size: 0, meta: "", changedFrom: assetMediaHash(file) });
  const earlier = media(1, bytes);
  assert.equal((await a.share(withdraw(earlier))).code, "asset_media_outdated", "a teammate changed the importer");
  assert.equal((await a.share(withdraw(copy))).outcome, "removed");
  assert.equal((await a.share(withdraw(image))).outcome, "kept");
  const late = await connect("late", capabilities);
  const row = (await late.next(m => m.type === "hierarchy_snapshot")).objects[0];
  assert.equal(row.componentEdits[0].values[0].value, sprite);
  assert.deepEqual(late.received.filter(m => m.type === "asset_media_snapshot").flatMap(m => m.files.map(f => f.asset)), [image.asset]);
  assert.deepEqual(await late.fetch(image), bytes);
});
