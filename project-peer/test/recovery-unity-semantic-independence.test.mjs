import assert from "node:assert/strict";
import test from "node:test";
import {mergeUnityText} from "../src/recovery-unity-text-merge.mjs";
import {objectText, sceneGraphText} from "./recovery-unity-text-fixture.mjs";
const script = (id,guid) => `--- !u!114 &${id}
MonoBehaviour:
  m_GameObject: {fileID: 10}
  m_Script: {fileID: 11500000, guid: ${guid}, type: 3}
`;
const baseComponent = script("12","a".repeat(32));
const dependentComponent = script("13","b".repeat(32));
const scene = (a, parts, bName="Other") => Buffer.from(sceneGraphText(
 [objectText("10","11","Machine",{components:a}),...parts,objectText("20","21",bName)],["11","21"]));
test("component membership on the same owner is not independent without a schema",()=>{
 const base=scene(["12"],[baseComponent]);
 const host=scene([],[]);
 const guest=scene(["12","13"],[baseComponent,dependentComponent]);
 const result=mergeUnityText(base,guest,host);
 assert.equal(result.state,"structural_conflict",result.bytes?.toString());
});
test("one side removing a component can merge with an edit on another GameObject",()=>{
 const base=scene(["12"],[baseComponent]);
 const host=scene([],[]);
 const guest=scene(["12"],[baseComponent],"Renamed");
 const result=mergeUnityText(base,guest,host);
 assert.equal(result.state,"merged");
 assert.match(result.bytes.toString(),/m_Name: Renamed/);
 assert.doesNotMatch(result.bytes.toString(),/!u!114 &12/);
});

test("RectTransform coupled anchors stay atomic across two-sided edits", () => {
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
  const b=make(),l=make(0.75,1),h=make(0,0.25);const result=mergeUnityText(b,l,h); const swapped=mergeUnityText(b,h,l);
  assert.deepEqual([span(b),span(l),span(h)],[100,25,25]);
  for(const x of [result,swapped]) {assert.equal(x.state,'property_conflict');assert.equal(x.bytes,undefined);}
  const ctrl=mergeUnityText(b,l,make(0,1,'NewPanel'));assert.equal(span(ctrl.bytes),25);assert.ok(ctrl.bytes.includes('NewPanel'));
  const equal=mergeUnityText(b,l,l);assert.deepEqual(equal.bytes,l);
});
