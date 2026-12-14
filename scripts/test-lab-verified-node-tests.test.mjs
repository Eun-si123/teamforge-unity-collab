import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

const runner = fileURLToPath(new URL("test-lab-verified-node-tests.mjs", import.meta.url));
const cases = [
  ["no files", null, 1, /no executed Node tests/],
  ["empty test file", "// no cases", 1, /no executed Node tests/],
  ["all TODO", "test.todo('unfinished');", 1, /no executed Node tests/],
  ["all skipped", "test.skip('skipped', () => {});", 1, /no executed Node tests/],
  ["passing", "test('passes', () => {});", 0, /pass 1/],
  ["assertion failure", "test('fails', () => { throw new Error('fixture failure'); });", 1, /fixture failure/],
  ["child premature exit", "process.exit(7);", 1, /fail 1/],
];

for (const [name, source, exit, evidence] of cases) {
  test(`verified Node runner: ${name}`, (t) => {
    const cwd = mkdtempSync(join(tmpdir(), "teamforge-testlab-count-"));
    t.after(() => rmSync(cwd, { recursive: true, force: true }));
    if (source) writeFileSync(join(cwd, "case.test.mjs"), `import test from "node:test";\n${source}\n`);
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT; // A separate CLI process, not a recursive test file.
    const result = spawnSync(process.execPath, [runner], { cwd, env, encoding: "utf8", timeout: 10_000 });
    assert.ifError(result.error);
    const output = result.stdout + result.stderr;
    assert.equal(result.status, exit, output);
    assert.match(output, evidence);
  });
}

const exactCases = [
  ["literal case", "test('ready (Windows).', () => {}); test('ready Windows!', () => { throw new Error('wrong match'); });", 0, /ready \(Windows\)\./],
  ["missing case", "test('some other case', () => {});", 1, /no executed Node tests/],
  ["skip", "test.skip('ready (Windows).', () => {});", 1, /no executed Node tests/],
  ["TODO", "test.todo('ready (Windows).');", 1, /no executed Node tests/],
  ["assertion failure", "test('ready (Windows).', () => { throw new Error('named failure'); });", 1, /named failure/],
  ["suite with the same label", "test.describe('ready (Windows).', () => test('another test', () => {}));", 1,
    /exactly one passing test.*saw 0|no executed Node tests/],
  ["duplicate case", "test('ready (Windows).', () => {}); test('ready (Windows).', () => {});", 1, /exactly one passing test.*saw 2/],
];

for (const [name, source, exit, evidence] of exactCases) {
  test(`verified named Node test: ${name}`, (t) => {
    const cwd = mkdtempSync(join(tmpdir(), "teamforge-testlab-name-"));
    t.after(() => rmSync(cwd, { recursive: true, force: true }));
    const file = "case with spaces.test.mjs";
    writeFileSync(join(cwd, file), `import test from "node:test";\n${source}\n`);
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT;
    const result = spawnSync(process.execPath, [runner, "--exact", "ready (Windows).", file],
      { cwd, env, encoding: "utf8", timeout: 10_000 });
    assert.ifError(result.error);
    const output = result.stdout + result.stderr;
    assert.equal(result.status, exit, output);
    assert.match(output, evidence);
  });
}

for (const [name, source, exit, evidence] of cases) {
  test(`verified single-file Node runner: ${name}`, (t) => {
    const cwd = mkdtempSync(join(tmpdir(), "teamforge-testlab-single-"));
    t.after(() => rmSync(cwd, { recursive: true, force: true }));
    const file = "selected tests.test.mjs";
    if (source !== null) writeFileSync(join(cwd, file), `import test from "node:test";\n${source}\n`);
    // If --file silently falls back to discovery this extra pass could mask an empty selection.
    writeFileSync(join(cwd, "unrelated.test.mjs"), 'import test from "node:test"; test("unrelated sentinel", () => {});');
    const env = { ...process.env };
    delete env.NODE_TEST_CONTEXT;
    const result = spawnSync(process.execPath, [runner, "--file", file],
      { cwd, env, encoding: "utf8", timeout: 10_000 });
    assert.ifError(result.error);
    const output = result.stdout + result.stderr;
    assert.equal(result.status, exit, output);
    assert.doesNotMatch(output, /unrelated sentinel/);
    if (source !== null) assert.match(output, evidence);
  });
}

