import assert from "node:assert/strict";
import test from "node:test";
import { sha256 } from "../src/hash.mjs";
import { reviewRecoveryReferences } from "../src/recovery-reference-review.mjs";
import { unityText } from "./recovery-unity-text-fixture.mjs";

const guid = char => char.repeat(32);
const pptr = (id,g,type="2") => "{fileID: "+id+(g ? ", guid: "+g+", type: "+type : "")+"}";
function fixture(entries, identities = [], historical = []) {
  const chunks = new Map();
  const files = Object.entries(entries).map(([path,text]) => {
    const bytes = Buffer.from(text);
    const rows = [];
    for (let offset=0;offset<bytes.length;offset+=65536) {
      const chunk=bytes.subarray(offset,offset+65536),hash=sha256(chunk);
      chunks.set(hash,chunk);
      rows.push({hash,size:chunk.length,offset});
    }
    return {path,size:bytes.length,fileHash:sha256(bytes),chunks:rows};
  });
  return {files, candidateIdentities:new Map(identities),inputSnapshots:{base:{identities:new Map(historical)}},
    store:{async read(hash,size){const bytes=chunks.get(hash);assert.equal(bytes.length,size);return bytes;}}};
}
const source = fields => unityText().replace("  m_Name: Cube",fields.map(([name,value])=>"  "+name+": "+value).join("\n")+"\n  m_Name: Cube");

test("reference review distinguishes local/external anchors, missing known GUIDs and unverifiable imported dependencies", async () => {
  const data = fixture({
    "Assets/Source.unity":source([
      ["local",pptr("9223372036854775806")],["dangling",pptr("99")],
      ["external",pptr("9223372036854775807",guid("a"))],["missingAnchor",pptr("99",guid("a"))],
      ["prefabMain",pptr("100100000",guid("a"),"3")],
      ["deleted",pptr("42",guid("b"))],["registryPackage",pptr("42",guid("c"))],
      ["duplicate",pptr("42",guid("d"))],["imported",pptr("42",guid("e"))],
      ["folder",pptr("42",guid("f"))],["builtin",pptr("10303","0000000000000000f000000000000000")],
      ["null",pptr("0")],
    ]),
    "Assets/Target.prefab":unityText(),
    "Assets/Model.fbx":Buffer.from([1,2,3]),
    "Assets/Target.prefab.meta":"metadata",
  },[
    ["Assets/Target.prefab.meta",guid("a")],["Assets/Duplicate1.mat.meta",guid("d")],
    ["Assets/Duplicate2.mat.meta",guid("d")],["Assets/Model.fbx.meta",guid("e")],
    ["Assets/Folder.meta",guid("f")],
  ],[["Assets/Removed.asset.meta",guid("b")]]);
  const result = await reviewRecoveryReferences(data);
  assert.deepEqual(result.coverage,{scanned:2,partial:0,outside_format:1,unsupported_text:0,file_budget:0,index_budget:0,metadata_excluded:1});
  assert.equal(result.potentialIssues,4);
  assert.equal(result.unverified,5);
  assert.equal(result.counts.externalAnchorPresent,1);
  assert.equal(result.counts.localAnchorPresent,5);
  assert.deepEqual(result.issueSamples.map(row=>row.status),["localAnchorAbsent","externalAnchorAbsent","knownGuidNotIndexed","duplicateGuid"]);
  assert.deepEqual(result.unverifiedSamples.map(row=>row.status),["targetFileIdUnverified","unknownGuid","targetFileIdUnverified","targetPayloadUnverified"]);
  assert.equal(result.omittedIssueSamples,0);
  assert.deepEqual(result.issueSamples[2].priorPaths,["Assets/Removed.asset"]);
  assert.equal(result.requiresUnityReview,true);
});

