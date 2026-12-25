import assert from "node:assert/strict";
import test from "node:test";
import { mergeUnityText, indexPlainPrefabSource, UNITY_TEXT_MERGE_LINES, UNITY_TEXT_MERGE_DOCUMENTS, UNITY_TEXT_MERGE_LINE_LENGTH } from "../src/recovery-unity-text-merge.mjs";

import { unityText, objectText, sceneGraphText, colliderScene, pointLightScene, orthoCameraScene, withSpectatorCamera } from "./recovery-unity-text-fixture.mjs";
const merge = (...texts) => mergeUnityText(...texts.map(t => Buffer.from(t)));

test("Unity document IDs and independent object properties / vector coordinates merge without reserializing fileIDs", () => {
  const result = merge(unityText(), unityText("3","0","Guest"), unityText("0","4","Cube","0"));
  assert.equal(result.state, "merged");
  assert.equal(result.bytes.toString(), unityText("3","4","Guest","0"));
});
test("Transform axis edits only compose a canonical three-dimensional Unity vector", () => {
  for (const key of ["m_LocalPosition","m_LocalScale"]) {
    const scene = (map) => unityText().replace(new RegExp("  "+key+": [^\\n]+"),"  "+key+": "+map);
    for (const map of [
      (x,y) => "{x: "+x+", y: "+y+"}",
      (r,g) => "{r: "+r+", g: "+g+", b: 0, a: 1}",
    ]) {
      const base=scene(map(1,1)), guest=scene(map(2,1)), host=scene(map(1,3));
      for (const [left,right] of [[guest,host],[host,guest]])
        assert.equal(merge(base,left,right).state,"property_conflict",key+" "+map(1,1));
    }
    const xyz=(x,y) => scene("{x: "+x+", y: "+y+", z: 1}");
    assert.equal(merge(xyz(1,1),xyz(2,1),xyz(1,3)).bytes.toString(),xyz(2,3));
  }
});

test("independent Inspector axis edits never synthesize an overflowing Unity Transform", () => {
  for (const key of ["m_LocalPosition","m_LocalScale"]) {
    const xyz=(x,y,z="0")=>unityText().replace(new RegExp("  "+key+": [^\\n]+"),
      "  "+key+": {x: "+x+", y: "+y+", z: "+z+"}");
    const base=xyz("0","0");
    for (const excess of ["3.403e38","-3.403e38","1e400"]) {
      const left=xyz(excess,"0"), right=xyz("0","-2");
      for (const pair of [[left,right],[right,left]])
        assert.equal(merge(base,...pair).state,"property_conflict",key+" "+excess);
      // Even when the invalid value is an *untouched* coordinate, do not
      // produce a new composite vector with no finite in-Editor meaning.
      assert.equal(merge(xyz("0","0",excess),xyz("1","0",excess),xyz("0","1",excess)).state,"property_conflict");
    }
    // Large finite floats, negative scale and subnormals stay byte-exact.
    const a=xyz("-3.4028235e38","0"), b=xyz("0","1.40129846e-45");
    assert.equal(merge(base,a,b).bytes.toString(),xyz("-3.4028235e38","1.40129846e-45"));
    assert.equal(merge(base,b,a).bytes.toString(),xyz("-3.4028235e38","1.40129846e-45"));
  }
});

test("same property conflict, rotation components, hierarchy edits and incomplete object deletion remain unresolved", () => {
  const base = unityText();
  assert.equal(merge(base, unityText("1"), unityText("2")).state, "property_conflict");
  const rotate = (x,y) => base.replace("x: 0, y: 0, z: 0, w: 1", "x: " + x + ", y: " + y + ", z: 0, w: 1");
  assert.equal(merge(base, rotate("1","0"), rotate("0","1")).state, "property_conflict");
  assert.equal(merge(base, base.replace("m_Father: {fileID: 0}", "m_Father: {fileID: 9}"), unityText("0","0","Host")).state, "structural_conflict");
  assert.equal(merge(base, base.slice(0,base.indexOf("--- !u!4")), unityText("1")).state, "structural_conflict");
});
test("Transform quaternion and Euler hint may not be spliced across sides; position remains independent", () => {
  const pose = (turn, hint, x = "0", y = "0") => unityText(x,y)
    .replace("y: 0, z: 0, w: 1", turn ? "y: 1, z: 0, w: 0" : "y: 0, z: 0, w: 1") +
    "  m_LocalEulerAnglesHint: {x: 0, y: " + hint + ", z: 0}\n";
  const base = pose(false,0);
  for (const reverse of [false,true]) {
    const combine = (a,b) => reverse ? merge(base,b,a) : merge(base,a,b);
    assert.equal(combine(pose(true,0),pose(false,360)).state, "property_conflict");
    const rotated = pose(true,180,"3");
    for (const other of [pose(false,0,"0","4"), pose(true,180,"0","4"), pose(true,0,"0","4")])
      assert.equal(combine(rotated,other).bytes.toString(), pose(true,180,"3","4"));
  }
});

test("nested property blocks are preserved as whole values, and ambiguous serialization is not guessed", () => {
  const base = unityText().replace("  m_IsActive: 1", "  m_IsActive: 1\n  custom:\n    values:\n    - 1\n    - 2");
  const local = base.replace("    - 2","    - 3");
  const host = base.replace("m_Name: Cube","m_Name: Host");
  assert.equal(merge(base,local,host).bytes.toString(),local.replace("m_Name: Cube","m_Name: Host"));
  assert.equal(merge(base, local, base.replace("    - 1","    - 4")).state,"property_conflict");
  assert.equal(merge(base, base.replace("  m_Name: Cube", '  m_Name: "unterminated'),host).state,"property_conflict");
  assert.equal(merge(base,base.replace("  m_Name: Cube","  m_Name: Cube\n  m_Name: Other"),host).state,"property_conflict");
  assert.equal(merge(base,base.replace("&9223372036854775806","&9223372036854775807"),host).state,"unsupported_text");
});
test("preserves Host CRLF and BOM; rejects binary and unsupported header", () => {
  const host = "\uFEFF" + unityText("0","4").replaceAll("\n","\r\n");
  const result = merge(unityText(),unityText("3"),host);
  assert.equal(result.bytes.toString(), "\uFEFF" + unityText("3","4").replaceAll("\n","\r\n"));
  assert.equal(mergeUnityText(Buffer.from([255]),Buffer.from(unityText()),Buffer.from(host)).state,"unsupported_text");
  assert.equal(merge("not YAML",unityText(),host).state,"unsupported_text");
});

