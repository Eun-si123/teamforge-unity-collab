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
