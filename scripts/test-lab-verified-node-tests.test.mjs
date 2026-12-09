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