test("custom numeric maps are atomic even when their shapes resemble vectors", () => {
  const base = unityText() + "--- !u!114 &42\nMonoBehaviour:\n  m_GameObject: {fileID: 9223372036854775807}\n  angleBounds: {x: 0, y: 10, z: 0}\n  m_LocalPosition: {x: 0, y: 10, z: 0}\n";
  for (const key of ["angleBounds", "m_LocalPosition"]) {
    const local = base.replace(key + ": {x: 0, y: 10", key + ": {x: 0, y: 3");
    const host = base.replace(key + ": {x: 0, y: 10", key + ": {x: 8, y: 10");
    assert.equal(merge(base, local, host).state, "property_conflict");
  }
  const local = base.replace("angleBounds: {x: 0, y: 10", "angleBounds: {x: 0, y: 3");
  const host = base.replace("m_Name: Cube", "m_Name: Host");
  assert.equal(merge(base, local, host).bytes.toString(), local.replace("m_Name: Cube", "m_Name: Host"));
});

test("one-side root insertion and independent surviving-object edits retain the new graph and exact ordering", () => {
  const a = objectText("10","11","A");
  const b = objectText("20","21","B");
  const c = objectText("30","31","C");
  const base = sceneGraphText([a,b],["11","21"]);
  const structure = sceneGraphText([a,c,b],["11","31","21"]);
  const edit = sceneGraphText([objectText("10","11","Edited A"),b],["11","21"]);
  const expected = sceneGraphText([objectText("10","11","Edited A"),c,b],["11","31","21"]);
  for (const inputs of [[base,structure,edit],[base,edit,structure]]) {
    const result = merge(...inputs);
    assert.equal(result.state,"merged");
    assert.equal(result.bytes.toString(),expected);
    assert.equal(result.kind,"object_membership");
  }
});

test("a structural merge still requires the Tag/Layer donor's project context for a retained object", () => {
  const settings=(obj, layer)=>obj.replace("  m_IsActive: 1", "  m_IsActive: 1\n  m_Layer: "+layer);
  const a=settings(objectText("10","11","A"),"0"), b=objectText("20","21","B");
  const c=objectText("30","31","C"), left=a.replace("m_Layer: 0","m_Layer: 8");
  const base=sceneGraphText([a,b],["11","21"]);
  const local=sceneGraphText([left,b],["11","21"]);
  const host=sceneGraphText([a,c,b],["11","31","21"]);
  assert.equal(merge(base,local,host).state,"property_conflict");
  const compatible=mergeUnityText(...[base,local,host].map(x=>Buffer.from(x)),
    {tagLayerDonors:{local:true,host:false}});
  assert.equal(compatible.bytes.toString(),sceneGraphText([left,c,b],["11","31","21"]));
});

test("one-side child creation and component creation preserve reciprocal parent and owner links", () => {
  const a = objectText("10","11","A");
  const b = objectText("20","21","B");
  const base = sceneGraphText([a,b],["11","21"]);
  const c = objectText("30","31","Child",{parent:"11",components:["32"]});
  const collider = "--- !u!65 &32\nBoxCollider:\n  m_GameObject: {fileID: 30}\n  m_Size: {x: 1, y: 1, z: 1}\n";
  const parent = objectText("10","11","A",{children:["31"]});
  const structure = sceneGraphText([parent,c,collider,b],["11","21"]);
  const editedB = objectText("20","21","Edited B");
  const edit = sceneGraphText([a,editedB],["11","21"]);
  const result = merge(base,structure,edit);
  assert.equal(result.state,"merged");
  assert.equal(result.bytes.toString(),sceneGraphText([parent,c,collider,editedB],["11","21"]));
  assert.equal(merge(base,structure.replace("m_GameObject: {fileID: 30}\n  m_Size","m_GameObject: {fileID: 20}\n  m_Size"),edit).state,"structural_conflict");
  assert.equal(merge(base,structure.replace("m_Father: {fileID: 11}","m_Father: {fileID: 21}"),edit).state,"structural_conflict");
});

test("one-side deletion combines unrelated edits but rejects delete/edit and newly dangling references", () => {
  const a = objectText("10","11","A");
  const b = objectText("20","21","B");
  const base = sceneGraphText([a,b],["11","21"]);
  const deletion = sceneGraphText([a],["11"]);
  const editedA = objectText("10","11","Edited A");
  const edit = sceneGraphText([editedA,b],["11","21"]);
  assert.equal(merge(base, deletion,edit).bytes.toString(),sceneGraphText([editedA],["11"]));
  const editedB = sceneGraphText([a,objectText("20","21","Edited B")],["11","21"]);
  assert.equal(merge(base,deletion,editedB).state,"structural_conflict");
  const newRef = sceneGraphText([a,b],["11","21"]).replace("  m_Name: A","  target: {fileID: 0}\n  m_Name: A");
  const deletionWithRef = sceneGraphText([a],["11"]).replace("  m_Name: A","  target: {fileID: 0}\n  m_Name: A");
  const editRef = newRef.replace("target: {fileID: 0}","target: {fileID: 21}");
  assert.equal(merge(newRef,deletionWithRef,editRef).state,"structural_conflict");
  const externalRef = newRef.replace("target: {fileID: 0}","target: {fileID: 21, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}");
  assert.equal(merge(newRef,deletionWithRef,externalRef).state,"merged");
});

test("structural graph merges independent membership and root reorder but refuses cycles and conflicting parent edits", () => {
  const a = objectText("10","11","A");
  const b = objectText("20","21","B");
  const c = objectText("30","31","C");
  const base = sceneGraphText([a,b],["11","21"]);
  const structure = sceneGraphText([a,b,c],["11","21","31"]);
  const bothStructure = sceneGraphText([a,objectText("40","41","D"),b],["11","41","21"]);
  const edit = sceneGraphText([objectText("10","11","Edited A"),b],["11","21"]);
  assert.equal(merge(base,structure,bothStructure).bytes.toString(),
    sceneGraphText([a,objectText("40","41","D"),b,c],["11","41","21","31"]));
  assert.equal(merge(base,sceneGraphText([a,b,c],["21","11","31"]),edit).bytes.toString(),sceneGraphText([objectText("10","11","Edited A"),b,c],["21","11","31"]));
  const cycle = sceneGraphText([objectText("10","11","A",{parent:"31",children:["31"]}),b,
    objectText("30","31","C",{parent:"11",children:["11"]})],["21"]);
  assert.equal(merge(base,cycle,edit).state,"structural_conflict");
  const child = sceneGraphText([objectText("10","11","A",{children:["31"]}),b,objectText("30","31","C",{parent:"11"})],["11","21"]);
  const movedParent = sceneGraphText([objectText("10","11","A",{position:"5"}),b],["11","21"]);
  assert.equal(merge(base,child,movedParent).state,"structural_conflict");
});

test("structural merges do not guess noncanonical reference encodings or stripped Prefab ownership", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B");
  const base = sceneGraphText([a,b],["11","21"]);
  const deletion = sceneGraphText([a],["11"]);
  const baseWithList = base.replace("m_Name: A", "targets: []\n  m_Name: A");
  const deletionWithList = deletion.replace("m_Name: A", "targets: []\n  m_Name: A");
  const edited = baseWithList.replace("targets: []", "targets: [{fileID: 21}]");
  assert.equal(merge(baseWithList,deletionWithList,edited).state,"structural_conflict");
  const stripped = base.replace("--- !u!4 &21","--- !u!4 &21 stripped");
  assert.equal(merge(stripped,deletion,stripped.replace("m_Name: A","m_Name: Edited")).state,"structural_conflict");
});

