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
  },[["Assets/Moved Paint.mat.meta",target],["Assets/Model.FBX.meta",model],["Assets/Poison.fbx.meta",model],["Assets/Big.fbx.meta",model]],[["Assets/Paint.mat.meta",target],["Assets/Gone.mat.meta",gone],["Assets/Decoy.mat.meta",decoy]]);
  const r=await reviewRecoveryReferences(data);
  assert.deepEqual(r.coverage,{scanned:1,partial:1,outside_format:0,unsupported_text:0,file_budget:1,index_budget:0,metadata_excluded:2});
  assert.equal(r.counts.externalAnchorPresent,1);
  assert.equal(r.potentialIssues,1);
  assert.deepEqual(r.issueSamples.map(x=>[x.source,x.kind,x.status,x.priorPaths]),[
    ["Assets/Model.FBX.meta","modelMaterialRemap","knownGuidNotIndexed",["Assets/Gone.mat"]]]);
  assert.equal(r.requiresUnityReview,true);
});

test("canonical wrapped Unity asset pointers preserve the warning and opening line", async () => {
  const oneLine = source([["m_Shader",pptr("-64655",guid("b"),"3")]]);
  const wrapped = oneLine.replace(", type: 3}","\u002c\n    type: 3}");
  const expected = oneLine.split("\n").findIndex(line=>line.includes("m_Shader"))+1;
  const data = fixture({"Assets/Mat.mat":wrapped.replaceAll("\n","\r\n")},[],[["Assets/Removed.shadergraph.meta",guid("b")]]);
  const result = await reviewRecoveryReferences(data);
  assert.equal(result.coverage.scanned,1);
  assert.equal(result.potentialIssues,1);
  assert.equal(result.issueSamples[0].status,"knownGuidNotIndexed");
  assert.equal(result.issueSamples[0].line,expected);
  assert.equal(result.requiresUnityReview,true);
});

test("unknown wrap, comments and text blocks do not claim asset references", async () => {
  const wrapped = pptr("41",guid("b"),"3").replace(", type: 3}","\u002c\n    type: 3}");
  const data = fixture({
    "Assets/Malformed.mat":source([["m_Shader",wrapped.replace("    type:","  type:")]]),
    "Assets/TooLong.mat":source([["m_Shader",wrapped.replace("type: 3}","type: "+ "1".repeat(260*1024)+"}")]]),
    "Assets/Comment.mat":source([["m_Shader",wrapped]]).replace("  m_Shader:", "  # m_Shader:"),
    "Assets/Text.asset":source([["literal","|\n    m_Shader: "+wrapped.replace("\n    ","\n      ")]]),
  },[],[["Assets/Removed.shadergraph.meta",guid("b")]]);
  const result=await reviewRecoveryReferences(data);
  assert.equal(result.potentialIssues,0);
  assert.equal(result.coverage.partial,2);
  assert.equal(result.coverage.file_budget,1);
  assert.equal(result.coverage.unsupported_text,1);
  assert.equal(result.requiresUnityReview,true);
});

const importer = (referenceGuid = guid("b")) => [
  "fileFormatVersion: 2", "guid: "+guid("a"), "ModelImporter:", "  serializedVersion: 27",
  "  externalObjects:", "  - first:", "      type: UnityEngine:Material",
  "      assembly: UnityEngine.CoreModule", "      name: Sample",
  "    second: "+pptr("42",referenceGuid), "  materials:", "    importMaterials: 1", "",
].join("\n");

test("verified FBX importer Material remaps provide bounded partial review", async () => {
  const path = "Assets/Boat.fbx.meta";
  const material = unityText().replace("&9223372036854775807","&42");
  const removed = fixture({[path]:importer().replaceAll("\n","\r\n")},[[path,guid("a")]],[
    ["Assets/Deleted.mat.meta",guid("b")],
  ]);
  const result = await reviewRecoveryReferences(removed);
  assert.equal(result.coverage.partial,1);
  assert.equal(result.coverage.metadata_excluded,0);
  assert.deepEqual(result.issueSamples.map(x=>[x.source,x.line,x.status]),[[path,10,"knownGuidNotIndexed"]]);
  assert.equal(result.requiresUnityReview,true);
  const restored = fixture({[path]:importer(),"Assets/Restored.mat":material},[
    [path,guid("a")],["Assets/Restored.mat.meta",guid("b")],
  ]);
  assert.equal((await reviewRecoveryReferences(restored)).counts.externalAnchorPresent,1);
  removed.files[0].fileHash = guid("b").repeat(2);
  await assert.rejects(reviewRecoveryReferences(removed),{code:"file_verification_failed"});
});

test("FBX metadata scope excludes ambiguous fields and enforces scan bounds", async () => {
  const asMap = [
    ["Assets/Scalar.fbx.meta", importer().replace("  externalObjects:","  custom: |\n  externalObjects:")],
    ["Assets/Duplicate.fbx.meta", importer().replace("  materials:","  externalObjects:\n  materials:")],
    ["Assets/Unknown.fbx.meta", importer().replace("UnityEngine:Material","UnityEngine:Mesh")],
    ["Assets/NonCanonical.fbx.meta", importer().replace("    second:","      second:")],
    ["Assets/Long.fbx.meta", importer()+"x".repeat(130*1024)],
    ["Assets/Other.png.meta", importer()],
  ];
  const result = await reviewRecoveryReferences(fixture(Object.fromEntries(asMap),
    asMap.map(([path])=>[path,guid("a")]),[["Assets/Removed.mat.meta",guid("b")]]));
  assert.equal(result.potentialIssues,0);
  assert.equal(result.coverage.partial,0);
  assert.equal(result.coverage.metadata_excluded,5);
  assert.equal(result.coverage.file_budget,1);
  assert.equal(result.requiresUnityReview,true);
});