test("scan handles chunk splits, CRLF/BOM and exact negative IDs, but reports noncanonical and ambiguous serialization", async () => {
  const large = source([["padding","x".repeat(65500)],["exact",pptr("-9223372036854775808")]])
    .replaceAll("9223372036854775806","-9223372036854775808");
  const data = fixture({
    "Assets/Long.unity":"\uFEFF"+large.replaceAll("\n","\r\n"),
    "Assets/Partial.unity":source([["list","[{fileID: 99}]"]]),
    "Assets/Scalar.unity":source([["literal","|\n    target: {fileID: 99}"]]),
    "Assets/Duplicate.unity":unityText().replace("&9223372036854775806","&9223372036854775807"),
    "Assets/Binary.asset":Buffer.from([255,0,1]),
    "Assets/LongLine.unity":source([["padding","x".repeat(256*1024)]]),
  });
  const result=await reviewRecoveryReferences(data);
  assert.equal(result.coverage.scanned,1);
  assert.equal(result.coverage.partial,1);
  assert.equal(result.coverage.unsupported_text,2);
  assert.equal(result.coverage.outside_format,1);
  assert.equal(result.coverage.file_budget,1);
  assert.equal(result.potentialIssues,0);
  assert.equal(result.counts.localAnchorPresent,5);
});

test("issue samples cannot be crowded out by unknown package references; all counts remain exact", async () => {
  const fields=Array.from({length:205},(_,i)=>["unknown"+i,pptr("42",guid("c"))]);
  fields.push(["missing",pptr("123",guid("b"))]);
  const result=await reviewRecoveryReferences(fixture({"Assets/Scene.unity":source(fields)},[],[["Assets/Deleted.mat.meta",guid("b")]]));
  assert.equal(result.unverified,205);
  assert.equal(result.unverifiedSamples.length,200);
  assert.equal(result.omittedUnverifiedSamples,5);
  assert.equal(result.issueSamples[0].status,"knownGuidNotIndexed");
});

test("corrupt reconstructed data and cancellation cannot produce a successful reference review", async () => {
  const data=fixture({"Assets/Scene.unity":unityText()});
  const controller=new AbortController();controller.abort();
  await assert.rejects(reviewRecoveryReferences({...data,signal:controller.signal}),{code:"download_cancelled"});
  data.files[0].fileHash="0".repeat(64);
  await assert.rejects(reviewRecoveryReferences(data),{code:"file_verification_failed"});
});

test("build Scene GUID review follows moved assets and does not treat arbitrary GUIDs as build rows",async()=>{
  const settings="ProjectSettings/EditorBuildSettings.asset";
  const row=(name,on,id)=>"  - enabled: "+on+"\n    path: Assets/"+name+".unity\n    guid: "+guid(id)+"\n";
  const text="%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n"+
    row("Moved",1,"A")+row("Disabled",0,"b")+row("Unknown",1,"c")+"  m_configObjects:\n"+row("Other",1,"b");
  const old=[["Assets/Deleted.unity.meta",guid("b")]];
  const r=await reviewRecoveryReferences(fixture({
    [settings]:"\uFEFF"+text.replaceAll("\n","\r\n"),
    "Assets/Other.asset":text, "Assets/Renamed.unity":unityText(),
  },[["Assets/Renamed.unity.meta",guid("a")]],old));
  assert.equal(r.counts.buildSceneGuidPresent,1);
  assert.equal(r.potentialIssues,0);
  assert.deepEqual(r.buildScenePathReview.samples.map(row=>[row.source,row.declaredPath,row.target]),
    [[settings,"Assets/Moved.unity","Assets/Renamed.unity"]]);
  assert.equal(r.buildScenePathReview.mismatchCount,1);
  assert.equal(r.unverified,1);
  assert.equal(r.unverifiedSamples[0].guid,guid("c"));
  for(const notSettings of [text.replace("1045","114"),text.replace("EditorBuildSettings:","Other:"),text.replace("m_Scenes:","other:")]){
    const other=await reviewRecoveryReferences(fixture({[settings]:notSettings},[],old));
    assert.equal(other.unverified,0);
    assert.equal(other.potentialIssues,0);
  }
  const malformed=await reviewRecoveryReferences(fixture({[settings]:text.replace(guid("A"),"oops")},[],old));
  assert.equal(malformed.coverage.partial,1);
});

