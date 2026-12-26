import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";
import { assertVerifiedActiveLaunchFailureContract, removeCSharpStringsAndComments, validateCSharpSource } from "./release-csharp-contract.mjs";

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


test("the exact source Active-launch failure path satisfies the packaged safety contract", () => {
  const source = readFileSync(resolve(root, "launcher/src/TeamForge.Launcher/MainWindow.UnityLaunch.cs"), "utf8");
  assert.doesNotThrow(() => assertVerifiedActiveLaunchFailureContract(source));
  assert.doesNotThrow(() => assertVerifiedActiveLaunchFailureContract(source.replace("Unity could not open the verified Active project safely. Receive it again before retrying.", "Could not safely open the project.")));
  const changes = [
    ["? safeDetail", "? exception.Message"],
    ['ShowFailure(status, "unity_open_failed", safeDetail);', 'ShowFailure(status, "unity_open_failed", exception.Message);'],
    ['ShowFailure(status, "unity_open_failed", safeDetail);', '// ShowFailure(status, "unity_open_failed", safeDetail);'],
    ["var safeDetail = DiagnosticHistory.Redact(exception.Message, _pendingAccessCode, AccessCodeBox.Password);", "var safeDetail = exception.Message;"],
    ["InvalidateReadyProject();\n                var status", "var status"],
    ["ClearPendingAccessCode();\n                InvalidateReadyProject();\n                var status", "InvalidateReadyProject();\n                var status"],
    ['"Unity could not open the verified Active project safely. Receive it again before retrying."', 'exception.Message'],
    ["// Keep fail-closed cleanup even if failure presentation throws.\n                ClearPendingAccessCode();", "// Keep fail-closed cleanup even if failure presentation throws."],
  ];
  // Modify only the verified Active path: a different offline launch handler
  // may legitimately have the same diagnostic method name.
  const start = source.indexOf("private async Task TryOpenUnityAsync()");
  const end = source.indexOf("private void ShowMissingUnityEditor(", start);
  const body = source.slice(start, end).replace(/\r\n/g,"\n");
  for (const [before, after] of changes) {
    assert(body.includes(before), "negative control must change the real source: " + before);
    const mutated = source.slice(0, start) + body.replace(before, after) + source.slice(end);
    assert.throws(() => assertVerifiedActiveLaunchFailureContract(mutated), /WP4 Active launch failure/);
  }
});
