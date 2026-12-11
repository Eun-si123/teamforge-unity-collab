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
