import assert from "node:assert/strict";
import { test } from "node:test";
import { COMPONENT_EDITS, MAXIMUM_ROW_EDIT_BYTES, mergeComponentEdits, validateComponentEdits } from "../src/component-edits.mjs";

const PLAYER = "Game.Player, Assembly-CSharp";
const value = (path, text, kind = "number") => ({ path, kind, value: text });
const edit = (...values) => ({ type: PLAYER, index: 0, count: 1, values });
const errorOf = (changes, ...values) => validateComponentEdits([{ ...edit(...(values.length ? values : [value("speed", "2")])), ...changes }]);

test("an edit names a Component and serialized values, never code (#1143)", () => {
  assert.equal(errorOf({}), null);
  assert.equal(errorOf({ type: "UnityEngine.UI.Image, UnityEngine.UI", index: 1, count: 2 }), null);
  assert.equal(errorOf({ type: "Game.Outer+Inner`1[System.Int32], My.Assembly" }), null);
  assert.equal(errorOf({}, value("<Health>k__BackingField", "80", "integer")), null, "[field: SerializeField] on a property");
  for (const [changes, expected] of [[{ type: "Player" }, /type/], [{ type: "Game.Player, Assembly-CSharp, Version=1" }, /type/],
    [{ index: 1 }, /index/], [{ count: 0 }, /index/], [{ values: [] }, /values/], [{ source: "class Player {}" }, /must hold/]])
    assert.match(errorOf(changes), expected);
  assert.match(validateComponentEdits([]), /1 to 64/);
  assert.match(validateComponentEdits([edit(value("a", "1")), edit(value("b", "1"))]), /twice/);
  assert.match(errorOf({}, value("speed", "1"), value("speed", "2")), /twice/);
});

test("each kind of value accepts only its own text", () => {
  const asset = `asset:${"a".repeat(32)}:-21300000`;
  const good = { boolean: ["0", "1"], integer: ["-5", "18446744073709551615"], number: ["1.5", "-3E-05", "Infinity", "NaN"],
    text: ["", "안녕 \u0000 {}"], curve: ["{}"], gradient: ["{}"],
    reference: ["", asset, "object:tf:0123", `component:GlobalObjectId_V1-2-a-1-0|3|${PLAYER}`] };
  const bad = { boolean: ["true"], integer: ["1.5", ""], number: ["1,5", "1e", "0x10"], text: ["x".repeat(131_073)], curve: ["1"],
    gradient: [""], reference: ["Assets/Door.prefab", "asset:1", "object:", "component:a|b"], code: ["class"], ["__proto__"]: [""] };
  for (const [kind, values] of Object.entries(good))
    for (const text of values) assert.equal(errorOf({}, value("p", text, kind)), null, `${kind} ${text}`);
  for (const [kind, values] of Object.entries(bad))
    for (const text of values) assert.notEqual(errorOf({}, value("p", text, kind)), null, `${kind} ${text}`);
  assert.match(errorOf({}, value("", "1")), /path/);
  assert.match(errorOf({}, { path: "p", kind: "number", value: 1 }), /value/);
});

test("newer values replace only the same property, and a row shares what it keeps", () => {
  const first = mergeComponentEdits(undefined, [edit(value("speed", "1"), value("title", "A", "text"))]);
  const other = { ...edit(value("volume", "1")), type: "Game.Horn, Assembly-CSharp" };
  const second = mergeComponentEdits(first, [edit(value("speed", "2")), other]);
  assert.deepEqual(second, [edit(value("speed", "2"), value("title", "A", "text")), other]);
  assert.deepEqual(first[0].values[0], value("speed", "1"), "an earlier reply is not changed");
  assert.equal(second[0].values[1], first[0].values[1]);
  assert.equal(COMPONENT_EDITS.fieldOf({ componentEdits: second }).componentEdits, second);
  assert.equal(validateComponentEdits(second), null);
});