test("ordinary Prefab component addition and child deletion preserve unrelated property edits without SceneRoots", () => {
  const root = objectText("10","11","Root",{children:["21"]});
  const child = objectText("20","21","Child",{parent:"11"});
  const wrap = docs => "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"+docs.join("");
  const base = wrap([root,child]);
  const collider = "--- !u!65 &32\nBoxCollider:\n  m_GameObject: {fileID: 10}\n  m_Size: {x: 1, y: 1, z: 1}\n";
  const attached = objectText("10","11","Root",{children:["21"],components:["32"]});
  const structure = wrap([attached,child,collider]);
  const renamedChild = objectText("20","21","Edited Child",{parent:"11"});
  assert.equal(merge(base,structure,wrap([root,renamedChild])).bytes.toString(),wrap([attached,renamedChild,collider]));
  const removed = objectText("10","11","Root");
  const moved = objectText("10","11","Root",{children:["21"],position:"5"});
  // Both edits affect the same Transform document.
  assert.equal(merge(base,wrap([removed]),wrap([moved,child])).state,"structural_conflict");
  const renamed = objectText("10","11","Renamed",{children:["21"]});
  assert.equal(merge(base,wrap([removed]),wrap([renamed,child])).bytes.toString(),wrap([objectText("10","11","Renamed")]));
});

test("custom scalar fields with coupled invariants do not auto-compose", () => {
  const base = unityText() + "--- !u!114 &42\nMonoBehaviour:\n  minAngle: 0\n  maxAngle: 10\n";
  const local = base.replace("maxAngle: 10","maxAngle: 3");
  const host = base.replace("minAngle: 0","minAngle: 8");
  assert.equal(merge(base,local,host).state,"property_conflict");
  assert.equal(merge(base,local,base.replace("m_Name: Cube","m_Name: Host")).bytes.toString(),
    local.replace("m_Name: Cube","m_Name: Host"));
});

test("simultaneous insertions in the same gap retain Host order then Guest order, including child lists", () => {
  const a = objectText("10","11","A");
  const b = objectText("20","21","B");
  const c = objectText("30","31","C");
  const d = objectText("40","41","D");
  const base = sceneGraphText([a,b],["11","21"]);
  const local = sceneGraphText([a,c,b],["11","31","21"]);
  const host = sceneGraphText([a,d,b],["11","41","21"]);
  assert.equal(merge(base,local,host).bytes.toString(),sceneGraphText([a,d,c,b],["11","41","31","21"]));
  const childC = objectText("30","31","C",{parent:"11"});
  const childD = objectText("40","41","D",{parent:"11"});
  const parentC = objectText("10","11","A",{children:["31"]});
  const parentD = objectText("10","11","A",{children:["41"]});
  const parentBoth = objectText("10","11","A",{children:["41","31"]});
  assert.equal(merge(base,sceneGraphText([parentC,childC,b],["11","21"]),
    sceneGraphText([parentD,childD,b],["11","21"])).bytes.toString(),
    sceneGraphText([parentBoth,childD,childC,b],["11","21"]));
});

test("independent deletions, common deletion, and concurrent add/delete combine without resurrecting IDs", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B"), c = objectText("30","31","C");
  const d = objectText("40","41","D");
  const base = sceneGraphText([a,b,c],["11","21","31"]);
  const local = sceneGraphText([a,c],["11","31"]), host = sceneGraphText([b,c],["21","31"]);
  assert.equal(merge(base,local,host).bytes.toString(),sceneGraphText([c],["31"]));
  assert.equal(merge(base,local,local).bytes.toString(),local);
  assert.equal(merge(base,local,sceneGraphText([a,b,d,c],["11","21","41","31"])).bytes.toString(),
    sceneGraphText([a,d,c],["11","41","31"]));
});

test("simultaneous allocation of identical fileIDs is not collapsed; shared-list component additions stay explicit", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B");
  const base = sceneGraphText([a,b],["11","21"]);
  const c = objectText("30","31","C");
  const d = objectText("30","31","D");
  assert.equal(merge(base,sceneGraphText([a,b,c],["11","21","31"]),
    sceneGraphText([a,b,d],["11","21","31"])).state,"structural_conflict");
  const collider = (id,owner) => "--- !u!65 &"+id+"\nBoxCollider:\n  m_GameObject: {fileID: "+owner+"}\n";
  const local = sceneGraphText([objectText("10","11","A",{components:["32"]}),collider("32","10"),b],["11","21"]);
  const host = sceneGraphText([a,objectText("20","21","B",{components:["42"]}),collider("42","20")],["11","21"]);
  assert.equal(merge(base,local,host).bytes.toString(),sceneGraphText([
    objectText("10","11","A",{components:["32"]}),collider("32","10"),
    objectText("20","21","B",{components:["42"]}),collider("42","20")],["11","21"]));
  const sameOwner = sceneGraphText([objectText("10","11","A",{components:["42"]}),collider("42","10"),b],["11","21"]);
  assert.equal(merge(base,local,sameOwner).state,"structural_conflict");

  // One side removed a Component that the one the other side added can need.
  const both = sceneGraphText([objectText("10","11","A",{components:["32","42"]}),collider("32","10"),collider("42","10"),b],["11","21"]);
  for (const [left,right] of [[both,base],[base,both]]) assert.equal(merge(local,left,right).state,"structural_conflict");
  const renamed = local.replace("m_Name: B","m_Name: Renamed");
  assert.equal(merge(local,base,renamed).bytes.toString(),base.replace("m_Name: B","m_Name: Renamed"));
});

test("reparent keeps the moved object's local pose with the new parent and combines unrelated edits", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B"), c = objectText("30","31","C");
  const base = sceneGraphText([a,b,c],["11","21","31"]);
  const parent = objectText("10","11","A",{children:["31"]});
  const child = objectText("30","31","C",{parent:"11",position:"7"});
  const moved = sceneGraphText([parent,b,child],["11","21"]);
  const editedB = objectText("20","21","Host B");
  const other = sceneGraphText([a,editedB,c],["11","21","31"]);
  const expected = sceneGraphText([parent,editedB,child],["11","21"]);
  for (const args of [[base,moved,other],[base,other,moved]]) {
    const result = merge(...args);
    assert.equal(result.state,"merged");
    assert.equal(result.kind,"hierarchy");
    assert.equal(result.bytes.toString(),expected);
  }
  const pose = sceneGraphText([a,b,objectText("30","31","C",{position:"9"})],["11","21","31"]);
  assert.equal(merge(base,moved,pose).state,"structural_conflict");
  const otherParent = sceneGraphText([a,objectText("20","21","B",{children:["31"]}),
    objectText("30","31","C",{parent:"21"})],["11","21"]);
  assert.equal(merge(base,moved,otherParent).state,"structural_conflict");
  // A child moved back to the root retains its new local pose.
  assert.equal(merge(moved,base,moved.replace("m_Name: B","m_Name: Host B")).bytes.toString(),
    base.replace("m_Name: B","m_Name: Host B"));
});

