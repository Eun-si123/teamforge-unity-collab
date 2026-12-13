// Test Lab requires actual test execution, not just an exit code of zero.
import { basename, isAbsolute, relative, resolve, sep } from "node:path";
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
const passingCaseFiles = new Set();
const observedFileSummaries = new Set();
tests.on("test:pass", (event) => {
  // Node can report a passing wrapper named for the file even if it exits without
  // running tests. A helper module under test/ can also get a wrapper, so only
  // require separate case evidence for conventional test file names.
  // --file / --exact already demand evidence from their only selected file.
  // Discovery wrappers are at the file origin, not a test named for its path.
  if (file !== undefined || event.nesting !== 0 || event.line !== 1 || event.column !== 1 ||
      typeof event.file !== "string" || typeof event.name !== "string") return;
  const source = resolve(event.file);
  const label = relative(process.cwd(), source);
  const separators = value => sep === "\\" ? value.replaceAll("\\", "/") : value;
  if (label && !isAbsolute(label) && label !== ".." && !label.startsWith(".." + sep) &&
      separators(event.name) === separators(label) &&
      /(?:^test(?:[-_].+)?|[._-](?:test|spec))\.[cm]?[jt]s$/iu.test(basename(source))) {
    passingCaseFiles.add(source);
  }
});
tests.on("test:summary", (summary) => {
  if (summary.file === undefined) {
    aggregate = summary;
  } else {
    observedFileSummaries.add(resolve(summary.file));
    // Explicit skip/TODO summaries are honest evidence, but at least one
    // actual case must execute somewhere in the selected scope.
    if (summary.counts.passed + summary.counts.failed > 0) hasExecutedTest = true;
  }
});
await pipeline(tests.compose(spec), process.stdout, { end: false });

const missingSummaries = [...passingCaseFiles].filter((file) => !observedFileSummaries.has(file)).sort();

if (!aggregate || !hasExecutedTest) {
  console.error("Test Lab: no executed Node tests were reported.");
  process.exitCode = 1;
} else if (!aggregate.success) {
  process.exitCode = 1;
} else if (missingSummaries.length > 0) {
  const names = missingSummaries.slice(0, 10).map((file) => JSON.stringify(relative(process.cwd(), file)));
  const more = missingSummaries.length > names.length ? " (more not shown)" : "";
  console.error("Test Lab: " + missingSummaries.length + " test file(s) finished without a test summary: " +
    names.join(", ") + more + ".");
  process.exitCode = 1;
} else if (exact && exactPasses !== 1) {
  console.error(`Test Lab: expected exactly one passing test named "${expectedName}"; saw ${exactPasses}.`);
  process.exitCode = 1;
}