test("combined FBX sidecar reads cannot exceed the importer review budget", async () => {
  const text = importer()+"  note: "+"x".repeat(120*1024)+"\n";
  const entries = Array.from({length:71},(_,index)=>["Assets/Boat"+index+".fbx.meta",text]);
  const data = fixture(Object.fromEntries(entries),entries.map(([path])=>[path,guid("a")]),
    [["Assets/Removed.mat.meta",guid("b")]]);
  let readBytes = 0;
  const read = data.store.read;
  data.store.read = async (hash,size) => { readBytes += size; return read(hash,size); };
  const result = await reviewRecoveryReferences(data);
  assert.ok(readBytes <= 8*1024*1024);
  assert.ok(result.coverage.file_budget > 0);
  assert.equal(result.coverage.partial+result.coverage.file_budget,entries.length);
  assert.equal(result.potentialIssues,result.coverage.partial);
});

test("build Scene path reuse needs an enabled row, a unique GUID target and an actual alternate payload",async()=>{
  const settings="ProjectSettings/EditorBuildSettings.asset", old="Assets/Start Room.unity", moved="Assets/New.unity";
  const row=(on,path)=>"  - enabled: "+on+"\n    path: "+path+"\n    guid: "+guid("A")+"\n";
  const text="%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n"+
    row(0,old)+row(1,old)+row(1,moved);
  const ids=[[moved+".meta",guid("a")],[old+".meta",guid("b")]];
  const entries={[settings]:text,[moved]:unityText(),[old]:unityText()};
  const check=(entries,ids)=>reviewRecoveryReferences(fixture(entries,ids));
  const r=await check(entries,ids);
  assert.equal(r.counts.buildSceneGuidPresent,1);
  assert.equal(r.counts.buildScenePathReused,1);
  assert.deepEqual(r.issueSamples.map(x=>[x.line,x.scenePath,x.target]),[[11,old,moved]]);
  assert.equal((await check(entries,ids.slice(0,1))).potentialIssues,0);
  assert.equal((await check({[settings]:text,[moved]:unityText()},ids)).potentialIssues,0);
  for (const ambiguous of [
    text+"\n    enabled: 0\n",
    text+"\n    # keep checking the same row\n    guid: "+guid("b")+"\n",
    text+"EditorBuildSettings:\n"+row(0,old),
    text+"...\n"+row(1,old),
    text+"  m_Scenes: []\n",
    text+'  "m_Scenes": []\n',
    text+"--- !u!1045 &2\nEditorBuildSettings:\n  m_Scenes: []\n",
    text.replace("    guid: "+guid("A")+"\n","    guid: "+guid("A")+"\n    guid: "+guid("b")+"\n"),
  ]) {
    const report=await check({...entries,[settings]:ambiguous},ids);
    assert.equal(report.counts.buildScenePathReused,0);
    assert.deepEqual(report.coverageSamples,[{path:settings,state:"unsupported_text"}]);
    assert.equal(report.requiresUnityReview,true);
  }
  const withTrivia=await check({...entries,[settings]:text+"\n    # trailing comment only: |\n"},ids);
  assert.equal(withTrivia.counts.buildScenePathReused,1);
  assert.equal(withTrivia.coverage.unsupported_text,0);
  const duplicate=await check(entries,[...ids,["Assets/Other.unity.meta",guid("a")]]);
  assert.equal(duplicate.counts.duplicateGuid,2);
  assert.equal(duplicate.counts.buildScenePathReused,0);
});

test("case-insensitive build Scene fallback requires one real payload with a different known GUID", async()=>{
  const settings="ProjectSettings/EditorBuildSettings.asset";
  const row="Assets/PLAYABLE.unity", occupant="Assets/Playable.unity", moved="Assets/Moved.unity";
  const text="%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_Scenes:\n"+
    "  - enabled: 1\n    path: "+row+"\n    guid: "+guid("a")+"\n";
  const files={[settings]:text,[moved]:unityText(),[occupant]:unityText()};
  const ids=[[moved+".meta",guid("a")],[occupant+".meta",guid("b")]];
  const check=(entries,identities)=>reviewRecoveryReferences(fixture(entries,identities));
  const collision=await check(files,ids);
  assert.deepEqual(collision.issueSamples.map(x=>[x.scenePath,x.caseInsensitiveOccupant,x.target]),[[row,occupant,moved]]);
  const cases=[
    [{[settings]:text,[moved]:unityText()},ids], // sidecar alone
    [{[settings]:text,[occupant]:unityText()},[[occupant+".meta",guid("a")]]], // same Scene, case only
    [{...files,"Assets/playable.unity":unityText()},ids], // two payload names for one folded key
    [{...files,[settings]:text.replace("enabled: 1","enabled: 0")},ids],
    [{...files,[settings]:text.replace(row,row+" # trailing comment")},ids],
  ];
  for (const [entries,identities] of cases)
    assert.equal((await check(entries,identities)).counts.buildScenePathReused,0);
});