test("independent reparent operations combine, including different children moved to the same parent", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B"), c = objectText("30","31","C"), d = objectText("40","41","D");
  const base = sceneGraphText([a,b,c,d],["11","21","31","41"]);
  const local = sceneGraphText([objectText("10","11","A",{children:["31"]}),b,objectText("30","31","C",{parent:"11"}),d],["11","21","41"]);
  const host = sceneGraphText([a,objectText("20","21","B",{children:["41"]}),c,objectText("40","41","D",{parent:"21"})],["11","21","31"]);
  assert.equal(merge(base,local,host).bytes.toString(),sceneGraphText([
    objectText("10","11","A",{children:["31"]}),objectText("20","21","B",{children:["41"]}),
    objectText("30","31","C",{parent:"11"}),objectText("40","41","D",{parent:"21"})],["11","21"]));
  const sameParent = sceneGraphText([objectText("10","11","A",{children:["41"]}),b,c,objectText("40","41","D",{parent:"11"})],["11","21","31"]);
  assert.equal(merge(base,local,sameParent).bytes.toString(),sceneGraphText([
    objectText("10","11","A",{children:["41","31"]}),b,
    objectText("30","31","C",{parent:"11"}),objectText("40","41","D",{parent:"11"})],["11","21"]));
});

test("a merge must not create a hierarchy cycle or move into a deleted parent", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B"), c = objectText("30","31","C");
  const base = sceneGraphText([a,b,c],["11","21","31"]);
  const local = sceneGraphText([objectText("10","11","A",{parent:"21"}),
    objectText("20","21","B",{children:["11"]}),c],["21","31"]);
  const host = sceneGraphText([objectText("10","11","A",{children:["21"]}),
    objectText("20","21","B",{parent:"11"}),c],["11","31"]);
  assert.equal(merge(base,local,host).state,"structural_conflict");
  assert.equal(merge(base,local,sceneGraphText([a,c],["11","31"])).state,"structural_conflict");
});

test("root and child reorders combine independent edits but incompatible orders and insertion anchors conflict", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B"), c = objectText("30","31","C"), d = objectText("40","41","D");
  const base = sceneGraphText([a,b,c],["11","21","31"]);
  const reordered = sceneGraphText([a,b,c],["31","11","21"]);
  const edited = base.replace("m_Name: B","m_Name: Edited");
  assert.equal(merge(base,reordered,edited).bytes.toString(),reordered.replace("m_Name: B","m_Name: Edited"));
  assert.equal(merge(base,reordered,sceneGraphText([a,b,c],["21","31","11"])).state,"structural_conflict");
  const added = sceneGraphText([a,b,c,d],["11","21","41","31"]);
  assert.equal(merge(base,reordered,added).state,"structural_conflict");
  const parent = objectText("10","11","A",{children:["21","31","41"]});
  const kids = [objectText("20","21","B",{parent:"11"}),objectText("30","31","C",{parent:"11"}),objectText("40","41","D",{parent:"11"})];
  const nestedBase = sceneGraphText([parent,...kids],["11"]);
  const nestedOrder = sceneGraphText([objectText("10","11","A",{children:["41","21","31"]}),...kids],["11"]);
  assert.equal(merge(nestedBase,nestedOrder,nestedBase.replace("m_Name: B","m_Name: Edited")).bytes.toString(),
    nestedOrder.replace("m_Name: B","m_Name: Edited"));
});

test("ordinary Prefab internal reparenting retains a single root and rejects incompatible legacy root-order fields", () => {
  const a = objectText("10","11","Root",{children:["21","31"]});
  const b = objectText("20","21","B",{parent:"11"}), c = objectText("30","31","C",{parent:"11"});
  const wrap = docs => "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"+docs.join("");
  const base = wrap([a,b,c]);
  const local = wrap([objectText("10","11","Root",{children:["21"]}),
    objectText("20","21","B",{parent:"11",children:["31"]}),objectText("30","31","C",{parent:"21",position:"2"})]);
  assert.equal(merge(base,local,base.replace("m_Name: Root","m_Name: Renamed")).bytes.toString(),
    local.replace("m_Name: Root","m_Name: Renamed"));
  const legacy = base.replace("m_Father: {fileID: 11}","m_Father: {fileID: 11}\n  m_RootOrder: 0");
  assert.equal(merge(legacy,legacy.replace("m_RootOrder: 0","m_RootOrder: 1"),legacy.replace("m_Name: Root","m_Name: Renamed")).state,
    "structural_conflict");
});

const remap = (base,local,host) => mergeUnityText(...[base,local,host].map(t => Buffer.from(t)),{sceneGuid:"6".repeat(32)});

test("Scene ID collision proposes distinct objects with exact 64-bit IDs and rewrites local PPtrs only", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B");
  const base = sceneGraphText([a,b],["11","21"]);
  const guest = objectText("30","31","Guest",{components:["32"]});
  const host = objectText("30","31","Host",{components:["32"]});
  const guestScript = "--- !u!114 &32\nMonoBehaviour:\n  m_GameObject: {fileID: 30}\n  target: {fileID: 31}\n  asset: {fileID: 31, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\n  rawNumber: 31\n";
  const hostScript = guestScript.replace("rawNumber: 31","rawNumber: 32");
  const local = sceneGraphText([a,guest,guestScript,b],["11","31","21"])
    .replace("m_Name: A","m_Name: A\n  target: {fileID: 30}");
  // Add matching reference fields in base and Host, without changing their values.
  const original = base.replace("m_Name: A","m_Name: A\n  target: {fileID: 0}");
  const incoming = sceneGraphText([a,host,hostScript,b],["11","31","21"])
    .replace("m_Name: A","m_Name: A\n  target: {fileID: 0}");
  const result = remap(original,local,incoming);
  assert.equal(result.state,"merged");
  const [go,tr,component] = ["9223372036854775806","9223372036854775805","9223372036854775804"];
  assert.deepEqual(result.remappedFileIds,[
    {previous:"30",replacement:go},{previous:"31",replacement:tr},{previous:"32",replacement:component}]);
  const expected = sceneGraphText([
    a.replace("m_Name: A","m_Name: A\n  target: {fileID: "+go+"}"),
    host,hostScript,objectText(go,tr,"Guest",{components:[component]}),
    "--- !u!114 &"+component+"\nMonoBehaviour:\n  m_GameObject: {fileID: "+go+"}\n  target: {fileID: "+tr+"}\n  asset: {fileID: 31, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}\n  rawNumber: 31\n",b],["11","31",tr,"21"]);
  assert.equal(result.bytes.toString(),expected);
  assert.deepEqual(remap(original,local,incoming).bytes,result.bytes);
});

