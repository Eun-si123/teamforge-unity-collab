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
  },[["Assets/Moved Paint.mat.meta",target]],[["Assets/Paint.mat.meta",target],["Assets/Gone.mat.meta",gone],["Assets/Decoy.mat.meta",decoy]]);
  const r=await reviewRecoveryReferences(data);
  assert.deepEqual(r.coverage,{scanned:2,partial:0,outside_format:0,unsupported_text:1,file_budget:1,index_budget:0,metadata_excluded:1});
  assert.equal(r.counts.externalAnchorPresent,1);
  assert.equal(r.potentialIssues,1);
  assert.deepEqual(r.issueSamples.map(x=>[x.source,x.kind,x.status,x.priorPaths]),[
    ["Assets/Model.FBX.meta","modelMaterialRemap","knownGuidNotIndexed",["Assets/Gone.mat"]]]);
  assert.equal(r.requiresUnityReview,true);
});