test("reference review scopes importer remaps to canonical FBX material rows and follows moved target GUIDs",async()=>{
  const target=guid("a"),gone=guid("b"),decoy=guid("c"),model=guid("d");
  const head="fileFormatVersion: 2\nguid: "+model+"\nModelImporter:\n  serializedVersion: 23\n";
  const row=(type,g)=>["  - first:","      type: "+type,"      assembly: UnityEngine.CoreModule",
    "      name: A material","    second: "+pptr("2100000",g),""].join("\n");
  const body="  externalObjects:\n"+row("UnityEngine:Material",target)+row("UnityEngine:Material",gone)+
    row("UnityEngine:Texture2D",decoy)+"  materials:\n    custom: "+pptr("2100000",decoy)+"\n";
  const material="%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  m_Name: Paint\n";
  const data=fixture({
    "Assets/Model.FBX.meta":"\uFEFF"+(head+body).replaceAll("\n","\r\n"),
    "Assets/Poison.fbx.meta":head+body+"  externalObjects: {}\n",
    "Assets/Other.asset.meta":head+body,
    "Assets/Big.fbx.meta":head+"# "+ "x".repeat(256*1024),
    "Assets/Moved Paint.mat":material,
  },[["Assets/Moved Paint.mat.meta",target]],[["Assets/Paint.mat.meta",target],["Assets/Gone.mat.meta",gone],["Assets/Decoy.mat.meta",decoy]]);
  const r=await reviewRecoveryReferences(data);
  assert.deepEqual(r.coverage,{scanned:2,partial:0,outside_format:0,unsupported_text:1,file_budget:1,index_budget:0,metadata_excluded:1});
  assert.equal(r.counts.externalAnchorPresent,1);
  assert.equal(r.potentialIssues,1);
  assert.deepEqual(r.issueSamples.map(x=>[x.source,x.kind,x.status,x.priorPaths]),[
    ["Assets/Model.FBX.meta","modelMaterialRemap","knownGuidNotIndexed",["Assets/Gone.mat"]]]);
  assert.equal(r.requiresUnityReview,true);
});

test("scanned asmref is not an imported anchor index, and lookalike JSON does not infer a dependency",async()=>{
  const text=JSON.stringify({reference:"GUID:"+guid("b")});
  const r=await reviewRecoveryReferences(fixture({
    "Assets/Caller.unity":source([["scriptLink",pptr("123",guid("a"),"2")]]),
    "Assets/Scripts/Test.asmref":text,
    "Assets/Decoy.json":text,
    "Assets/Retained.asmdef":'{"name":"Retained"}',
  },[["Assets/Scripts/Test.asmref.meta",guid("a")],["Assets/Retained.asmdef.meta",guid("b")]]));
  assert.equal(r.counts.assemblyGuidPresent,1);
  assert.equal(r.counts.targetFileIdUnverified,1);
  assert.equal(r.counts.externalAnchorAbsent,0);
  assert.equal(r.potentialIssues,0);
});

test("asmdef review ignores nested decoys and duplicate fields; assembly names stay partial",async()=>{
  const gone=guid("b"), decoy=guid("c");
  const files={
    "Assets/A.asmdef":JSON.stringify({name:"A",versionDefines:[{references:["GUID:"+decoy]}],
      references:["By.Name","GUID:"+gone]},null,2),
    "Assets/B.asmdef":'{"name":"B","references":["GUID:'+decoy+'"],"refe\\u0072ences":[]}',
    "Assets/C.asmdef":JSON.stringify({name:"C",references:[{nested:"GUID:"+decoy}]}),
    "Assets/D.asmdef":'{"name":"D","references":[]',
  };
  const r=await reviewRecoveryReferences(fixture(files,[],[["Assets/Gone.asmdef.meta",gone],["Assets/Decoy.asmdef.meta",decoy]]));
  assert.equal(r.potentialIssues,1);
  assert.equal(r.counts.knownGuidNotIndexed,1);
  assert.deepEqual(r.issueSamples.map(x=>[x.source,x.guid,x.priorPaths]),[["Assets/A.asmdef",gone,["Assets/Gone.asmdef"]]]);
  assert.equal(r.coverage.partial,1); assert.equal(r.coverage.unsupported_text,3);
});

