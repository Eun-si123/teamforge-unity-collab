import assert from "node:assert/strict";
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

import { unityText, objectText, sceneGraphText, prefabGuid, prefabSource, overrideRow, instanceScene } from "./recovery-unity-text-fixture.mjs";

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
const invalidPrefabBinding = (x="0",y="0") => prefabRoom(x,y).replace(
  "m_CorrespondingSourceObject: {fileID: 11","m_CorrespondingSourceObject: {fileID: 10");
const prefabVariant = (x="0",y="0") => {
  const text=prefabRoom(x,y);
  return text.slice(0,text.indexOf("--- !u!1660057539"));
};

const meta = guid => "fileFormatVersion: 2\nguid: " + guid.repeat(32) + "\n";
const tagManagerPath = "ProjectSettings/TagManager.asset";
const layerScenePath = "Assets/Layers.unity";
const layers = (name,other="") => [
  "%YAML 1.1", "%TAG !u! tag:unity3d.com,2011:", "--- !u!78 &1", "TagManager:",
  "  serializedVersion: 2", "  tags: []", "  layers:",
  ...Array.from({length:32},(_,i)=>"  - "+({0:"Default",1:"TransparentFX",2:"Ignore Raycast",4:"Water",5:"UI",8:other,9:name}[i]??"")),
  "  m_SortingLayers:", "  - name: Default", "    uniqueID: 0", "",
].join("\n");
const sceneLayer = (name, layer) => unityText("0","0",name).replace(
  "  m_Name: "+name, "  m_Layer: "+layer+"\n  m_Name: "+name);
// An unchanged GameObject uses the same layer and a neighboring 64-bit ID.
// It must not inherit the first object's Guest attribution.
const layeredPair = (name,layer) => sceneLayer(name,layer) +
  sceneLayer("Unchanged",9).split("\n").slice(2).join("\n")
    .replaceAll("9223372036854775807","9223372036854775805").replaceAll("9223372036854775806","9223372036854775804");
const tagSettings = names => layers("").replace("  tags: []", names.length ?
  "  tags:\n"+names.map(name=>"  - "+name).join("\n") : "  tags: []");
const tagScene = (name, value) => unityText("0","0",name).replace(
  "  m_Name: "+name, "  m_TagString: "+value+"\n  m_Name: "+name);
const taggedRoot = (id, transform, name, tag) => objectText(id,transform,name)
  .replace("  m_Name: "+name,"  m_TagString: "+tag+"\n  m_Name: "+name);
const structuralTagScene = (existing,extra) => sceneGraphText(
  [taggedRoot("10","11","Original",existing),
    ...(extra==="Host" ? [taggedRoot("20","21","Host","Untagged")] : []),
    ...(extra==="Guest" ? [taggedRoot("30","31","Guest","Loot")] : [])],
  ["11",...(extra==="Host"?["21"]:extra==="Guest"?["31"]:[])]);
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

