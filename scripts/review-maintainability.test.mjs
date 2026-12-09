import assert from "node:assert/strict";
import test from "node:test";
import { execFileSync } from "node:child_process";
import { mkdtempSync, mkdirSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import { evaluate, isFragmentationCandidate, isProductionSource } from "./review-maintainability.mjs";

const change = (path, lines, additions, deletions = 0, isNew = false) => ({
  path, lines, additions, deletions, isNew,
});

test("production-source classification ignores tests, generated output, and Unity build artifacts", () => {
  assert.equal(isProductionSource("unity-package/com.eunsung.teamforge/Editor/Presence/Foo.cs"), true);
  assert.equal(isProductionSource("server/src/foo.mjs"), true);
  assert.equal(isProductionSource("launcher/src/App/MainWindow.xaml"), true);
  assert.equal(isProductionSource("server/test/foo.test.mjs"), false);
  assert.equal(isProductionSource("unity-package/com.eunsung.teamforge/Tests/Editor/FooTests.cs"), false);
  assert.equal(isProductionSource("launcher/src/App/obj/Debug/Foo.g.cs"), false);
  assert.equal(isProductionSource("builds/current/runtime/foo.mjs"), false);
  assert.equal(isProductionSource("server\\src\\foo.mjs"), true, "Windows-style paths should normalize");
});

test("large files warn only when the diff grows them", () => {
  const grown = evaluate([change("server/src/session-authority.mjs", 1300, 40, 5)]);
  assert(grown.some((finding) => finding.kind === "large-file" && finding.message.includes("strong extraction signal")));

  const shrunk = evaluate([change("server/src/session-authority.mjs", 1300, 5, 40)]);
  assert.equal(shrunk.some((finding) => finding.kind === "large-file"), false);
});

test("normal C# one-type-per-file changes do not trip fragmentation prematurely", () => {
  const fourSmallTypes = Array.from({ length: 4 }, (_, index) =>
    change(`unity-package/com.eunsung.teamforge/Editor/New/Type${index}.cs`, 60, 60, 0, true));
  assert.equal(evaluate(fourSmallTypes).some((finding) => finding.kind === "fragmentation"), false);

  assert.equal(isFragmentationCandidate("launcher/src/App/Dialog.xaml"), false,
    "XAML layout files should not count toward tiny-code fragmentation bursts");
});

test("a burst of tiny source files in one owner area triggers a warning", () => {
  const fiveWrappers = Array.from({ length: 5 }, (_, index) =>
    change(`project-peer/src/flow/Wrapper${index}.mjs`, 50, 50, 0, true));
  assert(evaluate(fiveWrappers).some((finding) => finding.kind === "fragmentation"));
});

test("broad production changes trigger scope review", () => {
  const broad = Array.from({ length: 15 }, (_, index) =>
    change(`server/src/part-${index}.mjs`, 120, 70));
  assert(evaluate(broad).some((finding) => finding.kind === "scope"));
});

test("tests do not inflate production scope warnings", () => {
  const tests = Array.from({ length: 20 }, (_, index) =>
    change(`server/test/case-${index}.test.mjs`, 200, 200, 0, true));
  assert.deepEqual(evaluate(tests), []);
});

test("real Git stats retain Unicode source paths and rename growth", (t) => {
  const cwd = mkdtempSync(join(tmpdir(), "teamforge-maintainability-"));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const git = (...args) => execFileSync("git", args, { cwd, encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }).trim();
  const commit = (message) => git("-c", "user.name=Review Test", "-c", "user.email=review@example.invalid",
    "-c", "commit.gpgsign=false", "commit", "-qm", message);
  git("init", "-q");
  git("config", "core.quotePath", "true");
  mkdirSync(join(cwd, "src"));
  const original = Array.from({ length: 850 }, (_, index) => `// retained line ${index}\n`).join("");
  writeFileSync(join(cwd, "src/original.mjs"), original);
  git("add", ".");
  commit("baseline");
  const base = git("rev-parse", "HEAD");
  renameSync(join(cwd, "src/original.mjs"), join(cwd, "src/공유 폴더.mjs"));
  writeFileSync(join(cwd, "src/공유 폴더.mjs"), original + "// one addition");
  writeFileSync(join(cwd, "src/새 파일.mjs"), "// new file\n");
  git("add", "-A");
  commit("growth");
  const module = new URL("./review-maintainability.mjs", import.meta.url).href;
  const read = `import { collectChanges, evaluate } from ${JSON.stringify(module)};
    const { changes } = collectChanges(process.argv[1], "HEAD");
    console.log(JSON.stringify({ changes, findings: evaluate(changes) }));`;
  const result = JSON.parse(execFileSync(process.execPath, ["--input-type=module", "-e", read, base], { cwd, encoding: "utf8" }));
  const byPath = new Map(result.changes.map((entry) => [entry.path, entry]));
  assert.equal(byPath.size, 2);
  assert.deepEqual(byPath.get("src/공유 폴더.mjs"), change("src/공유 폴더.mjs", 851, 1));
  assert.deepEqual(byPath.get("src/새 파일.mjs"), change("src/새 파일.mjs", 1, 1, 0, true));
  assert(result.findings.some((finding) => finding.kind === "large-file" && finding.path === "src/공유 폴더.mjs"));
});
