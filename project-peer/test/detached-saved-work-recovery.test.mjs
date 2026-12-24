import assert from "node:assert/strict";
import fs from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { execFile } from "node:child_process";
import { PassThrough } from "node:stream";
import { createInterface } from "node:readline";
import { mkdir, readFile, readdir, rename, rm, writeFile, access } from "node:fs/promises";
import path from "node:path";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { ChunkStore } from "../src/content-store.mjs";
import { sha256 } from "../src/hash.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { ManagedProjectStore } from "../src/managed-project.mjs";
import { recoverDetachedSavedWork } from "../src/detached-saved-work-recovery.mjs";
import { prepareGuestDestination } from "../src/guest-destination.mjs";
import { prepareGuestStateRoot } from "../src/guest-state.mjs";
import { writeGuestTrustPin } from "../src/guest-trust.mjs";
import { runGuestBridge } from "../src/guest-orchestrator-cli.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

import { unityText, objectText, sceneGraphText, colliderScene, pointLightScene, orthoCameraScene, withSpectatorCamera, colliderPrefab, prefabGuid, prefabSource, overrideRow, instanceScene } from "./recovery-unity-text-fixture.mjs";

const originalGraph = () => sceneGraphText([objectText("10","11","A"),objectText("20","21","B")],["11","21"]);
const newGraph = () => sceneGraphText([objectText("10","11","A"),objectText("30","31","C"),objectText("20","21","B")],["11","31","21"]);
// Guest reparents the prop while keeping world X=5 (socket X=2 + local X=3).
// Host moves the rig but leaves the prop at world X=5. Combining would put it at 25.
const socketScene = (attached = false, rigX = "0") => sceneGraphText([
  objectText("10","11","Rig",{position:rigX,children:["21"]}),
  objectText("20","21","Socket",{parent:"11",position:"2",children:attached ? ["31"] : []}),
  objectText("30","31","Prop",{parent:attached ? "21" : "0",position:attached ? "3" : "5"}),
],attached ? ["11"] : ["11","31"]);
const removedGraph = () => sceneGraphText([objectText("10","11","A")],["11"]);
const oversizedIdScene = (...args) => unityText(...args).replaceAll("9223372036854775807","9223372036854775808");
const twoAxisScene = (x="0",y="0") => unityText(x,y).replace("m_LocalPosition: {x: "+x+", y: "+y+", z: 0}",
  "m_LocalPosition: {x: "+x+", y: "+y+"}");
const rotationScene = (halfTurn, hint) => sceneGraphText([
  objectText("10","11","A").replace("  m_LocalPosition:", "  m_LocalRotation: {x: 0, y: " +
    (halfTurn ? "1, z: 0, w: 0" : "0, z: 0, w: 1") + "}\n  m_LocalPosition:") +
    "  m_LocalEulerAnglesHint: {x: 0, y: " + hint + ", z: 0}\n",
],["11"]);

const referenceScene = (changed = false, enabled = "1") => unityText("0","0","Cube",enabled).replace("  m_Name: Cube",
  ["gone","present","missingId","package","imported"].map((key,i) => {
    const values = ["{fileID: 9223372036854775807, guid: "+"1".repeat(32)+", type: 2}",
      "{fileID: 9223372036854775807, guid: "+"2".repeat(32)+", type: 2}",
      "{fileID: 99, guid: "+"2".repeat(32)+", type: 2}",
      "{fileID: 11500000, guid: "+"3".repeat(32)+", type: 3}",
      "{fileID: 100100000, guid: "+"2".repeat(32)+", type: 3}"];
    return "  "+key+": "+(changed?values[i]:"{fileID: 0}");
  }).join("\n")+"\n  m_Name: Cube");

const prefabRoom = (x="0",y="0",guid=prefabGuid) => instanceScene([
  overrideRow("11","m_LocalPosition.x",x,"{fileID: 0}",guid),
  overrideRow("11","m_LocalPosition.y",y,"{fileID: 0}",guid),
],{guid});
const ambiguousPosition = (x="0",y="0") => instanceScene([
  overrideRow("11","m_LocalPosition",""),overrideRow("11","m_LocalPosition.x",x),overrideRow("11","m_LocalPosition.y",y),
]);
const ambiguousRotation = (angle="0",x="0") => instanceScene([
  overrideRow("11","m_LocalRotation",""),overrideRow("11","m_LocalEulerAnglesHint.y",angle),overrideRow("11","m_LocalPosition.x",x),
]);
const guestSettings = [overrideRow("10","m_TagString","Player"),overrideRow("10","m_Layer","5"),
  overrideRow("10","m_StaticEditorFlags","4")];
const hostRename = overrideRow("10","m_Name","Renamed");
const tagManager = "ProjectSettings/TagManager.asset";
const wrapperRoom = name => prefabRoom("0","0","4".repeat(32))+objectText("300","301",name);
const ordinaryRoom = (label = "Cube", layer = "0", tag = "Untagged") =>
  unityText("0","0",label).replace("  m_IsActive: 1",
    "  m_IsActive: 1\n  m_Layer: "+layer+"\n  m_TagString: "+tag);
const addedRoom = (name, added = false) => sceneGraphText([
  objectText("10","11",name),
  ...(added ? [objectText("20","21","Guest prop").replace("  m_IsActive: 1",
    "  m_IsActive: 1\n  m_Layer: 8\n  m_TagString: SharedTag")] : []),
],added ? ["11","21"] : ["11"]);
const ordinaryTagManager = (name, tag) => "TagManager:\n  tags: ["+tag+"]\n  layers:\n"+
  "  - Default\n  - TransparentFX\n  - Ignore Raycast\n  -\n  - Water\n  - UI\n  -\n  -\n  - "+name+"\n";
const invalidPrefabBinding = (x="0",y="0") => prefabRoom(x,y).replace(
  "m_CorrespondingSourceObject: {fileID: 11","m_CorrespondingSourceObject: {fileID: 10");
const prefabVariant = (x="0",y="0") => {
  const text=prefabRoom(x,y);
  return text.slice(0,text.indexOf("--- !u!1660057539"));
};

const meta = guid => "fileFormatVersion: 2\nguid: " + guid.repeat(32) + "\n";
const modelPayload = (format, version) => format === "obj"
  ? `o Prop\nv 0 0 0\nv ${version} 0 0\nv 0 1 0\nf 1 2 3\n`
  : `test FBX payload ${version}`;
