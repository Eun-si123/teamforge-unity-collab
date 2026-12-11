import assert from "node:assert/strict";
import test from "node:test";
import { mergeUnityText } from "../src/recovery-unity-text-merge.mjs";

import { unityText } from "./recovery-unity-text-fixture.mjs";
const merge = (...texts) => mergeUnityText(...texts.map(t => Buffer.from(t)));

test("Unity document IDs and independent object properties / vector coordinates merge without reserializing fileIDs", () => {
  const result = merge(unityText(), unityText("3","0","Guest"), unityText("0","4","Cube","0"));
  assert.equal(result.state, "merged");
  assert.equal(result.bytes.toString(), unityText("3","4","Guest","0"));
});
test("same property conflict, rotation components, hierarchy edits and object deletion remain unresolved", () => {
  const base = unityText();
  assert.equal(merge(base, unityText("1"), unityText("2")).state, "property_conflict");
  const rotate = (x,y) => base.replace("x: 0, y: 0, z: 0, w: 1", "x: " + x + ", y: " + y + ", z: 0, w: 1");
  assert.equal(merge(base, rotate("1","0"), rotate("0","1")).state, "property_conflict");
  assert.equal(merge(base, base.replace("m_Father: {fileID: 0}", "m_Father: {fileID: 9}"), unityText("0","0","Host")).state, "property_conflict");
  assert.equal(merge(base, base.slice(0,base.indexOf("--- !u!4")), unityText("1")).state, "structural_conflict");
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