test("Scene remap rewrites child-parent links and skips already occupied large IDs", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B");
  const high = objectText("9223372036854775806","9223372036854775805","Existing");
  const base = sceneGraphText([a,b,high],["11","21","9223372036854775805"]);
  const localParent = objectText("-30","-31","Local",{children:["41"]});
  const child = objectText("40","41","Child",{parent:"-31"});
  const hostParent = objectText("-30","-31","Host");
  const local = sceneGraphText([a,b,high,localParent,child],["11","21","9223372036854775805","-31"]);
  const host = sceneGraphText([a,b,high,hostParent],["11","21","9223372036854775805","-31"]);
  const result = remap(base,local,host);
  assert.equal(result.state,"merged");
  const go="9223372036854775804", tr="9223372036854775803";
  assert.deepEqual(result.remappedFileIds,[{previous:"-30",replacement:go},{previous:"-31",replacement:tr}]);
  assert.equal(result.bytes.toString(),sceneGraphText([a,b,high,hostParent,
    objectText(go,tr,"Local",{children:["41"]}),objectText("40","41","Child",{parent:tr})],
    ["11","21","9223372036854775805","-31",tr]));
});

test("remap declines uncertain shared creations, self-GUID pointers, ambiguous text and Prefab graphs", () => {
  const a = objectText("10","11","A"), b = objectText("20","21","B");
  const c = objectText("30","31","Guest"), d = objectText("30","31","Host");
  const base = sceneGraphText([a,b],["11","21"]);
  const local = sceneGraphText([a,b,c],["11","21","31"]);
  const host = sceneGraphText([a,b,d],["11","21","31"]);
  assert.equal(remap(base,local,local.replace("m_Name: A","m_Name: Host A")).state,"structural_conflict");
  const self = local.replace("m_Name: Guest","m_Name: Guest\n  external: {fileID: 31, guid: "+"6".repeat(32)+", type: 3}");
  assert.equal(remap(base,self,host).state,"structural_conflict");
  const quoted = local.replace("m_Name: Guest","m_Name: Guest\n  literal: |\n    target: {fileID: 31}");
  assert.equal(remap(base,quoted,host).state,"structural_conflict");
  const unknown = local.replace("m_Name: Guest","m_Name: Guest\n  target: [{fileID: 31}]");
  assert.equal(remap(base,unknown,host).state,"structural_conflict");
  const withoutRoots = text => text.slice(0,text.indexOf("--- !u!1660057539"));
  assert.equal(remap(withoutRoots(base),withoutRoots(local),withoutRoots(host)).state,"structural_conflict");
});

test("canonical text parsing limits allocation amplification and preserves within-budget bytes",()=>{
  const base=unityText();
  const withLine=n=>base.replace("  m_Name: Cube","  m_Name: "+"x".repeat(n-"  m_Name: ".length));
  const accepted=withLine(UNITY_TEXT_MERGE_LINE_LENGTH);
  assert.equal(merge(accepted,accepted,accepted).bytes.toString(),accepted);
  const long=withLine(UNITY_TEXT_MERGE_LINE_LENGTH+1);
  assert.equal(merge(base,long,base).state,"merge_budget");
  const excessiveLines=base+"\n".repeat(UNITY_TEXT_MERGE_LINES);
  assert.equal(merge(excessiveLines,base,base).state,"merge_budget");
  const excessiveDocs="%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"+
    Array.from({length:UNITY_TEXT_MERGE_DOCUMENTS+1},(_,i)=>"--- !u!1 &"+(i+1)+"\nGameObject:\n").join("");
  assert.equal(merge(base,base,excessiveDocs).state,"merge_budget");
  assert.equal(indexPlainPrefabSource(Buffer.from(excessiveDocs)),null);
});

test("a combined output that exceeds the line budget remains an unresolved merge",()=>{
  const base=unityText(), digits="1".repeat(Math.floor(UNITY_TEXT_MERGE_LINE_LENGTH/2));
  const local=unityText(digits,"0"),host=unityText("0",digits);
  assert.equal(merge(base,local,base).state,"merged");
  assert.equal(merge(base,base,host).state,"merged");
  assert.equal(merge(base,local,host).state,"merge_budget");
});

test("reparenting cannot silently combine with another side moving a destination ancestor", () => {
  const make = (attached, rigX="0", label="Socket", prop=true) => sceneGraphText([
    objectText("10","11","Rig",{position:rigX,children:["21"]}),
    objectText("20","21",label,{parent:"11",position:"2",children:attached ? ["31"] : []}),
    ...(prop ? [objectText("30","31","Prop",{parent:attached ? "21" : "0",position:attached ? "3" : "5"})] : []),
  ],attached || !prop ? ["11"] : ["11","31"]);
  for (const hasProp of [true, false]) {
    const base = make(false,"0","Socket",hasProp), attached = make(true);
    const moved = make(false,"20","Socket",hasProp);
    const renamed = make(false,"0","Socket renamed",hasProp);
    for (const pair of [[attached,moved],[moved,attached]]) {
      const result = merge(base,...pair);
      assert.equal(result.state,"structural_conflict", result.bytes?.toString());
      assert.equal(result.bytes,undefined);
    }
    assert.equal(merge(base,attached,renamed).bytes.toString(), make(true,"0","Socket renamed"));
    assert.equal(merge(base,make(true,"20"),moved).bytes.toString(),make(true,"20"));
  }
});

test("new ordinary objects require their own Tag/Layer donor, including remapped IDs", () => {
  const scene = (label, addition) => sceneGraphText([objectText("10","11",label),
    ...(addition ? [objectText("20","21","Prop").replace("  m_IsActive: 1","  m_IsActive: 1\n"+addition)] : [])],
    addition ? ["11","21"] : ["11"]);
  const base=scene("Base"), edit=scene("Rename");
  const defaults="  m_Layer: 0\n  m_TagString: Untagged";
  for (const setting of [defaults,"  m_Layer: 0","  m_TagString: Untagged"])
    assert.equal(merge(base,scene("Base",setting),edit).bytes.toString(),scene("Rename",setting));
  for (const setting of ["  m_Layer: 8","  m_TagString: SharedTag"]) {
    const insert=scene("Base",setting);
    assert.equal(merge(base,insert,edit).state,"property_conflict");
    for (const local of [true,false]) {
      const inputs=[base,...(local?[insert,edit]:[edit,insert])].map(text=>Buffer.from(text));
      const withDonor=matched=>mergeUnityText(...inputs,{tagLayerDonors:{local:matched,host:!matched}});
      assert.equal(withDonor(!local).state,"property_conflict");
      assert.equal(withDonor(local).bytes.toString(),scene("Rename",setting));
    }
    const collision=[base,insert,scene("Base",defaults)].map(text=>Buffer.from(text));
    const options={sceneGuid:"6".repeat(32),tagLayerDonors:{local:false,host:true}};
    assert.equal(mergeUnityText(...collision,options).state,"property_conflict");
    const safe=mergeUnityText(...collision,{...options,tagLayerDonors:{local:true,host:false}});
    assert.equal(safe.state,"merged");
    assert.equal(safe.remappedFileIds.length,2);
  }
});

