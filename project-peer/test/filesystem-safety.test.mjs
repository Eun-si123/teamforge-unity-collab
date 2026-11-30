import assert from "node:assert/strict";
import path from "node:path";
import test from "node:test";
import { isPathInsideOrEqual } from "../src/filesystem-safety.mjs";

test("lexical containment retains equality and rejects sibling prefixes and traversal", () => {
  const cases = [
    [path.posix, "/a", "/a", true],
    [path.posix, "/a", "/a/b", true],
    [path.posix, "/a", "/ab", false],
    [path.posix, "/a", "/a/../b", false],
    [path.posix, "/a", "/a/..named", true],
    [path.posix, "/", "/a", true],
    [path.win32, "C:\\Root", "c:\\root", true],
    [path.win32, "C:\\Root", "C:\\Root\\child", true],
    [path.win32, "C:\\Root", "C:\\Root2", false],
    [path.win32, "C:\\Root", "D:\\Root", false],
    [path.win32, "C:\\Root", "C:\\Root\\..\\other", false],
    [path.win32, "\\\\host\\share\\root", "\\\\host\\share\\root\\child", true],
    [path.win32, "\\\\host\\share\\root", "\\\\host\\other\\root", false],
  ];
  for (const [api, parent, child, expected] of cases)
    assert.equal(isPathInsideOrEqual(parent, child, api), expected, child);
});