test("verified Node batch refuses a nominal test file that exits before producing evidence", t => {
  const cwd = mkdtempSync(join(tmpdir(), "teamforge-testlab-missing-summary-"));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const env = { ...process.env };
  delete env.NODE_TEST_CONTEXT;
  writeFileSync(join(cwd, "actual.test.mjs"), 'import test from "node:test"; test("actual pass", () => {});');
  writeFileSync(join(cwd, "platform.test.mjs"), 'import test from "node:test"; test.skip("explicit skip", () => {});');
  // Default discovery may also run utility modules in a test directory.
  mkdirSync(join(cwd, "test"));
  writeFileSync(join(cwd, "test", "fixture-helper.mjs"), "export const fixture = 1;");
  const invoke = () => spawnSync(process.execPath, [runner], { cwd, env, encoding: "utf8", timeout: 10_000 });
  const positive = invoke();
  assert.ifError(positive.error);
  assert.equal(positive.status, 0, positive.stdout + positive.stderr);
  for (const [filename, content] of [
    ["exits-before-tests.test.mjs", 'import test from "node:test"; process.exit(0); test("never ran", () => {});'],
    ["accidentally-empty_test.mjs", 'import test from "node:test"; // missing cases'],
  ]) {
    const path = join(cwd, "test", filename);
    writeFileSync(path, content);
    const rejected = invoke();
    assert.ifError(rejected.error);
    assert.equal(rejected.status, 1, rejected.stdout + rejected.stderr);
    assert.match(rejected.stderr, /without a test summary/u);
    assert.ok(rejected.stderr.includes(filename));
    assert.doesNotMatch(rejected.stderr, /fixture-helper|platform\.test/u);
    rmSync(path);
  }
});

test("verified single file and named case accept real tests selected through a file symlink", t => {
  const cwd = mkdtempSync(join(tmpdir(), "teamforge-testlab-alias-"));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  const env = { ...process.env };
  delete env.NODE_TEST_CONTEXT;
  const original = join(cwd, "actual.test.mjs");
  const alias = join(cwd, "alias.test.mjs");
  writeFileSync(original, 'import test from "node:test"; test(import.meta.filename, () => {});');
  try { symlinkSync(original, alias, "file"); }
  catch (error) {
    if (process.platform === "win32" && ["EPERM", "EACCES", "ENOSYS"].includes(error.code))
      return t.skip("This Windows account cannot create a file symlink.");
    throw error;
  }
  for (const args of [["--file", alias], ["--exact", original, alias]]) {
    const result = spawnSync(process.execPath, [runner, ...args], { cwd, env, encoding: "utf8", timeout: 10_000 });
    assert.ifError(result.error);
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.match(result.stdout, /pass 1/u);
  }
});

test("verified discovery distinguishes a test named for its source from a file wrapper", t => {
  const root = mkdtempSync(join(tmpdir(), "teamforge-testlab-aliased-discovery-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const cwd = join(root, "checkout");
  mkdirSync(cwd);
  const source = join(root, "outside.test.mjs");
  const alias = join(cwd, "alias.test.mjs");
  const preload = join(root, "aliases.cjs");
  writeFileSync(preload, 'globalThis.test = require("node:test");');
  writeFileSync(source, 'test(import.meta.filename, () => {});');
  try { symlinkSync(source, alias, "file"); }
  catch (error) {
    if (process.platform === "win32" && ["EPERM", "EACCES", "ENOSYS"].includes(error.code))
      return t.skip("This Windows account cannot create a file symlink.");
    throw error;
  }
  const env = { ...process.env };
  delete env.NODE_TEST_CONTEXT;
  const result = spawnSync(process.execPath, ["--require", preload, runner],
    { cwd, env, encoding: "utf8", timeout: 10_000 });
  assert.ifError(result.error);
  assert.equal(result.status, 0, result.stdout + result.stderr);
  assert.match(result.stdout, /pass 1/u);
});