test("wrapped Unity references require a complete indented continuation, not sibling fields or quoted text",async()=>{
  const id=guid("b"), g="guid: "+id+", type: 2}", h="guid: "+id+",";
  const rows=["  refs:","  - {fileID: 17,","    "+g,"  - component: {fileID: 18, "+h,"      type: 2}",
    "  sibling: {fileID: 19,","  "+g,"  other: {fileID: 20,","    unrelated: 1","    "+g,
    "  quoted: \"{fileID: 21, "+g+"\"","  junk: {fileID: 22,","    "+g+"suffix",
    "  oneLine: {fileID: 23, "+g,"  malformed: {fileID: 24,","    guid: "+id+", type: 2"];
  const text=["%YAML 1.1","%TAG !u! tag:unity3d.com,2011:","--- !u!114 &11400000","MonoBehaviour:",...rows,""].join("\n");
  const r=await reviewRecoveryReferences(fixture({"Assets/Guest.asset":text},[],[["Assets/Gone.asset.meta",id]]));
  assert.deepEqual(r.issueSamples.map(x=>[x.fileId,x.line,x.priorPaths]),[
    ["17",6,["Assets/Gone.asset"]],["18",8,["Assets/Gone.asset"]],["23",18,["Assets/Gone.asset"]]]);
  assert.equal(r.coverage.partial,1);
});

test("package config references stay scoped to the exact build settings object and direct dictionary",async()=>{
  const settings="ProjectSettings/EditorBuildSettings.asset",gone=guid("b"),other=guid("c");
  const token="Unity.XR.Settings", value=id=>pptr("11400000",id);
  const rows=["%YAML 1.1","%TAG !u! tag:unity3d.com,2011:","--- !u!1045 &1","EditorBuildSettings:",
    "  m_configObjects:", "    "+token+": "+value(gone),
    "    package."+"x".repeat(260)+": "+value(other), "    unrelated:", "      nested.config: "+value(other),"  other:", "    wrong.field: "+value(other),
    "--- !u!114 &2","MonoBehaviour:", "  m_configObjects:", "    wrong.class: "+value(other),""];
  const data=fixture({[settings]:rows.join("\n"),"Assets/Decoy.asset":rows.join("\n")},[],
    [["Assets/Removed.asset.meta",gone],["Assets/Other.asset.meta",other]]);
  const result=await reviewRecoveryReferences(data);
  assert.deepEqual(result.issueSamples.map(r=>[r.source,r.line,r.configKey,r.guid]),[[settings,6,token,gone]]);
  assert.equal(result.potentialIssues,1);
});

test("Build Scene path occupancy advisory requires a unique different metadata GUID and actual payload",async()=>{
  const settings="ProjectSettings/EditorBuildSettings.asset",old="Assets/Old.unity",newPath="Assets/New.unity";
  const text="%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: "+old+"\n    guid: "+guid("a")+"\n  m_configObjects: {}\n";
  const base={[settings]:text,[newPath]:unityText()};
  for(const [name,entries,extraIds,expected] of [
    ["absent",{},[],undefined],
    ["payload only",{[old]:unityText()},[],undefined],
    ["metadata only",{[old+".meta"]:"meta"},[[old+".meta",guid("b")]],undefined],
    ["identified",{[old]:unityText(),[old+".meta"]:"meta"},[[old+".meta",guid("b")]],true],
    ["duplicate occupant",{[old]:unityText(),[old+".meta"]:"meta","Assets/Duplicate.unity.meta":"meta"},[[old+".meta",guid("b")],["Assets/Duplicate.unity.meta",guid("b")]],undefined],
  ]){
    const r=await reviewRecoveryReferences(fixture({...base,...entries},[[newPath+".meta",guid("a")],...extraIds]));
    assert.equal(r.counts.buildSceneGuidPresent,1,name);
    assert.equal(r.buildScenePathReview.mismatchCount,1,name);
    assert.equal(r.buildScenePathReview.samples[0].declaredPathOccupiedByDifferentGuid,expected,name);
  }
});