async function fixture(t, extra = false, guidCases = false, semantic = false) {
  const layerChoice = semantic === "layer-slot-choice";
  const layerReuse = semantic === "layer-slot-reuse";
  const layerSameName = semantic === "layer-slot-unchanged";
  const quotedTagControl = semantic === "tag-removal-ambiguous";
  const duplicateTagControl = semantic === "tag-removal-duplicate";
  const missingTagSettings = semantic === "tag-removal-settings-deleted";
  if (quotedTagControl || duplicateTagControl || missingTagSettings) semantic = "tag-removal";
  const layerClash = semantic === "layer-slot-clash";
  const layerMerge = semantic === "layer-slot-merged" || layerSameName || layerClash;
  if (layerChoice || layerReuse || layerMerge) semantic = "layer-slot";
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
        "Assets/HostVariant.prefab":prefabRoom(), "Assets/HostVariant.prefab.meta":meta("4"),
        "Assets/GuestVariant.prefab":prefabRoom("0","0","9".repeat(32)), "Assets/GuestVariant.prefab.meta":meta("5"),
        "Assets/GuestScene.unity":prefabRoom("0","0","4".repeat(32)), "Assets/GuestScene.unity.meta":meta("6"),
        "Assets/HostScene.unity":prefabRoom("0","0","5".repeat(32)), "Assets/HostScene.unity.meta":meta("7"),
        "Assets/GuestSecondScene.unity":prefabRoom("0","0","5".repeat(32)), "Assets/GuestSecondScene.unity.meta":meta("2"),
        "Assets/Independent.unity":unityText(), "Assets/Independent.unity.meta":meta("3"),
      } : semantic === "prefab-dependencies" ? {
        "Assets/HostSource.prefab":prefabSource(), "Assets/HostSource.prefab.meta":meta("8"),
        "Assets/GuestSource.prefab":prefabSource(), "Assets/GuestSource.prefab.meta":meta("9"),
        "Assets/GuestInstance.unity":prefabRoom(), "Assets/GuestInstance.unity.meta":meta("4"),
        "Assets/HostInstance.unity":prefabRoom("0","0","9".repeat(32)), "Assets/HostInstance.unity.meta":meta("5"),
        "Assets/GuestVariant.prefab":prefabRoom("0","0","9".repeat(32)), "Assets/GuestVariant.prefab.meta":meta("7"),
        "Assets/VariantInstance.unity":prefabRoom("0","0","7".repeat(32)), "Assets/VariantInstance.unity.meta":meta("6"),
        "Assets/Stable.prefab":prefabSource(), "Assets/Stable.prefab.meta":meta("2"),
        "Assets/Independent.unity":prefabRoom("0","0","2".repeat(32)), "Assets/Independent.unity.meta":meta("3"),
      } : semantic === "prefab-overrides" ? {
        "Assets/Source.prefab":prefabSource(), "Assets/Source.prefab.meta":meta("8"),
        "Assets/Changing.prefab":prefabSource(), "Assets/Changing.prefab.meta":meta("9"),
        "Assets/Instance.unity":prefabRoom(), "Assets/Instance.unity.meta":meta("4"),
        "Assets/InvalidBinding.unity":invalidPrefabBinding(), "Assets/InvalidBinding.unity.meta":meta("7"),
        "Assets/Variant.prefab":prefabVariant(), "Assets/Variant.prefab.meta":meta("5"),
        "Assets/ChangedSource.unity":prefabRoom("0","0","9".repeat(32)), "Assets/ChangedSource.unity.meta":meta("6"),
      } : semantic === "tag-removal" ? {
        "Assets/GuestTagged.unity":tagScene("Fixture","Untagged"), "Assets/GuestTagged.unity.meta":meta("4"),
        "Assets/SharedTagged.unity":tagScene("Fixture","Untagged"), "Assets/SharedTagged.unity.meta":meta("5"),
        "Assets/GuestStableTag.unity":tagScene("Fixture","Untagged"), "Assets/GuestStableTag.unity.meta":meta("6"),
        "Assets/RootTagged.unity":structuralTagScene("Untagged"), "Assets/RootTagged.unity.meta":meta("8"),
        "Assets/HostTagged.unity":tagScene("Fixture","Untagged"), "Assets/HostTagged.unity.meta":meta("7"),
      } : semantic === "layer-slot" ? {
        [layerScenePath]: layerMerge ? layeredPair("Fixture",0) : sceneLayer("Fixture",9), [layerScenePath+".meta"]: meta("4"),
        "Assets/LayerUnchanged.unity": sceneLayer("Other",9), "Assets/LayerUnchanged.unity.meta": meta("5"),
        "Assets/DefaultLayer.unity": sceneLayer("Control",0), "Assets/DefaultLayer.unity.meta": meta("6"),
      } : semantic === "model-remap" ? {
        "Assets/Model.fbx": "test importer payload",
        "Assets/Model.fbx.meta": modelMeta(),
        "Assets/Painted.mat": "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  m_Name: Paint\n",
        "Assets/Painted.mat.meta": meta("1"),
      } : semantic === "references" ? {
        "Assets/Review.unity": referenceScene(), "Assets/Review.unity.meta": meta("4"),
        "Assets/Gone.asset": unityText(), "Assets/Gone.asset.meta": meta("1"),
        "Assets/Target.asset": unityText(), "Assets/Target.asset.meta": meta("2"),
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
  if (semantic === "layer-slot") await writeFile(path.join(source,tagManagerPath),layers(layerReuse ? "" : "Damageable"));
  if (semantic === "build-scene" || semantic === "build-reuse" || semantic === "build-reuse-case") {
    await writeFile(path.join(source,buildPath),buildSettings());
    await writeFile(path.join(source,"Assets/Playable.unity"),originalGraph());
    await writeFile(path.join(source,"Assets/Playable.unity.meta"),meta("e"));
  }
  if (semantic === "tag-removal") await writeFile(path.join(source,tagManagerPath),tagSettings(["Loot","Door"]));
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
  } else if (semantic === "prefab-dependencies") {
    await edit(source,"HostSource.prefab",prefabSource().replace("m_Name: Child","m_Name: Host Child"));
    await edit(old.activePath,"GuestInstance.unity",prefabRoom("3","0"));
    await edit(old.activePath,"GuestSource.prefab",prefabSource().replace("m_Name: Child","m_Name: Guest Child"));
    await edit(source,"HostInstance.unity",prefabRoom("0","4","9".repeat(32)));
    await edit(old.activePath,"GuestVariant.prefab",prefabRoom("5","0","9".repeat(32)));
    await edit(old.activePath,"VariantInstance.unity",prefabRoom("6","0","7".repeat(32)));
    await edit(old.activePath,"Independent.unity",prefabRoom("7","0","2".repeat(32)));
  } else if (semantic === "prefab-overrides") {
    await edit(old.activePath,"Instance.unity",prefabRoom("3","0"));
    await edit(source,"Instance.unity",prefabRoom("0","4"));
    await edit(old.activePath,"InvalidBinding.unity",invalidPrefabBinding("3","0"));
    await edit(source,"InvalidBinding.unity",invalidPrefabBinding("0","4"));
    await edit(old.activePath,"Variant.prefab",prefabVariant("5","0"));
    await edit(source,"Variant.prefab",prefabVariant("0","6"));
    await edit(old.activePath,"ChangedSource.unity",prefabRoom("3","0","9".repeat(32)));
    await edit(source,"ChangedSource.unity",prefabRoom("0","4","9".repeat(32)));
    await edit(source,"Changing.prefab",prefabSource().replace("m_Name: Child","m_Name: Renamed"));
  } else if (semantic === "build-reuse" || semantic === "build-reuse-case") {
    const settings = buildSettings(true);
    await writeFile(path.join(old.activePath,buildPath),semantic === "build-reuse-case" ?
      settings.replace("Assets/Playable.unity","Assets/PLAYABLE.unity") : settings);
    for (const suffix of ["",".meta"])
      await rename(path.join(source,"Assets/Playable.unity"+suffix),path.join(source,"Assets/Moved.unity"+suffix));
    await writeFile(path.join(source,"Assets/Playable.unity"),originalGraph().replace("m_Name: A","m_Name: Replacement"));
    await writeFile(path.join(source,"Assets/Playable.unity.meta"),meta("d"));
  } else if (semantic === "build-scene") {
    await writeFile(path.join(old.activePath,buildPath),buildSettings(true));
    await rm(path.join(source,"Assets/Playable.unity"));
    await rm(path.join(source,"Assets/Playable.unity.meta"));
  } else if (semantic === "tag-removal") {
    if (missingTagSettings) await rm(path.join(source,tagManagerPath));
    else await writeFile(path.join(source,tagManagerPath),duplicateTagControl?
      tagSettings([]).replace("  m_SortingLayers:",'  "tags":\n  - Loot\n  m_SortingLayers:'):
      tagSettings(quotedTagControl?["Door",'"Loot"']:["Door"]));
    await edit(source,"RootTagged.unity",structuralTagScene("Untagged","Host"));
    await edit(old.activePath,"RootTagged.unity",structuralTagScene("Loot","Guest"));
    await edit(old.activePath,"GuestTagged.unity",tagScene("Guest edited","Loot"));
    await edit(old.activePath,"SharedTagged.unity",tagScene("Fixture","Loot"));
    await edit(source,"SharedTagged.unity",tagScene("Host edited","Untagged"));
    await edit(old.activePath,"GuestStableTag.unity",tagScene("Guest edited","Door"));
    await edit(source,"HostTagged.unity",tagScene("Fixture","Loot"));
    await edit(old.activePath,"HostTagged.unity",tagScene("Guest edited","Untagged"));
  } else if (semantic === "layer-slot") {
    await writeFile(path.join(source,tagManagerPath),layerSameName ?
      layers("Damageable","HUD") : layers("Cutscene"));
    if (layerChoice) await writeFile(path.join(source,layerScenePath),sceneLayer("Host edited",9));
    if (layerMerge) {
      await writeFile(path.join(source,layerScenePath),layeredPair("Host edited",layerClash ? 10 : 0));
      await writeFile(path.join(source,"Assets/DefaultLayer.unity"),sceneLayer("Control",9));
    }
    await writeFile(path.join(old.activePath,layerScenePath),layerMerge ? layeredPair("Fixture",9) : sceneLayer("Guest edited",9));
    await edit(old.activePath,"DefaultLayer.unity",sceneLayer("Default edited",0));
  } else if (semantic === "model-remap") {
    await edit(old.activePath,"Model.fbx.meta",modelMeta(true));
    await rm(path.join(source,"Assets/Painted.mat"));
    await rm(path.join(source,"Assets/Painted.mat.meta"));
  } else if (semantic === "references") {
    await edit(old.activePath,"Review.unity",referenceScene(true));
    await edit(source,"Review.unity",referenceScene(false,"0"));
    await rm(path.join(source,"Assets/Gone.asset"));
    await rm(path.join(source,"Assets/Gone.asset.meta"));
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

test("recovery refuses to publish when the retained revision disappears after capture", async t => {
  const d = await fixture(t);
  const descriptor = path.join(d.old.activePath, "ProjectSettings", "TeamForgeProject.json");
  const retained = await readFile(descriptor);
  const validatedCurrent = ManagedProjectStore.prototype.validatedCurrent;
  let checks = 0;
  t.mock.method(ManagedProjectStore.prototype, "validatedCurrent", async function () {
    const current = await validatedCurrent.call(this);
    if (++checks === 2) await rename(descriptor, descriptor + ".displaced");
    return current;
  });
  await assert.rejects(recoverDetachedSavedWork(d.args), { code: "recovery_source_changed" });
  assert.equal(checks, 2);
  assert.deepEqual(await readdir(d.outputParent), []);
  assert.deepEqual(await readFile(d.managed.currentPath), d.pointer);
  assert.deepEqual(await readFile(descriptor + ".displaced"), retained);
  assert.equal(await readFile(path.join(d.old.activePath, "Assets", "Local.mat"), "utf8"), "local material");
});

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
    {path:"Assets/InvalidBinding.unity",reason:"prefab_override_conflict"}]);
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

