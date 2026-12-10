// Test Lab requires actual test execution, not just an exit code of zero.
import { resolve } from "node:path";
import { pipeline } from "node:stream/promises";
import { run } from "node:test";
import { spec } from "node:test/reporters";

const [mode, first, second, ...extra] = process.argv.slice(2);
const exact = mode === "--exact";
const expectedName = exact ? first : undefined;
const file = exact ? second : mode === "--file" ? first : undefined;
if (mode === "--file" && (!file?.trim() || second !== undefined)) {
  console.error("Usage: test-lab-verified-node-tests.mjs --file <test file>");
  process.exit(1);
}
if (exact && (!expectedName?.trim() || !file?.trim() || extra.length)) {
  console.error("Usage: test-lab-verified-node-tests.mjs --exact <case name> <test file>");
  process.exit(1);
}

const exactName = exact ? new RegExp(`^${expectedName.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}$`, "u") : null;
const tests = run(file !== undefined
  ? { files: [resolve(file)], ...(exact && { testNamePatterns: [exactName] }) }
  : { concurrency: mode === "4" ? 4 : true });
let exactPasses = 0;
if (exact) {
  tests.on("test:pass", (event) => {
    if (event.details?.type === "test" && event.nesting === 0 && event.name === expectedName && !event.skip && !event.todo) {
      exactPasses += 1;
    }
  });
}
let aggregate;
let hasExecutedTest = false;
tests.on("test:summary", (summary) => {
  if (summary.file === undefined) {
    aggregate = summary;
  } else if (summary.counts.passed + summary.counts.failed > 0) {
    // Node may count a file with no test definitions as a passing entry.
    // Actual node:test cases produce a separate child-file summary.
    hasExecutedTest = true;
  }
});
await pipeline(tests.compose(spec), process.stdout, { end: false });

if (!aggregate || !hasExecutedTest) {
  console.error("Test Lab: no executed Node tests were reported.");
  process.exitCode = 1;
} else if (!aggregate.success) {
  process.exitCode = 1;
} else if (exact && exactPasses !== 1) {
  console.error(`Test Lab: expected exactly one passing test named "${expectedName}"; saw ${exactPasses}.`);
  process.exitCode = 1;
}