test("Scene merge and Prefab source indexing share the signed fileID boundaries", () => {
  for (const [id,valid] of [["9223372036854775807",true],["-9223372036854775808",true],
    ["9223372036854775808",false],["-9223372036854775809",false],["1".repeat(1000),false]]) {
    const shape=(...args)=>unityText(...args).replaceAll("9223372036854775807",id);
    const result = merge(shape(),shape("3"),shape("0","4"));
    assert.equal(result.state,valid?"merged":"unsupported_text");
    if (valid) assert.equal(result.bytes.toString(),shape("3","4"));
    const indexed=indexPlainPrefabSource(Buffer.from(shape()));
    assert.equal(indexed?.has(id)??false,valid);
  }
});

test("ordinary Box/Sphere Collider center and dimensions merge only across independent exact fields", () => {
  for (const type of ["Box","Sphere"]) {
    const a=colliderScene(type), g=colliderScene(type,"-0.25"), h=colliderScene(type,"0","2e1");
    const exact=colliderScene(type,"-0.25","2e1");
    for (const [left,right] of [[g,h],[h,g]]) assert.equal(merge(a,left,right).bytes?.toString(),exact);
    for (const [left,right] of [[g,colliderScene(type,"3")],[h,colliderScene(type,"0","4")],
      [g,h.replace("m_Enabled: 1","m_Enabled: 0")],[g,colliderScene(type,"-1","2")],
      [g,colliderScene(type,"0","-2")],
      [g,colliderScene(type,"0","1e80")],[colliderScene(type,"nan"),h]]) {
      assert.equal(merge(a,left,right).state,"property_conflict");
    }
    for (const corrupt of [
      x=>x.replace("  - component: {fileID: 12}\n",""),
      x=>x.replace("m_PrefabInstance: {fileID: 0}","m_PrefabInstance: {fileID: 11}"),
      x=>x.replaceAll("m_PrefabAsset: {fileID: 0}","m_PrefabAsset: {fileID: 11}"),
      x=>x.replace(type+"Collider:","CustomCollider:"),
      x=>x.replace("m_Center: {x: ","m_Center: {w: "),
      x=>x.replace("serializedVersion: 3","serializedVersion: 4"),
    ]) assert.notEqual(merge(...[a,g,h].map(corrupt)).state,"merged");
  }
});

test("ordinary CapsuleCollider recovers center and entire shape from distinct owners only", () => {
  const base=colliderScene("Sphere").replace("!u!135","!u!136").replace("SphereCollider:","CapsuleCollider:")
    .replace("serializedVersion: 3\n  m_Center","serializedVersion: 2\n  m_Center")
    .replace("  m_Radius: 1","  m_Radius: 1\n  m_Height: 3\n  m_Direction: 1");
  const guest=s=>s.replace("m_Center: {x: 0","m_Center: {x: -1.25");
  const host=s=>s.replace("m_Radius: 1","m_Radius: 2").replace("m_Height: 3","m_Height: 5").replace("m_Direction: 1","m_Direction: 2");
  for(const [a,b] of [[guest,host],[host,guest]]) assert.equal(merge(base,a(base),b(base)).bytes?.toString(),host(guest(base)));
  for(const changed of [s=>s.replace("m_Enabled: 1","m_Enabled: 0"),s=>s.replace("m_Direction: 2","m_Direction: 4"),
    s=>s.replace("m_Radius: 2","m_Radius: -1"),s=>s.replace("m_Height: 5","m_Height: 1e80")])
    assert.equal(merge(base,guest(base),changed(host(base))).state,"property_conflict");
  assert.equal(merge(base,base.replace("m_Radius: 1","m_Radius: 2"),base.replace("m_Height: 3","m_Height: 5")).state,"property_conflict");
  for(const corrupt of [s=>s.replace("!u!136","!u!135"),s=>s.replace("serializedVersion: 2\n  m_Center","serializedVersion: 3\n  m_Center"),
    s=>s.replace("  - component: {fileID: 12}\n",""),s=>s.replaceAll("m_PrefabAsset: {fileID: 0}","m_PrefabAsset: {fileID: 11}")])
    assert.notEqual(merge(...[base,guest(base),host(base)].map(corrupt)).state,"merged");
});

test("ordinary Collider enabled checkbox and one donor's complete Inspector geometry combine only in a draft",()=>{
  for(const type of ["Box","Sphere","Capsule"]) {
    const scene=(center="0",extent="1")=>{
      const raw=colliderScene(type==="Capsule"?"Sphere":type,center,extent);
      return type!=="Capsule"?raw:raw.replace("!u!135","!u!136").replace("SphereCollider:","CapsuleCollider:")
        .replace("serializedVersion: 3\n  m_Center","serializedVersion: 2\n  m_Center")
        .replace("  m_Radius: "+extent,"  m_Radius: "+extent+"\n  m_Height: 7\n  m_Direction: 1");
    };
    for(const initial of ["0","1"]) {
      const withFlag=(text,v)=>text.replace("m_Enabled: 1","m_Enabled: "+v);
      const other=initial==="0"?"1":"0";
      const base=withFlag(scene(),initial), toggle=withFlag(scene(),other);
      const geom=scene("-1.25","2.5").replace("m_Direction: 1","m_Direction: 2").replace("m_Height: 7","m_Height: 6");
      const resized=withFlag(geom,initial), combined=withFlag(geom,other);
      for(const [l,h] of [[toggle,resized],[resized,toggle]]) assert.equal(merge(base,l,h).bytes?.toString(),combined,type);
      // Unrecognized booleans, mixed unrelated fields, invalid dimensions, wrong schema/ownership cannot compose.
      for(const [l,h] of [[withFlag(scene(),"2"),resized],[toggle,resized.replace("m_IsTrigger: 0","m_IsTrigger: 1")],
        [toggle,withFlag(scene("0","-1"),initial)],[toggle,withFlag(scene("1e80","2"),initial)]])
        assert.equal(merge(base,l,h).state,"property_conflict");
      for(const mutate of [s=>s.replace("  - component: {fileID: 12}\n",""),s=>s.replace(/serializedVersion: [23]\n  m_Center/u,"serializedVersion: 4\n  m_Center")])
        assert.notEqual(merge(...[base,toggle,resized].map(mutate)).state,"merged");
    }
  }
});