test("signed recovery warns when a retained FBX material remap points to a Host-deleted asset", async t=>{
  const d=await fixture(t,false,false,"model-remap");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  const fbx="Assets/Model.fbx.meta";
  assert.equal(await readFile(path.join(out,"candidate",fbx),"utf8"),modelMeta(true));
  for (const suffix of ["",".meta"]) await assert.rejects(access(path.join(out,"candidate/Assets/Painted.mat"+suffix)),{code:"ENOENT"});
  assert.equal(await readFile(path.join(d.old.activePath,fbx),"utf8"),modelMeta(true));
  assert.equal(await readFile(path.join(d.active.activePath,fbx),"utf8"),modelMeta());
  assert.equal(await readFile(path.join(d.source,fbx),"utf8"),modelMeta());
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.deepEqual(report.referenceReview.issueSamples.map(r=>[r.source,r.line,r.kind,r.status,r.priorPaths]),[
    [fbx,10,"modelMaterialRemap","knownGuidNotIndexed",["Assets/Painted.mat"]]]);
  assert.ok(guide.includes("Model.fbx.meta\":10 [knownGuidNotIndexed; FBX material remap]"));
});

test("signed recovery warns for Guest-only tags absent from the candidate settings", async t=>{
  const d=await fixture(t,false,false,"tag-removal");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  for (const [name,payload] of [
    ["GuestTagged", tagScene("Guest edited","Loot")], ["SharedTagged",tagScene("Host edited","Loot")],
    ["GuestStableTag",tagScene("Guest edited","Door")], ["HostTagged",tagScene("Guest edited","Loot")],
  ]) assert.equal(await readFile(path.join(out,"candidate","Assets",name+".unity"),"utf8"),payload);
  assert.equal(await readFile(path.join(out,"candidate",tagManagerPath),"utf8"),tagSettings(["Door"]));
  assert.equal(await readFile(path.join(d.old.activePath,tagManagerPath),"utf8"),tagSettings(["Loot","Door"]));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  const mergedRoots=await readFile(path.join(out,"candidate","Assets/RootTagged.unity"),"utf8");
  for (const name of ["Original","Host","Guest"]) assert.ok(mergedRoots.includes("  m_Name: "+name));
  assert.equal((mergedRoots.match(/m_TagString: Loot/g)??[]).length,2);
  assert.equal(frame.result.referenceReview.tagDefinitionCoverage,"canonical_settings_compared");
  assert.equal(report.referenceReview.tagDefinitionCoverage,"canonical_settings_compared");
  const warnings=report.referenceReview.issueSamples.filter(r=>r.status==="gameObjectGuestTagMissing");
  assert.deepEqual(warnings.map(r=>[r.source,r.objectId,r.guestTag]).sort(),[
    ["Assets/GuestTagged.unity","9223372036854775807","Loot"],["Assets/RootTagged.unity","10","Loot"],
    ["Assets/RootTagged.unity","30","Loot"],["Assets/SharedTagged.unity","9223372036854775807","Loot"],
  ]);
  assert.match(await readFile(path.join(out,"recovery-review.txt"),"utf8"), /Guest tag "Loot" is absent from candidate/);
});