test("candidate assembly name review counts exact active-looking Assets declarations, not filenames or ambiguous JSON",async()=>{
  const all={};
  for(let i=0;i<7;i++) all["Assets/F"+i+"/Unrelated.asmdef"]=JSON.stringify({name:"Mixed.Runtime",references:["By.Name"]});
  for(const [path,data] of [
    ["Assets/Mixed.Runtime.asmdef",{name:"Mixed.runtime"}],
    ["Assets/NoName.asmdef",{nested:{name:"Mixed.Runtime"}}],
    ["Assets/File.json",{name:"Mixed.Runtime"}],["Assets/Other.asmref",{reference:"Mixed.Runtime"}],
    ["Assets/Examples~/Sample.asmdef",{name:"Mixed.Runtime"}],["Assets/.hidden/Hidden.asmdef",{name:"Mixed.Runtime"}],
    ["Assets/StreamingAssets/Raw.asmdef",{name:"Mixed.Runtime"}],["Assets/CVS/Ignored.asmdef",{name:"Mixed.Runtime"}],
    ["Packages/unused/Mod.asmdef",{name:"Mixed.Runtime"}],
  ]) all[path]=JSON.stringify(data);
  all["Assets/Double.asmdef"]='{"name":"First","na\\u006de":"Mixed.Runtime"}';
  const r=await reviewRecoveryReferences(fixture(all));
  const review=r.assemblyNameReview;
  assert.equal(review.duplicateNames,1); assert.equal(review.omittedSamples,0);
  assert.equal(review.samples[0].name,"Mixed.Runtime");
  assert.equal(review.samples[0].definitionCount,7);
  assert.deepEqual(review.samples[0].paths,[0,1,2,3,4].map(i=>"Assets/F"+i+"/Unrelated.asmdef"));
  assert.equal(r.potentialIssues,0);
});

test("assembly cycles require verified unambiguous local asmdefs, not asmrefs, raw assets, names, or edges leading into a cycle",async()=>{
  const entries={}, metas=[];
  function add(path,g,refs){
    entries[path]=JSON.stringify({name:path.split("/").at(-1),references:refs.map(x=>"GUID:"+guid(x))});
    metas.push([path+".meta",guid(g)]);
  }
  add("Assets/A.asmdef","1",["2","2","3","4","6","7","9"]);
  add("Assets/B/B.asmdef","2",["1"]);
  add("Assets/In/In.asmdef","3",["2"]);
  add("Assets/StreamingAssets/Test.asmdef","4",["1"]);
  add("Assets/Out/Out.asmdef","5",["1"]);
  add("Assets/D1/D1.asmdef","6",["1"]); add("Assets/D2/D2.asmdef","6",["1"]);
  add("Assets/Hidden~/T.asmdef","7",["1"]);
  add("Assets/Self/S.asmdef","8",["8"]);
  entries["Assets/Link/L.asmref"]=JSON.stringify({reference:"GUID:"+guid("1")});
  metas.push(["Assets/Link/L.asmref.meta",guid("9")]);
  entries["Assets/Out/Out.asmdef"]=JSON.stringify({name:"Out",references:["GUID:"+guid("1"),"By.Name"]});
  const r=await reviewRecoveryReferences(fixture(entries,metas));
  assert.equal(r.assemblyCycleReview.groupCount,2);
  assert.deepEqual(r.assemblyCycleReview.samples.map(x=>x.paths).sort((a,b)=>a[0].localeCompare(b[0])),
    [["Assets/A.asmdef","Assets/B/B.asmdef","Assets/In/In.asmdef"],["Assets/Self/S.asmdef"]]);
});
