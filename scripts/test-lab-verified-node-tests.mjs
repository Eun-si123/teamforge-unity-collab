// Test Lab requires actual test execution, not just an exit code of zero.
import { pipeline } from "node:stream/promises";
import { run } from "node:test";
import { spec } from "node:test/reporters";

const tests = run({ concurrency: process.argv[2] === "4" ? 4 : true });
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
}