test("signed recovery does not claim missing tags from ambiguous quoted settings", async t=>{
  const d=await fixture(t,false,false,"tag-removal-ambiguous");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  assert.equal(frame.result.referenceReview.potentialIssues,0);
  assert.equal(frame.result.referenceReview.tagDefinitionCoverage,"unverified_settings");
  const {output}=frame.result;
  const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  const settings=await readFile(path.join(output,"candidate",tagManagerPath),"utf8");
  assert.equal(settings,tagSettings(["Door",'"Loot"']));
  assert.equal(report.referenceReview.counts.gameObjectGuestTagMissing,0);
  assert.equal(report.referenceReview.requiresUnityReview,true);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("signed recovery does not certify tags when a quoted duplicate settings key follows a sibling", async t=>{
  const d=await fixture(t,false,false,"tag-removal-duplicate");
  const {output}=await recoverDetachedSavedWork(d.args);
  const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
  assert.match(await readFile(path.join(output,"candidate",tagManagerPath),"utf8"), /"tags":/);
  assert.equal(report.referenceReview.counts.gameObjectGuestTagMissing,0);
  assert.equal(report.referenceReview.requiresUnityReview,true);
});

test("signed recovery marks deleted tag settings unverified rather than showing a clean review", async t=>{
  const d=await fixture(t,false,false,"tag-removal-settings-deleted");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const {output,referenceReview}=frame.result;
  assert.equal(referenceReview.potentialIssues,0);
  assert.equal(referenceReview.tagDefinitionCoverage,"unverified_settings");
  await assert.rejects(access(path.join(output,"candidate",tagManagerPath)),{code:"ENOENT"});
  assert.equal(await readFile(path.join(d.old.activePath,tagManagerPath),"utf8"),tagSettings(["Loot","Door"]));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("signed recovery warns when a Guest Scene inherits a changed Project layer slot", async t=>{
  const d=await fixture(t,false,false,"layer-slot");
  const bridge=openRecoveryBridge(t);
  const frame=await bridge.send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.equal(await readFile(path.join(out,"candidate",layerScenePath),"utf8"),sceneLayer("Guest edited",9));
  assert.equal(await readFile(path.join(out,"candidate",tagManagerPath),"utf8"),layers("Cutscene"));
  assert.equal(await readFile(path.join(d.old.activePath,tagManagerPath),"utf8"),layers("Damageable"));
  assert.equal(await readFile(path.join(d.active.activePath,layerScenePath),"utf8"),sceneLayer("Fixture",9));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.deepEqual(report.referenceReview.issueSamples.map(r=>[r.source,r.status,r.layerIndex,r.guestLayer,r.candidateLayer]),[
    [layerScenePath,"gameObjectLayerChanged",9,"Damageable","Cutscene"]]);
  assert.ok(guide.includes('layer 9: "Damageable" → "Cutscene"'));
});

test("signed recovery warns only for the Guest layer assignment in a merged Scene", async t=>{
  const d=await fixture(t,false,false,"layer-slot-merged");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.equal(await readFile(path.join(out,"candidate",layerScenePath),"utf8"),layeredPair("Host edited",9));
  // In the second Scene the Host chose layer 9, and only the name came from the Guest.
  assert.equal(await readFile(path.join(out,"candidate","Assets/DefaultLayer.unity"),"utf8"),sceneLayer("Default edited",9));
  assert.equal(await readFile(path.join(out,"candidate",tagManagerPath),"utf8"),layers("Cutscene"));
  assert.equal(await readFile(path.join(d.old.activePath,layerScenePath),"utf8"),layeredPair("Fixture",9));
  assert.equal(await readFile(path.join(d.active.activePath,layerScenePath),"utf8"),layeredPair("Host edited",0));
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.deepEqual(report.referenceReview.issueSamples.map(r=>[r.source,r.status,r.layerIndex,r.guestLayer,r.candidateLayer]),[
    [layerScenePath,"gameObjectLayerChanged",9,"Damageable","Cutscene"]]);
  assert.equal(report.referenceReview.issueSamples[0].objectId,"9223372036854775807");
  assert.ok(guide.includes('layer 9: "Damageable" → "Cutscene"'));
});

test("merged layer review ignores an unchanged slot and retains incompatible choices separately", async t=>{
  for (const clash of [false,true]) {
    const d=await fixture(t,false,false,clash?"layer-slot-clash":"layer-slot-unchanged");
    const {output}=await recoverDetachedSavedWork(d.args);
    const report=JSON.parse(await readFile(path.join(output,"recovery-review.json"),"utf8"));
    assert.equal(report.referenceReview.counts.gameObjectLayerChanged,0);
    assert.equal(await readFile(path.join(output,"candidate",layerScenePath),"utf8"),layeredPair("Host edited",clash?10:9));
    if (clash) {
      assert.deepEqual(report.semanticReview.unresolved,[{path:layerScenePath,reason:"property_conflict"}]);
      assert.equal(await readFile(path.join(output,"unmerged-local",layerScenePath),"utf8"),layeredPair("Fixture",9));
    } else assert.ok(report.semanticReview.merged.some(row=>row.path===layerScenePath));
    assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  }
});

test("explicit Guest Scene choice rechecks layer names against the final signed Host settings", async t=>{
  const d=await fixture(t,false,false,"layer-slot-choice");
  const initial=await recoverDetachedSavedWork(d.args);
  const before=JSON.parse(await readFile(path.join(initial.output,"recovery-review.json"),"utf8"));
  assert.ok(!before.referenceReview.issueSamples.some(row=>row.kind==="gameObjectLayer"));
  const {token}=before.sceneChoiceReview.offers.find(row=>row.path===layerScenePath);
  const selected=await recoverDetachedSavedWork({...d.args,takeGuestTokens:[token]});
  const after=JSON.parse(await readFile(path.join(selected.output,"recovery-review.json"),"utf8"));
  assert.equal(await readFile(path.join(selected.output,"candidate",layerScenePath),"utf8"),sceneLayer("Guest edited",9));
  assert.equal(await readFile(path.join(selected.output,"replaced-host",layerScenePath),"utf8"),sceneLayer("Host edited",9));
  assert.deepEqual(after.referenceReview.issueSamples.filter(row=>row.kind==="gameObjectLayer").map(r=>[
    r.source,r.layerIndex,r.guestLayer,r.candidateLayer]),[[layerScenePath,9,"Damageable","Cutscene"]]);
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
});

test("signed recovery warns when a Guest Scene numeric layer gains a name from the signed Host", async t=>{
  const d=await fixture(t,false,false,"layer-slot-reuse");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  assert.equal(await readFile(path.join(out,"candidate",layerScenePath),"utf8"),sceneLayer("Guest edited",9));
  assert.equal(await readFile(path.join(d.old.activePath,tagManagerPath),"utf8"),layers(""));
  assert.deepEqual(await readFile(path.join(d.managed.currentPath)),d.pointer);
  assert.deepEqual(report.referenceReview.issueSamples.filter(row=>row.kind==="gameObjectLayer").map(r=>[
    r.source,r.layerIndex,r.guestLayer,r.candidateLayer]),[[layerScenePath,9,"","Cutscene"]]);
  assert.ok(guide.includes('layer 9: (unnamed) → "Cutscene"'),guide);
});

test("Guest enabled build Scene path reused by the signed Host is flagged without rewriting either Scene",async t=>{
  const d=await fixture(t,false,false,"build-reuse");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  const guide=await readFile(path.join(out,"recovery-review.txt"),"utf8");
  for (const relative of ["Assets/Playable.unity","Assets/Moved.unity"]) {
    for (const suffix of ["",".meta"])
      assert.deepEqual(await readFile(path.join(out,"candidate",relative+suffix)),await readFile(path.join(d.source,relative+suffix)));
  }
  assert.equal(await readFile(path.join(out,"candidate",buildPath),"utf8"),buildSettings(true));
  assert.equal(await readFile(path.join(d.old.activePath,buildPath),"utf8"),buildSettings(true));
  assert.equal(await readFile(path.join(d.old.activePath,"Assets/Playable.unity.meta"),"utf8"),meta("e"));
  assert.equal(await readFile(path.join(d.active.activePath,buildPath),"utf8"),buildSettings());
  assert.deepEqual(await readFile(d.managed.currentPath),d.pointer);
  assert.equal(frame.result.referenceReview.potentialIssues,1,JSON.stringify(report.referenceReview));
  assert.deepEqual(report.referenceReview.issueSamples.map(r=>[r.source,r.line,r.status,r.scenePath,r.target]),[
    [buildPath,10,"buildScenePathReused","Assets/Playable.unity","Assets/Moved.unity"]]);
  assert.ok(guide.includes('enabled build scene: "Assets/Playable.unity" now names a different Scene; GUID points to "Assets/Moved.unity"'));
});

test("Guest build Scene path warning includes a distinct case-insensitive occupant",async t=>{
  const d=await fixture(t,false,false,"build-reuse-case");
  const frame=await openRecoveryBridge(t).send(recoveryFrame(d));
  assert.equal(frame.event,"complete",JSON.stringify(frame));
  const out=frame.result.output;
  const report=JSON.parse(await readFile(path.join(out,"recovery-review.json"),"utf8"));
  assert.deepEqual(report.referenceReview.issueSamples.map(r=>[r.status,r.scenePath,r.caseInsensitiveOccupant,r.target]),[
    ["buildScenePathReused","Assets/PLAYABLE.unity","Assets/Playable.unity","Assets/Moved.unity"]]);
  assert.match(await readFile(path.join(out,"recovery-review.txt"),"utf8"),/case-insensitive path match/u);
  assert.equal(await readFile(path.join(out,"candidate",buildPath),"utf8"),
    buildSettings(true).replace("Assets/Playable.unity","Assets/PLAYABLE.unity"));
  assert.deepEqual(await readFile(path.join(d.managed.currentPath)),d.pointer);
});
