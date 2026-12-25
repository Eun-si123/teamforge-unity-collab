import assert from "node:assert/strict";
import test from "node:test";
import { sha256 } from "../src/hash.mjs";
import { inspectPrefabDependencyConflicts } from "../src/recovery-prefab-dependencies.mjs";
import { prefabSource, prefabGuid, overrideRow, instanceScene } from "./recovery-unity-text-fixture.mjs";

const meta = "fileFormatVersion: 2\nguid: "+prefabGuid+"\n";
const scene = x => instanceScene([overrideRow("11","m_LocalPosition.x",x)]);
function fixture(base,local,host) {
  const bytes=new Map();
  const snapshots={};
  const manifests={};
  for(const [name,entries] of Object.entries({base,local,host})) {
    const identities=new Map();
    const files=Object.entries(entries).map(([path,text])=>{
      const data=Buffer.from(text),fileHash=sha256(data);
      bytes.set(fileHash,data);
      const guid=/^guid: ([0-9a-f]{32})$/mu.exec(data.toString());
      if(path.endsWith(".meta")&&guid) identities.set(path,guid[1]);
      return {path,fileHash,size:data.length};
    });
    snapshots[name]={identities};
    manifests[name]={files};
  }
  return {...manifests,snapshots,readFile:async file=>bytes.get(file.fileHash)};
}
const initial={"Assets/Root.prefab":prefabSource(),"Assets/Root.prefab.meta":meta,"Assets/Scene.unity":scene("0")};

test("Host deletion or rename of a direct source is recognized by GUID rather than just matching paths",async()=>{
  const removed={"Assets/Scene.unity":scene("0")};
  const moved={...removed,"Assets/Moved.prefab":prefabSource(),"Assets/Moved.prefab.meta":meta};
  for(const host of [removed,moved]) {
    const result=await inspectPrefabDependencyConflicts(fixture(initial,{...initial,"Assets/Scene.unity":scene("2")},host));
    assert.deepEqual([...result.blocked.keys()],["assets/scene.unity"]);
    assert.equal(result.blocked.get("assets/scene.unity").reason,"host_prefab_source_changed");
  }
  const local={...moved};
  const result=await inspectPrefabDependencyConflicts(fixture(initial,local,{...initial,"Assets/Scene.unity":scene("3")}));
  assert.deepEqual(new Set(result.blocked.keys()),new Set(["assets/root.prefab","assets/moved.prefab"]));
});

test("matching source changes and independent same-side changes are not withheld",async()=>{
  const changed=prefabSource().replace("m_Name: Child","m_Name: Edited");
  const shared={...initial,"Assets/Root.prefab":changed};
  const local={...shared,"Assets/Scene.unity":scene("2")};
  for(const host of [shared,initial]) {
    const result=await inspectPrefabDependencyConflicts(fixture(initial,local,host));
    assert.equal(result.blocked.size,0);
  }
  const result=await inspectPrefabDependencyConflicts(fixture(initial,{...initial,"Assets/Scene.unity":scene("2")},{...shared,"Assets/Scene.unity":scene("2")}));
  assert.equal(result.blocked.size,0);
});

test("unknown serialization, missing source rows, and unavailable historical reads are not counted as complete scans",async()=>{
  const local={...initial,"Assets/Binary.unity":Buffer.from([0,255]),"Assets/Broken.unity":scene("2").replace("  m_SourcePrefab:","  other:"),
    "Assets/Unavailable.unity":scene("3"),"Assets/Scene.unity":scene("4")};
  const data=fixture(initial,local,{...initial,"Assets/Root.prefab":prefabSource().replace("m_Name: Child","m_Name: Edited")});
  const original=data.readFile;
  data.readFile=async file=>{
    if(file.path==="Assets/Unavailable.unity") throw Object.assign(new Error("missing"),{code:"chunk_unavailable"});
    return original(file);
  };
  const result=await inspectPrefabDependencyConflicts(data);
  assert.equal(result.report.coverage.unavailable,2);
  assert.equal(result.report.coverage.partial,1);
  assert.deepEqual([...result.blocked.keys()],["assets/scene.unity"]);
  const controller=new AbortController();
  data.readFile=async file=>{const bytes=await original(file);controller.abort();return bytes;};
  await assert.rejects(inspectPrefabDependencyConflicts({...data,signal:controller.signal}),{code:"download_cancelled"});
});