test("ordinary point Light toggle and intensity preserve both Inspector donors, never arbitrary component fields",()=>{
  const base=pointLightScene();
  const toggle=s=>s.replace("m_Enabled: 1","m_Enabled: 0");
  const brightness=(s,x)=>s.replace("m_Intensity: 1.5","m_Intensity: "+x);
  const guest=toggle(base), host=brightness(base,"3.75");
  for(const [l,h] of [[guest,host],[host,guest]]) assert.equal(merge(base,l,h).bytes?.toString(),toggle(host));
  for(const [g,h] of [[guest,host.replace("m_Range: 10","m_Range: 8")],
    [guest.replace("m_Range: 10","m_Range: 8"),host],[guest,brightness(base,"1e80")],
    [guest,brightness(base,"-1")],[guest,brightness(base,"nan")],[guest.replace("m_Enabled: 0","m_Enabled: 2"),host]])
    assert.equal(merge(base,g,h).state,"property_conflict");
  for(const mutate of [s=>s.replace("!u!108","!u!114"),s=>s.replace("Light:","CustomLight:"),
    s=>s.replace("m_Type: 2","m_Type: 1"),s=>s.replace("  - component: {fileID: 12}\n",""),
    s=>s.replaceAll("m_PrefabAsset: {fileID: 0}","m_PrefabAsset: {fileID: 11}")])
    assert.notEqual(merge(...[base,guest,host].map(mutate)).state,"merged");
});

test("a spectator Camera in a Scene must not block recovery of unrelated native Inspector edits",()=>{
  const inputs=[pointLightScene(),pointLightScene("0"),pointLightScene("1","3.75")].map(withSpectatorCamera);
  for (const [l,h] of [[1,2],[2,1]]) assert.equal(merge(inputs[0],inputs[l],inputs[h]).bytes?.toString(),withSpectatorCamera(pointLightScene("0","3.75")));
  for (const mutate of [
    s=>s.replace("!u!20 &22","!u!114 &22"), s=>s.replace("Camera:\n","CustomCamera:\n"),
    s=>s.replace("  near clip plane: 0.3","  foreign field: 5"), s=>s.replace("  far clip plane:","  near clip plane:"),
    s=>s.replace("near clip plane: 0.3","near clip plane: 1e80"),
    s=>s.replace("  - component: {fileID: 22}\n",""), s=>s.replace("  orthographic size: 5","  orthographic size: {fileID: 99}")
  ]) assert.notEqual(merge(...inputs.map(mutate)).state,"merged");
  assert.notEqual(merge(inputs[0],inputs[1].replace("field of view: 60","field of view: 65"),inputs[2]).state,"merged");
});

test("ordinary point Light range survives an independent enabled checkbox without composing other fields",()=>{
  const base=withSpectatorCamera(pointLightScene()), disabled=base.replace("m_Enabled: 1","m_Enabled: 0");
  const range=(s,n)=>s.replace("m_Range: 10","m_Range: "+n);
  for(const [g,h] of [[disabled,range(base,"15.75")],[range(base,"15.75"),disabled]])
    assert.equal(merge(base,g,h).bytes?.toString(),range(disabled,"15.75"));
  for(const [g,h] of [[disabled,range(base,"1e80")],[disabled,range(base,"-1")],
    [disabled,range(base,"0.0").replace("m_Intensity: 1.5","m_Intensity: 2")],
    [range(base,"12"),range(base,"18")],[disabled,range(base,"18").replace("m_Type: 2","m_Type: 1")],
    [disabled.replace("m_Enabled: 0","m_Enabled: 2"),range(base,"18")]])
    assert.equal(merge(base,g,h).state,"property_conflict");
});

test("ordinary orthographic Camera enabled and size come from separate whole donors",()=>{
  const base=orthoCameraScene(), guest=orthoCameraScene("0"),host=orthoCameraScene("1","8.75");
  for(const [l,h] of [[guest,host],[host,guest]])
    assert.equal(merge(base,l,h).bytes?.toString(),orthoCameraScene("0","8.75"));
  for(const h of [orthoCameraScene("1","0"),orthoCameraScene("1","-1"),orthoCameraScene("1","1e80"),
    orthoCameraScene("1","1e-100"),host.replace("orthographic: 1","orthographic: 0"),
    host.replace("field of view: 60","field of view: 75")])
    assert.notEqual(merge(base,guest,h).state,"merged");
  assert.notEqual(merge(base,orthoCameraScene("1","6"),host).state,"merged");
  for(const mutate of [s=>s.split("--- !u!1660057539")[0],s=>s.replace("!u!20 &22","!u!114 &22"),s=>s.replace("Camera:\n","Custom:\n"),
    s=>s.replace("  - component: {fileID: 22}\n",""),s=>s.replace("orthographic: 1","orthographic: 0"),
    s=>s.replace("serializedVersion: 2\n  near clip","serializedVersion: 999\n  near clip"),
    s=>s.replace("m_PrefabAsset: {fileID: 0}","m_PrefabAsset: {fileID: 31}"),
    s=>s.replace("  far clip plane: 1000","  near clip plane: 1")])
    assert.notEqual(merge(...[base,guest,host].map(mutate)).state,"merged");
});

test("orthographic Camera near clip and checkbox require an ordered finite float32 interval",()=>{
  const scene=(enabled="1",near="0.3",far="1000")=>orthoCameraScene(enabled)
    .replace("near clip plane: 0.3","near clip plane: "+near).replace("far clip plane: 1000","far clip plane: "+far);
  const base=scene(),off=scene("0"),near=scene("1","1.25");
  for (const [l,h] of [[off,near],[near,off]]) assert.equal(merge(base,l,h).bytes?.toString(),scene("0","1.25"));
  for (const bad of ["0","-1","1e-100","1e80","1000","999.99999","1001","nan"])
    assert.notEqual(merge(base,off,scene("1",bad)).state,"merged",bad);
  for (const bad of [scene("1","1.25","128"),near.replace("orthographic size: 5","orthographic size: 8"),
    near.replace("orthographic: 1","orthographic: 0"),near.replace("near clip plane: 1.25","near clip plane: 1.25\n  near clip plane: 1.26")])
    assert.notEqual(merge(base,off,bad).state,"merged");
  for (const change of [s=>s.replace("far clip plane: 1000","far clip plane: 0.2"),
    s=>s.replace("!u!20 &22","!u!114 &22"),s=>s.split("--- !u!1660057539")[0]])
    assert.notEqual(merge(...[base,off,near].map(change)).state,"merged");
  assert.notEqual(merge(base,scene("1","2"),near).state,"merged");
});

test("orthographic Camera far clip plus checkbox preserves the full clip interval from one donor",()=>{
  const scene=(enabled="1",far="1000",near="0.3")=>orthoCameraScene(enabled)
    .replace("near clip plane: 0.3","near clip plane: "+near).replace("far clip plane: 1000","far clip plane: "+far);
  const base=scene(),off=scene("0"),far=scene("1","128.5");
  for (const [l,h] of [[off,far],[far,off]]) assert.equal(merge(base,l,h).bytes?.toString(),scene("0","128.5"));
  for (const v of ["0.3","0.300000001","0.299","-2","1e-100","1e80","nan"])
    assert.notEqual(merge(base,off,scene("1",v)).state,"merged",v);
  for (const [l,h] of [[far,scene("1","129")],[scene("1","1000","0.5"),far],
    [off,scene("1","128.5","0.5")],[off,far.replace("orthographic: 1","orthographic: 0")],
    [off,far.replace("far clip plane: 128.5","far clip plane: 128.5\n  far clip plane: 129")]])
    assert.notEqual(merge(base,l,h).state,"merged");
});

