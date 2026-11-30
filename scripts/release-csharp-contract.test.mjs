import assert from "node:assert/strict";
import { resolve } from "node:path";
import test from "node:test";
import { removeCSharpStringsAndComments, validateCSharpSource } from "./release-csharp-contract.mjs";

const root = resolve(".");
const file = resolve(root, "Fixture.cs");
test("release C# contract accepts delimiters in strings, comments, and nested independent fields", () => {
  const source = 'class A { public int x; class B { public int x; } string s = @"{[ "" ]"; /* } */ }';
  assert.doesNotThrow(() => validateCSharpSource(source, file, root));
  assert.equal(removeCSharpStringsAndComments(source).length, source.length);
});
test("release C# contract preserves every diagnostic family", () => {
  for (const [source, expected] of [
    ["class A { ) }", /Unbalanced delimiter in Fixture.cs/],
    ["class A {", /Unclosed delimiter in Fixture.cs/],
    ['class A { string s = "unterminated', /Unterminated C# lexical construct/],
    ["class A { public int x; public int x; }", /Duplicate public field A.x in Fixture.cs/],
    ["// UnityEngine.Object.GetInstanceID\n", /Cross-editor ID must not use Instance ID/],
    ["class A { void F(){ UnityEditor.Progress.Start(); } }", /Unexpected Unity Progress API lifecycle/],
  ]) assert.throws(() => validateCSharpSource(source, file, root), expected);
});