const guidFor = n => n.toString(16).padStart(32,"0");
const refScene = (guid,x="0") => instanceScene([
  overrideRow("11","m_LocalPosition.x",x,"{fileID: 0}",guid),
],{guid});
const prefabMeta = guid => "fileFormatVersion: 2\nguid: "+guid+"\n";

test("unchanged middle Prefabs carry divergent source changes in both directions",async()=>{
  const root=guidFor(1),middle=guidFor(2),upper=guidFor(3);
  const baseline={
    "Assets/Root.prefab":prefabSource(),"Assets/Root.prefab.meta":prefabMeta(root),
    "Assets/Middle.prefab":refScene(root),"Assets/Middle.prefab.meta":prefabMeta(middle),
    "Assets/Upper.prefab":refScene(middle),"Assets/Upper.prefab.meta":prefabMeta(upper),
    "Assets/Scene.unity":refScene(upper),
    "Assets/Independent.unity":refScene(guidFor(99)),
  };
  const editedRoot={...baseline,"Assets/Root.prefab":prefabSource().replace("m_Name: Child","m_Name: Changed")};
  const editedScene={...baseline,"Assets/Scene.unity":refScene(upper,"7"),"Assets/Independent.unity":refScene(guidFor(99),"8")};
  const forward=await inspectPrefabDependencyConflicts(fixture(baseline,editedScene,editedRoot));
  assert.deepEqual([...forward.blocked.keys()],["assets/scene.unity"]);
  assert.equal(forward.blocked.get("assets/scene.unity").sourceGuid,root);
  assert.equal(forward.blocked.get("assets/scene.unity").dependencyDepth,3);
  const backward=await inspectPrefabDependencyConflicts(fixture(baseline,editedRoot,editedScene));
  assert.deepEqual([...backward.blocked.keys()],["assets/root.prefab"]);
  assert.equal(backward.blocked.get("assets/root.prefab").sourceGuid,root);
  assert.equal(backward.blocked.get("assets/root.prefab").dependencyDepth,3);
  assert.ok(forward.report.coverage.reusedScans>=2);
});

test("withheld Guest source propagates through an unchanged variant to another changed Guest scene",async()=>{
  const root=guidFor(1),middle=guidFor(2);
  const baseline={
    "Assets/Root.prefab":prefabSource(),"Assets/Root.prefab.meta":prefabMeta(root),
    "Assets/Middle.prefab":refScene(root),"Assets/Middle.prefab.meta":prefabMeta(middle),
    "Assets/HostScene.unity":refScene(middle),"Assets/GuestScene.unity":refScene(middle),
  };
  const local={...baseline,"Assets/Root.prefab":prefabSource().replace("m_Name: Child","m_Name: Changed"),
    "Assets/GuestScene.unity":refScene(middle,"5")};
  const host={...baseline,"Assets/HostScene.unity":refScene(middle,"6")};
  const result=await inspectPrefabDependencyConflicts(fixture(baseline,local,host));
  assert.deepEqual([...result.blocked.keys()],["assets/root.prefab","assets/guestscene.unity"]);
  assert.equal(result.blocked.get("assets/guestscene.unity").reason,"guest_prefab_source_withheld");
  assert.equal(result.blocked.get("assets/guestscene.unity").dependencyDepth,2);
});

test("cyclic and shared graphs terminate and identical contents are read once",async()=>{
  const n=1500, baseline={};
  for(let i=1;i<=n;i++){
    baseline["Assets/P"+i+".prefab"]=refScene(guidFor(i===1?n:i-1));
    baseline["Assets/P"+i+".prefab.meta"]=prefabMeta(guidFor(i));
  }
  baseline["Assets/Scene.unity"]=refScene(guidFor(n));
  const local={...baseline,"Assets/Scene.unity":refScene(guidFor(n),"5")};
  const host={...baseline,"Assets/P1.prefab":refScene(guidFor(n),"6")};
  const data=fixture(baseline,local,host);
  let reads=0;
  const read=data.readFile;
  data.readFile=async file=>{reads++;return read(file);};
  const result=await inspectPrefabDependencyConflicts(data);
  assert.deepEqual([...result.blocked.keys()],["assets/scene.unity"]);
  assert.equal(result.blocked.get("assets/scene.unity").dependencyDepth,n);
  assert.equal(reads,n+2);
  assert.equal(result.report.coverage.uniqueReads,reads);
  assert.equal(result.report.coverage.reusedScans,n-1);
  assert.equal(result.report.coverage.graphEdges,n*2+1);
});