test("a shorter list forgets the elements past its end", () => {
  const list = (size, ...items) => edit(value("items.Array.size", String(size), "integer"),
    ...items.map(([index, text]) => value(`items.Array.data[${index}].name`, text, "text")));
  const long = mergeComponentEdits(undefined, [list(12, [1, "b"], [2, "c"], [10, "k"])]);
  assert.deepEqual(mergeComponentEdits(long, [list(2)])[0].values.map(item => item.path), ["items.Array.size", "items.Array.data[1].name"]);
  const nested = edit(value("rows.Array.data[3].cells.Array.data[0]", "1"), value("rows.Array.data[0].cells.Array.data[7]", "1"));
  assert.deepEqual(mergeComponentEdits(mergeComponentEdits(undefined, [nested]), [edit(value("rows.Array.size", "2", "integer"))])[0]
    .values.map(item => item.path), ["rows.Array.data[0].cells.Array.data[7]", "rows.Array.size"]);
});

test("another object in a field forgets the values of the one before it", () => {
  const paths = edits => edits[0].values.map(item => `${item.path}=${item.value}`);
  const first = mergeComponentEdits(undefined, [edit(value("shape.@type", "A.Circle, A", "text"), value("shape.radius", "2"), value("shapes.Array.size", "1", "integer"),
    value("shape.inside.@type", "A.Circle, A", "text"), value("shape.inside.radius", "3"))]);
  assert.deepEqual(paths(mergeComponentEdits(first, [edit(value("shape.inside.@type", "", "text"))])),
    ["shape.@type=A.Circle, A", "shape.radius=2", "shapes.Array.size=1", "shape.inside.@type="]);
  assert.deepEqual(paths(mergeComponentEdits(first, [edit(value("shape.side", "4"), value("shape.@type", "A.Square, A", "text"))])),
    ["shapes.Array.size=1", "shape.side=4", "shape.@type=A.Square, A"]);
});

test("a row refuses more than it can hold instead of dropping values", () => {
  const long = name => value(name, "x".repeat(16_000), "text");
  const fitting = [long("a"), ...Array.from({ length: 15 }, (_, index) => long(`a${index}`))];
  assert.equal(validateComponentEdits([edit(...fitting)]), null);
  const row = mergeComponentEdits(undefined, [edit(...fitting)]);
  assert.equal(mergeComponentEdits(row, [edit(long("e"))]), "component_edits_limit");
  assert.ok(Buffer.byteLength(JSON.stringify(row)) <= MAXIMUM_ROW_EDIT_BYTES);
  assert.equal(typeof mergeComponentEdits(row, [edit(value("a", "", "text"), long("e"))]), "object", "a value that shrinks makes room");
});

test("an added or removed Component replaces what the row says of its type (#1143)", () => {
  const whole = (index, count, ...values) => ({ type: PLAYER, index, count, whole: true, values });
  const other = { ...edit(value("volume", "1")), type: "Game.Horn, Assembly-CSharp" };
  const one = mergeComponentEdits(undefined, [edit(value("speed", "1")), other]);
  const two = mergeComponentEdits(one, [whole(0, 2, value("speed", "1")), whole(1, 2, value("speed", "5"))]);
  assert.deepEqual(two, [other, whole(0, 2, value("speed", "1")), whole(1, 2, value("speed", "5"))]);
  const changed = mergeComponentEdits(two, [{ ...edit(value("title", "B", "text")), index: 1, count: 2 }]);
  assert.deepEqual(changed[2], whole(1, 2, value("speed", "5"), value("title", "B", "text")));
  assert.equal(validateComponentEdits(structuredClone(changed)), null);
  assert.equal(mergeComponentEdits(two, [edit(value("speed", "7"))]), "component_structure_changed", "sent before the second was known");
  const none = mergeComponentEdits(changed, [whole(0, 0)]);
  assert.deepEqual(none, [other, whole(0, 0)]);
  assert.equal(mergeComponentEdits(none, [edit(value("speed", "7"))]), "component_structure_changed");
  assert.deepEqual(mergeComponentEdits(none, [whole(0, 1)]), [other, whole(0, 1)], "one without values to share");
  for (const wrong of [[whole(0, 2)], [whole(0, 1), { ...edit(value("a", "1")), index: 1, count: 2 }], [{ ...whole(0, 0), whole: false }],
    [whole(0, 0, value("a", "1"))], [{ ...whole(0, 1), whole: 1 }], [{ ...whole(0, 1), values: null }]])
    assert.notEqual(validateComponentEdits(wrong), null, JSON.stringify(wrong));
});
