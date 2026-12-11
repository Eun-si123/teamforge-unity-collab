import assert from "node:assert/strict";
import test from "node:test";
import { indexPlainPrefabSource, mergeUnityText } from "../src/recovery-unity-text-merge.mjs";
import { prefabGuid, prefabSource, overrideRow as row, instanceScene as scene } from "./recovery-unity-text-fixture.mjs";

const schema = indexPlainPrefabSource(Buffer.from(prefabSource()));
const sources = new Map([[prefabGuid,schema]]);
const merge = (b,l,h,options={prefabSources:sources})=>mergeUnityText(...[b,l,h].map(x=>Buffer.from(x)),options);
const x = value => row("11","m_LocalPosition.x",value);
const y = value => row("11","m_LocalPosition.y",value);

test("real-format instance overrides combine independent axis edits and preserve stripped placeholders",()=>{
  assert.equal(schema.get("11"),"Transform");
  assert.equal(schema.get("12"),"opaque");
  const b=scene([x("0"),y("0")]),l=scene([x("3"),y("0")]),h=scene([x("0"),y("4")]);
  const result=merge(b,l,h);
  assert.equal(result.kind,"prefab_overrides");
  assert.equal(result.bytes.toString(),scene([x("3"),y("4")]));
  assert.equal(merge(b,l,h,{}).state,"prefab_override_conflict");
});

test("independent new overrides and override reverts preserve Host ordering and common removals",()=>{
  const name=row("10","m_Name","Guest");
  const active=row("20","m_IsActive","0");
  const b=scene([x("0"),y("0")]),l=scene([y("0"),name]),h=scene([x("0"),y("2"),active]);
  assert.equal(merge(b,l,h).bytes.toString(),scene([y("2"),active,name]));
  assert.equal(merge(scene([]),scene([name]),scene([active])).bytes.toString(),scene([active,name]));
  assert.equal(merge(b,scene([]),scene([x("1"),y("0")])).state,"prefab_override_conflict");
});

test("same override conflict, coupled rotation and unknown script edits stay unresolved",()=>{
  assert.equal(merge(scene([x("0")]),scene([x("1")]),scene([x("2")])).state,"prefab_override_conflict");
  const rx=v=>row("11","m_LocalRotation.x",v), rw=v=>row("11","m_LocalRotation.w",v);
  assert.equal(merge(scene([rx("0"),rw("1")]),scene([rx("1"),rw("1")]),scene([rx("0"),rw("0")])).state,"prefab_override_conflict");
  const min=v=>row("12","minAngle",v),max=v=>row("12","maxAngle",v);
  assert.equal(merge(scene([min("0"),max("10")]),scene([min("0"),max("3")]),scene([min("8"),max("10")])).state,"prefab_override_conflict");
  // A custom field with a misleading built-in-looking property name.
  const customX=v=>row("12","m_LocalPosition.x",v),customY=v=>row("12","m_LocalPosition.y",v);
  assert.equal(merge(scene([customX("0"),customY("0")]),scene([customX("1"),customY("0")]),
    scene([customX("0"),customY("1")])).state,"prefab_override_conflict");
});

test("source/target identity, duplicate rows, structural overrides and stripped bindings are verified conservatively",()=>{
  const b=scene([x("0"),y("0")]),h=scene([x("0"),y("4")]);
  for(const l of [
    scene([x("1"),y("0"),x("2")]),
    scene([x("1"),y("0"),row("999","m_Name","Unknown")]),
    scene([x("1"),row("11","m_LocalPosition.y","0","{fileID: 0}","9".repeat(32))]),
    scene([x("1"),y("0")],{tail:["    m_RemovedComponents: []","    m_RemovedGameObjects:","    - {fileID: 20, guid: "+prefabGuid+", type: 3}","    m_AddedGameObjects: []","    m_AddedComponents: []"]}),
    scene([x("1"),y("0")]).replace("m_PrefabInstance: {fileID: 100}","m_PrefabInstance: {fileID: 999}"),
    scene([x("1"),y("0"),row("12","target","","{fileID: 999}")]),
    scene([x("1"),y("0")],{guid:"9".repeat(32)}),
  ]) assert.equal(merge(b,l,h).state,"prefab_override_conflict");
  assert.equal(indexPlainPrefabSource(Buffer.from(b)),null);
});

test("unchanged but invalid stripped source anchors do not establish a valid instance binding",()=>{
  const bad=text=>text.replace("m_CorrespondingSourceObject: {fileID: 11","m_CorrespondingSourceObject: {fileID: 999");
  assert.equal(merge(bad(scene([x("0"),y("0")])),bad(scene([x("3"),y("0")])),
    bad(scene([x("0"),y("4")]))).state,"prefab_override_conflict");
});

test("one-sided opaque override additions retain their exact order alongside an independent object edit",()=>{
  const a=row("12","minAngle","1"),b=row("12","maxAngle","10");
  const extra=row("12","customValue","4");
  const base=scene([a,b]).replace("--- !u!1660057539","--- !u!1 &99\nGameObject:\n  m_Name: Other\n--- !u!1660057539");
  const local=base.replace(a+"\n"+b,a+"\n"+extra+"\n"+b);
  const host=base.replace("m_Name: Other","m_Name: Renamed");
  assert.equal(merge(base,local,host).bytes.toString(),local.replace("m_Name: Other","m_Name: Renamed"));
});