test("duplicate or noncanonical source rows have explicit partial coverage",async()=>{
  const bad=scene("3").replace("  m_SourcePrefab:","  m_SourcePrefab: {fileID: 100100000, guid: "+guidFor(4)+", type: 3}\n  m_SourcePrefab:");
  const data=fixture(initial,{...initial,"Assets/Scene.unity":bad},{...initial,"Assets/Root.prefab":prefabSource().replace("m_Name: Child","m_Name: Changed")});
  const result=await inspectPrefabDependencyConflicts(data);
  assert.equal(result.report.coverage.partial,1);
  assert.equal(result.blocked.size,1);
});

test("file-planner withholding can be propagated repeatedly without reading the graph again",async()=>{
  const root=guidFor(1),middle=guidFor(2),other=guidFor(3);
  const baseline={
    "Assets/Root.prefab":prefabSource(),"Assets/Root.prefab.meta":prefabMeta(root),
    "Assets/Middle.prefab":refScene(root),"Assets/Middle.prefab.meta":prefabMeta(middle),
    "Assets/Other.prefab":prefabSource(),"Assets/Other.prefab.meta":prefabMeta(other),
    "Assets/Scene.unity":refScene(middle),"Assets/OtherScene.unity":refScene(other),
  };
  const local={...baseline,"Assets/Root.prefab":prefabSource().replace("m_Name: Child","m_Name: Changed"),
    "Assets/Other.prefab":prefabSource().replace("m_Name: Child","m_Name: Other"),
    "Assets/Scene.unity":refScene(middle,"5"),"Assets/OtherScene.unity":refScene(other,"6")};
  const data=fixture(baseline,local,baseline);
  let reads=0;
  const read=data.readFile;
  data.readFile=async file=>{reads++;return read(file);};
  const result=await inspectPrefabDependencyConflicts(data);
  const originalReads=reads;
  assert.equal(result.blocked.size,0);
  assert.equal(result.isDivergentSourceUnit("assets/root.prefab"),true);
  assert.equal(result.isDivergentSourceUnit("assets/middle.prefab"),false);
  assert.deepEqual(result.propagateWithheld(["assets/root.prefab"]),["assets/scene.unity"]);
  assert.deepEqual(result.propagateWithheld(["assets/root.prefab"]),[]);
  assert.deepEqual(result.propagateWithheld(["assets/other.prefab"]),["assets/otherscene.unity"]);
  assert.equal(result.report.blockedAssetUnits,2);
  assert.equal(result.report.omittedSamples,0);
  assert.equal(reads,originalReads);
});

test("unreferenced FBX edits do not imply a serialized Prefab tag/layer conflict",async()=>{
  const base={"Assets/Model.FBX":"model-v1","Assets/Model.FBX.meta":meta,
    "Assets/Room.unity":refScene(guidFor(42)),"ProjectSettings/TagManager.asset":"settings-A"};
  const local={...base,"Assets/Model.FBX":"model-v2","Assets/Room.unity":refScene(guidFor(42),"7")};
  const host={...base,"ProjectSettings/TagManager.asset":"settings-B"};
  const result=await inspectPrefabDependencyConflicts(fixture(base,local,host));
  assert.equal(result.isDivergentSourceUnit("assets/model.fbx"),true);
  assert.equal(result.blocked.size,0);
});

test("a separated source comment cannot replace the pointer, and malformed suffixes stay partial",async()=>{
  const genuine=scene("2"), moved=prefabSource().replace("m_Name: Child","m_Name: Changed");
  const pointer="  m_SourcePrefab: {fileID: 100100000, guid: "+prefabGuid+", type: 3}";
  assert.ok(genuine.includes(pointer));
  const run=async text=>inspectPrefabDependencyConflicts(fixture(initial,{...initial,"Assets/Scene.unity":text},
    {...initial,"Assets/Root.prefab":moved}));
  for(const trailing of ["   ","\t# retained reference", " # m_SourcePrefab: {guid: "+guidFor(42)+"}"]) {
    const result=await run(genuine.replace(pointer,pointer+trailing).replaceAll("\n","\r\n"));
    assert.equal(result.blocked.get("assets/scene.unity").sourceGuid,prefabGuid);
    assert.equal(result.report.coverage.partial,0);
  }
  for(const invalid of [pointer+"#joined",pointer+" !!invalid",pointer+" unexpected # note",
    "  m_SourcePrefab: {fileID: 0} # "+pointer]) {
    const result=await run(genuine.replace(pointer,invalid));
    assert.equal(result.blocked.size,0);
    assert.equal(result.report.coverage.partial,1);
  }
});
