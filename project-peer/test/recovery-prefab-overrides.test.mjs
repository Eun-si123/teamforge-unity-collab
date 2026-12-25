import assert from "node:assert/strict";
import test from "node:test";
import { indexPlainPrefabSource, mergeUnityText } from "../src/recovery-unity-text-merge.mjs";
import { prefabGuid, prefabSource, colliderPrefab, overrideRow as row, instanceScene as scene, objectText } from "./recovery-unity-text-fixture.mjs";

const schema = indexPlainPrefabSource(Buffer.from(prefabSource()));
const sources = new Map([[prefabGuid,schema]]);
const merge = (b,l,h,options={prefabSources:sources})=>mergeUnityText(...[b,l,h].map(x=>Buffer.from(x)),options);
const x = value => row("11","m_LocalPosition.x",value);
const y = value => row("11","m_LocalPosition.y",value);

test("real-format instance overrides combine independent axis edits and preserve stripped placeholders",()=>{
  assert.equal(schema.get("11").kind,"Transform");
  assert.equal(schema.get("12").kind,"opaque");
  const b=scene([x("0"),y("0")]),l=scene([x("3"),y("0")]),h=scene([x("0"),y("4")]);
  const result=merge(b,l,h);
  assert.equal(result.kind,"prefab_overrides");
  assert.equal(result.bytes.toString(),scene([x("3"),y("4")]));
  assert.equal(merge(b,l,h,{}).state,"prefab_override_conflict");
});

test("placed Transform axes cannot compose through an ambiguous whole-vector or nonfinite override",()=>{
  const axis=(target,key,dim,value)=>row(target,key+"."+dim,value);
  for (const key of ["m_LocalPosition","m_LocalScale"]) {
    const v=(dim,value)=>axis("11",key,dim,value);
    const composed=(raw,a=v("x","4"),b=v("y","7"))=>{
      const base=scene(raw), local=scene([...raw,a]), host=scene([...raw,b]);
      for (const [l,h] of [[local,host],[host,local]]) {
        const result=merge(base,l,h);
        assert.equal(result.state,"prefab_override_conflict");
        assert.equal(result.bytes,undefined);
      }
    };
    composed([row("11",key,"")]); // unchanged whole-vector override on this Transform
    composed([v("z","3.403e38")]); // untouched coordinate, finite double but not a Unity float
    composed([],v("x","-3.403e38"));
    const other=axis("21",key,"z","3.403e38");
    const x=v("x","-3.4028235e38"), y=v("y","1.40129846e-45");
    assert.equal(merge(scene([other]),scene([other,x]),scene([other,y])).bytes.toString(),scene([other,y,x]));
    const unrelated=row("11",key==="m_LocalScale"?"m_LocalPosition":"m_LocalScale","");
    assert.equal(merge(scene([unrelated]),scene([unrelated,x]),scene([unrelated,y])).bytes.toString(),
      scene([unrelated,y,x]));
  }
});

test("placed rotation and Euler hints form one finite float group before composing a position edit",()=>{
  const rotation=(key,v="0",target="11")=>row(target,key,v);
  const rot=rotation("m_LocalRotation.y","1"), hint=rotation("m_LocalEulerAnglesHint.y","180"), pos=x("3");
  for (const opaque of [
    rotation("m_LocalRotation",""),rotation("m_LocalEulerAnglesHint",""),
    rotation("m_LocalRotation.w","3.403e38"),rotation("m_LocalEulerAnglesHint.z","1e999"),
    rotation("m_LocalRotation.Array.data[0]","0"),rotation("m_LocalEulerAnglesHint.w","3")
  ]) {
    for (const edit of [rot,hint]) {
      const base=scene([opaque]), turn=scene([opaque,edit]), move=scene([opaque,pos]);
      for (const [l,h] of [[turn,move],[move,turn]]) {
        assert.equal(merge(base,l,h).state,"prefab_override_conflict",opaque);
        assert.equal(merge(base,l,h).bytes,undefined);
      }
    }
  }
  for (const edit of [rotation("m_LocalRotation.x","-3.403e38"),rotation("m_LocalEulerAnglesHint.x","1e999")])
    assert.equal(merge(scene([]),scene([edit]),scene([pos])).state,"prefab_override_conflict");
  // A valid rotation bundle and its Revert compose with a position change; invalid
  // rotation on another Transform does not poison this instance's exact target.
  const other=rotation("m_LocalEulerAnglesHint","", "21");
  assert.equal(merge(scene([other]),scene([other,rot,hint]),scene([other,pos])).bytes?.toString(),scene([other,pos,rot,hint]));
  assert.equal(merge(scene([other,rot,hint]),scene([other]),scene([other,rot,hint,pos])).bytes?.toString(),scene([other,pos]));
  assert.equal(merge(scene([]),scene([rot]),scene([hint])).state,"prefab_override_conflict");
});