test("ordinary Camera checkbox and a separate Scene document edit retain exact IDs in either donor order",()=>{
  for(const mode of ["0","1"]) {
    const scene=(enabled="1")=>orthoCameraScene(enabled).replaceAll("orthographic: 1","orthographic: "+mode);
    const rename=s=>s.replace("m_Name: View","m_Name: Closeup");
    const base=scene(),off=scene("0"),peer=rename(base);
    for (const [g,h] of [[off,peer],[peer,off]]) assert.equal(merge(base,g,h).bytes?.toString(),rename(off));
    for (const bad of [off.replace("field of view: 60","field of view: 65"),scene("2"),
      off.replace("orthographic size: 5","orthographic size: 9"),off.replace("serializedVersion: 2\n  near clip","serializedVersion: 1\n  near clip")])
      assert.notEqual(merge(base,bad,peer).state,"merged");
    for (const mutate of [s=>s.split("--- !u!1660057539")[0],s=>s.replace("  - component: {fileID: 22}\n",""),
      s=>s.replace("  m_PrefabInstance: {fileID: 0}","  m_PrefabInstance: {fileID: 30}"),
      s=>s.replace("near clip plane: 0.3","near clip plane: 1000"),s=>s.replace("orthographic: "+mode,"orthographic: 2")])
      assert.notEqual(merge(...[base,off,peer].map(mutate)).state,"merged");
  }
});

test("nonphysical perspective Camera FoV and enabled use exact whole donors, not orthographic, physical or competing lenses",()=>{
  const scene=(enabled="1",fov="60",projection="1")=>orthoCameraScene(enabled)
    .replaceAll("orthographic: 1","orthographic: 0")
    .replaceAll("  field of view: 60","  m_projectionMatrixMode: "+projection+"\n  field of view: 60")
    .replace("field of view: 60","field of view: "+fov);
  const base=scene(),off=scene("0"),lens=scene("1","72");
  for(const [l,h] of [[off,lens],[lens,off]]) assert.equal(merge(base,l,h).bytes?.toString(),scene("0","72"));
  for(const bad of ["0","-2","1e-100","1e80","NaN","180","179.9999999","181"])
    assert.notEqual(merge(base,off,scene("1",bad)).state,"merged",bad);
  for(const mutate of [s=>s.replaceAll("m_projectionMatrixMode: 1","m_projectionMatrixMode: 2"),s=>s.replaceAll("  m_projectionMatrixMode: 1\n",""),
    s=>s.replace("  m_projectionMatrixMode: 1","  m_projectionMatrixMode: 1\n  m_projectionMatrixMode: 1"),
    s=>s.replace("orthographic: 0","orthographic: 1"),s=>s.replace("near clip plane: 0.3","near clip plane: 1200"),
    s=>s.replace("  - component: {fileID: 22}\n","")])
    assert.notEqual(merge(...[base,off,lens].map(mutate)).state,"merged");
  for(const [l,h] of [[lens,scene("1","48")],[off,lens.replace("orthographic size: 5","orthographic size: 8")],
    [off,scene("1","72","2")],[off,lens.replace("field of view: 72","field of view: 72\n  field of view: 72")]])
    assert.notEqual(merge(base,l,h).state,"merged");
});

test("same ordinary perspective Camera keeps the exact FoV and near donors in either order",()=>{
  const base=orthoCameraScene().replaceAll("orthographic: 1","orthographic: 0")
    .replaceAll("  field of view: 60","  m_projectionMatrixMode: 1\n  field of view: 60");
  const fov=base.replace("field of view: 60","field of view: 72");
  const near=base.replace("near clip plane: 0.3","near clip plane: 1.25");
  const expected=fov.replace("near clip plane: 0.3","near clip plane: 1.25");
  for (const [local,host] of [[fov,near],[near,fov]])
    assert.equal(merge(base,local,host).bytes?.toString(),expected);
  for (const value of ["0","-1","1e-100","1000","999.9999999","1001","1e80"])
    assert.notEqual(merge(base,fov,near.replace("plane: 1.25","plane: "+value)).state,"merged",value);
  for (const value of ["0","180","179.9999999","NaN"])
    assert.notEqual(merge(base,near,fov.replace("view: 72","view: "+value)).state,"merged",value);
  for (const [from,to] of [["m_projectionMatrixMode: 1","m_projectionMatrixMode: 2"],
    ["  m_projectionMatrixMode: 1\n",""],["orthographic: 0","orthographic: 1"],
    ["  - component: {fileID: 22}\n",""],["  near clip plane:","  near clip plane: 0.2\n  near clip plane:"]])
    assert.notEqual(merge(...[base,fov,near].map(x=>x.replace(from,to))).state,"merged",from);
  for (const h of [near.replace("m_Enabled: 1","m_Enabled: 0"), near.replace("m_projectionMatrixMode: 1","m_projectionMatrixMode: 2"),
    near.replace("far clip plane: 1000","far clip plane: 250")]) assert.notEqual(merge(base,fov,h).state,"merged");
});

test("same ordinary perspective Camera keeps exact FoV and far donors without composing a clip interval",()=>{
  const base=orthoCameraScene().replaceAll("orthographic: 1","orthographic: 0")
    .replaceAll("  field of view: 60","  m_projectionMatrixMode: 1\n  field of view: 60");
  const fov=base.replace("field of view: 60","field of view: 72");
  const far=base.replace("far clip plane: 1000","far clip plane: 128.5");
  for(const [local,host] of [[fov,far],[far,fov]])
    assert.equal(merge(base,local,host).bytes?.toString(),fov.replace("far clip plane: 1000","far clip plane: 128.5"));
  for(const v of ["0","0.2","0.3","0.30000000001","-1","1e80","NaN"])
    assert.notEqual(merge(base,fov,far.replace("plane: 128.5","plane: "+v)).state,"merged",v);
  for(const v of ["0","180","179.9999999","NaN"])
    assert.notEqual(merge(base,far,fov.replace("view: 72","view: "+v)).state,"merged",v);
  for(const [from,to] of [["m_projectionMatrixMode: 1","m_projectionMatrixMode: 2"],
    ["  m_projectionMatrixMode: 1\n",""],["orthographic: 0","orthographic: 1"],
    ["  - component: {fileID: 22}\n",""],["  far clip plane:","  far clip plane: 200\n  far clip plane:"]])
    assert.notEqual(merge(...[base,fov,far].map(x=>x.replace(from,to))).state,"merged",from);
  for(const h of [far.replace("m_Enabled: 1","m_Enabled: 0"),base.replace("far clip plane: 1000","far clip plane: 250")])
    assert.notEqual(merge(base,far,h).state,"merged","competing or additional edit");
  // Two valid individual intervals are not sufficient evidence that their
  // combination is intended. Leave near+far changes for manual recovery.
  const near=base.replace("near clip plane: 0.3","near clip plane: 250");
  for(const [local,host] of [[near,far],[far,near]])
    assert.notEqual(merge(base,local,host).state,"merged");
});