const modelMeta = (remapped = false) => meta("4") + [
  "ModelImporter:", "  serializedVersion: 23",
  ...(remapped ? ["  externalObjects:", "  - first:", "      type: UnityEngine:Material",
    "      assembly: UnityEngine.CoreModule", "      name: Blinn",
    "    second: {fileID: 2100000, guid: "+"1".repeat(32)+", type: 2}"] : ["  externalObjects: {}"]),
  "  materials:", "    importMaterials: 1", "",
].join("\n");
const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
const run = promisify(execFile);
const buildSettings = (enabled = false) => [
  "%YAML 1.1", "%TAG !u! tag:unity3d.com,2011:", "--- !u!1045 &1", "EditorBuildSettings:",
  "  m_ObjectHideFlags: 0", "  serializedVersion: 2",
  ...(enabled ? ["  m_Scenes:", "  - enabled: 1", "    path: Assets/Playable.unity", "    guid: "+"e".repeat(32)] : ["  m_Scenes: []"]),
  "  m_configObjects: {}", "  m_UseUCBPForAssetBundles: 0", ""
].join("\n");
const buildPath = "ProjectSettings/EditorBuildSettings.asset";
const make=(min=0,max=1,name='Panel')=>Buffer.from(`%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &101
GameObject:
  m_Component:
  - component: {fileID: 102}
  m_Name: ${name}
--- !u!224 &102
RectTransform:
  m_GameObject: {fileID: 101}
  m_Father: {fileID: 0}
  m_Children:
  - {fileID: 202}
  m_AnchorMin: {x: 0, y: 0}
  m_AnchorMax: {x: 0, y: 0}
  m_SizeDelta: {x: 100, y: 100}
--- !u!1 &201
GameObject:
  m_Component:
  - component: {fileID: 202}
  m_Name: Child
--- !u!224 &202
RectTransform:
  m_GameObject: {fileID: 201}
  m_Father: {fileID: 102}
  m_Children: []
  m_AnchorMin: {x: ${min}, y: 0}
  m_AnchorMax: {x: ${max}, y: 1}
  m_SizeDelta: {x: 0, y: 0}
`);
  const span=b=>{const s=b.toString().split('--- !u!224 &202')[1]; return 100*(Number(s.match(/m_AnchorMax: \{x: ([^,]+)/)[1])-Number(s.match(/m_AnchorMin: \{x: ([^,]+)/)[1]));};

async function fixture(t, extra = false, guidCases = false, semantic = false, editorDonors = null) {
  const remapFormat = ["obj-remap","obj-importer-replaced"].includes(semantic) ? "obj" : "fbx";
  const remapCase = remapFormat === "obj" || semantic === "model-remap";
  const modelFormat = semantic === "obj-model-sources" ? "obj" : "fbx";
  const modelCase = semantic === "obj-model-sources" || semantic === "fbx-model-sources";
  const annotated = semantic === "annotated-variant";
  const wrapAfterFileId = semantic === "wrapped-variant-fileid";
  const wrapAfterGuid = semantic === "wrapped-variant-guid";
  if (annotated || wrapAfterFileId || wrapAfterGuid) semantic = "prefab-transitive";
  const variantBytes = text => annotated ? text.replace(/^(  m_SourcePrefab: .+)$/mu, "$1  # source verified") :
    wrapAfterFileId ? text.replace(/^(  m_SourcePrefab: \{fileID: 100100000), /mu, "$1,\n    ") :
    wrapAfterGuid ? text.replace(/^(  m_SourcePrefab: [^\r\n]+), type: 3\}/mu, "$1,\n    type: 3}").replaceAll("\n","\r\n") : text;
  const sourceSettings=typeof semantic==="string" && semantic.startsWith("source-settings-");
  const newScene = typeof semantic === "string" && semantic.startsWith("new-scene-");
  const movedCase = typeof semantic === "string" && semantic.startsWith("moved-inspector-");
  const donorCase = typeof semantic === "string" && semantic.startsWith("prefab-donor-");
  const inspectorCase = typeof semantic === "string" && semantic.startsWith("prefab-inspector-");
  const addedInspector = typeof semantic === "string" && semantic.startsWith("ordinary-insert-");
  const ordinaryInspector = typeof semantic === "string" && semantic.startsWith("ordinary-inspector-");
  const panelCase = semantic === "opposing-panel";
  if (panelCase) semantic = "prefab-file-conflicts";
  const root = await temporaryRoot("teamforge-detached-recovery-");
  t.after(() => cleanup(root));
  const source = path.join(root, "Host");
  const managedRoot = path.join(root, "Managed");
  const outputParent = path.join(root, "Recovery");
  const stateRoot = path.join(root, "LauncherState");
  await mkdir(outputParent);
  await prepareGuestDestination({ destinationRoot: managedRoot });
  const state = await prepareGuestStateRoot({ stateRoot, destinationRoot: managedRoot });
  await createUnityProject(source, {
    assetFiles: {
      "Assets/Local.mat": "old material",
      "Assets/Local.mat.meta": meta("a"),
      "Assets/Conflict.prefab": "old prefab",
      "Assets/Conflict.prefab.meta": meta("b"),
      "Assets/Removed.txt": "remove this",
      "Assets/Equal.txt": "old",
      "Assets/Host.txt": "old host",
      ...(semantic === "capture-storage" ? {
        "Assets/LargeA.bin":Buffer.concat([Buffer.alloc(1024*1024,81),Buffer.alloc(1024*1024,82)]),
        "Assets/LargeB.bin":Buffer.concat([Buffer.alloc(1024*1024,81),Buffer.alloc(1024*1024,82)]),
      } : semantic === "prefab-file-conflicts" ? {
        ...(panelCase ? { "Assets/Panel.unity": make().toString(), "Assets/Panel.unity.meta": "fileFormatVersion: 2\nguid: 34aca9b18c3de321334b308ea31b9542\n" } : {}),
        "Assets/Models.meta":meta("1")+"folderAsset: yes\n",
        "Assets/Models/Source.prefab":prefabSource(), "Assets/Models/Source.prefab.meta":meta("8"),
        "Assets/Variant.prefab":prefabVariant(), "Assets/Variant.prefab.meta":meta("4"),
        "Assets/Dependent.unity":prefabRoom("0","0","4".repeat(32)), "Assets/Dependent.unity.meta":meta("6"),
        "Assets/Independent.unity":unityText(), "Assets/Independent.unity.meta":meta("3"),
        "Assets/Free.prefab":prefabSource(), "Assets/Free.prefab.meta":meta("9"),
        "Assets/FreeScene.unity":prefabRoom("0","0","9".repeat(32)), "Assets/FreeScene.unity.meta":meta("5"),
        "Assets/DuplicateSource.prefab":prefabSource(), "Assets/DuplicateSource.prefab.meta":meta("7"),
        "Assets/DuplicateDependent.unity":prefabRoom("0","0","7".repeat(32)), "Assets/DuplicateDependent.unity.meta":meta("f"),
      } : semantic === "prefab-transitive" ? {
        "Assets/HostRoot.prefab":prefabSource(), "Assets/HostRoot.prefab.meta":meta("8"),
        "Assets/GuestRoot.prefab":prefabSource(), "Assets/GuestRoot.prefab.meta":meta("9"),
        "Assets/HostVariant.prefab":variantBytes(prefabRoom()), "Assets/HostVariant.prefab.meta":meta("4"),
        "Assets/GuestVariant.prefab":prefabRoom("0","0","9".repeat(32)), "Assets/GuestVariant.prefab.meta":meta("5"),
        "Assets/GuestScene.unity":prefabRoom("0","0","4".repeat(32)), "Assets/GuestScene.unity.meta":meta("6"),
        "Assets/HostScene.unity":prefabRoom("0","0","5".repeat(32)), "Assets/HostScene.unity.meta":meta("7"),
        "Assets/GuestSecondScene.unity":prefabRoom("0","0","5".repeat(32)), "Assets/GuestSecondScene.unity.meta":meta("2"),
        "Assets/Independent.unity":unityText(), "Assets/Independent.unity.meta":meta("3"),
      } : modelCase ? {
        [`Assets/Vehicle.${modelFormat}`]:modelPayload(modelFormat,1), [`Assets/Vehicle.${modelFormat}.meta`]:modelMeta(),
        "Assets/VehicleVariant.prefab":prefabRoom("0","0","4".repeat(32)), "Assets/VehicleVariant.prefab.meta":meta("6"),
        "Assets/Track.unity":prefabRoom("0","0","6".repeat(32)), "Assets/Track.unity.meta":meta("7"),
        [`Assets/Car.${modelFormat}`]:modelPayload(modelFormat,2), [`Assets/Car.${modelFormat}.meta`]:modelMeta().replace("4".repeat(32),"5".repeat(32)),
        "Assets/Garage.unity":prefabRoom("0","0","5".repeat(32)), "Assets/Garage.unity.meta":meta("8"),
        "Assets/Practice.unity":unityText(), "Assets/Practice.unity.meta":meta("9"),
      } : semantic === "prefab-dependencies" ? {
        "Assets/HostSource.prefab":prefabSource(), "Assets/HostSource.prefab.meta":meta("8"),
        "Assets/GuestSource.prefab":prefabSource(), "Assets/GuestSource.prefab.meta":meta("9"),
        "Assets/GuestInstance.unity":prefabRoom(), "Assets/GuestInstance.unity.meta":meta("4"),
        "Assets/HostInstance.unity":prefabRoom("0","0","9".repeat(32)), "Assets/HostInstance.unity.meta":meta("5"),
        "Assets/GuestVariant.prefab":prefabRoom("0","0","9".repeat(32)), "Assets/GuestVariant.prefab.meta":meta("7"),
        "Assets/VariantInstance.unity":prefabRoom("0","0","7".repeat(32)), "Assets/VariantInstance.unity.meta":meta("6"),
        "Assets/Stable.prefab":prefabSource(), "Assets/Stable.prefab.meta":meta("2"),
        "Assets/Independent.unity":prefabRoom("0","0","2".repeat(32)), "Assets/Independent.unity.meta":meta("3"),
      } : sourceSettings ? {
        "Assets/Root.prefab":ordinaryRoom(), "Assets/Root.prefab.meta":meta("8"),
        "Assets/Wrapper.prefab":prefabVariant(), "Assets/Wrapper.prefab.meta":meta("4"),
        "Assets/Room.unity":wrapperRoom("Base"), "Assets/Room.unity.meta":meta("6"),
        "Assets/Solo.prefab":ordinaryRoom(), "Assets/Solo.prefab.meta":meta("9"),
        [tagManager]:ordinaryTagManager("Guest Team","SharedTag"),
      } : ordinaryInspector || addedInspector || movedCase || newScene ? {
        "Assets/Ordinary.unity":addedInspector ? addedRoom("Cube") : ordinaryRoom(), "Assets/Ordinary.unity.meta":meta("4"),
        [tagManager]:ordinaryTagManager("Guest Team","SharedTag"),
      } : donorCase ? {
        "Assets/Source.prefab":prefabSource(), "Assets/Source.prefab.meta":meta("8"),
        "Assets/Instance.unity":instanceScene([overrideRow("10","m_Layer","0")]), "Assets/Instance.unity.meta":meta("4"),
        [tagManager]:ordinaryTagManager("Guest Team","GuestTag"),
      } : inspectorCase ? {
        "Assets/Source.prefab":prefabSource(), "Assets/Source.prefab.meta":meta("8"),
        "Assets/Instance.unity":instanceScene([]), "Assets/Instance.unity.meta":meta("4"),
        ...(semantic === "prefab-inspector-missing" ? {} : {
          [tagManager]:"TagManager:\n  tags: []\n  layers:\n  - Default\n  - TransparentFX\n  - Ignore Raycast\n  -\n  - Water\n  - UI\n",
        }),
      } : semantic === "prefab-overrides" ? {
        "Assets/Source.prefab":prefabSource(), "Assets/Source.prefab.meta":meta("8"),
        "Assets/Changing.prefab":prefabSource(), "Assets/Changing.prefab.meta":meta("9"),
        "Assets/Instance.unity":prefabRoom(), "Assets/Instance.unity.meta":meta("4"),
        "Assets/AmbiguousPosition.unity":ambiguousPosition(), "Assets/AmbiguousPosition.unity.meta":meta("1"),
        "Assets/AmbiguousRotation.unity":ambiguousRotation(), "Assets/AmbiguousRotation.unity.meta":meta("2"),
        "Assets/InvalidBinding.unity":invalidPrefabBinding(), "Assets/InvalidBinding.unity.meta":meta("7"),
        "Assets/Variant.prefab":prefabVariant(), "Assets/Variant.prefab.meta":meta("5"),
        "Assets/ChangedSource.unity":prefabRoom("0","0","9".repeat(32)), "Assets/ChangedSource.unity.meta":meta("6"),
      } : remapCase ? {
        [`Assets/Model.${remapFormat}`]: modelPayload(remapFormat,1),
        [`Assets/Model.${remapFormat}.meta`]: modelMeta(),
        "Assets/Painted.mat": "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  m_Name: Paint\n",
        "Assets/Painted.mat.meta": meta("1"),
      } : semantic === "references" ? {
        "Assets/Review.unity": referenceScene(), "Assets/Review.unity.meta": meta("4"),
        "Assets/Gone.asset": unityText(), "Assets/Gone.asset.meta": meta("1"),
        "Assets/Target.asset": unityText(), "Assets/Target.asset.meta": meta("2"),
      } : semantic === "oversized-id" ? {
        "Assets/Rig.unity": oversizedIdScene(), "Assets/Rig.unity.meta": meta("7"),
      } : editorDonors ? {
        "Assets/Source.prefab":editorDonors.prefab, "Assets/Source.prefab.meta":editorDonors.prefabMeta,
        "Assets/Instance.unity":editorDonors.base, "Assets/Instance.unity.meta":editorDonors.sceneMeta,
      } : semantic === "placed-collider" ? {
        "Assets/Reverted.unity":instanceScene([overrideRow("12","m_Enabled","0")]), "Assets/Reverted.unity.meta":meta("3"),
        "Assets/Source.prefab":colliderPrefab("Box"), "Assets/Source.prefab.meta":meta("8"),
        "Assets/Competing.unity":instanceScene([]), "Assets/Competing.unity.meta":meta("6"),
        "Assets/Instance.unity":instanceScene([]), "Assets/Instance.unity.meta":meta("4"),
      } : semantic === "collider-inspector" ? {
        "Assets/Enabled.unity": colliderScene("Sphere"), "Assets/Enabled.unity.meta":meta("3"),
        "Assets/Shape.unity": colliderScene(), "Assets/Shape.unity.meta": meta("7"),
        "Assets/Overlap.unity": colliderScene("Sphere"), "Assets/Overlap.unity.meta": meta("8"),
      } : semantic === "two-axis" ? {
        "Assets/Rig.unity": twoAxisScene(), "Assets/Rig.unity.meta": meta("7"),
      } : semantic === "rotation" ? {
        "Assets/Rig.unity": rotationScene(false,0), "Assets/Rig.unity.meta": meta("7"),
      } : semantic === "hierarchy" ? {
        "Assets/Rig.unity": socketScene(), "Assets/Rig.unity.meta": meta("7"),
        "Assets/Reparent.unity": originalGraph(), "Assets/Reparent.unity.meta": meta("4"),
        "Assets/Reorder.unity": originalGraph(), "Assets/Reorder.unity.meta": meta("5"),
        "Assets/ParentConflict.unity": originalGraph(), "Assets/ParentConflict.unity.meta": meta("6"),
      } : semantic === "both-structural" ? {
        "Assets/BothAdded.unity": originalGraph(), "Assets/BothAdded.unity.meta": meta("4"),
        "Assets/BothDeleted.unity": sceneGraphText([objectText("10","11","A"),objectText("20","21","B"),objectText("30","31","C")],["11","21","31"]), "Assets/BothDeleted.unity.meta": meta("5"),
        "Assets/Collision.unity": originalGraph(), "Assets/Collision.unity.meta": meta("6"),
      } : semantic === "structural" ? {
        "Assets/AddedObject.unity": originalGraph(), "Assets/AddedObject.unity.meta": meta("4"),
        "Assets/DeletedObject.unity": originalGraph(), "Assets/DeletedObject.unity.meta": meta("5"),
        "Assets/DeletedEdited.unity": originalGraph(), "Assets/DeletedEdited.unity.meta": meta("6"),
      } : semantic ? {
        "Assets/Room.unity": unityText(), "Assets/Room.unity.meta": meta("4"),
        "Assets/Prop.prefab": unityText(), "Assets/Prop.prefab.meta": meta("5"),
        "Assets/Clash.unity": unityText(), "Assets/Clash.unity.meta": meta("6"),
        "Assets/MetaChanged.prefab": unityText(), "Assets/MetaChanged.prefab.meta": meta("7"),
      } : {}),
      ...(semantic==="assembly-cycle" ? Object.fromEntries(["Alpha","Bravo","Charlie"].flatMap((name,i)=>[
        ["Assets/"+name+"/"+name+".asmdef",JSON.stringify({name,references:i===1?["GUID:"+"3".repeat(32)]:[]})],
        ["Assets/"+name+"/"+name+".asmdef.meta",meta(String(i+1))]
      ])):{}),
      ...(["assembly-ref","assembly-def"].includes(semantic) ? {
        ...(semantic === "assembly-def" ? {"Assets/Feature/Feature.asmdef":JSON.stringify({name:"Feature",references:[]})} : {}),
        "Assets/Code/Old.asmdef": '{"name":"Old"}', "Assets/Code/Old.asmdef.meta":"fileFormatVersion: 2\nguid: "+"dc".repeat(16)+"\n",
        "Assets/Safe/Keep.asmdef": '{"name":"Keep"}', "Assets/Safe/Keep.asmdef.meta":meta("e"),
        "Assets/Link/Runtime.asmref": JSON.stringify({reference:"GUID:"+"e".repeat(32)}),
        "Assets/Retained/Keep.asmref": JSON.stringify({reference:"GUID:"+"e".repeat(32)}),
        "Assets/Named/Named.asmref": '{"reference":"Keep"}',
        "Assets/Ambiguous/Broken.asmref": '{"reference":"GUID:'+"d".repeat(32)+'","reference":"GUID:'+"e".repeat(32)+'"}',
        "Assets/Wrong/Wrong.asmref": JSON.stringify({reference:"GUID:"+"a".repeat(32)}),
      } : {}),
      ...(extra ? {
        "Assets/Moved.mat": "original moved",
        "Assets/Moved.mat.meta": meta("e"),
        "Assets/Folder.meta": "fileFormatVersion: 2\nguid: " + "f".repeat(32) + "\nfolderAsset: yes\n",
        "Assets/Folder/Child.txt": "old child",
      } : {}),
      ...(guidCases ? {
        "Assets/Solo.mat": "solo",
        "Assets/Solo.mat.meta": meta("8"),
        "Assets/SharedFolder.meta": "fileFormatVersion: 2\nguid: " + "7".repeat(32) + "\nfolderAsset: yes\n",
        "Assets/SharedFolder/A.txt": "old A",
        "Assets/SharedFolder/B.txt": "old B",
      } : {}),
    },
    dependencies: { "com.eunsung.teamforge": "file:com.eunsung.teamforge" },
  });
  await mkdir(path.join(source, "Packages/com.eunsung.teamforge"));
  await writeFile(path.join(source, "Packages/com.eunsung.teamforge/package.json"),
    JSON.stringify({ name: "com.eunsung.teamforge", version: "0.5.1" }));
  const engine = new ProjectPeerEngine({ managedRoot });
  if (typeof semantic === "string" && semantic.startsWith("build-scene")) {
    await writeFile(path.join(source,buildPath),buildSettings());
    await writeFile(path.join(source,"Assets/Playable.unity"),originalGraph());
    await writeFile(path.join(source,"Assets/Playable.unity.meta"),meta("e"));
  }
  if (semantic === "build-config") {
    await writeFile(path.join(source,buildPath),buildSettings());
    await writeFile(path.join(source,inputPath),'{"name":"Controls","maps":[]}');
    await writeFile(path.join(source,inputPath+".meta"),"fileFormatVersion: 2\nguid: "+inputGuid+"\n");
  }
  const first = await engine.preparePublication({ projectRoot: source, projectId: "recovery-fixture", baselineRevision: 1 });
  const projectUuid = first.descriptor.projectUuid;
  const managed = new ManagedProjectStore({ managedRoot, projectUuid, chunkStore: first.store });
  const old = await managed.activate({ ...first, trustApproval: async () => true, requireLaunchableProject: true });
  const edit = (root, name, text) => writeFile(path.join(root, "Assets", name), text);
  await edit(old.activePath, "Local.mat", "local material");
  await edit(old.activePath, "Conflict.prefab", "local prefab");
  await edit(old.activePath, "Conflict.prefab.meta", meta("c"));
  await rm(path.join(old.activePath, "Assets/Removed.txt"));
  await edit(old.activePath, "Equal.txt", "equal");
  await edit(old.activePath, "Added.txt", "local new asset");
  await edit(old.activePath, "Added.txt.meta", meta("d"));
  await edit(source, "Conflict.prefab", "host prefab");
  await edit(source, "Equal.txt", "equal");
  await edit(source, "Host.txt", "host update");
  if (extra) {
    // Guest and Host rename the same asset to different paths.
    for (const suffix of ["", ".meta"]) {
      await rename(path.join(old.activePath, "Assets", "Moved.mat" + suffix),
        path.join(old.activePath, "Assets", "GuestMove.mat" + suffix));
      await rename(path.join(source, "Assets", "Moved.mat" + suffix),
        path.join(source, "Assets", "HostMove.mat" + suffix));
    }
    // Host edits a descendant, Guest changes the folder metadata.
    await edit(source, "Folder/Child.txt", "host child");
    await edit(old.activePath, "Folder.meta", "fileFormatVersion: 2\nguid: " + "1".repeat(32) + "\nfolderAsset: yes\n");
  }
  if (guidCases) {
    // Same GUID, different importer bytes: exact metadata hashes cannot
    // recognize this competing rename.
    await edit(old.activePath, "GuestMove.mat.meta", meta("e") + "NativeFormatImporter:\n  userData: local\n");
    await edit(source, "HostMove.mat.meta", meta("e") + "NativeFormatImporter:\n  userData: host\n");
    // Local copied an existing metadata GUID under an unrelated path.
    await edit(old.activePath, "Duplicate.mat", "duplicate");
    await edit(old.activePath, "Duplicate.mat.meta", meta("a") + "NativeFormatImporter:\n  userData: copied\n");
    // Both sides create different files with the same GUID.
    await edit(old.activePath, "GuestNew.mat", "new local");
    await edit(old.activePath, "GuestNew.mat.meta", meta("9") + "NativeFormatImporter:\n  userData: local\n");
    await edit(source, "HostNew.mat", "new host");
    await edit(source, "HostNew.mat.meta", meta("9") + "NativeFormatImporter:\n  userData: host\n");
    // A genuine local-only rename should still work.
    for (const suffix of ["", ".meta"])
      await rename(path.join(old.activePath, "Assets", "Solo.mat" + suffix),
        path.join(old.activePath, "Assets", "SoloRenamed.mat" + suffix));
    // Different children of an ordinary shared folder are independent.
    await edit(old.activePath, "SharedFolder/A.txt", "local A");
    await edit(source, "SharedFolder/B.txt", "host B");
    // Malformed metadata is not a verified identity.
    await edit(old.activePath, "Unknown.mat", "unknown local");
    await edit(old.activePath, "Unknown.mat.meta", meta("2") + "guid: " + "3".repeat(32) + "\n");
    if (guidCases === "host-duplicates") {
      await edit(source, "HostDuplicate.mat", "host duplicate");
      await edit(source, "HostDuplicate.mat.meta", meta("b") + "NativeFormatImporter:\n  userData: duplicate\n");
    }
  }
  if (semantic === "capture-storage") {
    await edit(old.activePath,"LocalLarge.bin",Buffer.concat([Buffer.alloc(1024*1024,83),Buffer.alloc(1024*1024,83)]));
  } else if (semantic === "prefab-file-conflicts") {
    if (panelCase) { await edit(old.activePath,"Panel.unity",make(.75,1)); await edit(source,"Panel.unity",make(0,.25)); }
    await edit(source,"Models.meta",meta("2")+"folderAsset: yes\n");
    await edit(old.activePath,"Models/Source.prefab",prefabSource().replace("m_Name: Child","m_Name: Guest Child"));
    await edit(old.activePath,"Dependent.unity",prefabRoom("3","0","4".repeat(32)));
    await edit(old.activePath,"Independent.unity",unityText("7"));
    await edit(old.activePath,"Free.prefab",prefabSource().replace("m_Name: Child","m_Name: Free Child"));
    await edit(old.activePath,"FreeScene.unity",prefabRoom("5","0","9".repeat(32)));
    await edit(old.activePath,"DuplicateCopy.prefab",prefabSource().replace("m_Name: Child","m_Name: Duplicate"));
    await edit(old.activePath,"DuplicateCopy.prefab.meta",meta("7"));
    await edit(old.activePath,"DuplicateDependent.unity",prefabRoom("6","0","7".repeat(32)));
  } else if (semantic === "prefab-transitive") {
    await edit(source,"HostRoot.prefab",prefabSource().replace("m_Name: Child","m_Name: Host Child"));
    await edit(old.activePath,"GuestScene.unity",prefabRoom("3","0","4".repeat(32)));
    await edit(old.activePath,"GuestRoot.prefab",prefabSource().replace("m_Name: Child","m_Name: Guest Child"));
    await edit(source,"HostScene.unity",prefabRoom("0","4","5".repeat(32)));
    await edit(old.activePath,"GuestSecondScene.unity",prefabRoom("5","0","5".repeat(32)));
    await edit(old.activePath,"Independent.unity",unityText("7"));
  } else if (modelCase) {
    await edit(source,`Vehicle.${modelFormat}.meta`,modelMeta(true));
    await edit(old.activePath,"Track.unity",prefabRoom("7","0","6".repeat(32)));
    await edit(old.activePath,`Car.${modelFormat}`,modelPayload(modelFormat,3));
    await edit(source,"Garage.unity",prefabRoom("0","3","5".repeat(32)));
    await edit(old.activePath,"Practice.unity",unityText("7"));
  } else if (semantic === "prefab-dependencies") {
    await edit(source,"HostSource.prefab",prefabSource().replace("m_Name: Child","m_Name: Host Child"));
    await edit(old.activePath,"GuestInstance.unity",prefabRoom("3","0"));
    await edit(old.activePath,"GuestSource.prefab",prefabSource().replace("m_Name: Child","m_Name: Guest Child"));
    await edit(source,"HostInstance.unity",prefabRoom("0","4","9".repeat(32)));
    await edit(old.activePath,"GuestVariant.prefab",prefabRoom("5","0","9".repeat(32)));
    await edit(old.activePath,"VariantInstance.unity",prefabRoom("6","0","7".repeat(32)));
    await edit(old.activePath,"Independent.unity",prefabRoom("7","0","2".repeat(32)));
  } else if (addedInspector) {
    await edit(old.activePath,"Ordinary.unity",addedRoom("Cube",true));
    await edit(source,"Ordinary.unity",addedRoom("Host renamed"));
    if (semantic === "ordinary-insert-changed")
      await writeFile(path.join(source,tagManager),ordinaryTagManager("Host Team","DifferentTag"));
  } else if (sourceSettings) {
    const mode=semantic.slice("source-settings-".length);
    await edit(old.activePath,"Root.prefab",ordinaryRoom(mode==="name"?"Renamed":"Cube",
      mode==="name"||mode==="tag"?"0":"8",mode==="tag"?"SharedTag":"Untagged"));
    await edit(old.activePath,"Room.unity",wrapperRoom("Guest rename"));
    await edit(old.activePath,"Solo.prefab",ordinaryRoom("Independent"));
    if(mode!=="stable") await writeFile(path.join(source,tagManager),ordinaryTagManager("Host Team","OtherTag"));
  } else if (newScene) {
    const scene=semantic.endsWith("-opaque") ? instanceScene([overrideRow("10","m_Layer","8")]) :
      sceneGraphText([objectText("10","11","신규").replace("  m_IsActive: 1","  m_IsActive: 1\n  m_Layer: "+
        (semantic.endsWith("-layer")||semantic.endsWith("-stable")?"8":"0")+"\n  m_TagString: "+
        (semantic.endsWith("-tag")||semantic.endsWith("-stable")?"SharedTag":"Untagged"))],["11"]);
    await edit(old.activePath,"New.unity",scene);
    await edit(old.activePath,"New.unity.meta",meta("7"));
    if (!semantic.endsWith("-stable"))
      await writeFile(path.join(source,tagManager),ordinaryTagManager("Host Team","DifferentTag"));
  } else if (movedCase) {
    for (const suffix of ["",".meta"])
      await rename(path.join(old.activePath,"Assets/Ordinary.unity"+suffix),path.join(old.activePath,"Assets/Renamed.unity"+suffix));
    if (semantic!=="moved-inspector-pure")
      await edit(old.activePath,"Renamed.unity",semantic==="moved-inspector-safe"?ordinaryRoom("Guest rename"):ordinaryRoom("Cube","8"));
    await writeFile(path.join(source,tagManager),ordinaryTagManager("Host Team","DifferentTag"));
  } else if (ordinaryInspector) {
    const hostDonor=semantic === "ordinary-inspector-host-donor";
    await edit(old.activePath,"Ordinary.unity",hostDonor ? ordinaryRoom("Guest renamed") :
      ordinaryRoom("Cube","8","SharedTag"));
    await edit(source,"Ordinary.unity",hostDonor ? ordinaryRoom("Cube","8","DifferentTag") :
      ordinaryRoom("Host renamed"));
    if (semantic !== "ordinary-inspector-stable")
      await writeFile(path.join(source,tagManager),ordinaryTagManager("Host Team","DifferentTag"));
  } else if (donorCase) {
    const hostDonor=semantic==="prefab-donor-host";
    const layer=n=>overrideRow("10","m_Layer",n), other=overrideRow("20","m_Name","Renamed child");
    await edit(old.activePath,"Instance.unity",instanceScene(hostDonor?[layer("0"),other]:[layer("8")]));
    if (!semantic.startsWith("prefab-donor-whole-"))
      await edit(source,"Instance.unity",instanceScene(hostDonor?[layer("8")]:[layer("0"),other]));
    else if (semantic.endsWith("-safe"))
      await edit(old.activePath,"Instance.unity",instanceScene([layer("0"),other]));

    await writeFile(path.join(source,tagManager),ordinaryTagManager("Host Team","HostTag"));
  } else if (inspectorCase) {
    await edit(old.activePath,"Instance.unity",instanceScene(guestSettings));
    await edit(source,"Instance.unity",instanceScene([hostRename]));
    if (semantic === "prefab-inspector-host" || semantic === "prefab-inspector-guest")
      await writeFile(path.join(semantic.endsWith("-host") ? source : old.activePath,tagManager),"TagManager:\n  tags: [Other]\n");
  } else if (semantic === "prefab-overrides") {
    await edit(old.activePath,"Instance.unity",prefabRoom("3","0"));
    await edit(source,"Instance.unity",prefabRoom("0","4"));
    await edit(old.activePath,"AmbiguousPosition.unity",ambiguousPosition("3","0"));
    await edit(source,"AmbiguousPosition.unity",ambiguousPosition("0","4"));
    await edit(old.activePath,"AmbiguousRotation.unity",ambiguousRotation("180","0"));
    await edit(source,"AmbiguousRotation.unity",ambiguousRotation("0","3"));
    await edit(old.activePath,"InvalidBinding.unity",invalidPrefabBinding("3","0"));
    await edit(source,"InvalidBinding.unity",invalidPrefabBinding("0","4"));
    await edit(old.activePath,"Variant.prefab",prefabVariant("5","0"));
    await edit(source,"Variant.prefab",prefabVariant("0","6"));
    await edit(old.activePath,"ChangedSource.unity",prefabRoom("3","0","9".repeat(32)));
    await edit(source,"ChangedSource.unity",prefabRoom("0","4","9".repeat(32)));
    await edit(source,"Changing.prefab",prefabSource().replace("m_Name: Child","m_Name: Renamed"));
  } else if (["build-scene-moved","build-scene-reoccupied","build-scene-same","build-scene-disabled","build-scene-quoted"].includes(semantic)) {
    const list=semantic==="build-scene-disabled" ? buildSettings(true).replace("enabled: 1","enabled: 0") :
      semantic==="build-scene-quoted" ? buildSettings(true).replace("path: Assets/Playable.unity",'path: "Assets/Playable.unity"') : buildSettings(true);
    await writeFile(path.join(old.activePath,buildPath),list);
    if(semantic!=="build-scene-same") for (const suffix of ["",".meta"])
      await rename(path.join(source,"Assets/Playable.unity"+suffix),path.join(source,"Assets/Renamed.unity"+suffix));
    if(semantic==="build-scene-reoccupied"){
      await writeFile(path.join(source,"Assets/Playable.unity"),newGraph());
      await writeFile(path.join(source,"Assets/Playable.unity.meta"),meta("d"));
    }
  } else if (semantic === "build-scene") {
    await writeFile(path.join(old.activePath,buildPath),buildSettings(true));
    await rm(path.join(source,"Assets/Playable.unity"));
    await rm(path.join(source,"Assets/Playable.unity.meta"));
  } else if (semantic === "build-config") {
    await writeFile(path.join(old.activePath,buildPath),configSettings());
    for(const suffix of ["",".meta"]) await rm(path.join(source,inputPath+suffix));
  } else if (semantic === "assembly-cycle") {
    await writeFile(path.join(source,"Assets/Alpha/Alpha.asmdef"),JSON.stringify({name:"Alpha",references:["GUID:"+"2".repeat(32)]}));
    await writeFile(path.join(old.activePath,"Assets/Charlie/Charlie.asmdef"),JSON.stringify({name:"Charlie",references:["GUID:"+"1".repeat(32)]}));
  } else if (semantic === "assembly-name-collision") {
    for (const [root,side,g] of [[source,"Host","1"],[old.activePath,"Guest","2"]]) {
      const dir=path.join(root,"Assets",side);
      await mkdir(dir,{recursive:true});
      await writeFile(path.join(dir,side+".asmdef"),JSON.stringify({name:"World.Runtime",rootNamespace:side}));
      await writeFile(path.join(dir,side+".asmdef.meta"),meta(g));
    }
  } else if (semantic === "assembly-def") {
    await writeFile(path.join(old.activePath,asmPath), JSON.stringify({name:"Feature",references:["GUID:"+"DC".repeat(16),"GUID:"+"e".repeat(32)],versionDefines:[{name:"GUID:"+"a".repeat(32)}]},null,2));
    for (const suffix of ["",".meta"]) await rm(path.join(source,"Assets/Code/Old.asmdef"+suffix));
  } else if (semantic === "assembly-ref") {
    await writeFile(path.join(old.activePath,refPath),'{\r\n  "reference": "GUID:'+"DC".repeat(16)+'"\r\n}\r\n');
    for (const suffix of ["",".meta"]) await rm(path.join(source,"Assets/Code/Old.asmdef"+suffix));
  } else if (remapCase) {
    await edit(old.activePath,`Model.${remapFormat}.meta`,semantic === "obj-importer-replaced"
      ? modelMeta(true).replace("ModelImporter:", "DefaultImporter:") : modelMeta(true));
    await rm(path.join(source,"Assets/Painted.mat"));
    await rm(path.join(source,"Assets/Painted.mat.meta"));
  } else if (semantic === "references") {
    await edit(old.activePath,"Review.unity",referenceScene(true));
    await edit(source,"Review.unity",referenceScene(false,"0"));
    await rm(path.join(source,"Assets/Gone.asset"));
    await rm(path.join(source,"Assets/Gone.asset.meta"));
  } else if (semantic === "oversized-id") {
    await edit(old.activePath,"Rig.unity",oversizedIdScene("3"));
    await edit(source,"Rig.unity",oversizedIdScene("0","4"));
  } else if (editorDonors) {
    await edit(old.activePath,"Instance.unity",editorDonors.guest);
    await edit(source,"Instance.unity",editorDonors.host);
  } else if (semantic === "placed-collider") {
    await edit(old.activePath,"Reverted.unity",instanceScene([]));
    await edit(source,"Reverted.unity",instanceScene([overrideRow("12","m_Enabled","0"),overrideRow("12","m_Center.x","2"),overrideRow("12","m_Size.z","5")]));
    await edit(source,"Competing.unity",instanceScene([overrideRow("12","m_Size.x","9")]));
    await edit(old.activePath,"Competing.unity",instanceScene([overrideRow("12","m_Size.y","8")]));
    await edit(source,"Instance.unity",instanceScene([overrideRow("12","m_Size.y","4")]));
    await edit(old.activePath,"Instance.unity",instanceScene([overrideRow("12","m_Center.x","-1.25")]));
  } else if (semantic === "collider-inspector") {
    await edit(old.activePath,"Enabled.unity",colliderScene("Sphere").replace("m_Enabled: 1","m_Enabled: 0"));
    await edit(source,"Enabled.unity",colliderScene("Sphere","-0.5","4"));
    await edit(old.activePath,"Shape.unity",colliderScene("Box","-0.25"));
    await edit(source,"Shape.unity",colliderScene("Box","0","8"));
    await edit(old.activePath,"Overlap.unity",colliderScene("Sphere","0","2"));
    await edit(source,"Overlap.unity",colliderScene("Sphere","0","3"));
  } else if (semantic === "two-axis") {
    await edit(old.activePath,"Rig.unity",twoAxisScene("3"));
    await edit(source,"Rig.unity",twoAxisScene("0","4"));
  } else if (semantic === "rotation") {
    await edit(old.activePath,"Rig.unity",rotationScene(true,0));
    await edit(source,"Rig.unity",rotationScene(false,360));
  } else if (semantic === "hierarchy") {
    const a = objectText("10","11","A"), b = objectText("20","21","B");
    const moved = sceneGraphText([objectText("10","11","A",{children:["21"]}),
      objectText("20","21","B",{parent:"11",position:"7"})],["11"]);
    await edit(old.activePath,"Rig.unity",socketScene(true));
    await edit(source,"Rig.unity",socketScene(false,"20"));
    await edit(old.activePath,"Reparent.unity",moved);
    await edit(source,"Reparent.unity",originalGraph().replace("m_Name: A","m_Name: Host A"));
    await edit(old.activePath,"Reorder.unity",sceneGraphText([a,b],["21","11"]));
    await edit(source,"Reorder.unity",originalGraph().replace("m_Name: B","m_Name: Host B"));
    await edit(old.activePath,"ParentConflict.unity",moved);
    await edit(source,"ParentConflict.unity",sceneGraphText([a,objectText("20","21","B",{position:"9"})],["11","21"]));
  } else if (semantic === "both-structural") {
    const a = objectText("10","11","A"), b = objectText("20","21","B"), c = objectText("30","31","C");
    const d = objectText("40","41","D");
    await edit(old.activePath,"BothAdded.unity",newGraph());
    await edit(source,"BothAdded.unity",sceneGraphText([a,d,b],["11","41","21"]));
    await edit(old.activePath,"BothDeleted.unity",sceneGraphText([a,c],["11","31"]));
    await edit(source,"BothDeleted.unity",sceneGraphText([b,c],["21","31"]));
    await edit(old.activePath,"Collision.unity",newGraph());
    await edit(source,"Collision.unity",newGraph().replace("m_Name: C","m_Name: Other C"));
  } else if (semantic === "structural") {
    await edit(old.activePath, "AddedObject.unity", newGraph());
    await edit(source, "AddedObject.unity", originalGraph().replace("m_Name: B","m_Name: Host B"));
    await edit(source, "DeletedObject.unity", removedGraph());
    await edit(old.activePath, "DeletedObject.unity", originalGraph().replace("m_Name: A","m_Name: Guest A"));
    await edit(source, "DeletedEdited.unity", removedGraph());
    await edit(old.activePath, "DeletedEdited.unity", originalGraph().replace("m_Name: B","m_Name: Guest B"));
  } else if (semantic) {
    await edit(old.activePath, "Room.unity", unityText("3", "0", "Guest"));
    await edit(source, "Room.unity", unityText("0", "4", "Cube", "0"));
    await edit(old.activePath, "Prop.prefab", unityText("1"));
    await edit(source, "Prop.prefab", unityText("0", "2"));
    await edit(old.activePath, "Clash.unity", unityText("1"));
    await edit(source, "Clash.unity", unityText("2"));
    await edit(old.activePath, "MetaChanged.prefab", unityText("1"));
    await edit(old.activePath, "MetaChanged.prefab.meta", meta("8"));
    await edit(source, "MetaChanged.prefab", unityText("0", "2"));
  }
  const second = await engine.preparePublication({ projectRoot: source, projectId: "recovery-fixture",
    projectUuid, baselineRevision: 2 });
  const active = await managed.activate({ ...second, trustApproval: async () => true, requireLaunchableProject: true });
  await writeGuestTrustPin(state.guestRoot, { projectUuid,
    ownerKeyId: second.descriptor.ownerKeyId, publisherKeyId: second.descriptor.publisherKeyId });
  // The current mutable folder is not the signed Host revision.
  await edit(active.activePath, "Host.txt", "unsent current local edit");
  const args = { managedRoot, projectUuid, previousRevision: 1, previousManifestHash: first.manifest.manifestHash,
    previousDescriptorHash: first.descriptor.descriptorHash, outputParent };
  return { ...args, args, root, source, engine, stateRoot, guestStateRoot: state.guestRoot, first, second, old, active, managed, pointer: await readFile(managed.currentPath) };
}

test("actual recovery CLI creates a detached candidate, preserves conflict bytes and both Active folders", async t => {
  const d = await fixture(t);
  const { stdout } = await run(process.execPath, [cli, "recover-saved-work", "--managed-root", d.managedRoot,
    "--project-uuid", d.projectUuid, "--previous-revision", "1", "--previous-manifest-hash", d.previousManifestHash,
    "--previous-descriptor-hash", d.previousDescriptorHash, "--output-parent", d.outputParent]);
  const result = JSON.parse(stdout);
  assert.equal(result.state, "unvalidated_recovery_candidate");
  assert.deepEqual([result.applied, result.alreadyEqual, result.conflicts], [4, 1, 2]);
  const project = path.join(result.output, "candidate");
  const read = (root, file) => readFile(path.join(root, "Assets", file), "utf8");
  assert.equal(await read(project, "Local.mat"), "local material");
  assert.equal(await read(project, "Local.mat.meta"), meta("a"));
  assert.equal(await read(project, "Added.txt"), "local new asset");
  assert.equal(await read(project, "Added.txt.meta"), meta("d"));
  assert.equal(await read(project, "Host.txt"), "host update");
  assert.equal(await read(project, "Conflict.prefab"), "host prefab");
  assert.equal(await read(project, "Conflict.prefab.meta"), meta("b"));
  assert.equal(await read(path.join(result.output, "unmerged-local"), "Conflict.prefab"), "local prefab");
  assert.equal(await read(path.join(result.output, "unmerged-local"), "Conflict.prefab.meta"), meta("c"));
  await assert.rejects(access(path.join(project, "Assets/Removed.txt")), { code: "ENOENT" });
  await assert.rejects(access(path.join(project, "ProjectSettings/TeamForgeProject.json")), { code: "ENOENT" });
  const report = JSON.parse(await readFile(path.join(result.output, "recovery-review.json"), "utf8"));
  assert.equal(report.requiresUnityReview, true);
  assert.equal(report.currentLocalEditsIncluded, false);
  assert.ok(report.applied.some(row => row.path === "Assets/Removed.txt" && row.localDeleted));
  assert.equal(result.reviewGuideAvailable,true);
  const guide=await readFile(path.join(result.output,"recovery-review.txt"),"utf8");
  assert.match(guide,/Detached draft, NOT an approved or joined project/);
  assert.match(guide,/Candidate: "candidate\/Assets\/Conflict.prefab", "candidate\/Assets\/Conflict.prefab.meta"/);
  assert.match(guide,/Preserved: "unmerged-local\/Assets\/Conflict.prefab", "unmerged-local\/Assets\/Conflict.prefab.meta"/);
  assert.equal(report.reviewGuide.groups,1);
  assert.equal(report.reviewGuide.truncated,false);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.equal(await read(d.old.activePath, "Conflict.prefab"), "local prefab");
  assert.equal(await read(d.active.activePath, "Host.txt"), "unsent current local edit");
  assert.deepEqual((await readdir(result.output)).sort(), ["candidate", "recovery-review.json", "recovery-review.txt", "unmerged-local"]);
  const again = await recoverDetachedSavedWork(d.args);
  assert.notEqual(again.output, result.output);
  assert.equal(await read(project, "Local.mat"), "local material");
});

test("wrong revision, managed destination and cancelled selection cannot overwrite managed data", async t => {
  const d = await fixture(t);
  await assert.rejects(recoverDetachedSavedWork({ ...d.args, previousRevision: 2 }), { code: "invalid_recovery_selection" });
  await assert.rejects(recoverDetachedSavedWork({ ...d.args, outputParent: d.old.activePath }), { code: "invalid_recovery_destination" });
  const controller = new AbortController();
  controller.abort();
  await assert.rejects(recoverDetachedSavedWork({ ...d.args, signal: controller.signal }), { code: "download_cancelled" });
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("damaged incoming chunk aborts recovery without exposing a ready candidate", async t => {
  const d = await fixture(t);
  const changed = d.second.manifest.files.find(file => file.path === "Assets/Host.txt");
  await writeFile(d.second.store.pathForHash(changed.chunks[0].hash), "broken chunk");
  await assert.rejects(recoverDetachedSavedWork(d.args));
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.equal(await readFile(path.join(d.old.activePath, "Assets/Local.mat"), "utf8"), "local material");
});

test("competing asset renames and folder metadata versus descendant edits are not applied as independent changes", async t => {
  const d = await fixture(t, true);
  const result = await recoverDetachedSavedWork(d.args);
  const candidate = path.join(result.output, "candidate");
  const recovery = path.join(result.output, "unmerged-local");
  assert.equal(await readFile(path.join(candidate, "Assets/HostMove.mat"), "utf8"), "original moved");
  await assert.rejects(access(path.join(candidate, "Assets/GuestMove.mat")), { code: "ENOENT" });
  assert.equal(await readFile(path.join(recovery, "Assets/GuestMove.mat.meta"), "utf8"), meta("e"));
  assert.equal(await readFile(path.join(candidate, "Assets/Folder/Child.txt"), "utf8"), "host child");
  assert.ok((await readFile(path.join(candidate, "Assets/Folder.meta"), "utf8")).includes("f".repeat(32)));
  assert.ok((await readFile(path.join(recovery, "Assets/Folder.meta"), "utf8")).includes("1".repeat(32)));
  const report = JSON.parse(await readFile(path.join(result.output, "recovery-review.json"), "utf8"));
  assert.ok(report.conflicts.some(row => row.path === "Assets/GuestMove.mat"));
  assert.ok(report.conflicts.some(row => row.path === "Assets/Folder.meta"));
  const guide=await readFile(path.join(result.output,"recovery-review.txt"),"utf8");
  assert.match(guide,/"Assets\/GuestMove.mat" — Guest change/);
  assert.match(guide,/Candidate: "candidate\/Assets\/HostMove.mat", "candidate\/Assets\/HostMove.mat.meta"/);
  assert.match(guide,/Preserved: "unmerged-local\/Assets\/GuestMove.mat", "unmerged-local\/Assets\/GuestMove.mat.meta"/);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("GUID-aware recovery preserves conflicting importer edits, detects duplicate identities and retains ordinary independent edits", async t => {
  const d = await fixture(t, true, true);
  const result = await recoverDetachedSavedWork(d.args);
  const candidate = path.join(result.output, "candidate");
  const unmerged = path.join(result.output, "unmerged-local");
  const read = (root, file) => readFile(path.join(root, "Assets", file), "utf8");
  assert.equal(await read(candidate, "HostMove.mat"), "original moved");
  assert.match(await read(candidate, "HostMove.mat.meta"), /userData: host/u);
  assert.match(await read(unmerged, "GuestMove.mat.meta"), /userData: local/u);
  assert.equal(await read(unmerged, "Duplicate.mat"), "duplicate");
  assert.equal(await read(candidate, "Local.mat"), "old material");
  assert.equal(await read(candidate, "HostNew.mat"), "new host");
  assert.equal(await read(unmerged, "GuestNew.mat"), "new local");
  for (const name of ["GuestMove.mat", "Duplicate.mat", "GuestNew.mat", "Solo.mat"])
    await assert.rejects(access(path.join(candidate, "Assets", name)), { code: "ENOENT" });
  assert.equal(await read(candidate, "SoloRenamed.mat"), "solo");
  assert.equal(await read(candidate, "SoloRenamed.mat.meta"), meta("8"));
  assert.equal(await read(candidate, "SharedFolder/A.txt"), "local A");
  assert.equal(await read(candidate, "SharedFolder/B.txt"), "host B");
  assert.equal(await read(candidate, "Unknown.mat"), "unknown local");
  const report = JSON.parse(await readFile(path.join(result.output, "recovery-review.json"), "utf8"));
  assert.deepEqual(report.guidReview.duplicateGuids, []);
  assert.deepEqual(result.guidReview, { checkedMetadata: report.guidReview.checkedMetadata, unidentifiedMetadata: 1, duplicateGuids: 0 });
  assert.ok(report.guidReview.inputCoverage.local.duplicateGuids.some(row =>
    row.guid === "a".repeat(32) && row.paths.includes("Assets/Duplicate.mat.meta")));
  assert.deepEqual(report.guidReview.unidentifiedMetadata, [
    { path: "Assets/Unknown.mat.meta", reason: "unrecognized_metadata_identity" },
  ]);
  assert.ok(report.guidReview.checkedMetadata > 5);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("pre-existing signed Host duplicate identities are reported, not silently deleted", async t => {
  const d = await fixture(t, true, "host-duplicates");
  const result = await recoverDetachedSavedWork(d.args);
  const report = JSON.parse(await readFile(path.join(result.output, "recovery-review.json"), "utf8"));
  const duplicates = [{ guid: "b".repeat(32), paths: ["Assets/Conflict.prefab.meta", "Assets/HostDuplicate.mat.meta"] }];
  assert.deepEqual(report.guidReview.duplicateGuids, duplicates);
  assert.deepEqual(report.guidReview.inputCoverage.host.duplicateGuids, duplicates);
  assert.equal(result.guidReview.duplicateGuids, 1);
  assert.equal(await readFile(path.join(result.output, "candidate/Assets/HostDuplicate.mat"), "utf8"), "host duplicate");
  assert.equal(report.requiresUnityReview, true);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

// Use the real NDJSON bridge, not a mocked recovery operation. Every terminal
// frame is correlated; stdin remains open while recovery is running.
function openRecoveryBridge(t, forbiddenRoots = []) {
  const input = new PassThrough(), output = new PassThrough();
  const lines = createInterface({ input: output });
  const pending = new Map();
  lines.on("line", line => {
    const frame = JSON.parse(line);
    const resolve = pending.get(frame.id);
    if (resolve && ["complete", "error"].includes(frame.event)) {
      pending.delete(frame.id);
      resolve(frame);
    }
  });
  const completion = runGuestBridge({ input, output, forbiddenRoots });
  const send = frame => new Promise(resolve => {
    pending.set(frame.id, resolve);
    input.write(JSON.stringify(frame) + "\n");
  });
  t.after(async () => { input.end(); await completion; lines.close(); output.end(); });
  return { send };
}

function recoveryFrame(d, id = "recover") {
  return { id, type: "recover_saved_work", managedRoot: d.managedRoot, stateRoot: d.stateRoot,
    previousProjectPath: d.old.activePath, outputParent: d.outputParent };
}

test("Launcher bridge recovers a selected retained Project without manually supplying hashes or connecting", { timeout: 10_000 }, async t => {
  const d = await fixture(t);
  const bridge = openRecoveryBridge(t);
  const frame = await bridge.send(recoveryFrame(d));
  assert.equal(frame.event, "complete", JSON.stringify(frame));
  assert.equal(frame.result.state, "unvalidated_recovery_candidate");
  assert.equal(frame.result.conflicts, 2);
  assert.equal(frame.result.applied, 4);
  assert.equal(await readFile(path.join(frame.result.output, "candidate/Assets/Local.mat"), "utf8"), "local material");
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.equal((await bridge.send({ id: "health", type: "health" })).result.ready, true);
  assert.equal((await bridge.send({ id: "idle-cancel", type: "cancel_saved_work_recovery" })).result.accepted, false);
});

test("Launcher recovery rejects current or unowned sources, protected destinations, and missing trust without leaking paths", { timeout: 10_000 }, async t => {
  const d = await fixture(t);
  const protectedRoot = path.join(d.root, "Runtime");
  await mkdir(protectedRoot);
  const otherManaged = path.join(d.root, "OtherManaged");
  await prepareGuestDestination({ destinationRoot: otherManaged });
  const bridge = openRecoveryBridge(t, [protectedRoot]);
  for (const [id, changes, code] of [
    ["current", { previousProjectPath: d.active.activePath }, "invalid_recovery_selection"],
    ["other-project", { previousProjectPath: path.join(d.root, "Host") }, "invalid_recovery_selection"],
    ["runtime", { outputParent: protectedRoot }, "invalid_recovery_destination"],
    ["state", { outputParent: d.stateRoot }, "invalid_recovery_destination"],
    ["project", { outputParent: path.join(d.root, "Host", "Assets") }, "invalid_recovery_destination"],
    ["managed", { outputParent: d.old.activePath }, "invalid_recovery_destination"],
    ["other-managed", { outputParent: otherManaged }, "invalid_recovery_destination"],
    ["relative", { previousProjectPath: "relative/path" }, "invalid_recovery_selection"],
  ]) {
    const frame = await bridge.send({ ...recoveryFrame(d, id), ...changes });
    assert.equal(frame.event, "error", JSON.stringify(frame));
    assert.equal(frame.error.code, code);
    assert.ok(!JSON.stringify(frame).includes(d.root));
  }
  await writeGuestTrustPin(d.guestStateRoot, { projectUuid: d.projectUuid,
    ownerKeyId: d.second.descriptor.ownerKeyId, publisherKeyId: "0".repeat(64) });
  const mismatch = await bridge.send(recoveryFrame(d, "wrong-trust"));
  assert.equal(mismatch.error.code, "recovery_trust_unavailable");
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("Launcher recovery can be cancelled, and an overlapping receive cannot take its operation", { timeout: 10_000 }, async t => {
  const d = await fixture(t);
  const bridge = openRecoveryBridge(t);
  const recovery = bridge.send(recoveryFrame(d));
  const receiving = bridge.send({ id: "receive", type: "start", invite: "{}",
    managedRoot: d.managedRoot, stateRoot: d.stateRoot });
  const cancelled = bridge.send({ id: "cancel", type: "cancel_saved_work_recovery" });
  assert.equal((await receiving).error.code, "guest_operation_busy");
  assert.equal((await cancelled).result.accepted, true);
  assert.equal((await recovery).error.code, "download_cancelled");
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  // The same verified bridge remains usable after cancellation.
  assert.equal((await bridge.send(recoveryFrame(d, "retry"))).event, "complete");
});

for (const diskFailure of [false, true]) {
  test(`Launcher recovery refuses late cancel once the report commit starts (${diskFailure ? "rename fails" : "rename succeeds"})`,
    { timeout: 10_000 }, async t => {
      const d = await fixture(t);
      const bridge = openRecoveryBridge(t);
      let enter, release;
      const started = new Promise(resolve => { enter = resolve; });
      const held = new Promise(resolve => { release = resolve; });
      const original = fs.rename;
      fs.rename = async (from, to) => {
        if (path.basename(from) === "recovery-review.pending.json" &&
            path.basename(to) === "recovery-review.json" &&
            path.dirname(path.dirname(to)) === d.outputParent) {
          enter(to);
          await held;
          if (diskFailure) throw Object.assign(new Error("fixture rename error"), { code: "EIO" });
        }
        return original(from, to);
      };
      syncBuiltinESMExports();
      let completion, target, late, overlapping;
      try {
        completion = bridge.send(recoveryFrame(d));
        target = await Promise.race([started, completion.then(frame => {
          assert.fail("Recovery settled before entering the report rename: " + frame.event);
        })]);
        await assert.rejects(access(target), { code: "ENOENT" });
        late = await bridge.send({ id: "late-cancel", type: "cancel_saved_work_recovery" });
        overlapping = await bridge.send({ ...recoveryFrame(d), id: "overlap" });
      } finally {
        release();
        fs.rename = original;
        syncBuiltinESMExports();
      }
      const result = await completion;
      assert.equal(late.result.accepted, false);
      assert.equal(overlapping.error.code, "guest_operation_busy");
      if (diskFailure) {
        assert.equal(result.event, "error");
        assert.equal(result.error.code, "EIO");
        assert.deepEqual(await readdir(d.outputParent), []);
      } else {
        assert.equal(result.event, "complete");
        assert.equal(path.join(result.result.output, "recovery-review.json"), target);
        assert.equal(JSON.parse(await readFile(target, "utf8")).state, "unvalidated_recovery_candidate");
      }
      assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
      assert.equal(await readFile(path.join(d.old.activePath, "Assets/Local.mat"), "utf8"), "local material");
      const idle = await bridge.send({ id: "idle-cancel", type: "cancel_saved_work_recovery" });
      assert.equal(idle.result.accepted, false);
      assert.equal((await bridge.send(recoveryFrame(d, "retry"))).event, "complete");
    });
}

test("revision discovery lists signed retained revisions by name, skips damaged siblings, and recovers the exact selection", { timeout: 10000 }, async t => {
  const d = await fixture(t);
  const bad = path.join(d.managed.activeRoot, "1-000000000000");
  await mkdir(bad);
  const bridge = openRecoveryBridge(t);
  const frame = await bridge.send({ id: "list", type: "list_saved_work", managedRoot: d.managedRoot, stateRoot: d.stateRoot });
  assert.equal(frame.event, "complete", JSON.stringify(frame));
  assert.deepEqual(frame.result, { state: "recovery_revision_list", unavailable: 1, omitted: 0, revisions: [{
    projectId: "recovery-fixture", projectUuid: d.projectUuid, previousPath: d.old.activePath,
    previousRevision: 1, previousDescriptorHash: d.first.descriptor.descriptorHash,
    currentRevision: 2, currentDescriptorHash: d.second.descriptor.descriptorHash,
  }] });
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  const row = frame.result.revisions[0];
  const selection = { ...recoveryFrame(d), type: "recover_listed_work",
    expectedPreviousDescriptorHash: row.previousDescriptorHash, expectedCurrentDescriptorHash: row.currentDescriptorHash };
  const result = await bridge.send(selection);
  assert.equal(result.event, "complete", JSON.stringify(result));
  assert.equal(result.result.currentRevision, 2);
  assert.equal(await readFile(path.join(result.result.output, "candidate/Assets/Local.mat"), "utf8"), "local material");
});

test("listed recovery rejects an actual newer activation until the revision list is refreshed", { timeout: 10000 }, async t => {
  const d = await fixture(t);
  const bridge = openRecoveryBridge(t);
  const listRequest = { id: "list", type: "list_saved_work", managedRoot: d.managedRoot, stateRoot: d.stateRoot };
  const row = (await bridge.send(listRequest)).result.revisions[0];
  await writeFile(path.join(d.source, "Assets/Host.txt"), "revision 3");
  const third = await d.engine.preparePublication({ projectRoot: d.source, projectId: "recovery-fixture",
    projectUuid: d.projectUuid, baselineRevision: 3 });
  await d.managed.activate({ ...third, trustApproval: async () => true, requireLaunchableProject: true });
  const pointer = await readFile(d.managed.currentPath);
  const stale = await bridge.send({ ...recoveryFrame(d), type: "recover_listed_work",
    expectedPreviousDescriptorHash: row.previousDescriptorHash, expectedCurrentDescriptorHash: row.currentDescriptorHash });
  assert.equal(stale.error.code, "recovery_current_changed");
  assert.deepEqual(await readdir(d.outputParent), []);
  const fresh = (await bridge.send({ ...listRequest, id: "fresh" })).result;
  assert.deepEqual(fresh.revisions.map(r => [r.previousRevision, r.currentRevision]), [[2, 3], [1, 3]]);
  const next = fresh.revisions[1];
  const result = await bridge.send({ ...recoveryFrame(d, "fresh-recover"), type: "recover_listed_work",
    expectedPreviousDescriptorHash: next.previousDescriptorHash, expectedCurrentDescriptorHash: next.currentDescriptorHash });
  assert.equal(result.event, "complete", JSON.stringify(result));
  assert.equal(result.result.currentRevision, 3);
  assert.deepEqual(await readFile(d.managed.currentPath), pointer);
});

test("revision discovery respects stored trust and cancellation without changing files", { timeout: 10000 }, async t => {
  const d = await fixture(t);
  const bridge = openRecoveryBridge(t);
  const request = { id: "list", type: "list_saved_work", managedRoot: d.managedRoot, stateRoot: d.stateRoot };
  const pending = bridge.send(request);
  const cancel = await bridge.send({ id: "cancel-list", type: "cancel_saved_work_recovery" });
  assert.equal(cancel.result.accepted, true);
  assert.equal((await pending).error.code, "download_cancelled");
  await writeGuestTrustPin(d.guestStateRoot, { projectUuid: d.projectUuid,
    ownerKeyId: d.second.descriptor.ownerKeyId, publisherKeyId: "0".repeat(64) });
  const result = await bridge.send({ ...request, id: "untrusted" });
  assert.deepEqual(result.result, { state: "recovery_revision_list", revisions: [], unavailable: 1, omitted: 0 });
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.deepEqual(await readdir(d.outputParent), []);
});

test("real Guest bridge recovery merges independent Scene and Prefab edits into actual files, preserves conflicts and original projects", { timeout: 10000 }, async t => {
  const d = await fixture(t, false, false, true);
  const bridge = openRecoveryBridge(t);
  const result = await bridge.send(recoveryFrame(d));
  assert.equal(result.event, "complete", JSON.stringify(result));
  assert.equal(result.result.semanticMerged, 2);
  const candidate = path.join(result.result.output, "candidate/Assets");
  const unmerged = path.join(result.result.output, "unmerged-local/Assets");
  assert.equal(await readFile(path.join(candidate, "Room.unity"), "utf8"), unityText("3","4","Guest","0"));
  assert.equal(await readFile(path.join(candidate, "Prop.prefab"), "utf8"), unityText("1","2"));
  assert.equal(await readFile(path.join(candidate, "Clash.unity"), "utf8"), unityText("2"));
  assert.equal(await readFile(path.join(unmerged, "Clash.unity"), "utf8"), unityText("1"));
  assert.equal(await readFile(path.join(candidate, "MetaChanged.prefab"), "utf8"), unityText("0","2"));
  assert.equal(await readFile(path.join(unmerged, "MetaChanged.prefab.meta"), "utf8"), meta("8"));
  await assert.rejects(access(path.join(unmerged,"Room.unity")), {code:"ENOENT"});
  const report = JSON.parse(await readFile(path.join(result.result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(row => row.path), ["Assets/Prop.prefab","Assets/Room.unity"]);
  assert.deepEqual(report.semanticReview.unresolved, [{path:"Assets/Clash.unity",reason:"property_conflict"}]);
  assert.equal(report.requiresUnityReview, true);
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Room.unity"),"utf8"), unityText("3","0","Guest"));
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Room.unity"),"utf8"), unityText("0","4","Cube","0"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("Guest recovery keeps an unrepresentable object fileID in separate Scene copies", async t => {
  const d = await fixture(t,false,false,"oversized-id");
  const frame = await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event, "complete", JSON.stringify(frame));
  const { output, semanticMerged } = frame.result;
  assert.equal(semanticMerged, 0);
  const report = JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  const scene = "Assets/Rig.unity";
  assert.deepEqual(report.semanticReview.unresolved, [{ path: scene, reason: "unsupported_text" }]);
  for (const root of [d.old.activePath, path.join(output,"unmerged-local")])
    assert.equal(await readFile(path.join(root,scene),"utf8"), oversizedIdScene("3"));
  for (const root of [d.active.activePath, d.source, path.join(output,"candidate")])
    assert.equal(await readFile(path.join(root,scene),"utf8"), oversizedIdScene("0","4"));
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("Guest recovery keeps malformed two-axis Transform edits in separate Scene copies", async t => {
  const d = await fixture(t,false,false,"two-axis");
  const frame = await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event, "complete", JSON.stringify(frame));
  const { output, semanticMerged } = frame.result;
  assert.equal(semanticMerged, 0);
  const report = JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  const scene = "Assets/Rig.unity";
  assert.deepEqual(report.semanticReview.unresolved, [{ path: scene, reason: "property_conflict" }]);
  for (const root of [d.old.activePath, path.join(output,"unmerged-local")])
    assert.equal(await readFile(path.join(root,scene),"utf8"), twoAxisScene("3"));
  for (const root of [d.active.activePath, d.source, path.join(output,"candidate")])
    assert.equal(await readFile(path.join(root,scene),"utf8"), twoAxisScene("0","4"));
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("Guest recovery keeps competing Transform rotation and Euler hint in separate Scene copies", async t => {
  const d = await fixture(t,false,false,"rotation");
  const frame = await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event, "complete", JSON.stringify(frame));
  const { output, semanticMerged } = frame.result;
  assert.equal(semanticMerged, 0);
  const report = JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  const scene = "Assets/Rig.unity";
  assert.deepEqual(report.semanticReview.unresolved, [{ path: scene, reason: "property_conflict" }]);
  for (const root of [d.old.activePath, path.join(output,"unmerged-local")])
    assert.equal(await readFile(path.join(root,scene),"utf8"), rotationScene(true,0));
  for (const root of [d.active.activePath, d.source, path.join(output,"candidate")])
    assert.equal(await readFile(path.join(root,scene),"utf8"), rotationScene(false,360));
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("missing signed base bytes keep Scene edits separate rather than making a two-way guess", async t => {
  const d = await fixture(t, false, false, true);
  const baseFile = d.first.manifest.files.find(file => file.path === "Assets/Room.unity");
  for (const chunk of baseFile.chunks) await rm(d.first.store.pathForHash(chunk.hash));
  const result = await recoverDetachedSavedWork(d.args);
  assert.equal(result.semanticMerged, 0);
  const report = JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.unresolved, ["Assets/Clash.unity","Assets/Prop.prefab","Assets/Room.unity"]
    .map(path => ({path, reason:"merge_input_unavailable"})));
  assert.equal(await readFile(path.join(result.output,"candidate/Assets/Room.unity"),"utf8"), unityText("0","4","Cube","0"));
  assert.equal(await readFile(path.join(result.output,"unmerged-local/Assets/Room.unity"),"utf8"), unityText("3","0","Guest"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("actual recovery materializes independent object membership changes, keeps edited deletions separate", async t => {
  const d = await fixture(t,false,false,"structural");
  const bridge = openRecoveryBridge(t);
  const result = await bridge.send(recoveryFrame(d));
  assert.equal(result.event,"complete",JSON.stringify(result));
  assert.equal(result.result.semanticMerged,2);
  const candidate = path.join(result.result.output,"candidate/Assets");
  const unmerged = path.join(result.result.output,"unmerged-local/Assets");
  assert.equal(await readFile(path.join(candidate,"AddedObject.unity"),"utf8"),newGraph().replace("m_Name: B","m_Name: Host B"));
  assert.equal(await readFile(path.join(candidate,"DeletedObject.unity"),"utf8"),removedGraph().replace("m_Name: A","m_Name: Guest A"));
  assert.equal(await readFile(path.join(candidate,"DeletedEdited.unity"),"utf8"),removedGraph());
  assert.equal(await readFile(path.join(unmerged,"DeletedEdited.unity"),"utf8"),originalGraph().replace("m_Name: B","m_Name: Guest B"));
  const report = JSON.parse(await readFile(path.join(result.result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(row => [row.path,row.kind]),[
    ["Assets/AddedObject.unity","object_membership"],["Assets/DeletedObject.unity","object_membership"]]);
  assert.deepEqual(report.semanticReview.unresolved,[{path:"Assets/DeletedEdited.unity",reason:"structural_conflict"}]);
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/AddedObject.unity"),"utf8"),newGraph());
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/DeletedObject.unity"),"utf8"),removedGraph());
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("actual detached recovery combines both-sided membership changes and materializes ID collision proposals with original review copies", async t => {
  const d = await fixture(t,false,false,"both-structural");
  const bridge = openRecoveryBridge(t);
  const result = await bridge.send(recoveryFrame(d));
  assert.equal(result.event,"complete",JSON.stringify(result));
  assert.equal(result.result.semanticMerged,3);
  assert.equal(result.result.remappedScenes,1);
  const candidate = path.join(result.result.output,"candidate/Assets");
  const unmerged = path.join(result.result.output,"unmerged-local/Assets");
  const a = objectText("10","11","A"), b = objectText("20","21","B"), c = objectText("30","31","C");
  const other = objectText("40","41","D");
  assert.equal(await readFile(path.join(candidate,"BothAdded.unity"),"utf8"),
    sceneGraphText([a,other,c,b],["11","41","31","21"]));
  assert.equal(await readFile(path.join(candidate,"BothDeleted.unity"),"utf8"),sceneGraphText([c],["31"]));
  const guestGo="9223372036854775806", guestTransform="9223372036854775805";
  assert.equal(await readFile(path.join(candidate,"Collision.unity"),"utf8"),sceneGraphText([
    a,objectText("30","31","Other C"),objectText(guestGo,guestTransform,"C"),b],["11","31",guestTransform,"21"]));
  assert.equal(await readFile(path.join(unmerged,"Collision.unity"),"utf8"),newGraph());
  const report = JSON.parse(await readFile(path.join(result.result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(row => [row.path,row.kind]),[
    ["Assets/BothAdded.unity","object_membership"],["Assets/BothDeleted.unity","object_membership"],["Assets/Collision.unity","object_membership"]]);
  assert.deepEqual(report.semanticReview.unresolved,[]);
  const remap = report.semanticReview.merged[2];
  assert.deepEqual(remap.remappedFileIds,[{previous:"30",replacement:guestGo},{previous:"31",replacement:guestTransform}]);
  assert.equal(remap.localReviewCopy,true);
  assert.equal(remap.identityIntentUnverified,true);
  assert.equal(remap.externalReferenceScreen,"literal_scene_guid_in_captured_guest_files");
  assert.equal(await readFile(path.join(unmerged,"Collision.unity.meta"),"utf8"),meta("6"));
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Collision.unity"),"utf8"),newGraph());
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/BothAdded.unity"),"utf8"),newGraph());
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/BothDeleted.unity"),"utf8"),sceneGraphText([b,c],["21","31"]));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("actual recovery materializes reparented poses and sibling order while preserving competing pose changes", async t => {
  const d = await fixture(t,false,false,"hierarchy");
  const bridge = openRecoveryBridge(t);
  const result = await bridge.send(recoveryFrame(d));
  assert.equal(result.event,"complete",JSON.stringify(result));
  assert.equal(result.result.semanticMerged,2);
  const candidate = path.join(result.result.output,"candidate/Assets");
  const unmerged = path.join(result.result.output,"unmerged-local/Assets");
  const a = objectText("10","11","A"), b = objectText("20","21","B");
  const moved = sceneGraphText([objectText("10","11","A",{children:["21"]}),
    objectText("20","21","B",{parent:"11",position:"7"})],["11"]);
  assert.equal(await readFile(path.join(candidate,"Reparent.unity"),"utf8"),moved.replace("m_Name: A","m_Name: Host A"));
  assert.equal(await readFile(path.join(candidate,"Reorder.unity"),"utf8"),sceneGraphText([a,b],["21","11"]).replace("m_Name: B","m_Name: Host B"));
  assert.equal(await readFile(path.join(candidate,"ParentConflict.unity"),"utf8"),
    sceneGraphText([a,objectText("20","21","B",{position:"9"})],["11","21"]));
  assert.equal(await readFile(path.join(unmerged,"ParentConflict.unity"),"utf8"),moved);
  assert.equal(await readFile(path.join(candidate,"Rig.unity"),"utf8"),socketScene(false,"20"));
  assert.equal(await readFile(path.join(unmerged,"Rig.unity"),"utf8"),socketScene(true));
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Rig.unity"),"utf8"),socketScene(false,"20"));
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Rig.unity"),"utf8"),socketScene(true));
  const report = JSON.parse(await readFile(path.join(result.result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(row => [row.path,row.kind]),[
    ["Assets/Reorder.unity","hierarchy"],["Assets/Reparent.unity","hierarchy"]]);
  assert.deepEqual(report.semanticReview.unresolved,[
    {path:"Assets/ParentConflict.unity",reason:"structural_conflict"},
    {path:"Assets/Rig.unity",reason:"structural_conflict"}]);
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Reparent.unity"),"utf8"),moved);
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Reparent.unity"),"utf8"),originalGraph().replace("m_Name: A","m_Name: Host A"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("cross-file literal Scene GUID references prevent ID remap and retain original conflict files", async t => {
  const d = await fixture(t,false,false,"both-structural");
  const file = path.join(d.old.activePath,"Assets","External.asset");
  for (const bytes of [
    Buffer.from("external: {fileID: 31, guid: "+"6".repeat(32)+", type: 3}\n"),
    Buffer.from("6".repeat(32),"utf16le"),
    Buffer.from("6".repeat(32),"hex"),
  ]) {
    await writeFile(file,bytes);
    const result = await recoverDetachedSavedWork(d.args);
    assert.equal(result.semanticMerged,2);
    assert.equal(result.remappedScenes,0);
    const report = JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
    assert.deepEqual(report.semanticReview.unresolved,[{path:"Assets/Collision.unity",reason:"external_scene_reference"}]);
    assert.equal(await readFile(path.join(result.output,"candidate/Assets/Collision.unity"),"utf8"),
      newGraph().replace("m_Name: C","m_Name: Other C"));
    assert.equal(await readFile(path.join(result.output,"unmerged-local/Assets/Collision.unity"),"utf8"),newGraph());
    assert.deepEqual(await readFile(path.join(result.output,"candidate/Assets/External.asset")),bytes);
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("recovery checks references against final merged bytes, including assets deleted by Host", async t => {
  const d=await fixture(t,false,false,"references");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const result=frame.result;
  assert.equal(result.semanticMerged,1);
  assert.equal(result.referenceReview.scanned,2);
  assert.equal(result.referenceReview.potentialIssues,2);
  assert.equal(result.referenceReview.unverified,2);
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.referenceReview.issueSamples.map(row=>[row.source,row.status]),[
    ["Assets/Review.unity","knownGuidNotIndexed"],["Assets/Review.unity","externalAnchorAbsent"]]);
  assert.deepEqual(report.referenceReview.issueSamples[0].priorPaths,["Assets/Gone.asset"]);
  assert.equal(report.referenceReview.counts.externalAnchorPresent,1);
  assert.deepEqual(report.referenceReview.unverifiedSamples.map(row=>row.status),["unknownGuid","targetFileIdUnverified"]);
  assert.equal(await readFile(path.join(result.output,"candidate/Assets/Review.unity"),"utf8"),referenceScene(true,"0"));
  await assert.rejects(access(path.join(result.output,"candidate/Assets/Gone.asset")),{code:"ENOENT"});
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Gone.asset"),"utf8"),unityText());
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Review.unity"),"utf8"),referenceScene(true));
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Review.unity"),"utf8"),referenceScene(false,"0"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("signed Guest recovery keeps independent Prefab Inspector overrides only with stable project settings",async t=>{
  for (const settings of ["stable","host","guest","missing"]) {
    const changed=settings!=="stable";
    const d=await fixture(t,false,false,"prefab-inspector-"+settings);
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const {output,semanticMerged}=frame.result;
    const read=root=>readFile(path.join(root,"Assets/Instance.unity"),"utf8");
    assert.equal(semanticMerged,changed?0:1,settings);
    assert.equal(await read(path.join(output,"candidate")),instanceScene(changed?[hostRename]:[hostRename,...guestSettings]));
    if(changed) assert.equal(await read(path.join(output,"unmerged-local")),instanceScene(guestSettings));
    assert.equal(await read(d.old.activePath),instanceScene(guestSettings));
    assert.equal(await read(d.active.activePath),instanceScene([hostRename]));
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("signed recovery checks which project supplies a Prefab layer even when the opposite edit targets its child",async t=>{
  for(const owner of ["guest","host"]) {
    const hostDonor=owner==="host";
    const d=await fixture(t,false,false,"prefab-donor-"+owner);
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const {output,semanticMerged}=frame.result;
    const read=root=>readFile(path.join(root,"Assets/Instance.unity"),"utf8");
    const layer=n=>overrideRow("10","m_Layer",n),other=overrideRow("20","m_Name","Renamed child");
    const host=instanceScene(hostDonor?[layer("8")]:[layer("0"),other]);
    const guest=instanceScene(hostDonor?[layer("0"),other]:[layer("8")]);
    assert.equal(await readFile(path.join(output,"candidate",tagManager),"utf8"),ordinaryTagManager("Host Team","HostTag"));
    assert.equal(semanticMerged,hostDonor?1:0,owner);
    assert.equal(await read(path.join(output,"candidate")),hostDonor?instanceScene([layer("8"),other]):host);
    if (!hostDonor) {
      assert.equal(await read(path.join(output,"unmerged-local")),guest);
      const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
      assert.deepEqual(report.semanticReview.unresolved,[{path:"Assets/Instance.unity",reason:"prefab_override_conflict"}]);
    }
    assert.equal(await read(d.old.activePath),guest);
    assert.equal(await read(d.active.activePath),host);
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("one-sided Guest Scene edits still require the retained project's layer mapping",async t=>{
  const layer=n=>overrideRow("10","m_Layer",n),other=overrideRow("20","m_Name","Renamed child");
  for (const safe of [false,true]) {
    const d=await fixture(t,false,false,"prefab-donor-whole-"+(safe?"safe":"wrong"));
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const {output,semanticMerged}=frame.result;
    const read=root=>readFile(path.join(root,"Assets/Instance.unity"),"utf8");
    const host=instanceScene([layer("0")]),guest=instanceScene(safe?[layer("0"),other]:[layer("8")]);
    assert.equal(semanticMerged,0,"a one-sided byte copy is not a content merge");
    assert.equal(await read(path.join(output,"candidate")),safe?guest:host);
    assert.equal(await readFile(path.join(output,"candidate",tagManager),"utf8"),ordinaryTagManager("Host Team","HostTag"));
    const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
    assert.equal(report.applied.some(r=>r.path==="Assets/Instance.unity"),safe);
    if(!safe) {
      assert.equal(await read(path.join(output,"unmerged-local")),guest);
      assert.equal(await readFile(path.join(output,"unmerged-local/Assets/Instance.unity.meta"),"utf8"),meta("4"));
      assert.ok(report.conflicts.some(r=>r.path==="Assets/Instance.unity"));
    }
    assert.equal(await read(d.old.activePath),guest);
    assert.equal(await read(d.active.activePath),host);
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("a renamed Scene and both metadata paths move atomically under changed Host layer settings",async t=>{
  for (const mode of ["wrong","safe","pure"]) {
    const d=await fixture(t,false,false,"moved-inspector-"+mode);
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const {output,semanticMerged}=frame.result, pass=mode!=="wrong";
    const old="Assets/Ordinary.unity", dest="Assets/Renamed.unity";
    const paths=[old,old+".meta",dest,dest+".meta"].sort();
    const guest=mode==="wrong"?ordinaryRoom("Cube","8"):mode==="safe"?ordinaryRoom("Guest rename"):ordinaryRoom();
    const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
    const applied=report.applied.filter(r=>paths.includes(r.path)).map(r=>r.path).sort();
    const conflicts=report.conflicts.filter(r=>paths.includes(r.path)).map(r=>r.path).sort();
    assert.equal(report.sceneChoiceReview.offers.some(r=>paths.includes(r.path)),false);
    assert.equal(report.guidReview.duplicateGuids.length,0);
    assert.deepEqual(applied,pass?paths:[]);
    assert.deepEqual(conflicts,pass?[]:paths);
    for (const [where,name,content] of [["candidate",pass?dest:old,pass?guest:ordinaryRoom()],...(!pass?[["unmerged-local",dest,guest]]:[])]) {
      assert.equal(await readFile(path.join(output,where,name),"utf8"),content);
      assert.equal(await readFile(path.join(output,where,name+".meta"),"utf8"),meta("4"));
      for(const suffix of ["",".meta"])
        await assert.rejects(access(path.join(output,where,(name===old?dest:old)+suffix)),{code:"ENOENT"});
    }
    assert.equal(semanticMerged,0);
    assert.equal(await readFile(path.join(output,"candidate",tagManager),"utf8"),ordinaryTagManager("Host Team","DifferentTag"));
    assert.equal(await readFile(path.join(d.old.activePath,dest),"utf8"),guest);
    assert.equal(await readFile(path.join(d.active.activePath,old),"utf8"),ordinaryRoom());
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("signed Guest recovery must not move ordinary Tag and Layer edits into a different project mapping",async t=>{
  for (const settings of ["stable","changed","host-donor"]) {
    const changed=settings!=="stable", hostDonor=settings==="host-donor";
    const d=await fixture(t,false,false,"ordinary-inspector-"+settings);
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const data=frame.result;
    assert.equal(await readFile(path.join(data.output,"candidate",tagManager),"utf8"),
      changed ? ordinaryTagManager("Host Team","DifferentTag") : ordinaryTagManager("Guest Team","SharedTag"));
    const read=root=>readFile(path.join(root,"Assets/Ordinary.unity"),"utf8");
    assert.equal(await read(path.join(data.output,"candidate")),hostDonor ?
      ordinaryRoom("Guest renamed","8","DifferentTag") : changed ?
      ordinaryRoom("Host renamed") : ordinaryRoom("Host renamed","8","SharedTag"),settings);
    const report=JSON.parse(await readFile(path.join(data.output,"recovery-review.json"),"utf8"));
    assert.equal(data.semanticMerged, settings==="changed" ? 0 : 1);
    if (settings==="changed") {
      assert.equal(await read(path.join(data.output,"unmerged-local")),ordinaryRoom("Cube","8","SharedTag"));
      assert.deepEqual(report.semanticReview.unresolved,
        [{path:"Assets/Ordinary.unity",reason:"property_conflict"}]);
      assert.equal(report.requiresUnityReview,true);
    }
    assert.equal(await read(d.old.activePath),hostDonor ? ordinaryRoom("Guest renamed") : ordinaryRoom("Cube","8","SharedTag"));
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("signed recovery keeps a new object on the side whose Tag and Layer mapping it needs",async t=>{
  for (const changed of [false,true]) {
    const d=await fixture(t,false,false,"ordinary-insert-"+(changed?"changed":"stable"));
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const {output,semanticMerged}=frame.result;
    const read=root=>readFile(path.join(root,"Assets/Ordinary.unity"),"utf8");
    assert.equal(await readFile(path.join(output,"candidate",tagManager),"utf8"),
      changed ? ordinaryTagManager("Host Team","DifferentTag") : ordinaryTagManager("Guest Team","SharedTag"));
    assert.equal(await read(path.join(output,"candidate")),addedRoom("Host renamed",!changed));
    assert.equal(await readFile(path.join(output,"candidate/Assets/Added.txt"),"utf8"),"local new asset");
    assert.equal(semanticMerged,changed?0:1);
    if (changed) {
      assert.equal(await read(path.join(output,"unmerged-local")),addedRoom("Cube",true));
      const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
      assert.deepEqual(report.semanticReview.unresolved,[{path:"Assets/Ordinary.unity",reason:"property_conflict"}]);
    }
    assert.equal(await read(d.old.activePath),addedRoom("Cube",true));
    assert.equal(await read(d.active.activePath),addedRoom("Host renamed"));
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("actual recovery combines Scene and variant Prefab overrides only against an unchanged verified source",async t=>{
  const d=await fixture(t,false,false,"prefab-overrides");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const result=frame.result;
  assert.equal(result.semanticMerged,2);
  const candidate=path.join(result.output,"candidate/Assets");
  const unmerged=path.join(result.output,"unmerged-local/Assets");
  assert.equal(await readFile(path.join(candidate,"Instance.unity"),"utf8"),prefabRoom("3","4"));
  assert.equal(await readFile(path.join(candidate,"Variant.prefab"),"utf8"),prefabVariant("5","6"));
  assert.equal(await readFile(path.join(candidate,"Source.prefab"),"utf8"),prefabSource());
  assert.equal(await readFile(path.join(candidate,"Changing.prefab"),"utf8"),prefabSource().replace("m_Name: Child","m_Name: Renamed"));
  assert.equal(await readFile(path.join(candidate,"ChangedSource.unity"),"utf8"),prefabRoom("0","4","9".repeat(32)));
  assert.equal(await readFile(path.join(unmerged,"ChangedSource.unity"),"utf8"),prefabRoom("3","0","9".repeat(32)));
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(row=>[row.path,row.kind]),[
    ["Assets/Instance.unity","prefab_overrides"],["Assets/Variant.prefab","prefab_overrides"]]);
  assert.deepEqual(report.semanticReview.unresolved,[
    {path:"Assets/AmbiguousPosition.unity",reason:"prefab_override_conflict"},
    {path:"Assets/AmbiguousRotation.unity",reason:"prefab_override_conflict"},
    {path:"Assets/InvalidBinding.unity",reason:"prefab_override_conflict"}]);
  for(const [folder,expect] of [[candidate,ambiguousRotation("0","3")],[unmerged,ambiguousRotation("180","0")],
    [path.join(d.old.activePath,"Assets"),ambiguousRotation("180","0")],[path.join(d.active.activePath,"Assets"),ambiguousRotation("0","3")]])
    assert.equal(await readFile(path.join(folder,"AmbiguousRotation.unity"),"utf8"),expect);
  assert.equal(await readFile(path.join(candidate,"AmbiguousPosition.unity"),"utf8"),ambiguousPosition("0","4"));
  assert.equal(await readFile(path.join(unmerged,"AmbiguousPosition.unity"),"utf8"),ambiguousPosition("3","0"));
  assert.ok(report.conflicts.some(row=>row.path==="Assets/ChangedSource.unity"&&row.reason==="prefab_dependency_conflict"));
  assert.equal(await readFile(path.join(candidate,"InvalidBinding.unity"),"utf8"),invalidPrefabBinding("0","4"));
  assert.equal(await readFile(path.join(unmerged,"InvalidBinding.unity"),"utf8"),invalidPrefabBinding("3","0"));
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/InvalidBinding.unity"),"utf8"),invalidPrefabBinding("3","0"));
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Instance.unity"),"utf8"),prefabRoom("3","0"));
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Instance.unity"),"utf8"),prefabRoom("0","4"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("cross-file Prefab source conflicts preserve both directions and propagate through changed direct dependencies",async t=>{
  const d=await fixture(t,false,false,"prefab-dependencies");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const candidate=path.join(frame.result.output,"candidate/Assets");
  const unmerged=path.join(frame.result.output,"unmerged-local/Assets");
  const report=JSON.parse(await readFile(path.join(frame.result.output,"recovery-review.json"),"utf8"));
  const expected=new Map([
    ["GuestInstance.unity",[prefabRoom(),prefabRoom("3","0"),"4"]],
    ["GuestSource.prefab",[prefabSource(),prefabSource().replace("m_Name: Child","m_Name: Guest Child"),"9"]],
    ["GuestVariant.prefab",[prefabRoom("0","0","9".repeat(32)),prefabRoom("5","0","9".repeat(32)),"7"]],
    ["VariantInstance.unity",[prefabRoom("0","0","7".repeat(32)),prefabRoom("6","0","7".repeat(32)),"6"]],
  ]);
  for(const [name,[host,local,guid]] of expected) {
    assert.equal(await readFile(path.join(candidate,name),"utf8"),host);
    assert.equal(await readFile(path.join(unmerged,name),"utf8"),local);
    assert.equal(await readFile(path.join(unmerged,name+".meta"),"utf8"),meta(guid));
    assert.equal(await readFile(path.join(d.old.activePath,"Assets",name),"utf8"),local);
  }
  assert.equal(report.prefabDependencyReview.blockedAssetUnits,4);
  assert.ok(report.prefabDependencyReview.divergentSources>=3);
  assert.deepEqual(new Set(report.conflicts.filter(row=>row.reason==="prefab_dependency_conflict").map(row=>row.path)),new Set([
    "Assets/GuestInstance.unity","Assets/GuestSource.prefab","Assets/GuestVariant.prefab","Assets/VariantInstance.unity"]));
  assert.equal(await readFile(path.join(candidate,"HostSource.prefab"),"utf8"),prefabSource().replace("m_Name: Child","m_Name: Host Child"));
  assert.equal(await readFile(path.join(candidate,"HostInstance.unity"),"utf8"),prefabRoom("0","4","9".repeat(32)));
  assert.equal(await readFile(path.join(candidate,"Independent.unity"),"utf8"),prefabRoom("7","0","2".repeat(32)));
  assert.ok(report.applied.some(row=>row.path==="Assets/Independent.unity"));
  assert.deepEqual(new Set(report.prefabDependencyReview.samples.map(row=>row.reason)),new Set([
    "host_prefab_source_changed","guest_prefab_source_changed","guest_prefab_source_withheld"]));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("cancellation after captured Prefab dependency bytes are read removes only incomplete staging and permits retry",async t=>{
  const d=await fixture(t,false,false,"prefab-dependencies");
  const sentinel=path.join(d.outputParent,"Existing-recovery.txt");
  await writeFile(sentinel,"keep");
  const controller=new AbortController();
  const hash=sha256(Buffer.from(prefabRoom("3","0")));
  const original=ChunkStore.prototype.read;
  let reached=false;
  const mock=t.mock.method(ChunkStore.prototype,"read",async function(...args){
    const bytes=await original.apply(this,args);
    if(args[0]===hash&&this.root.endsWith("temporary-chunks")) {
      reached=true;
      controller.abort();
    }
    return bytes;
  });
  await assert.rejects(recoverDetachedSavedWork({...d.args,signal:controller.signal}),{code:"download_cancelled"});
  assert.equal(reached,true);
  assert.deepEqual(await readdir(d.outputParent),["Existing-recovery.txt"]);
  assert.equal(await readFile(sentinel,"utf8"),"keep");
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/GuestInstance.unity"),"utf8"),prefabRoom("3","0"));
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/HostInstance.unity"),"utf8"),prefabRoom("0","4","9".repeat(32)));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  mock.mock.restore();
  const result=await recoverDetachedSavedWork(d.args);
  assert.equal(result.state,"unvalidated_recovery_candidate");
  assert.equal(await readFile(sentinel,"utf8"),"keep");
});

test("actual recovery withholds indirect Prefab conflicts through unchanged intermediate files",async t=>{
  const d=await fixture(t,false,false,"prefab-transitive");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const candidate=path.join(frame.result.output,"candidate/Assets");
  const unmerged=path.join(frame.result.output,"unmerged-local/Assets");
  const expected=[
    ["GuestScene.unity",prefabRoom("0","0","4".repeat(32)),prefabRoom("3","0","4".repeat(32)),"6"],
    ["GuestRoot.prefab",prefabSource(),prefabSource().replace("m_Name: Child","m_Name: Guest Child"),"9"],
    ["GuestSecondScene.unity",prefabRoom("0","0","5".repeat(32)),prefabRoom("5","0","5".repeat(32)),"2"],
  ];
  for(const [name,host,local,guid] of expected){
    assert.equal(await readFile(path.join(candidate,name),"utf8"),host);
    assert.equal(await readFile(path.join(unmerged,name),"utf8"),local);
    assert.equal(await readFile(path.join(unmerged,name+".meta"),"utf8"),meta(guid));
    assert.equal(await readFile(path.join(d.old.activePath,"Assets",name),"utf8"),local);
  }
  assert.equal(await readFile(path.join(candidate,"HostVariant.prefab"),"utf8"),prefabRoom());
  assert.equal(await readFile(path.join(candidate,"GuestVariant.prefab"),"utf8"),prefabRoom("0","0","9".repeat(32)));
  assert.equal(await readFile(path.join(candidate,"HostRoot.prefab"),"utf8"),prefabSource().replace("m_Name: Child","m_Name: Host Child"));
  assert.equal(await readFile(path.join(candidate,"HostScene.unity"),"utf8"),prefabRoom("0","4","5".repeat(32)));
  assert.equal(await readFile(path.join(candidate,"Independent.unity"),"utf8"),unityText("7"));
  const report=JSON.parse(await readFile(path.join(frame.result.output,"recovery-review.json"),"utf8"));
  assert.equal(report.prefabDependencyReview.state,"transitive_prefab_dependency_review");
  assert.equal(report.prefabDependencyReview.blockedAssetUnits,3);
  assert.equal(report.prefabDependencyReview.samples.every(row=>row.dependencyDepth===2),true);
  assert.ok(report.prefabDependencyReview.coverage.reusedScans>=2);
  assert.deepEqual(new Set(report.conflicts.filter(row=>row.reason==="prefab_dependency_conflict").map(row=>row.path)),new Set(expected.map(([name])=>"Assets/"+name)));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("folder metadata conflict withholds dependent Guest changes through an unchanged Prefab variant",async t=>{
  const d=await fixture(t,false,false,"prefab-file-conflicts");
  const result=await recoverDetachedSavedWork(d.args);
  const candidate=path.join(result.output,"candidate/Assets");
  const unmerged=path.join(result.output,"unmerged-local/Assets");
  const guestSource=prefabSource().replace("m_Name: Child","m_Name: Guest Child");
  assert.equal(await readFile(path.join(candidate,"Models/Source.prefab"),"utf8"),prefabSource());
  assert.equal(await readFile(path.join(candidate,"Dependent.unity"),"utf8"),prefabRoom("0","0","4".repeat(32)));
  assert.equal(await readFile(path.join(unmerged,"Models/Source.prefab"),"utf8"),guestSource);
  assert.equal(await readFile(path.join(unmerged,"Models/Source.prefab.meta"),"utf8"),meta("8"));
  assert.equal(await readFile(path.join(unmerged,"Dependent.unity"),"utf8"),prefabRoom("3","0","4".repeat(32)));
  assert.equal(await readFile(path.join(unmerged,"Dependent.unity.meta"),"utf8"),meta("6"));
  assert.equal(await readFile(path.join(candidate,"Models.meta"),"utf8"),meta("2")+"folderAsset: yes\n");
  assert.equal(await readFile(path.join(candidate,"Variant.prefab"),"utf8"),prefabVariant());
  assert.equal(await readFile(path.join(candidate,"Independent.unity"),"utf8"),unityText("7"));
  assert.equal(await readFile(path.join(candidate,"Free.prefab"),"utf8"),prefabSource().replace("m_Name: Child","m_Name: Free Child"));
  assert.equal(await readFile(path.join(candidate,"FreeScene.unity"),"utf8"),prefabRoom("5","0","9".repeat(32)));
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.equal(report.prefabDependencyReview.blockedAssetUnits,2);
  assert.deepEqual(report.prefabDependencyReview.samples.map(row=>[row.unit,row.reason,row.dependencyDepth]).sort((a,b)=>a[0].localeCompare(b[0])),[
    ["assets/dependent.unity","guest_prefab_source_withheld",2],
    ["assets/duplicatedependent.unity","guest_prefab_source_withheld",1]]);
  await assert.rejects(access(path.join(candidate,"DuplicateCopy.prefab")),{code:"ENOENT"});
  assert.equal(await readFile(path.join(candidate,"DuplicateSource.prefab"),"utf8"),prefabSource());
  assert.equal(await readFile(path.join(unmerged,"DuplicateCopy.prefab"),"utf8"),prefabSource().replace("m_Name: Child","m_Name: Duplicate"));
  assert.equal(await readFile(path.join(unmerged,"DuplicateCopy.prefab.meta"),"utf8"),meta("7"));
  assert.equal(await readFile(path.join(candidate,"DuplicateDependent.unity"),"utf8"),prefabRoom("0","0","7".repeat(32)));
  assert.equal(await readFile(path.join(unmerged,"DuplicateDependent.unity"),"utf8"),prefabRoom("6","0","7".repeat(32)));
  assert.ok(report.conflicts.some(row=>row.path==="Assets/Models/Source.prefab"));
  assert.ok(report.conflicts.some(row=>row.path==="Assets/Dependent.unity"&&row.reason==="prefab_dependency_conflict"));
  assert.ok(!report.applied.some(row=>row.path==="Assets/Dependent.unity"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Models/Source.prefab"),"utf8"),guestSource);
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Models.meta"),"utf8"),meta("2")+"folderAsset: yes\n");
});

test("over-budget Unity text preserves exact Guest files and continues independent recovery",async t=>{
  const d=await fixture(t,false,false,true);
  const text=unityText("3","0","Guest").replace("m_Name: Guest","m_Name: "+"x".repeat(256*1024));
  await writeFile(path.join(d.old.activePath,"Assets/Room.unity"),text);
  const result=await recoverDetachedSavedWork(d.args);
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.ok(report.semanticReview.unresolved.some(row=>row.path==="Assets/Room.unity"&&row.reason==="merge_budget"));
  assert.equal(await readFile(path.join(result.output,"candidate/Assets/Room.unity"),"utf8"),unityText("0","4","Cube","0"));
  assert.equal(await readFile(path.join(result.output,"unmerged-local/Assets/Room.unity"),"utf8"),text);
  assert.equal(await readFile(path.join(result.output,"unmerged-local/Assets/Room.unity.meta"),"utf8"),meta("4"));
  assert.equal(await readFile(path.join(result.output,"candidate/Assets/Prop.prefab"),"utf8"),unityText("1","2"));
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Room.unity"),"utf8"),text);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("recovery reuses verified current signed chunks and stages duplicate new content once",async t=>{
  const d=await fixture(t,false,false,"capture-storage");
  const put=ChunkStore.prototype.put, writes=new Map();
  let calls=0, logicalBytes=0;
  const mock=t.mock.method(ChunkStore.prototype,"put",async function(bytes,hash){
    assert.ok(this.root.endsWith("temporary-chunks"),"recovery must not write managed chunks");
    calls++;logicalBytes+=bytes.length;
    const result=await put.call(this,bytes,hash);
    writes.set(result,bytes.length);
    return result;
  });
  const read=ChunkStore.prototype.read;
  let reads=0,readBytes=0;
  const readMock=t.mock.method(ChunkStore.prototype,"read",async function(...args){
    const bytes=await read.apply(this,args);
    reads++;
    readBytes+=bytes.length;
    return bytes;
  });
  const start=performance.now();
  const result=await recoverDetachedSavedWork(d.args);
  const elapsed=performance.now()-start;
  mock.mock.restore();
  readMock.mock.restore();
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  const stagedUniqueBytes=[...writes.values()].reduce((a,b)=>a+b,0);
  for(const name of ["LargeA.bin","LargeB.bin","LocalLarge.bin"]){
    assert.deepEqual(await readFile(path.join(result.output,"candidate/Assets",name)),
      await readFile(path.join(d.old.activePath,"Assets",name)));
  }
  assert.equal(await readFile(path.join(result.output,"unmerged-local/Assets/Conflict.prefab"),"utf8"),"local prefab");
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  await assert.rejects(access(path.join(result.output,"temporary-chunks")),{code:"ENOENT"});
  console.log("capture-storage measurement",JSON.stringify({calls,logicalBytes,stagedUniqueBytes,reads,readBytes,elapsedMs:Math.round(elapsed)}));
  assert.ok(report.materializationReads.reusedBytes>=3*1024*1024);
  assert.ok(report.materializationReads.reusedReads>=3);
  assert.ok(report.materializationReads.peakRetainedBytes<=16*1024*1024);
  assert.ok(report.materializationReads.peakRetainedChunks<=128);
  assert.ok(report.captureStorage.reusedSignedBytes>=2*1024*1024);
  assert.ok(report.captureStorage.duplicateBytes>=3*1024*1024);
  assert.equal(report.captureStorage.stagedBytes,stagedUniqueBytes);
  assert.equal(report.captureStorage.stagedChunks,calls);
  assert.equal(calls,writes.size);
  assert.equal(writes.has(sha256(Buffer.alloc(1024*1024,81))),false);
  assert.equal(writes.has(sha256(Buffer.alloc(1024*1024,82))),false);
  assert.equal(writes.has(sha256(Buffer.alloc(1024*1024,83))),true);
});

test("missing and corrupt reusable signed chunks fall back to actual retained bytes without shared cache writes",async t=>{
  const d=await fixture(t,false,false,"capture-storage");
  const chunks=d.second.manifest.files.find(f=>f.path==="Assets/LargeA.bin").chunks;
  assert.equal(chunks.length,2);
  const missing=d.second.store.pathForHash(chunks[0].hash);
  const corrupt=d.second.store.pathForHash(chunks[1].hash);
  await rm(missing);
  await writeFile(corrupt,Buffer.alloc(chunks[1].size,99));
  const result=await recoverDetachedSavedWork(d.args);
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.ok(report.captureStorage.stagedBytes>=3*1024*1024);
  assert.deepEqual(await readFile(path.join(result.output,"candidate/Assets/LargeA.bin")),
    await readFile(path.join(d.old.activePath,"Assets/LargeA.bin")));
  await assert.rejects(access(missing),{code:"ENOENT"});
  assert.deepEqual(await readFile(corrupt),Buffer.alloc(chunks[1].size,99));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

for (const damage of ["missing","corrupt"]) test("a borrowed required chunk becoming "+damage+" after verification fails cleanly without rereading mutable source",async t=>{
  const d=await fixture(t,false,false,"capture-storage");
  const chunk=d.second.manifest.files.find(f=>f.path==="Assets/LargeA.bin").chunks[0];
  const sentinel=path.join(d.outputParent,"Existing.txt");
  await writeFile(sentinel,"keep");
  const has=ChunkStore.prototype.has;
  let removed=false;
  const mock=t.mock.method(ChunkStore.prototype,"has",async function(hash,size,verify){
    const result=await has.call(this,hash,size,verify);
    if(!removed&&this.root===d.second.store.root&&hash===chunk.hash&&verify===true&&result){
      removed=true;
      if (damage==="missing") await rm(this.pathForHash(hash));
      else await writeFile(this.pathForHash(hash),Buffer.alloc(size,99));
    }
    return result;
  });
  await assert.rejects(recoverDetachedSavedWork(d.args),{code:damage==="missing"?"chunk_unavailable":"invalid_stored_chunk"});
  mock.mock.restore();
  assert.equal(removed,true);
  assert.deepEqual(await readdir(d.outputParent),["Existing.txt"]);
  assert.equal(await readFile(sentinel,"utf8"),"keep");
  assert.deepEqual(await readFile(path.join(d.old.activePath,"Assets/LargeA.bin")),
    Buffer.concat([Buffer.alloc(1024*1024,81),Buffer.alloc(1024*1024,82)]));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  const retry=await recoverDetachedSavedWork(d.args);
  assert.equal(retry.state,"unvalidated_recovery_candidate");
});

test("detached candidate and conflict copy reuse actual verified bytes and retain independent output files",async t=>{
  const d=await fixture(t,false,false,"capture-storage");
  const local=path.join(d.old.activePath,"Assets/LocalLarge.bin");
  const conflict=path.join(d.old.activePath,"Assets/Conflict.prefab");
  const bytes=await readFile(local);
  await writeFile(conflict,bytes);
  const result=await recoverDetachedSavedWork(d.args);
  const candidate=path.join(result.output,"candidate/Assets/LocalLarge.bin");
  const separate=path.join(result.output,"unmerged-local/Assets/Conflict.prefab");
  assert.deepEqual(await readFile(candidate),bytes);
  assert.deepEqual(await readFile(separate),bytes);
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.ok(report.materializationReads.reusedBytes>=5*1024*1024);
  // Neither output is linked to the other or the original.
  await writeFile(candidate,"changed recovery draft");
  assert.deepEqual(await readFile(separate),bytes);
  assert.deepEqual(await readFile(local),bytes);
  assert.deepEqual(await readFile(conflict),bytes);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("explicit whole-Scene choice rebuilds a new detached draft and preserves exact signed Host and Guest copies",async t=>{
  const d=await fixture(t,false,false,true);
  const initial=await recoverDetachedSavedWork(d.args);
  const reportPath=path.join(initial.output,"recovery-review.json");
  const originalReport=await readFile(reportPath);
  const report=JSON.parse(originalReport);
  assert.equal(report.sceneChoiceReview.eligible,1);
  const [choice]=report.sceneChoiceReview.offers;
  assert.equal(choice.path,"Assets/Clash.unity");
  assert.equal(choice.guestHash,sha256(Buffer.from(unityText("1"))));
  assert.equal(choice.hostHash,sha256(Buffer.from(unityText("2"))));
  assert.match(await readFile(path.join(initial.output,"recovery-review.txt"),"utf8"),new RegExp("Take Guest token: "+choice.token));
  const {stdout}=await run(process.execPath,[cli,"recover-saved-work","--managed-root",d.managedRoot,
    "--project-uuid",d.projectUuid,"--previous-revision","1","--previous-manifest-hash",d.previousManifestHash,
    "--previous-descriptor-hash",d.previousDescriptorHash,"--output-parent",d.outputParent,"--take-guest",choice.token]);
  const result=JSON.parse(stdout);
  assert.equal(result.selectedGuestScenes,1);
  assert.notEqual(result.output,initial.output);
  const read=(root,dir,file)=>readFile(path.join(root,dir,"Assets",file),"utf8");
  assert.equal(await read(result.output,"candidate","Clash.unity"),unityText("1"));
  assert.equal(await read(result.output,"candidate","Clash.unity.meta"),meta("6"));
  assert.equal(await read(result.output,"replaced-host","Clash.unity"),unityText("2"));
  assert.equal(await read(result.output,"replaced-host","Clash.unity.meta"),meta("6"));
  assert.equal(await read(result.output,"unmerged-local","Clash.unity"),unityText("1"));
  assert.equal(await read(initial.output,"candidate","Clash.unity"),unityText("2"));
  assert.equal(await read(result.output,"candidate","Prop.prefab"),unityText("1","2"));
  assert.deepEqual(await readFile(reportPath),originalReport);
  const resolved=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.equal(resolved.sceneChoiceReview.selected[0].choice,"take_guest_whole_scene");
  assert.deepEqual(resolved.sceneChoiceReview.offers,[]);
  assert.ok(!resolved.conflicts.some(row=>row.path==="Assets/Clash.unity"));
  assert.ok(resolved.conflicts.some(row=>row.path==="Assets/MetaChanged.prefab"));
  assert.match(await readFile(path.join(result.output,"recovery-review.txt"),"utf8"),/exact Host file and .meta in replaced-host/);
  await assert.rejects(access(path.join(result.output,"candidate/ProjectSettings/TeamForgeProject.json")),{code:"ENOENT"});
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Clash.unity"),"utf8"),unityText("1"));
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Clash.unity"),"utf8"),unityText("2"));
});

test("stale or invalid Scene selections cannot materialize a draft or partially apply a batch",async t=>{
  const d=await fixture(t,false,false,true);
  const initial=await recoverDetachedSavedWork(d.args);
  const report=JSON.parse(await readFile(path.join(initial.output,"recovery-review.json"),"utf8"));
  const token=report.sceneChoiceReview.offers[0].token;
  const unchanged=await readdir(d.outputParent);
  for(const [tokens,code] of [
    [[token,token],"invalid_recovery_choice"],
    [[token,"not-a-token"],"invalid_recovery_choice"],
    [[token,"f".repeat(64)],"stale_recovery_choice"],
    [[...Array.from({length:65},(_,i)=>i.toString(16).padStart(64,"0"))],"invalid_recovery_choice"],
  ]) {
    await assert.rejects(recoverDetachedSavedWork({...d.args,takeGuestTokens:tokens}),{code});
    assert.deepEqual(await readdir(d.outputParent),unchanged);
  }
  await writeFile(path.join(d.old.activePath,"Assets/Local.mat"),"new unrelated saved edit");
  await assert.rejects(recoverDetachedSavedWork({...d.args,takeGuestTokens:[token]}),{code:"stale_recovery_choice"});
  assert.deepEqual(await readdir(d.outputParent),unchanged);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  const refreshed=await recoverDetachedSavedWork(d.args);
  const fresh=JSON.parse(await readFile(path.join(refreshed.output,"recovery-review.json"),"utf8"));
  assert.notEqual(fresh.sceneChoiceReview.offers[0].token,token);
});

test("dependency-withheld Scene changes are not offered as independently selectable choices",async t=>{
  const d=await fixture(t,false,false,"prefab-dependencies");
  const result=await recoverDetachedSavedWork(d.args);
  const report=JSON.parse(await readFile(path.join(result.output,"recovery-review.json"),"utf8"));
  assert.ok(report.prefabDependencyReview.blockedAssetUnits>0);
  assert.equal(report.sceneChoiceReview.eligible,0);
  assert.deepEqual(report.sceneChoiceReview.offers,[]);
});

test("selecting a Guest Scene reruns the reference audit on its actual final bytes",async t=>{
  const d=await fixture(t,false,false,true);
  const guest=unityText("1").replace("  m_Name: Cube","  m_Name: Cube\n  broken: {fileID: 999999}");
  await writeFile(path.join(d.old.activePath,"Assets/Clash.unity"),guest);
  const first=await recoverDetachedSavedWork(d.args);
  const before=JSON.parse(await readFile(path.join(first.output,"recovery-review.json"),"utf8"));
  const token=before.sceneChoiceReview.offers.find(row=>row.path==="Assets/Clash.unity").token;
  assert.ok(!before.referenceReview.issueSamples.some(row=>row.source==="Assets/Clash.unity"));
  const second=await recoverDetachedSavedWork({...d.args,takeGuestTokens:[token]});
  const after=JSON.parse(await readFile(path.join(second.output,"recovery-review.json"),"utf8"));
  assert.equal(await readFile(path.join(second.output,"candidate/Assets/Clash.unity"),"utf8"),guest);
  assert.ok(after.referenceReview.issueSamples.some(row=>row.source==="Assets/Clash.unity"&&
    row.fileId==="999999"&&row.status==="localAnchorAbsent"));
  assert.equal(after.requiresUnityReview,true);
});

test("Guest build list still enables a Scene the signed Host removed: review points to that row",async t=>{
  const d=await fixture(t,false,false,"build-scene");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.equal(await readFile(path.join(out,"candidate",buildPath),"utf8"),buildSettings(true));
  for (const suffix of ["",".meta"]) await assert.rejects(access(path.join(out,"candidate/Assets/Playable.unity"+suffix)),{code:"ENOENT"});
  assert.equal(await readFile(path.join(d.old.activePath,buildPath),"utf8"),buildSettings(true));
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Playable.unity"),"utf8"),originalGraph());
  assert.equal(await readFile(path.join(d.active.activePath,buildPath),"utf8"),buildSettings());
  assert.equal(await readFile(path.join(d.source,buildPath),"utf8"),buildSettings());
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(frame.result.referenceReview.potentialIssues,1);
  assert.deepEqual(report.referenceReview.issueSamples.map(r=>[r.source,r.line,r.status,r.priorPaths]),[
    [buildPath,10,"knownGuidNotIndexed",["Assets/Playable.unity"]]]);
  assert.ok(guide.includes("EditorBuildSettings.asset\":10 [knownGuidNotIndexed; enabled build scene]"));
});

test("Guest recovery preserves opposing RectTransform anchors as a conflict alongside independent Prefab dependency decisions", async t=>{
 const d=await fixture(t,false,false,"opposing-panel");
 const bridge=openRecoveryBridge(t);
 const frame=await bridge.send(recoveryFrame(d));
 assert.equal(frame.event,"complete",JSON.stringify(frame));
 const output=frame.result.output, panel="Assets/Panel.unity";
 const candidate=await readFile(path.join(output,"candidate",panel));
 const local=await readFile(path.join(d.old.activePath,panel)),host=await readFile(path.join(d.active.activePath,panel));
 const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
 const panelConflict=report.semanticReview.unresolved.find(r=>r.path===panel);
 assert.deepEqual([span(local),span(host),span(candidate)],[25,25,25]);
 assert.deepEqual(candidate,host); assert.deepEqual(await readFile(path.join(output,"unmerged-local",panel)),local);
 assert.equal(panelConflict.reason,"property_conflict"); assert.equal(report.requiresUnityReview,true);
 assert.equal(report.prefabDependencyReview.blockedAssetUnits,2); assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

for (const format of ["fbx","obj"]) test(`signed recovery warns when a retained ${format} material remap points to a Host-deleted asset`, async t=>{
  const d=await fixture(t,false,false,format==="obj"?"obj-remap":"model-remap");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  const sidecar=`Assets/Model.${format}.meta`;
  assert.equal(await readFile(path.join(out,"candidate",sidecar),"utf8"),modelMeta(true));
  for (const suffix of ["",".meta"]) await assert.rejects(access(path.join(out,"candidate/Assets/Painted.mat"+suffix)),{code:"ENOENT"});
  assert.equal(await readFile(path.join(d.old.activePath,sidecar),"utf8"),modelMeta(true));
  assert.equal(await readFile(path.join(d.active.activePath,sidecar),"utf8"),modelMeta());
  assert.equal(await readFile(path.join(d.source,sidecar),"utf8"),modelMeta());
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.deepEqual(report.referenceReview.issueSamples.map(r=>[r.source,r.line,r.kind,r.status,r.priorPaths]),[
    [sidecar,10,"modelMaterialRemap","knownGuidNotIndexed",["Assets/Painted.mat"]]]);
  assert.ok(guide.includes(`Model.${format}.meta":10 [knownGuidNotIndexed; ${format==="fbx"?"FBX":"model"} material remap] — previously: "Assets/Painted.mat"`));
});

test("signed material review ignores the old OBJ importer after Guest replaced that sidecar",async t=>{
  const d=await fixture(t,false,false,"obj-importer-replaced");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const output=frame.result.output, file="Assets/Model.obj.meta";
  assert.equal(await readFile(path.join(output,"candidate",file),"utf8"),modelMeta(true).replace("ModelImporter:","DefaultImporter:"));
  const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  assert.equal(report.referenceReview.issueSamples.some(item=>item.source===file),false);
  assert.ok(!report.referenceReview.coverageSamples.some(item=>item.path===file));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

// Only save after the candidate file has been opened for materialization,
// not during an earlier analysis read of the same chunk.
function duringCandidateWrite(t,save) {
  const original=ChunkStore.prototype.read;
  const materialHash=sha256(Buffer.from("local material"));
  let saved=false;
  const hook=t.mock.method(ChunkStore.prototype,"read",async function(...args) {
    const bytes=await original.apply(this,args);
    if (!saved && args[0]===materialHash && this.root.endsWith("temporary-chunks")) {
      const target=path.join(path.dirname(this.root),"candidate/Assets/Local.mat");
      if (await access(target).then(()=>true,()=>false)) {
        await save();
        saved=true;
      }
    }
    return bytes;
  });
  return ()=>{hook.mock.restore();assert.equal(saved,true);};
}

test("Launcher recovery refuses a new Guest asset saved during candidate writes and includes it on retry",async t=>{
  const d=await fixture(t);
  const bridge=openRecoveryBridge(t);
  const file=path.join(d.old.activePath,"Assets/NewScene.unity");
  const restore=duringCandidateWrite(t,()=>writeFile(file,unityText("4")));
  const frame=await bridge.send(recoveryFrame(d));
  restore();
  assert.equal(frame.event,"error");
  assert.equal(frame.error.code,"recovery_source_changed");
  assert.match(frame.error.userMessage,/saved work/i);
  assert.ok(!JSON.stringify(frame).includes(d.root));
  assert.ok(!JSON.stringify(frame).includes("NewScene.unity"));
  assert.deepEqual(await readdir(d.outputParent),[]);
  assert.equal(await readFile(file,"utf8"),unityText("4"));
  const retry=await bridge.send(recoveryFrame(d,"retry"));
  assert.equal(retry.event,"complete");
  assert.equal(await readFile(path.join(retry.result.output,"candidate/Assets/NewScene.unity"),"utf8"),unityText("4"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("late equal-size Scene replacement invalidates a Guest choice, keeps the old review, and allows fresh selection",async t=>{
  const d=await fixture(t,false,false,true);
  const choose=async()=>{
    const {output}=await recoverDetachedSavedWork(d.args);
    const report=await readFile(path.join(output,"recovery-review.json"),"utf8");
    return {output,report,token:JSON.parse(report).sceneChoiceReview.offers[0].token};
  };
  const old=await choose();
  const guest=path.join(d.old.activePath,"Assets/Clash.unity");
  const restore=duringCandidateWrite(t,async()=>{
    const temp=path.join(d.root,"save.tmp");
    await writeFile(temp,unityText("9"));
    await rename(temp,guest);
  });
  const args={...d.args,takeGuestTokens:[old.token]};
  await assert.rejects(recoverDetachedSavedWork(args),{code:"recovery_source_changed"});
  restore();
  assert.deepEqual(await readdir(d.outputParent),[path.basename(old.output)]);
  assert.equal(await readFile(path.join(old.output,"recovery-review.json"),"utf8"),old.report);
  assert.equal(await readFile(guest,"utf8"),unityText("9"));
  assert.equal(await readFile(path.join(d.active.activePath,"Assets/Clash.unity"),"utf8"),unityText("2"));
  await assert.rejects(recoverDetachedSavedWork(args),{code:"stale_recovery_choice"});
  const fresh=await choose();
  assert.notEqual(fresh.token,old.token);
  const {output}=await recoverDetachedSavedWork({...d.args,takeGuestTokens:[fresh.token]});
  assert.equal(await readFile(path.join(output,"candidate/Assets/Clash.unity"),"utf8"),unityText("9"));
  assert.equal(await readFile(path.join(output,"replaced-host/Assets/Clash.unity"),"utf8"),unityText("2"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("generated Unity cache changes during materialization do not invalidate a Guest draft",async t=>{
  const d=await fixture(t);
  const restore=duringCandidateWrite(t,async()=>{
    const dir=path.join(d.old.activePath,"Library");
    await mkdir(dir,{recursive:true});
    await writeFile(path.join(dir,"SessionCache"),"refresh");
  });
  const {output}=await recoverDetachedSavedWork(d.args);
  restore();
  assert.equal(await readFile(path.join(output,"candidate/Assets/Local.mat"),"utf8"),"local material");
  await assert.rejects(access(path.join(output,"candidate/Library/SessionCache")),{code:"ENOENT"});
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("a switched retained descriptor during materialization prevents publishing the recovery report",async t=>{
  const d=await fixture(t);
  const descriptor="ProjectSettings/TeamForgeProject.json";
  const guest=path.join(d.old.activePath,descriptor);
  const newer=await readFile(path.join(d.active.activePath,descriptor));
  const restore=duringCandidateWrite(t,()=>writeFile(guest,newer));
  await assert.rejects(recoverDetachedSavedWork(d.args),{code:"recovery_source_changed"});
  restore();
  assert.deepEqual(await readdir(d.outputParent),[]);
  assert.deepEqual(await readFile(guest),newer);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("a Guest save while the final signed Active is being validated blocks report publication",async t=>{
  const d=await fixture(t);
  const guest=path.join(d.old.activePath,"Assets/SavedDuringActiveValidation.unity");
  const original=ManagedProjectStore.prototype.validatedCurrent;
  let calls=0, saved=false;
  t.mock.method(ManagedProjectStore.prototype,"validatedCurrent",async function(...args) {
    calls++;
    if (calls===2) {
      const outputs=await readdir(d.outputParent);
      assert.equal(outputs.length,1);
      await access(path.join(d.outputParent,outputs[0],"recovery-review.pending.json"));
      await writeFile(guest,unityText("5"));
      saved=true;
    }
    return original.apply(this,args);
  });
  await assert.rejects(recoverDetachedSavedWork(d.args),{code:"recovery_source_changed"});
  assert.equal(saved,true);
  assert.equal(await readFile(guest,"utf8"),unityText("5"));
  assert.deepEqual(await readdir(d.outputParent),[]);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("an Active pointer removed after full validation blocks publishing the detached report",async t=>{
  const d=await fixture(t);
  const moved=path.join(d.root,"concurrent-pointer.json");
  const original=ManagedProjectStore.prototype.validatedCurrent;
  let calls=0;
  t.mock.method(ManagedProjectStore.prototype,"validatedCurrent",async function(...args) {
    const current=await original.apply(this,args);
    if (++calls===2) await rename(d.managed.currentPath,moved);
    return current;
  });
  await assert.rejects(recoverDetachedSavedWork(d.args),{code:"recovery_current_changed"});
  await assert.rejects(access(d.managed.currentPath),{code:"ENOENT"});
  assert.deepEqual(await readFile(moved),d.pointer);
  assert.deepEqual(await readdir(d.outputParent),[]);
});

test("cancel at the final Active pointer read never publishes a detached report and a fresh attempt still works", async t => {
  const d = await fixture(t);
  const original = ManagedProjectStore.prototype.current;
  const controller = new AbortController();
  const abortReason = new Error("owner cancelled at last pointer read");
  let cancellationReached = false;
  let validationCount = 0;
  let finalSignedActiveChecked = false;
  const validate = ManagedProjectStore.prototype.validatedCurrent;
  t.mock.method(ManagedProjectStore.prototype, "validatedCurrent", async function (...args) {
    const result = await validate.apply(this, args);
    if (++validationCount === 2) finalSignedActiveChecked = true;
    return result;
  });
  t.mock.method(ManagedProjectStore.prototype, "current", async function (...args) {
    const current = await original.apply(this, args);
    if (!finalSignedActiveChecked || cancellationReached) return current;
    const outputs = await readdir(d.outputParent);
    if (outputs.length !== 1) return current;
    const pending = path.join(d.outputParent, outputs[0], "recovery-review.pending.json");
    if (!(await access(pending).then(() => true, () => false))) return current;
    // The complete signed Active and saved source checks preceded this pointer read.
    cancellationReached = true;
    controller.abort(abortReason);
    return current;
  });
  await assert.rejects(recoverDetachedSavedWork({ ...d.args, signal: controller.signal }), { code: "download_cancelled" });
  assert.equal(cancellationReached, true);
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.equal(await readFile(path.join(d.old.activePath, "Assets/Local.mat"), "utf8"), "local material");
  const retry = await recoverDetachedSavedWork(d.args);
  assert.equal(retry.state, "unvalidated_recovery_candidate");
  assert.equal(await readFile(path.join(retry.output, "candidate/Assets/Local.mat"), "utf8"), "local material");
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
});

test("a newly created Guest Scene keeps its asset and GUID together under different TagManager meanings",async t=>{
  for (const mode of ["layer","tag","default","stable","opaque"]) {
    const d=await fixture(t,false,false,"new-scene-"+mode);
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const {output,semanticMerged}=frame.result, accept=mode==="default" || mode==="stable";
    const scene="Assets/New.unity",paths=[scene,scene+".meta"];
    const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
    assert.equal(semanticMerged,0);
    for(const file of paths) {
      assert.equal(report.applied.some(row=>row.path===file),accept,mode+" "+file);
      assert.equal(report.conflicts.some(row=>row.path===file),!accept,mode+" "+file);
      const original=await readFile(path.join(d.old.activePath,file));
      assert.deepEqual(await readFile(path.join(output,accept?"candidate":"unmerged-local",file)),original);
      await assert.rejects(access(path.join(output,accept?"unmerged-local":"candidate",file)),{code:"ENOENT"});
      await assert.rejects(access(path.join(d.active.activePath,file)),{code:"ENOENT"});
    }
    assert.deepEqual(await readFile(path.join(output,"candidate",tagManager)),await readFile(path.join(d.active.activePath,tagManager)));
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("withholding a Guest Prefab layer also retains changed Scenes through unchanged nested Prefabs",async t=>{
  for(const mode of ["layer","tag","name","stable"]) {
    const d=await fixture(t,false,false,"source-settings-"+mode);
    const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
    assert.equal(frame.event,"complete",JSON.stringify(frame));
    const {output}=frame.result, pass=["name","stable"].includes(mode);
    const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
    for(const file of ["Assets/Root.prefab","Assets/Room.unity"]) {
      assert.equal(report.applied.some(r=>r.path===file),pass,mode+" "+file);
      assert.equal(report.conflicts.some(r=>r.path===file),!pass);
      for(const suffix of ["",".meta"]) {
        const f=file+suffix;
        assert.deepEqual(await readFile(path.join(output,"candidate",f)),await readFile(path.join(pass?d.old.activePath:d.active.activePath,f)));
        if(!pass) assert.deepEqual(await readFile(path.join(output,"unmerged-local",f)),await readFile(path.join(d.old.activePath,f)));
      }
    }
    if(!pass) assert.ok(report.prefabDependencyReview.samples.some(r=>r.reason==="guest_prefab_source_withheld" &&
      r.dependentPath==="Assets/Room.unity" && r.dependencyDepth===2));
    assert.equal(await readFile(path.join(output,"candidate/Assets/Solo.prefab"),"utf8"),ordinaryRoom("Independent"));
    assert.equal(await readFile(path.join(output,"candidate/Assets/Wrapper.prefab"),"utf8"),prefabVariant());
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

for (const modelFormat of ["fbx","obj"]) test(`${modelFormat} model Prefab instances retain opposing edits across importer and model changes`,async t=>{
  const d=await fixture(t,false,false,`${modelFormat}-model-sources`);
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const grab=(dir,name)=>readFile(path.join(dir,"Assets",name),"utf8");
  const keep=path.join(out,"candidate"), local=path.join(out,"unmerged-local");
  const track=x=>prefabRoom(x,"0","6".repeat(32));
  assert.equal(await grab(keep,"Track.unity"),track("0"));
  assert.equal(await grab(local,"Track.unity"),track("7"));
  assert.equal(await grab(local,"Track.unity.meta"),meta("7"));
  assert.equal(await grab(keep,`Vehicle.${modelFormat}.meta`),modelMeta(true));
  assert.equal(await grab(keep,`Car.${modelFormat}`),modelPayload(modelFormat,2));
  assert.equal(await grab(local,`Car.${modelFormat}`),modelPayload(modelFormat,3));
  assert.equal(await grab(keep,"Garage.unity"),prefabRoom("0","3","5".repeat(32)));
  assert.equal(await grab(keep,"Practice.unity"),unityText("7"));
  assert.equal(await grab(d.old.activePath,"Track.unity"),track("7"));
  assert.equal(await grab(d.active.activePath,"Track.unity"),track("0"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  assert.ok(report.prefabDependencyReview.samples.some(s=>s.sourcePaths.includes(`Assets/Vehicle.${modelFormat}`)&&s.dependencyDepth===2));
  assert.ok(report.prefabDependencyReview.samples.some(s=>s.sourcePaths.includes(`Assets/Car.${modelFormat}`)&&s.reason==="guest_prefab_source_changed"));
});

for (const variant of ["annotated-variant","wrapped-variant-fileid","wrapped-variant-guid"]) test(variant+" source keeps opposing Scene edits out of the detached candidate", async t => {
  const d=await fixture(t,false,false,variant);
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const output=frame.result.output;
  const get=(dir,file)=>readFile(path.join(dir,"Assets",file),"utf8");
  const keep=path.join(output,"candidate"), local=path.join(output,"unmerged-local");
  const guest=x=>prefabRoom(x,"0","4".repeat(32));
  assert.equal(await get(keep,"GuestScene.unity"),guest("0"));
  assert.equal(await get(local,"GuestScene.unity"),guest("3"));
  assert.equal(await get(local,"GuestScene.unity.meta"),meta("6"));
  assert.equal(await get(keep,"HostRoot.prefab"),await get(d.active.activePath,"HostRoot.prefab"));
  assert.equal(await get(keep,"HostVariant.prefab"),await get(d.active.activePath,"HostVariant.prefab"));
  assert.equal(await get(keep,"Independent.unity"),unityText("7"));
  assert.equal(await get(d.old.activePath,"GuestScene.unity"),guest("3"));
  assert.equal(await get(d.active.activePath,"GuestScene.unity"),guest("0"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  assert.ok(report.prefabDependencyReview.samples.some(s=>s.dependentPath==="Assets/GuestScene.unity" && s.dependencyDepth===2));
});

const refPath="Assets/Link/Runtime.asmref";
test("Guest assembly reference flags precisely the removed signed assembly in detached recovery",async t=>{
  const d=await fixture(t,false,false,"assembly-ref");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const review=report.referenceReview;
  assert.deepEqual(review.issueSamples.filter(r=>r.source===refPath).map(r=>[r.kind,r.status,r.line,r.priorPaths]),[
    ["assemblyDefinitionReference","knownGuidNotIndexed",2,["Assets/Code/Old.asmdef"]]]);
  assert.equal(review.counts.assemblyGuidPresent,1);
  assert.ok(review.coverageSamples.some(r=>r.path==="Assets/Named/Named.asmref" && r.state==="unsupported_text"));
  assert.ok(review.coverageSamples.some(r=>r.path==="Assets/Ambiguous/Broken.asmref" && r.state==="unsupported_text"));
  assert.ok(review.unverifiedSamples.some(r=>r.source==="Assets/Wrong/Wrong.asmref" && r.status==="targetPayloadUnverified"));
  assert.equal(review.potentialIssues,1);
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.ok(guide.includes("Runtime.asmref\":2 [knownGuidNotIndexed; assembly definition reference]"));
  assert.ok(guide.includes("Assets/Code/Old.asmdef"));
  assert.deepEqual(await readFile(path.join(out,"candidate",refPath)),await readFile(path.join(d.old.activePath,refPath)));
  assert.deepEqual(await readFile(path.join(d.active.activePath,refPath)),await readFile(path.join(d.source,refPath)));
  assert.ok((await readFile(path.join(d.old.activePath,"Assets/Code/Old.asmdef"),"utf8")).includes("Old"));
  await assert.rejects(access(path.join(out,"candidate/Assets/Code/Old.asmdef")),{code:"ENOENT"});
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(report.requiresUnityReview,true);
});

const asmPath="Assets/Feature/Feature.asmdef";
test("signed detached recovery locates Guest assembly dependency removed by Host",async t=>{
  const d=await fixture(t,false,false,"assembly-def");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const review=report.referenceReview;
  assert.deepEqual(review.issueSamples.filter(r=>r.source===asmPath).map(r=>[r.kind,r.status,r.line,r.priorPaths]),
    [["assemblyDefinitionReference","knownGuidNotIndexed",4,["Assets/Code/Old.asmdef"]]]);
  assert.equal(review.counts.assemblyGuidPresent,3);
  assert.ok((await readFile(path.join(out,"recovery-review.txt"),"utf8")).includes('Feature.asmdef":4 [knownGuidNotIndexed; assembly definition reference]'));
  assert.deepEqual(await readFile(path.join(out,"candidate",asmPath)),await readFile(path.join(d.old.activePath,asmPath)));
  assert.deepEqual(await readFile(path.join(d.active.activePath,asmPath)),await readFile(path.join(d.source,asmPath)));
  await assert.rejects(access(path.join(out,"candidate/Assets/Code/Old.asmdef")),{code:"ENOENT"});
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(report.requiresUnityReview,true);
});

test("signed recovery locates a wrapped Unity asset reference removed by the Host",async t=>{
  const d=await fixture(t,false,false,"references");
  const asset="Assets/Guest.asset", guest=path.join(d.old.activePath,asset);
  const lines=["%YAML 1.1","%TAG !u! tag:unity3d.com,2011:","--- !u!114 &11400000","MonoBehaviour:",
    "  m_Name: Guest","  m_Target: {fileID: 9223372036854775807, guid: "+"1".repeat(32)+",","    type: 2}",
    "  m_Keep: {fileID: 9223372036854775807,","    guid: "+"2".repeat(32)+", type: 2}",""];
  const bytes=Buffer.from(lines.join("\r\n"));
  await writeFile(guest,bytes);
  await writeFile(guest+".meta",meta("7"));
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const rows=report.referenceReview.issueSamples.filter(r=>r.source===asset);
  assert.deepEqual(rows.map(r=>[r.line,r.fileId,r.status,r.priorPaths]),[[6,"9223372036854775807","knownGuidNotIndexed",["Assets/Gone.asset"]]]);
  assert.equal(report.referenceReview.counts.externalAnchorPresent,2);
  assert.deepEqual(await readFile(path.join(out,"candidate",asset)),bytes);
  assert.deepEqual(await readFile(guest),bytes);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  await assert.rejects(access(path.join(d.active.activePath,asset)),{code:"ENOENT"});
  await assert.rejects(access(path.join(out,"candidate/Assets/Gone.asset")),{code:"ENOENT"});
});

const inputPath="Assets/Player.inputactions", inputKey="com.unity.input.settings.actions", inputGuid="dc".repeat(16);
const configSettings=()=>buildSettings().replace("  m_configObjects: {}",
  ["  m_configObjects:", "    "+inputKey+": {fileID: -944628639613478452, guid: "+inputGuid+",","      type: 3}"].join("\n"));
test("signed recovery identifies a deleted project-wide Input Actions config asset",async t=>{
  const d=await fixture(t,false,false,"build-config");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const rows=report.referenceReview.issueSamples.filter(r=>r.source===buildPath);
  assert.deepEqual(rows.map(r=>[r.line,r.kind,r.configKey,r.fileId,r.status,r.priorPaths]),
    [[9,"buildConfigObject",inputKey,"-944628639613478452","knownGuidNotIndexed",[inputPath]]]);
  assert.ok((await readFile(path.join(out,"recovery-review.txt"),"utf8")).includes(inputKey));
  assert.equal(await readFile(path.join(out,"candidate",buildPath),"utf8"),configSettings());
  assert.equal(await readFile(path.join(d.old.activePath,buildPath),"utf8"),configSettings());
  assert.equal(await readFile(path.join(d.active.activePath,buildPath),"utf8"),buildSettings());
  assert.equal(await readFile(path.join(d.old.activePath,inputPath),"utf8"),'{"name":"Controls","maps":[]}');
  await assert.rejects(access(path.join(out,"candidate",inputPath)),{code:"ENOENT"});
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(report.requiresUnityReview,true);
});

test("signed offline recovery distinguishes an enabled Scene's former path from the GUID-resolved current path", async t=>{
  const d=await fixture(t,false,false,"build-scene-moved");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const review=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8")).referenceReview;
  const rows=review.buildScenePathReview.samples.filter(r=>r.source===buildPath);
  assert.deepEqual(rows.map(r=>[r.line,r.kind,r.status,r.declaredPath,r.target]),[
    [10,"enabledBuildScene","buildScenePathMismatch","Assets/Playable.unity","Assets/Renamed.unity"]]);
  assert.equal(review.counts.buildSceneGuidPresent,1);
  assert.equal(review.potentialIssues,0);
  assert.equal(review.buildScenePathReview.mismatchCount,1);
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.ok(guide.includes('saved path: "Assets/Playable.unity"; GUID resolves to: "Assets/Renamed.unity"'));
  assert.equal(rows[0].declaredPathOccupiedByDifferentGuid,undefined);
  assert.ok(!guide.includes("saved path is now occupied by a different Scene GUID"));
  assert.equal(await readFile(path.join(out,"candidate",buildPath),"utf8"),buildSettings(true));
  assert.equal(await readFile(path.join(out,"candidate/Assets/Renamed.unity"),"utf8"),originalGraph());
  await assert.rejects(access(path.join(out,"candidate/Assets/Playable.unity")),{code:"ENOENT"});
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

for(const variant of ["same","disabled","quoted"]) test("signed build scene path comparison "+variant+" control", async t=>{
  const d=await fixture(t,false,false,"build-scene-"+variant);
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const report=JSON.parse(await readFile(path.join(frame.result.output,"recovery-review.json"),"utf8"));
  assert.equal(report.referenceReview.buildScenePathReview.mismatchCount,0);
  assert.equal(report.referenceReview.counts.buildSceneGuidPresent,variant==="disabled"?0:1);
  assert.ok(!report.referenceReview.issueSamples.some(row=>row.source===buildPath));
  assert.deepEqual(await readFile(path.join(frame.result.output,"candidate",buildPath)),await readFile(path.join(d.old.activePath,buildPath)));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("signed offline recovery warns when a moved Build Scene's saved path belongs to a different Scene", async t=>{
  const d=await fixture(t,false,false,"build-scene-reoccupied");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  assert.equal(await readFile(path.join(out,"candidate/Assets/Renamed.unity"),"utf8"),originalGraph());
  assert.equal(await readFile(path.join(out,"candidate/Assets/Renamed.unity.meta"),"utf8"),meta("e"));
  assert.equal(await readFile(path.join(out,"candidate/Assets/Playable.unity"),"utf8"),newGraph());
  assert.equal(await readFile(path.join(out,"candidate/Assets/Playable.unity.meta"),"utf8"),meta("d"));
  assert.equal(await readFile(path.join(out,"candidate",buildPath),"utf8"),buildSettings(true));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  const review=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8")).referenceReview;
  assert.equal(review.counts.buildSceneGuidPresent,1);
  assert.equal(review.potentialIssues,0);
  assert.equal(review.buildScenePathReview.mismatchCount,1);
  const row=review.buildScenePathReview.samples.find(r=>r.source===buildPath);
  assert.equal(row.declaredPathOccupiedByDifferentGuid,true);
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.ok(guide.includes("saved path is now occupied by a different Scene GUID"));
});


test("signed recovery reports two independently added Unity assembly declarations without rewriting either",async t=>{
  const d=await fixture(t,false,false,"assembly-name-collision");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const review=report.referenceReview.assemblyNameReview;
  assert.equal(review.duplicateNames,1);
  const [{name,definitionCount,paths}]=review.samples;
  assert.equal(name,"World.Runtime"); assert.equal(definitionCount,2);
  const expected=["Assets/Guest/Guest.asmdef","Assets/Host/Host.asmdef"];
  assert.deepEqual([...paths].sort(),expected);
  for (const [index,root] of [d.old.activePath,d.source].entries()) {
    for (const ext of ["",".meta"]) assert.deepEqual(await readFile(path.join(out,"candidate",expected[index]+ext)),await readFile(path.join(root,expected[index]+ext)));
    await assert.rejects(access(path.join(root,expected[1-index])),{code:"ENOENT"});
  }
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.ok(guide.includes("DUPLICATE ASSEMBLY NAMES")); assert.ok(guide.includes('"World.Runtime"'));
  assert.ok(expected.every(p=>guide.includes(p)));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(report.requiresUnityReview,true);
});

test("signed recovery identifies a three-assembly dependency cycle introduced only by combining Host and Guest",async t=>{
  const d=await fixture(t,false,false,"assembly-cycle");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const r=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const paths=["Alpha","Bravo","Charlie"].map(n=>"Assets/"+n+"/"+n+".asmdef");
  const refs=async(root,p)=>JSON.parse(await readFile(path.join(root,p),"utf8")).references;
  for(const [i,p] of paths.entries()){
    const next=["2","3","1"][i];
    assert.deepEqual(await refs(path.join(out,"candidate"),p),["GUID:"+next.repeat(32)]);
    assert.deepEqual(await refs(d.source,p),i===2?[]:["GUID:"+next.repeat(32)]);
    assert.deepEqual(await refs(d.old.activePath,p),i===0?[]:["GUID:"+next.repeat(32)]);
  }
  assert.equal(r.referenceReview.counts.assemblyGuidPresent,3);
  assert.deepEqual(r.referenceReview.assemblyCycleReview,{groupCount:1,samples:[{definitionCount:3,paths}],omittedSamples:0});
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.ok(guide.includes("CIRCULAR ASSEMBLY REFERENCES")); assert.ok(paths.every(p=>guide.includes(p)));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(r.requiresUnityReview,true);
});

test("signed Guest recovery combines ordinary BoxCollider Inspector edits in a draft, retaining conflicting Sphere copies",async t=>{
  const d=await fixture(t,false,false,"collider-inspector");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  assert.equal(frame.result.semanticMerged,2);
  const output=frame.result.output, report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(x=>x.path),["Assets/Enabled.unity","Assets/Shape.unity"]);
  assert.deepEqual(report.semanticReview.unresolved,[{path:"Assets/Overlap.unity",reason:"property_conflict"}]);
  assert.equal(report.requiresUnityReview,true);
  const read=(dir,name)=>readFile(path.join(dir,"Assets",name+".unity"),"utf8");
  assert.equal(await read(path.join(output,"candidate"),"Enabled"),colliderScene("Sphere","-0.5","4").replace("m_Enabled: 1","m_Enabled: 0"));
  assert.equal(await read(d.old.activePath,"Enabled"),colliderScene("Sphere").replace("m_Enabled: 1","m_Enabled: 0"));
  for(const root of [d.source,d.active.activePath]) assert.equal(await read(root,"Enabled"),colliderScene("Sphere","-0.5","4"));
  assert.equal(await read(path.join(output,"candidate"),"Shape"),colliderScene("Box","-0.25","8"));
  assert.equal(await read(d.old.activePath,"Shape"),colliderScene("Box","-0.25"));
  for(const root of [d.source,d.active.activePath]) assert.equal(await read(root,"Shape"),colliderScene("Box","0","8"));
  assert.equal(await read(path.join(output,"candidate"),"Overlap"),colliderScene("Sphere","0","3"));
  assert.equal(await read(path.join(output,"unmerged-local"),"Overlap"),colliderScene("Sphere","0","2"));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

for(const [withCamera,range] of [[false,false],[true,false],[true,true]]) test("signed Guest draft carries a native point Light checkbox and peer "+(range?"range":"brightness")+" without replacing either donor"+(withCamera?" with an unchanged Camera":""),async t=>{
  const scene=(...args)=>withCamera?withSpectatorCamera(pointLightScene(...args)):pointLightScene(...args);
  const edited=enabled=>range?scene(enabled).replace("m_Range: 10","m_Range: 15.75"):scene(enabled,"3.75");
  const base=scene(), guest=scene("0"), host=edited("1");
  const d=await fixture(t,false,false,false,{prefab:prefabSource(),prefabMeta:meta("8"),base,sceneMeta:meta("4"),guest,host});
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output, report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(x=>[x.path,x.kind]),[["Assets/Instance.unity","properties"]]);
  assert.equal(report.requiresUnityReview,true);
  for(const [root,expected] of [[path.join(out,"candidate"),edited("0")],[d.old.activePath,guest],[d.active.activePath,host],[d.source,host]])
    assert.equal(await readFile(path.join(root,"Assets/Instance.unity"),"utf8"),expected);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

for (const edit of ["size","near clip","far clip","peer object rename"]) test("signed orthographic Camera "+edit+" draft preserves both donors, source Prefab and Active pointer",async t=>{
  const edited=enabled=>edit==="peer object rename"?orthoCameraScene(enabled).replace("m_Name: View","m_Name: Closeup"):
    edit==="size"?orthoCameraScene(enabled,"8.75"):
    edit==="near clip"?orthoCameraScene(enabled).replace("near clip plane: 0.3","near clip plane: 1.25"):
    orthoCameraScene(enabled).replace("far clip plane: 1000","far clip plane: 128.5");
  const base=orthoCameraScene(), guest=orthoCameraScene("0"), host=edited("1");
  const prefab=prefabSource(),sceneMeta=meta("4");
  const d=await fixture(t,false,false,false,{prefab,prefabMeta:meta("8"),base,sceneMeta,guest,host});
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output,report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(x=>[x.path,x.kind]),[["Assets/Instance.unity","properties"]]);
  assert.equal(report.requiresUnityReview,true);
  for(const [root,expected] of [[path.join(out,"candidate"),edited("0")],[d.old.activePath,guest],[d.active.activePath,host],[d.source,host]]){
    assert.equal(await readFile(path.join(root,"Assets/Instance.unity"),"utf8"),expected);
    assert.equal(await readFile(path.join(root,"Assets/Instance.unity.meta"),"utf8"),sceneMeta);
    assert.equal(await readFile(path.join(root,"Assets/Source.prefab"),"utf8"),prefab);
  }
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("signed Guest draft rescues disjoint native Collider overrides on one placed Prefab only", async t=>{
  const d=await fixture(t,false,false,"placed-collider");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  assert.equal(frame.result.semanticMerged,2);
  const candidate=path.join(frame.result.output,"candidate");
  const report=JSON.parse(await readFile(path.join(frame.result.output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(x=>[x.path,x.kind]),[["Assets/Instance.unity","prefab_overrides"],["Assets/Reverted.unity","prefab_overrides"]]);
  assert.deepEqual(report.semanticReview.unresolved,[{path:"Assets/Competing.unity",reason:"prefab_override_conflict"}]);
  for(const [root,field,value] of [[candidate,"m_Size.x","9"],[path.join(frame.result.output,"unmerged-local"),"m_Size.y","8"]])
    assert.equal(await readFile(path.join(root,"Assets/Competing.unity"),"utf8"),instanceScene([overrideRow("12",field,value)]));
  const geometry=[overrideRow("12","m_Center.x","2"),overrideRow("12","m_Size.z","5")];
  const hostRows=[overrideRow("12","m_Enabled","0"),...geometry];
  for(const [root,rows] of [[candidate,geometry],[d.old.activePath,[]],[d.active.activePath,hostRows],[d.source,hostRows]])
    assert.equal(await readFile(path.join(root,"Assets/Reverted.unity"),"utf8"),instanceScene(rows));
  assert.equal(report.requiresUnityReview,true);
  const center=overrideRow("12","m_Center.x","-1.25"),size=overrideRow("12","m_Size.y","4");
  for(const [root,rows] of [[candidate,[size,center]],[d.old.activePath,[center]],[d.active.activePath,[size]],[d.source,[size]]]){
    assert.equal(await readFile(path.join(root,"Assets/Instance.unity"),"utf8"),instanceScene(rows));
    assert.equal(await readFile(path.join(root,"Assets/Source.prefab"),"utf8"),colliderPrefab("Box"));
  }
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

// Called by the existing native EditMode lane. The three independent scenes
// are Editor saves of the SAME Scene (same meta), never generated YAML.
const nativeColliderFixture = process.env.TEAMFORGE_CI_COLLIDER_RECOVERY;
test("Editor-authored native Inspector signed draft", {skip:!nativeColliderFixture}, async t=>{
  assert.match(nativeColliderFixture,/^__TeamForge(?:(?:Scene)?Collider|SceneLight)Recovery_[a-f0-9]{32}$/u);
  const dir=path.join("Library",nativeColliderFixture);
  for (const parent of ["Library",dir]) assert.ok((await fs.lstat(parent)).isDirectory());
  async function donor(name) {
    const file=path.join(dir,name), stat=await fs.lstat(file);
    assert.ok(stat.isFile() && stat.size>0 && stat.size<=1024*1024);
    return readFile(file);
  }
  const [prefab,prefabMeta,base,sceneMeta,guest,host]=await Promise.all(
    ["Source.prefab","Source.prefab.meta","Base.unity","Instance.unity.meta","Guest.unity","Host.unity"].map(donor));
  assert.notDeepEqual(guest,base); assert.notDeepEqual(host,base); assert.notDeepEqual(guest,host);
  const d=await fixture(t,false,false,false,{prefab,prefabMeta,base,sceneMeta,guest,host});
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const {output}=frame.result;
  const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.merged.map(x=>[x.path,x.kind]),[["Assets/Instance.unity",nativeColliderFixture.startsWith("__TeamForgeScene") ? "properties" : "prefab_overrides"]]);
  assert.equal(report.requiresUnityReview,true);
  const candidate=path.join(output,"candidate");
  for (const root of [candidate,d.old.activePath,d.active.activePath,d.source]) {
    assert.deepEqual(await readFile(path.join(root,"Assets/Source.prefab")),prefab);
    assert.deepEqual(await readFile(path.join(root,"Assets/Instance.unity.meta")),sceneMeta);
  }
  for(const [root,expected] of [[d.old.activePath,guest],[d.active.activePath,host],[d.source,host]])
    assert.deepEqual(await readFile(path.join(root,"Assets/Instance.unity")),expected);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  const bytes=await readFile(path.join(candidate,"Assets/Instance.unity"));
  assert.notDeepEqual(bytes,guest); assert.notDeepEqual(bytes,host);
  await writeFile(path.join(dir,"Candidate.unity"),bytes,{flag:"wx"});
});

for (const [key,a,b,c] of [["field of view","60","72","48"],["near clip plane","0.3","1.25","2.5"],["far clip plane","1000","128.5","250"]])
  test(`signed perspective conflict preserves both ${key} edits without switching the Active pointer`,async t=>{
  const scene=value=>orthoCameraScene().replaceAll("orthographic: 1","orthographic: 0")
    .replaceAll("  field of view: 60","  m_projectionMatrixMode: 1\n  field of view: 60")
    .replace(key+": "+a,key+": "+value);
  const base=scene(a),guest=scene(b),host=scene(c),prefab=prefabSource(),sceneMeta=meta("4");
  const d=await fixture(t,false,false,false,{prefab,prefabMeta:meta("8"),base,sceneMeta,guest,host});
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output,report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.semanticReview.unresolved,[{path:"Assets/Instance.unity",reason:"property_conflict"}]);
  assert.equal(report.requiresUnityReview,true);
  for(const [root,expected] of [[path.join(out,"candidate"),host],[path.join(out,"unmerged-local"),guest],
    [d.old.activePath,guest],[d.active.activePath,host],[d.source,host]])
    assert.equal(await readFile(path.join(root,"Assets/Instance.unity"),"utf8"),expected);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});