test("independent new overrides and override reverts preserve Host ordering and common removals",()=>{
  const name=row("10","m_Name","Guest");
  const active=row("20","m_IsActive","0");
  const b=scene([x("0"),y("0")]),l=scene([y("0"),name]),h=scene([x("0"),y("2"),active]);
  assert.equal(merge(b,l,h).bytes.toString(),scene([y("2"),active,name]));
  assert.equal(merge(scene([]),scene([name]),scene([active])).bytes.toString(),scene([active,name]));
  assert.equal(merge(b,scene([]),scene([x("1"),y("0")])).state,"prefab_override_conflict");
});

test("direct Prefab GameObject settings compose with a rename, not competing or unclassified rows",()=>{
  const options={prefabSources:sources,stableTagManager:true};
  const name=row("10","m_Name","Renamed");
  const layer=value=>row("10","m_Layer",value);
  for (const [key,value] of [["m_Layer","31"],["m_StaticEditorFlags","4"],["m_TagString","Blue Team"]]) {
    const setting=row("10",key,value);
    assert.equal(merge(scene([]),scene([setting]),scene([name]),options).bytes.toString(),scene([name,setting]));
    assert.equal(merge(scene([]),scene([name]),scene([setting]),options).bytes.toString(),scene([setting,name]));
    // Revert to Prefab default on one side and rename on the other.
    assert.equal(merge(scene([setting]),scene([]),scene([setting,name]),options).bytes.toString(),scene([name]));
    if(key!=="m_StaticEditorFlags")
      assert.equal(merge(scene([]),scene([setting]),scene([name])).state,"prefab_override_conflict");
  }
  for (const invalid of [layer("32"),layer("01"),layer("-1"),row("10","m_TagString","Blue "),
    row("10","m_TagString","*alias"),row("10","m_StaticEditorFlags","2147483648"),
    row("10","m_StaticEditorFlags","1e2"),row("10","m_Layer","","{fileID: 101}"),
    row("12","m_Layer","3"),row("11","m_TagString","Player")])
    assert.equal(merge(scene([]),scene([invalid]),scene([name]),options).state,"prefab_override_conflict",invalid);
  const flags=value=>row("10","m_StaticEditorFlags",value);
  assert.equal(merge(scene([]),scene([flags("1")]),scene([flags("2")]),options).state,"prefab_override_conflict");
  assert.equal(merge(scene([layer("1")]),scene([layer("2")]),scene([layer("3")]),options).state,"prefab_override_conflict");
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

test("direct instance overrides reject a parent that is not a Transform or is its own stripped object",()=>{
  const modify = (text,parent) => text.replace("m_TransformParent: {fileID: 0}","m_TransformParent: {fileID: "+parent+"}");
  const versions = [scene([x("0"),y("0")]),scene([x("3"),y("0")]),scene([x("0"),y("4")])];
  for(const id of ["100","101","9223372036854775807"])
    assert.equal(merge(...versions.map(text=>modify(text,id))).state,"prefab_override_conflict",id);
});

test("stripped placeholder must correspond to the same serialized class and not duplicate a source binding",()=>{
  const versions = [scene([x("0"),y("0")]),scene([x("3"),y("0")]),scene([x("0"),y("4")])];
  const wrongClass = text=>text.replace("m_CorrespondingSourceObject: {fileID: 11","m_CorrespondingSourceObject: {fileID: 10");
  assert.equal(merge(...versions.map(wrongClass)).state,"prefab_override_conflict");
  const duplicate = text=>text.replace("--- !u!1660057539","--- !u!4 &102 stripped\nTransform:\n  m_CorrespondingSourceObject: {fileID: 11, guid: "+prefabGuid+", type: 3}\n  m_PrefabInstance: {fileID: 100}\n  m_PrefabAsset: {fileID: 0}\n--- !u!1660057539");
  assert.equal(merge(...versions.map(duplicate)).state,"prefab_override_conflict");
});

test("object-reference overrides cannot also contain an independent nonempty scalar",()=>{
  const invalid=row("12","target","3","{fileID: 101}");
  const base=scene([x("0"),y("0")]).replace("--- !u!1660057539","--- !u!1 &99\nGameObject:\n  m_Name: Other\n--- !u!1660057539");
  const local=base.replace(y("0"),y("0")+"\n"+invalid);
  const host=base.replace("m_Name: Other","m_Name: Renamed");
  assert.equal(merge(base,local,host).state,"prefab_override_conflict");
  const valid=row("12","target","","{fileID: 101}");
  assert.equal(merge(base,local.replace(invalid,valid),host).bytes.toString(),
    local.replace(invalid,valid).replace("m_Name: Other","m_Name: Renamed"));
});

test("ordinary parent placement is retained; missing reciprocal links and ancestor cycles are not merged",()=>{
  // Only change the SceneRoots occurrence, not the parent's child link.
  const placed=(text,children=["101"],father="0")=>{
    const root=text.lastIndexOf("  - {fileID: 101}");
    const corrected=text.slice(0,root)+text.slice(root).replace("  - {fileID: 101}","  - {fileID: 201}");
    return corrected.replace("m_TransformParent: {fileID: 0}","m_TransformParent: {fileID: 201}")
      .replace("--- !u!1660057539",objectText("200","201","Container",{children,parent:father})+"--- !u!1660057539");
  };
  const versions=[scene([x("0"),y("0")]),scene([x("3"),y("0")]),scene([x("0"),y("4")])];
  assert.equal(merge(...versions.map(text=>placed(text))).bytes.toString(),placed(scene([x("3"),y("4")])));
  assert.equal(merge(...versions.map(text=>placed(text,[]))).state,"prefab_override_conflict");
  assert.equal(merge(...versions.map(text=>placed(text,["101","201"],"201"))).state,"prefab_override_conflict");
  assert.equal(merge(...versions.map(text=>placed(text,["101"],"101"))).state,"prefab_override_conflict");
});

function manyInstances(count,xValue,yValue) {
  const docs=[],roots=[];
  for(let i=0;i<count;i++){
    const id=100+2*i,placeholder=id+1;
    const text=scene([x(xValue),y(yValue)]);
    docs.push(text.slice(text.indexOf("--- !u!1001"),text.indexOf("--- !u!1660057539"))
      .replaceAll("&100\n","&"+id+"\n").replaceAll("&101 stripped","&"+placeholder+" stripped")
      .replaceAll("m_PrefabInstance: {fileID: 100}","m_PrefabInstance: {fileID: "+id+"}"));
    roots.push("  - {fileID: "+placeholder+"}");
  }
  return "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"+docs.join("")+
    "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n  m_Roots:\n"+roots.join("\n")+"\n";
}

test("many direct instances can share source IDs without sharing instance bindings",()=>{
  const n=300;
  const b=manyInstances(n,"0","0"),l=manyInstances(n,"3","0"),h=manyInstances(n,"0","4");
  assert.equal(merge(b,l,h).bytes.toString(),manyInstances(n,"3","4"));
  // Even an unrelated, unedited instance's invalid owner still blocks an
  // override merge, preserving the previous global check.
  const invalid=text=>text.replace("m_PrefabInstance: {fileID: 698}","m_PrefabInstance: {fileID: 999999}");
  assert.equal(merge(invalid(b),invalid(l),invalid(h)).state,"prefab_override_conflict");
  const firstEdited=b.replace("      value: 0","      value: 3");
  const secondEdited=b.replace("      propertyPath: m_LocalPosition.y\n      value: 0","      propertyPath: m_LocalPosition.y\n      value: 4");
  assert.equal(merge(invalid(b),invalid(firstEdited),invalid(secondEdited)).state,"prefab_override_conflict");
  assert.equal(merge(b,l.replace("m_PrefabInstance: {fileID: 698}","m_PrefabInstance: {fileID: 696}"),h).state,"prefab_override_conflict");
});

test("changed and reverted Prefab tag/layer rows need a matching project-settings donor across targets",()=>{
  const name=row("20","m_Name","Renamed child");
  for(const [key,oldValue,newValue] of [["m_Layer","7","8"],["m_TagString","Player","Enemy"]]) {
    const old=row("10",key,oldValue),next=row("10",key,newValue);
    const options=(local,host)=>({prefabSources:sources,tagLayerDonors:{local,host}});
    for(const desired of [[next],[]]) {
      const b=scene([old]), changed=scene(desired), other=scene([old,name]);
      assert.equal(merge(b,changed,other,options(false,true)).state,"prefab_override_conflict");
      assert.equal(merge(b,other,changed,options(true,false)).state,"prefab_override_conflict");
      for(const [l,h,scope] of [[changed,other,options(true,false)],[other,changed,options(false,true)]])
        assert.equal(merge(b,l,h,scope).bytes.toString(),scene([...desired,name]));
    }
  }
});

test("instance Collider center and shape are separate atomic Inspector groups, not arbitrary float fields",()=>{
  for(const type of ["Box","Sphere"]){
    const source=colliderPrefab(type);
    const options=src=>({prefabSources:new Map([[prefabGuid,indexPlainPrefabSource(Buffer.from(src))]])});
    const center=row("12","m_Center.x","-1.25"), size=row("12",type==="Box"?"m_Size.y":"m_Radius","2.5");
    const attempt=(l,h,src=source,b=[])=>merge(scene(b),scene(l),scene(h),options(src));
    assert.equal(attempt([center],[size]).bytes?.toString(),scene([size,center]));
    assert.equal(attempt([size],[center]).bytes?.toString(),scene([center,size]));
    assert.equal(attempt([],[center,size],source,[center]).bytes?.toString(),scene([size]));
    for(const bad of [row("12","m_Center.y","1"),row("12","m_Center.x","4"),row("12","m_Enabled","2"),
      row("12",type==="Box"?"m_Size.y":"m_Radius","-1"),row("12","m_Size.y","1e400"),
      row("12","m_Size.y","","{fileID: 101}")]){
      assert.equal(attempt([center],[bad]).state,"prefab_override_conflict");
    }
    const opaque=row("12","m_Center","");
    assert.equal(attempt([opaque,center],[opaque,size],source,[opaque]).state,"prefab_override_conflict");
    for(const malformed of [source.replace("serializedVersion: 3","serializedVersion: 9"),
      source.replace(type+"Collider:", "MonoBehaviour:"), source.replace("m_Center: {x: 0","m_Center: {x: 1e999")])
      assert.equal(attempt([center],[size],malformed).state,"prefab_override_conflict");
  }
});

test("placed CapsuleCollider v2: center is independent; radius, height and axis are one shape",()=>{
  // Layout checked against Unity's 6000.3.22f1 CharacterControllerSamples BasicCharacter.prefab.
  const source=colliderPrefab("Sphere").replace("!u!135","!u!136").replace("SphereCollider:","CapsuleCollider:")
    .replace("serializedVersion: 3","serializedVersion: 2").replace("  m_Radius: 1","  m_Radius: 0.5\n  m_Height: 2\n  m_Direction: 1");
  const center=row("12","m_Center.x","-1.25");
  const shape=[row("12","m_Radius","0.75"),row("12","m_Height","4"),row("12","m_Direction","2")];
  const attempt=(l,h,src=source)=>merge(scene([]),scene(l),scene(h),{
    prefabSources:new Map([[prefabGuid,indexPlainPrefabSource(Buffer.from(src))]])});
  for(const [a,b] of [[[center],shape],[shape,[center]]])
    assert.equal(attempt(a,b).bytes?.toString(),scene([...b,...a]));
  for(const a of shape) for(const b of shape) if(a!==b)
    assert.equal(attempt([a],[b]).state,"prefab_override_conflict");
  for(const bad of [row("12","m_Direction","3"),row("12","m_Direction","1.0"),row("12","m_Height","-1"),
    row("12","m_Radius","1e39"),row("12","m_Size.y","2"),row("12","m_Height","","{fileID: 101}")])
    assert.equal(attempt([center],[bad]).state,"prefab_override_conflict");
  for(const bad of [source.replace("!u!136","!u!135"),source.replace("serializedVersion: 2\n  m_Center","serializedVersion: 3\n  m_Center"),
    source.replace("m_Direction: 1","m_Direction: 3"),source.replace("m_Height: 2","m_Height: -2"),
    source.replace("m_Radius: 0.5","m_Radius: 1e39"),source.replace("  m_Height: 2\n","")])
    assert.equal(attempt([center],shape,bad).state,"prefab_override_conflict");
});

test("placed Collider checkbox overrides apply and revert beside the other donor's intact geometry",()=>{
  for(const type of ["Box","Sphere","Capsule"]) {
    const source=type==="Capsule"?colliderPrefab("Sphere").replace("!u!135","!u!136").replace("SphereCollider:","CapsuleCollider:")
      .replace("serializedVersion: 3","serializedVersion: 2").replace("  m_Radius: 1","  m_Radius: 1\n  m_Height: 3\n  m_Direction: 1"):colliderPrefab(type);
    const checked=row("12","m_Enabled","1"), unchecked=row("12","m_Enabled","0");
    const center=row("12","m_Center.x","-0.5"), size=row("12",type==="Box"?"m_Size.y":"m_Radius","2");
    const geometry=[center,size,...(type==="Capsule"?[row("12","m_Height","4"),row("12","m_Direction","2")]:[])];
    const attempt=(base,l,h,src=source)=>merge(scene(base),scene(l),scene(h),{
      prefabSources:new Map([[prefabGuid,indexPlainPrefabSource(Buffer.from(src))]])});
    for(const [src,flag] of [[source,unchecked],[source.replace("m_Enabled: 1","m_Enabled: 0"),checked]]) {
      for (const [l,h] of [[[flag],geometry],[geometry,[flag]]])
        assert.equal(attempt([],l,h,src).bytes?.toString(),scene([...h,...l]),type);
      for (const [l,h] of [[[],[flag,...geometry]],[[flag,...geometry],[]]])
        assert.equal(attempt([flag],l,h,src).bytes?.toString(),scene(geometry),type+" revert");
    }
    for(const invalid of [row("12","m_Enabled","true"),row("12","m_Enabled","01"),row("12","m_Enabled","","{fileID: 101}"),
      row("12","m_IsTrigger","1")])
      assert.equal(attempt([],[invalid],geometry).state,"prefab_override_conflict");
    for(const src of [source.replace("m_Enabled: 1","m_Enabled: 9"),source.replace("  m_Enabled: 1\n","")])
      assert.equal(attempt([],[unchecked],geometry,src).state,"prefab_override_conflict");
    // Preserve a competing group and reject splitting a donor's compound checkbox+geometry edit.
    assert.equal(attempt([],[unchecked,center],[size]).state,"prefab_override_conflict");
    assert.equal(attempt([],geometry,[row("12","m_Center.y","1"),unchecked]).state,"prefab_override_conflict");
    const opaque=row("12","m_Center","");
    assert.equal(attempt([opaque],[opaque,unchecked],[opaque,...geometry]).state,"prefab_override_conflict");
  }
});
