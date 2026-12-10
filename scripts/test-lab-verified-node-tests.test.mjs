import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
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
