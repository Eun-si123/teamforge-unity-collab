import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";

const runner = fileURLToPath(new URL("./test-lab.mjs", import.meta.url));

test("checked-in field plan keeps clean Windows Launcher and two-PC acceptance separate and unverified", () => {
  const plan = spawnSync(process.execPath, [runner, "plan", "field"], { encoding: "utf8", timeout: 10_000 });
  assert.equal(plan.status, 0, plan.stderr);
  assert.match(plan.stdout, /^1\. \[manual\] clean-windows-portable-launcher: docs\/STATUS\.md$/mu);
  assert.match(plan.stdout, /^2\. \[manual\] physical-field-run: docs\/TEST_LAB\.md$/mu);
  assert.match(plan.stdout, /Check the current candidate and blockers in docs\/STATUS\.md/u);
  assert.match(plan.stdout, /PASS, FAIL, BLOCKED, or NOT RUN per row/u);

  const doctor = spawnSync(process.execPath, [runner, "doctor", "field", "--json"], { encoding: "utf8", timeout: 10_000 });
  assert.equal(doctor.status, 2, doctor.stderr);
  const report = JSON.parse(doctor.stdout);
  assert.equal(report.status, "incomplete");
  assert.equal(report.testsExecuted, false);
  assert.deepEqual(report.external.map(({ id, kind, status, reference }) => [id, kind, status, reference]), [
    ["clean-windows-portable-launcher", "manual", "not-run", "docs/STATUS.md"],
    ["physical-field-run", "manual", "not-run", "docs/TEST_LAB.md"],
  ]);
});

// A Test Lab runner can exit before Windows releases a terminated descendant's
// working-directory or output handles. Node's native rmSync maxRetries does not
// reliably retry this root-level EPERM/EBUSY, so retry those errors explicitly.
// Persistent failures still fail the test after a bounded 6-second budget.
const FIXTURE_TEARDOWN_OPTIONS = Object.freeze({
  recursive: true, force: true, maxRetries: 0,
});
const TRANSIENT_TEARDOWN_CODES = new Set(["EPERM", "EBUSY", "ENOTEMPTY"]);
const FIXTURE_TEARDOWN_RETRIES = 30;
const FIXTURE_TEARDOWN_DELAY_MS = 200;
const TEARDOWN_SLEEP_SIGNAL = new Int32Array(new SharedArrayBuffer(4));

function removeFixtureRoot(root, remove = rmSync,
  sleep = delay => Atomics.wait(TEARDOWN_SLEEP_SIGNAL, 0, 0, delay)) {
  for (let retry = 0; ; retry += 1) {
    try {
      remove(root, FIXTURE_TEARDOWN_OPTIONS);
      return;
    } catch (error) {
      if (!TRANSIENT_TEARDOWN_CODES.has(error?.code) || retry >= FIXTURE_TEARDOWN_RETRIES) {
        throw error;
      }
      sleep(FIXTURE_TEARDOWN_DELAY_MS);
    }
  }
}

test("fixture cleanup retains a bounded Windows handle-release retry budget", () => {
  const pathUnderTest = path.join(os.tmpdir(), "synthetic-testlab-cleanup-fixture");
  let observed;
  removeFixtureRoot(pathUnderTest, (actual, options) => {
    assert.equal(actual, pathUnderTest);
    observed = options;
  });
  assert.equal(observed.recursive, true);
  assert.equal(observed.force, true);
  assert.equal(observed.maxRetries, 0,
    "Nested native retries must not multiply the bounded explicit retry budget");
  const error = Object.assign(new Error("persistent unsafe teardown"), { code: "EPERM" });
  assert.throws(() => removeFixtureRoot(pathUnderTest, () => { throw error; }, () => {}),
    error, "Persistent directory teardown failures must not be concealed");

  const delays = [];
  let attempted = 0;
  const denied = Object.assign(new Error("Windows handle still busy"), { code: "EPERM" });
  const busy = Object.assign(new Error("Folder is in use"), { code: "EBUSY" });
  removeFixtureRoot(pathUnderTest, () => {
    attempted += 1;
    if (attempted === 1) throw denied;
    if (attempted === 2) throw busy;
  }, delay => delays.push(delay));
  assert.equal(attempted, 3, "A released Windows directory should eventually be removed");
  assert.deepEqual(delays, [200, 200], "Retry delays must be bounded and explicit");

  let persistentAttempts = 0;
  const persistentDelays = [];
  assert.throws(() => removeFixtureRoot(pathUnderTest, () => {
    persistentAttempts += 1;
    throw denied;
  }, delay => persistentDelays.push(delay)), denied);
  assert.equal(persistentAttempts, 31, "Persistent EPERM must propagate after a finite budget");
  assert.equal(persistentDelays.length, 30);

  let fatalAttempts = 0;
  assert.throws(() => removeFixtureRoot(pathUnderTest, () => {
    fatalAttempts += 1;
    throw Object.assign(new Error("not transient"), { code: "EIO" });
  }, () => assert.fail("Non-transient errors must not sleep")), { code: "EIO" });
  assert.equal(fatalAttempts, 1);
});

function executeFixture(scenarios, command = "validate", scenarioId = "", {
  preload, keepLogs = false, prepare, onResult, parent = os.tmpdir(), fixtureTimeoutMs = 10_000, env = process.env,
  removeRoot = removeFixtureRoot,
} = {}) {
  const root = mkdtempSync(path.join(parent, "teamforge-testlab-"));
  let failed = false;
  let primaryError;
  try {
    mkdirSync(path.join(root, "scripts"));
    copyFileSync(runner, path.join(root, "scripts", "test-lab.mjs"));
    copyFileSync(new URL("./test-lab-environment.mjs", import.meta.url), path.join(root, "scripts", "test-lab-environment.mjs"));
    copyFileSync(new URL("./test-lab-command.mjs", import.meta.url), path.join(root, "scripts", "test-lab-command.mjs"));
    writeFileSync(path.join(root, "test-lab.json"), JSON.stringify({ schemaVersion: 1, scenarios }));
    copyFileSync(new URL("../release-contract.json", import.meta.url), path.join(root, "release-contract.json"));
    writeFileSync(path.join(root, "field-evidence.md"), "Synthetic fixture reference.\n");
    const scenarioArgs = Array.isArray(scenarioId) ? scenarioId : scenarioId ? [scenarioId] : [];
    const nodeArgs = [];
    if (preload) {
      writeFileSync(path.join(root, "preload.mjs"), preload);
      nodeArgs.push("--import", pathToFileURL(path.join(root, "preload.mjs")).href);
    }
    const checkout = prepare?.(root) ?? root;
    const result = spawnSync(process.execPath, [...nodeArgs, "scripts/test-lab.mjs", command, ...scenarioArgs, ...(keepLogs ? ["--keep-logs"] : [])], {
      cwd: checkout, env, encoding: "utf8", timeout: fixtureTimeoutMs, maxBuffer: 8 * 1024 * 1024,
    });
    // A fixture runner can die after creating its evidence directory but
    // before finalizing the summary. Do not hide a harness timeout as ENOENT.
    if (result.error) throw new Error("Test Lab fixture subprocess failed before evidence could be read", {
      cause: result.error,
    });
    const resultDir = path.join(checkout, "test-results", "test-lab");
    const folders = existsSync(resultDir) ? readdirSync(resultDir) : [];
    const summary = folders.length === 1
      ? JSON.parse(readFileSync(path.join(resultDir, folders[0], "summary.json"), "utf8"))
      : null;
    const logs = summary ? summary.steps.filter((step) => step.logFile).map((step) =>
      readFileSync(path.join(resultDir, folders[0], step.logFile), "utf8")) : [];
    const fixtureResult = { ...result, summary, logs };
    onResult?.(fixtureResult, checkout);
    return fixtureResult;
  } catch (error) {
    failed = true;
    primaryError = error;
    throw error;
  } finally {
    try {
      removeRoot(root);
    } catch (cleanupError) {
      if (!failed) throw cleanupError;
      throw new AggregateError([primaryError, cleanupError], "Test Lab fixture run and cleanup both failed");
    }
  }
}

test("a Test Lab step log write failure stops the batch and leaves an honest summary", () => {
  const preload = `
    import fs from "node:fs";
    import { Writable } from "node:stream";
    const open = fs.createWriteStream;
    const writeSync = fs.writeSync;
    fs.writeSync = (fd, message, ...options) => {
      if (fd === 2 && String(message).includes("could not write step evidence"))
        throw Object.assign(new Error("secondary synthetic write error"), {code:"ENOSPC"});
      return writeSync(fd, message, ...options);
    };
    fs.createWriteStream = function(file, ...options) {
      if (!String(file).endsWith("first.log") && !String(file).endsWith("1-first.log"))
        return open.call(this, file, ...options);
      return new Writable({write(_data, _encoding, done) {
        done(Object.assign(new Error("synthetic storage error"), {code:"ENOSPC"}));
      }});
    };
  `;
  const scenarios = {
    first: {description: "Owned writer", steps: [
      {id:"first", kind:"command", command:"node", args:["-e","console.log('owned mark'); setTimeout(()=>{},750)"]},
    ]},
    second: {description: "Independent command", steps: [
      {id:"second", kind:"command", command:"node", args:["-e","console.log('should remain unrun')"]},
    ]},
  };
  const result = executeFixture(scenarios, "run", ["first", "second", "--keep-going"], { preload });
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.summary?.status, "failed");
  assert.equal(result.summary.steps[0].logWriteError, "ENOSPC");
  assert.equal(result.summary.steps[0].logRetained, false);
  assert.equal(result.summary.steps[0].logFile, null);
  if (process.platform !== "win32") {
    assert.equal(result.summary.steps[0].signal, "SIGKILL", "Owned child must be stopped rather than allowed to exit normally.");
  }
  assert.equal(result.summary.steps[1].status, "not-run");
  assert.doesNotMatch(result.stderr, /Unhandled 'error'/u);
});

test("Test Lab retains completed evidence when only successful-log cleanup fails", () => {
  const preload = `
    import fs from "node:fs";
    const remove = fs.rmSync;
    fs.rmSync = function(file, ...options) {
      if (String(file).endsWith("1-first.log"))
        throw Object.assign(new Error("synthetic busy log"), {code:"EBUSY"});
      return remove.call(this, file, ...options);
    };
  `;
  const command = (id, text) => ({id, kind:"command", command:"node", args:["-e", `console.log(${JSON.stringify(text)})`]});
  const result = executeFixture({
    first: {description:"Completed log is temporarily busy", steps:[command("first", "completed evidence")]},
    second: {description:"Remaining independent check", steps:[command("second", "next check")]},
  }, "run", ["first", "second"], { preload });
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.summary.status, "passed");
  const [first, second] = result.summary.steps;
  assert.equal(first.status, "passed");
  assert.equal(first.logCleanupError, "EBUSY");
  assert.equal(first.logRetained, true);
  assert.equal(first.logFile, "1-first.log");
  assert.match(result.logs[0], /completed evidence/u);
  assert.match(result.stderr, /could not remove an optional passed log \(EBUSY\)/u);
  assert.equal(second.status, "passed");
  assert.equal(second.logRetained, false);
  const warningSinkClosed = executeFixture({
    first: {description:"Warning sink unavailable", steps:[command("first", "completed evidence")]},
    second: {description:"Remaining independent check", steps:[command("second", "next check")]},
  }, "run", ["first", "second"], { preload: preload + `
    const warn = console.warn;
    console.warn = (...args) => {
      if (String(args[0]).includes("could not remove an optional passed log"))
        throw Object.assign(new Error("synthetic warning output error"), {code:"EIO"});
      return warn(...args);
    };
    const writeSync = fs.writeSync;
    fs.writeSync = (fd, message, ...options) => {
      if (fd === 2 && String(message).includes("could not remove an optional passed log"))
        throw Object.assign(new Error("synthetic warning output error"), {code:"EIO"});
      return writeSync(fd, message, ...options);
    };
  ` });
  assert.equal(warningSinkClosed.status, 0);
  assert.equal(warningSinkClosed.summary.steps[0].logCleanupError, "EBUSY");
  assert.equal(warningSinkClosed.summary.steps[1].status, "passed");
});

test("Test Lab retains earlier evidence but stops the batch after a required log write fails", () => {
  const preload = `
    import fs from "node:fs";
    import { Writable } from "node:stream";
    const remove = fs.rmSync;
    const open = fs.createWriteStream;
    fs.rmSync = (file, ...args) => {
      if (String(file).endsWith("1-completed.log"))
        throw Object.assign(new Error("busy optional log"), { code: "EBUSY" });
      return remove(file, ...args);
    };
    fs.createWriteStream = (file, ...args) => {
      if (!String(file).endsWith("2-missing-evidence.log")) return open(file, ...args);
      return new Writable({
        write(_data, _encoding, done) { done(); },
        final(done) { done(Object.assign(new Error("required flush failed"), { code: "EIO" })); },
      });
    };
  `;
  const step = (id) => ({ id, kind: "command", command: "node", args: ["-e", `console.log(${JSON.stringify(id)})`] });
  const result = executeFixture({
    first: { description: "Passed command with retained log", steps: [step("completed")] },
    second: { description: "Zero exit without valid evidence", steps: [step("missing-evidence")] },
    third: { description: "Must not start after evidence loss", steps: [step("unrun")] },
  }, "run", ["first", "second", "third", "--keep-going"], { preload });
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.summary?.status, "failed");
  const [first, second, third] = result.summary.steps;
  assert.equal(first.status, "passed");
  assert.equal(first.logCleanupError, "EBUSY");
  assert.equal(first.logFile, "1-completed.log");
  assert.match(result.logs[0], /completed/u);
  assert.equal(second.status, "failed");
  assert.equal(second.exitCode, 0);
  assert.equal(second.logWriteError, "EIO");
  assert.equal(second.logFile, null);
  assert.equal(third.status, "not-run");
});

test("a Test Lab log error during final flush cannot turn exit zero into a pass", () => {
  const preload = `
    import fs from "node:fs";
    import { Writable } from "node:stream";
    fs.createWriteStream = () => new Writable({
      write(_data, _encoding, done) { done(); },
      final(done) { done(Object.assign(new Error("synthetic flush error"), {code:"EIO"})); },
    });
  `;
  const result = executeFixture({
    first: {description: "Owned writer", steps: [
      {id:"first", kind:"command", command:"node", args:["-e","console.log('completed work')"]},
    ]},
  }, "run", "first", { preload, keepLogs:true });
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.summary?.status, "failed");
  assert.equal(result.summary.steps[0].exitCode, 0);
  assert.equal(result.summary.steps[0].logWriteError, "EIO");
  assert.equal(result.summary.steps[0].logFile, null);
});

test("fixture subprocess timeout is not masked by a missing summary", () => {
  const preload = `
    import { mkdirSync } from 'node:fs';
    mkdirSync('test-results/test-lab/unfinished', { recursive: true });
    await new Promise(resolve => setTimeout(resolve, 2_000));
  `;
  assert.throws(() => executeFixture({}, "validate", "", { preload, fixtureTimeoutMs: 500 }),
    error => error.message === "Test Lab fixture subprocess failed before evidence could be read"
      && error.cause?.code === "ETIMEDOUT");
});

test("fixture teardown retains the original error when cleanup fails too", () => {
  const cleanupError = Object.assign(new Error("synthetic fixture root busy"), { code: "EBUSY" });
  const removeRoot = (root) => {
    removeFixtureRoot(root);
    throw cleanupError;
  };
  const observerError = new Error("synthetic observer failure");
  assert.throws(() => executeFixture({}, "validate", "", {
    onResult: () => { throw observerError; }, removeRoot,
  }), error => error instanceof AggregateError
    && error.errors.length === 2
    && error.errors[0] === observerError
    && error.errors[1] === cleanupError);
  assert.throws(() => executeFixture({}, "validate", "", { removeRoot }), error => error === cleanupError);
});

test("Windows fixture cleanup waits for a recently exiting detached child cwd", {
  skip: process.platform !== "win32",
}, () => {
  const root = mkdtempSync(path.join(os.tmpdir(), "teamforge-testlab-cwd-"));
  try {
    // Independent child releases its working directory after the parent
    // returns. This does not touch another process or a real user directory.
    const bootstrap = [
      "const {spawn}=require('node:child_process');",
      "const child=spawn(process.execPath,['-e','setTimeout(()=>{},1250)'],",
      "{cwd:process.argv[1],stdio:'ignore',detached:true,windowsHide:true});",
      "child.once('error',()=>process.exit(2));",
      "child.once('spawn',()=>{process.stdout.write(String(child.pid));child.unref();});",
    ].join("");
    const launched = spawnSync(process.execPath, ["-e", bootstrap, root], {
      encoding: "utf8", timeout: 5000, windowsHide: true,
    });
    assert.equal(launched.status, 0, launched.stderr);
    assert.match(launched.stdout, /^\d+$/u, "Expected a disposable descendant PID");
    removeFixtureRoot(root);
    assert.equal(existsSync(root), false, "Released Windows cwd must not leave fixture files");
  } finally {
    if (existsSync(root)) removeFixtureRoot(root);
  }
});

const empty = { empty: { description: "No evidence", steps: [] } };

test("validate rejects a scenario with zero expanded steps", () => {
  const result = executeFixture(empty);
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /Scenario empty must expand to at least one step/);
});

test("run cannot report PASS for a scenario with no steps", () => {
  const result = executeFixture(empty, "run", "empty");
  assert.notEqual(result.status, 0);
  assert.equal(result.summary, null);
  assert.doesNotMatch(result.stdout, /Test Lab result: PASSED/);
});

test("includes-only scenario inherits steps and still passes", () => {
  const scenarios = {
    base: {
      description: "A real command",
      steps: [{ id: "noop", kind: "command", command: process.execPath, args: ["-e", "process.exit(0)"] }],
    },
    aggregate: { description: "Included command", includes: ["base"], steps: [] },
  };
  const result = executeFixture(scenarios, "run", "aggregate");
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.summary?.status, "passed");
  assert.equal(result.summary?.steps.length, 1);
  assert.equal(result.summary?.steps[0].status, "passed");
});

function sourceReceiptScenarios(code = "process.exit(0)") {
  const step = { id: "check", kind: "command", command: process.execPath, args: ["-e", code] };
  return {
    base: { description: "Fixture", steps: [step] },
    aggregate: { description: "Fixture including base", includes: ["base"], steps: [] },
  };
}

function fixtureGit(root, ...args) {
  // Preparing a throwaway Git fixture (including index writes) can exceed
  // three seconds on shared Windows runners. Read-only fixture probes and
  // the product's Git timeouts are unchanged.
  const fixtureSetup = ["init", "add", "commit"].includes(args[0]) ||
    (args[0] === "worktree" && args[1] === "add");
  const timeout = fixtureSetup ? 12_000 : 3_000;
  const result = spawnSync("git", ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
    "-c", "core.hooksPath=.git/no-fixture-hooks", "-c", "commit.gpgsign=false", ...args],
  { cwd: root, encoding: "utf8", timeout, windowsHide: true });
  if (result.error) throw new Error("Fixture Git " + args[0] + " did not exit normally", { cause: result.error });
  assert.equal(result.status, 0, result.stderr);
  return result.stdout.trim();
}

function initializeFixtureGit(root) {
  writeFileSync(path.join(root, ".gitignore"), "test-results/\n");
  fixtureGit(root, "init", "-q", "--template=");
  fixtureGit(root, "add", "--all");
  fixtureGit(root, "commit", "-qm", "test fixture");
}

test("a non-Git Test Lab run passes its steps but does not pin source evidence", () => {
  const result = executeFixture(sourceReceiptScenarios(), "run", ["aggregate", "base"]);
  assert.equal(result.status, 0, result.stderr);
  assert.deepEqual(result.summary.source, { status: "unavailable", before: null, after: null });
  assert.equal(result.summary.steps.length, 1);
  assert.match(result.stdout, /do not attribute this result to a pinned tree/u);
});

test("Test Lab records exact Git endpoints without changing batch or single-run outcomes", async t => {
  if (spawnSync("git", ["--version"], { timeout: 3_000 }).error?.code === "ENOENT") {
    return t.skip("Git is unavailable");
  }
  const cleanReceipt = (snapshot, root) => {
    assert.deepEqual(snapshot, {
      commit: fixtureGit(root, "rev-parse", "HEAD"),
      tree: fixtureGit(root, "rev-parse", "HEAD^{tree}"),
      clean: true,
    });
  };
  for (const [label, code, prepare, expected] of [
    ["clean detached checkout", "", root => fixtureGit(root, "checkout", "--detach", "-q", "HEAD"), "same-clean-checkout"],
    ["untracked addition before run", "", root => writeFileSync(path.join(root, "fixture-untracked.txt"), "dirty"), "dirty"],
    ["tracked change by a step", "require('node:fs').writeFileSync('field-evidence.md','modified');", () => {}, "changed"],
    ["HEAD movement by a step", "require('node:child_process').execFileSync('git',['checkout','--detach','--quiet','HEAD^']);",
      root => fixtureGit(root, "commit", "--allow-empty", "-qm", "second fixture commit"), "changed"],
  ]) {
    await t.test(label, () => {
      const run = executeFixture(sourceReceiptScenarios(code), "run", ["base", "aggregate"], {
        prepare(root) { initializeFixtureGit(root); prepare(root); },
        onResult({ summary }, root) {
          const { source } = summary;
          assert.equal(source.status, expected);
          assert.doesNotMatch(JSON.stringify(source), /fixture-untracked|field-evidence/u);
          assert.ok(!JSON.stringify(source).includes(root));
          if (expected === "same-clean-checkout") {
            cleanReceipt(source.before, root);
            assert.deepEqual(source.after, source.before);
          } else if (expected === "dirty") {
            assert.equal(source.before.clean, false);
            assert.deepEqual(source.after, source.before);
          } else if (label.startsWith("tracked")) {
            assert.equal(source.before.clean, true);
            assert.equal(source.after.clean, false);
          } else {
            cleanReceipt(source.after, root);
            assert.equal(source.before.clean, true);
            assert.notEqual(source.before.commit, source.after.commit);
            assert.equal(source.before.tree, source.after.tree);
          }
        },
      });
      assert.equal(run.status, 0, run.stderr);
      assert.equal(run.summary.status, "passed");
    });
  }
  for (const flag of ["--assume-unchanged", "--skip-worktree"]) {
    await t.test(`index ${flag} cannot certify a clean source checkout`, () => {
      const result = executeFixture(sourceReceiptScenarios(), "run", "base", {
        prepare(root) {
          initializeFixtureGit(root);
          fixtureGit(root, "update-index", flag, "field-evidence.md");
          writeFileSync(path.join(root, "field-evidence.md"), "local fixture change");
          assert.equal(fixtureGit(root, "status", "--porcelain"), "");
        },
        onResult({ summary, stdout }, root) {
          assert.deepEqual(summary.source, { status: "unavailable", before: null, after: null });
          assert.doesNotMatch(JSON.stringify(summary.source), /field-evidence/u);
          assert.ok(!JSON.stringify(summary.source).includes(root));
          assert.match(stdout, /do not attribute this result to a pinned tree/u);
        },
      });
      assert.equal(result.status, 0, result.stderr);
      assert.equal(result.summary.status, "passed");
    });
  }
  await t.test("real linked worktree receipts contain IDs, not source paths", () => {
    const result = executeFixture(sourceReceiptScenarios(), "run", ["base", "aggregate"], {
      prepare(root) {
        initializeFixtureGit(root);
        const linked = path.join(root, "linked worktree");
        fixtureGit(root, "worktree", "add", "--detach", "-q", linked, "HEAD");
        return linked;
      },
      onResult({ summary, stdout }, checkout) {
        assert.equal(summary.source.status, "same-clean-checkout");
        cleanReceipt(summary.source.before, checkout);
        assert.deepEqual(summary.source.after, summary.source.before);
        assert.ok(!JSON.stringify(summary.source).includes(checkout));
        assert.doesNotMatch(stdout, /linked worktree/u);
      },
    });
    assert.equal(result.status, 0, result.stderr);
  });
  await t.test("archive nested in a Git checkout", () => {
    const parent = mkdtempSync(path.join(os.tmpdir(), "teamforge-testlab-parent-"));
    try {
      initializeFixtureGit(parent);
      const result = executeFixture(sourceReceiptScenarios(), "run", "base", { parent });
      assert.equal(result.status, 0, result.stderr);
      assert.deepEqual(result.summary.source, { status: "unavailable", before: null, after: null });
      const redirected = executeFixture(sourceReceiptScenarios(), "run", "base", {
        parent,
        prepare(root) { writeFileSync(path.join(root, ".git"), "gitdir: ../.git\n"); },
      });
      assert.equal(redirected.status, 0, redirected.stderr);
      assert.deepEqual(redirected.summary.source, { status: "unavailable", before: null, after: null });
    } finally {
      removeFixtureRoot(parent);
    }
  });
});

test("checked-in Test Lab configuration remains valid", () => {
  const root = path.resolve(path.dirname(runner), "..");
  const result = spawnSync(process.execPath, [runner, "validate"], {
    cwd: root, encoding: "utf8", timeout: 10000,
  });
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /PASS Test Lab configuration/);
});

test("parallel runs with identical timestamps preserve independent evidence", async () => {
  const root = mkdtempSync(path.join(os.tmpdir(), "teamforge-testlab-parallel-"));
  try {
    mkdirSync(path.join(root, "scripts"));
    copyFileSync(runner, path.join(root, "scripts", "test-lab.mjs"));
    copyFileSync(new URL("./test-lab-environment.mjs", import.meta.url), path.join(root, "scripts", "test-lab-environment.mjs"));
    copyFileSync(new URL("./test-lab-command.mjs", import.meta.url), path.join(root, "scripts", "test-lab-command.mjs"));
    writeFileSync(path.join(root, "test-lab.json"), JSON.stringify({
      schemaVersion: 1,
      scenarios: { race: {
        description: "Concurrent evidence",
        steps: [{ id: "noop", kind: "command", command: process.execPath, args: ["-e", "process.exit(0)"] }],
      } },
    }));
    const freeze = path.join(root, "freeze-time.cjs");
    writeFileSync(freeze, "const D=Date;globalThis.Date=class extends D {constructor(...args){super(...(args.length?args:[D.UTC(2026,0,1)]));}};\n");
    const run = () => new Promise((resolve, reject) => {
      const child = spawn(process.execPath, ["--require", freeze, "scripts/test-lab.mjs", "run", "race"], {
        cwd: root, stdio: ["ignore", "pipe", "pipe"],
      });
      let stderr = "";
      child.stdout.resume();
      child.stderr.on("data", (chunk) => { stderr += chunk; });
      child.once("error", reject);
      child.once("close", (code) => resolve({ code, stderr }));
    });
    const runs = await Promise.all([run(), run()]);
    assert.deepEqual(runs.map(({ code }) => code), [0, 0], JSON.stringify(runs));
    const dirs = readdirSync(path.join(root, "test-results", "test-lab"));
    assert.equal(dirs.length, 2, "each run must own a unique result directory");
    for (const dir of dirs) {
      const summary = JSON.parse(readFileSync(path.join(root, "test-results", "test-lab", dir, "summary.json"), "utf8"));
      assert.equal(summary.status, "passed");
      assert.equal(summary.steps.length, 1);
    }
  } finally {
    removeFixtureRoot(root);
  }
});

test("Test Lab caps streamed console output when command floods logs", () => {
  const scenarios = { flood: {
    description: "Bounded noisy output",
    steps: [{ id: "flood", kind: "command", command: process.execPath,
      args: ["-e", "process.stdout.write('x'.repeat(3 * 1024 * 1024))"] }],
  } };
  const result = executeFixture(scenarios, "run", "flood");
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.summary?.status, "passed");
  assert.ok(Buffer.byteLength(result.stdout) < 2 * 1024 * 1024 + 4096,
    "command output must not bypass the Test Lab's 2 MiB budget");
  assert.match(result.stdout, /log truncated at 2 MiB/);
});

test("Test Lab shares one output budget across stdout and stderr", () => {
  const scenarios = { mixed: {
    description: "Two noisy streams",
    steps: [{ id: "mixed", kind: "command", command: process.execPath,
      args: ["-e", "process.stdout.write('a'.repeat(1536 * 1024)); process.stderr.write('b'.repeat(1536 * 1024))"] }],
  } };
  const result = executeFixture(scenarios, "run", "mixed");
  assert.equal(result.status, 0, result.stderr.slice(-500));
  assert.equal(result.summary?.status, "passed");
  assert.ok(Buffer.byteLength(result.stdout) + Buffer.byteLength(result.stderr) < 2 * 1024 * 1024 + 4096,
    "stdout and stderr must not each get an independent 2 MiB allowance");
  assert.match(result.stdout + result.stderr, /log truncated at 2 MiB/);
});

test("Test Lab runs the installed npm CLI without a shell, including on Windows", () => {
  const commands = process.platform === "win32" ? ["npm", "npm.cmd"] : ["npm"];
  // npm run sets npm_execpath. Also exercise the real Windows installation
  // fallback used when contributors start the runner directly with Node.
  const modes = process.platform === "win32" ? [{}, { preload: "delete process.env.npm_execpath;" }] : [{}];
  for (const options of modes) {
    const result = executeFixture({ npm: {
      description: "Installed npm version",
      steps: commands.map((command, index) => ({ id: `npm-version-${index}`, kind: "command", command, args: ["--version"] })),
    } }, "run", "npm", options);
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.summary?.status, "passed");
    assert.equal(result.summary.steps.length, commands.length);
    assert.equal(result.summary.steps.every((step) => step.exitCode === 0), true);
    assert.match(result.stdout, /\r?\n\d+\.\d+\.\d+\r?\n/);
  }
});

test("unavailable Windows npm CLI leaves failed evidence instead of terminating before the summary", () => {
  const result = executeFixture({ npm: {
    description: "Missing npm installation fixture",
    steps: [{ id: "npm-version", kind: "command", command: "npm", args: ["--version"] }],
  } }, "run", "npm", { preload: `
    import { fileURLToPath } from "node:url";
    Object.defineProperty(process, "platform", { value: "win32" });
    Object.defineProperty(process, "execPath", { value: fileURLToPath(new URL("./uninstalled/node.exe", import.meta.url)) });
    process.env.PATH = "";
    process.env.Path = "";
    delete process.env.npm_execpath;
  ` });
  assert.notEqual(result.status, 0);
  assert.equal(result.summary?.status, "failed", result.stderr);
  assert.equal(result.summary.steps[0].exitCode, null);
  assert.equal(result.summary.steps[0].logRetained, true);
  assert.match(result.summary.steps[0].spawnError, /npm-cli\.js was not found/);
  assert.match(result.logs[0], /could not start command/);
});

test("missing executable leaves a failed summary and retained start diagnostic", () => {
  const result = executeFixture({ missing: {
    description: "Missing command",
    steps: [{ id: "missing-command", kind: "command", command: "teamforge-nonexistent-command-fixture", args: [] }],
  } }, "run", "missing");
  assert.notEqual(result.status, 0);
  assert.equal(result.summary?.status, "failed");
  assert.equal(result.summary.steps[0].status, "failed");
  assert.equal(result.summary.steps[0].logRetained, true);
  assert.match(result.summary.steps[0].spawnError, /ENOENT/);
  assert.match(result.logs[0], /could not start command/);
});

test("synchronous spawn rejection still writes failed evidence and retains its diagnostic", () => {
  const result = executeFixture({ invalid: {
    description: "Invalid spawn argument",
    steps: [{ id: "invalid-argument", kind: "command", command: process.execPath, args: ["invalid\0argument"] }],
  } }, "run", "invalid");
  assert.notEqual(result.status, 0);
  assert.equal(result.summary?.status, "failed");
  assert.equal(result.summary.steps[0].status, "failed");
  assert.equal(result.summary.steps[0].exitCode, null);
  assert.equal(result.summary.steps[0].logRetained, true);
  assert.match(result.summary.steps[0].spawnError, /null bytes/);
  assert.match(result.logs[0], /could not start command/);
});

test("timed-out command records failed evidence and skips later steps", () => {
  const scenarios = { timeout: {
    description: "Bounded hanging command",
    steps: [
      { id: "hang", kind: "command", command: process.execPath,
        args: ["-e", "setInterval(() => {}, 1000)"], timeoutMs: 120 },
      { id: "after", kind: "command", command: process.execPath, args: ["-e", "process.exit(0)"] },
    ],
  } };
  const result = executeFixture(scenarios, "run", "timeout");
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.summary?.status, "failed");
  assert.equal(result.summary?.steps[0].timedOut, true);
  assert.equal(result.summary?.steps[0].status, "failed");
  assert.equal(result.summary?.steps[1].status, "not-run");
  assert.match(result.logs[0], /timed out/);
});

test("invalid command timeout is rejected during configuration validation", () => {
  const result = executeFixture({ bad: {
    description: "Invalid deadline",
    steps: [{ id: "command", kind: "command", command: process.execPath, args: [], timeoutMs: -1 }],
  } });
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /timeoutMs must be an integer/);
});

test("timeout also terminates a descendant retaining command output pipes", { skip: process.platform === "win32" }, async () => {
  const code = "const {spawn}=require('node:child_process');const child=spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:['ignore','inherit','inherit']});console.log('descendant-pid='+child.pid);";
  const result = executeFixture({ descendants: {
    description: "Descendant holds stdout",
    steps: [{ id: "descendant", kind: "command", command: process.execPath,
      args: ["-e", code], timeoutMs: 1000 }],
  } }, "run", "descendants");
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.summary?.steps[0].timedOut, true);
  const pid = Number(result.logs[0].match(/descendant-pid=(\d+)/)?.[1]);
  assert.ok(Number.isSafeInteger(pid) && pid > 0, "descendant PID must appear in the log");
  const isRunning = () => {
    const probe = spawnSync("ps", ["-o", "stat=", "-p", String(pid)], { encoding: "utf8" });
    assert.equal(probe.error, undefined, "ps must be available for this POSIX test");
    assert.equal(probe.stderr.trim(), "", "ps must not report an inspection error");
    assert.ok(probe.status === 0 || probe.status === 1, `unexpected ps exit status: ${probe.status}`);
    if (probe.status === 1) {
      assert.equal(probe.stdout.trim(), "", "missing PID must not produce process state");
      return false;
    }
    const state = probe.stdout.trim();
    assert.notEqual(state, "", "ps must report state for an existing PID");
    return !state.startsWith("Z");
  };
  const deadline = Date.now() + 2000;
  while (isRunning() && Date.now() < deadline) {
    await new Promise((resolve) => setTimeout(resolve, 50));
  }
  const leaked = isRunning();
  if (leaked) process.kill(pid, "SIGKILL");
  assert.equal(leaked, false, "timed-out descendant must not remain running");
});


test("Windows timeout cleans an orphan whose parent exited with inherited output pipes", { skip: process.platform !== "win32" }, () => {
  const code = "const {spawn}=require('node:child_process');const kid=spawn(process.execPath,['-e','setInterval(()=>{},1000)'],{stdio:['ignore','inherit','inherit'],windowsHide:true,detached:true});console.log('orphan-pid='+kid.pid);kid.unref();";
  let probeFailure = null;
  let emergencyKillFailure = null;
  const isExactNodeAlive = (pid) => {
    const observed = spawnSync("tasklist", ["/FI", "PID eq " + pid, "/FO", "CSV", "/NH"], {
      // The first tasklist on a busy runner can take longer than 5 s to start.
      encoding: "utf8", timeout: 20_000,
    });
    if (observed.error || observed.status !== 0) {
      probeFailure = observed.error?.message ?? "tasklist status " + observed.status;
      return null; // unknown does not count as a pass
    }
    return observed.stdout.split(/\r?\n/).some((line) =>
      /^"node(?:\.exe)?","(\d+)"/i.exec(line)?.[1] === String(pid));
  };
  // onResult executes before fixture temp-root teardown. Observe the actual
  // runner outcome; emergency PID-scoped cleanup never turns a leak into PASS.
  executeFixture({ orphan: {
    description: "Orphan inherited stdout after parent exit",
    steps: [{ id: "orphan", kind: "command", command: process.execPath,
      args: ["-e", code], timeoutMs: 1800 }],
  } }, "run", "orphan", {
    // Include the Windows runner's cleanup grace and helper deadlines.
    // This does not change the command's 1.8 s timeout.
    fixtureTimeoutMs: 22_000,
    keepLogs: true,
    onResult: (fixture) => {
      const pid = Number(fixture.logs[0]?.match(/orphan-pid=(\d+)/)?.[1]);
      const validPid = Number.isSafeInteger(pid) && pid > 0;
      let alive = null;
      if (validPid) {
        const deadline = Date.now() + 2500;
        alive = isExactNodeAlive(pid);
        while (alive === true && Date.now() < deadline) {
          Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 100);
          alive = isExactNodeAlive(pid);
        }
        if (alive === true) {
          const killed = spawnSync("taskkill", ["/PID", String(pid), "/F"], { timeout: 5000 });
          if (killed.error || killed.status !== 0)
            emergencyKillFailure = killed.error?.message ?? "taskkill status " + killed.status;
        }
      }
      assert.ok(fixture.summary, "No fixture summary: " + fixture.stderr);
      assert.ok(validPid, "Orphan PID missing; stdout=" + fixture.stdout + " stderr=" + fixture.stderr);
      assert.equal(probeFailure, null, "Windows PID liveness unknown: " + probeFailure);
      assert.equal(emergencyKillFailure, null, "Windows emergency cleanup failed: " + emergencyKillFailure);
      assert.equal(alive, false, "Windows orphan survived the runner timeout (emergency cleanup is not a PASS)");
      assert.equal(fixture.status, 1, "Test Lab must not mark abandoned descendants successful");
      assert.equal(fixture.summary.steps[0].timedOut, true);
      assert.doesNotMatch(fixture.logs[0], /cleanup could not be verified/);
    },
  });
});

test("fixture observer receives summary before teardown", () => {
  let observed = false;
  const result = executeFixture({ simple: {
    description: "Safe no-op",
    steps: [{ id: "noop", kind: "command", command: process.execPath,
      args: ["-e", "process.exit(0)"] }],
  } }, "run", "simple", { onResult: (evidence) => {
    observed = true;
    assert.equal(evidence.status, 0);
    assert.equal(evidence.summary?.status, "passed");
  } });
  assert.equal(result.status, 0);
  assert.equal(observed, true);
});

test("Windows hung CIM helper is bounded and taskkill fallback marks timeout evidence", { skip: process.platform !== "win32" }, () => {
  // Only the isolated runner fixture intercepts PowerShell; the real host is
  // untouched. Simulate a CIM helper that never exits and verify the CLI
  // still completes with failed evidence rather than waiting indefinitely.
  // The synthetic children self-exit after the outer harness deadline, only
  // as an orphan guard if this regression fails before stopping them.
  const preload = [
    "import childProcess from 'node:child_process';",
    "import { syncBuiltinESMExports } from 'node:module';",
    "const realSpawn = childProcess.spawn;",
    "let fixturePid;",
    "childProcess.spawn = (command, args, options) => {",
    "  if (command === 'powershell.exe') return realSpawn(process.execPath, ['-e', 'setTimeout(() => process.exit(0), 24_000)'], options);",
    "  if (command === 'taskkill') {",
    "    if (!fixturePid || args.join(' ') !== '/PID ' + fixturePid + ' /T /F') throw new Error('Unexpected taskkill fixture target');",
    "    const child = realSpawn(command, args, options);",
    "    process.stderr.write('TESTLAB_FIXTURE_TASKKILL_DISPATCHED\\n');",
    "    return child;",
    "  }",
    "  const child = realSpawn(command, args, options);",
    "  if (command === process.execPath && args[1]?.includes('bounded-helper-test')) fixturePid = child.pid;",
    "  return child;",
    "};",
    "syncBuiltinESMExports();",
  ].join("\n");
  const scenarios = { hung: {
    description: "Hung Windows cleanup helper",
    steps: [{ id: "hang", kind: "command", command: process.execPath,
      args: ["-e", "console.log('bounded-helper-test');setTimeout(()=>process.exit(0),24_000)"], timeoutMs: 240 }],
  } };
  // The 8 s CIM deadline can be followed by a separately bounded 8 s
  // fallback; the 10 s step cleanup grace is not the runner's exit deadline.
  // Measure CLI completion, not independent fixture-directory teardown.
  const started = performance.now();
  let elapsed;
  const result = executeFixture(scenarios, "run", "hung", {
    preload, keepLogs: true, fixtureTimeoutMs: 22_000,
    onResult: () => { elapsed = performance.now() - started; },
  });
  assert.equal(result.status, 1, "Test Lab must record a failing timeout; " + result.stderr + result.stdout);
  assert.equal(result.summary?.status, "failed");
  assert.equal(result.summary?.steps[0].timedOut, true);
  assert.match(result.logs[0], /Windows process-tree cleanup could not be verified/);
  assert.equal((result.stderr.match(/^TESTLAB_FIXTURE_TASKKILL_DISPATCHED\r?$/gm) ?? []).length, 1,
    "Test Lab must dispatch one taskkill fallback for its owned fixture PID");
  assert.ok(elapsed < 20_000, "Hung Windows CIM helper must not prevent runner shutdown");
});

test("POSIX runner interruption kills its detached command group and skips later steps", { skip: process.platform === "win32" }, async () => {
  const root = mkdtempSync(path.join(os.tmpdir(), "teamforge-testlab-interrupt-"));
  let runnerProcess;
  let childPid;
  let childGone = false;
  try {
    mkdirSync(path.join(root, "scripts"));
    for (const name of ["test-lab.mjs", "test-lab-command.mjs", "test-lab-environment.mjs"]) {
      copyFileSync(new URL("./" + name, import.meta.url), path.join(root, "scripts", name));
    }
    writeFileSync(path.join(root, "test-lab.json"), JSON.stringify({
      schemaVersion: 1,
      scenarios: { interrupt: {
        description: "Control signal to runner",
        steps: [
          { id: "alive", kind: "command", command: process.execPath,
            args: ["-e", "console.log('running-pid='+process.pid);setInterval(()=>{},1000)"] },
          { id: "after", kind: "command", command: process.execPath, args: ["-e", "process.exit(0)"] },
        ],
      } },
    }));
    runnerProcess = spawn(process.execPath, ["scripts/test-lab.mjs", "run", "interrupt"], {
      cwd: root, stdio: ["ignore", "pipe", "pipe"],
    });
    let output = "";
    let stderr = "";
    let sent = false;
    const result = await new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        if (runnerProcess && runnerProcess.exitCode === null) runnerProcess.kill("SIGKILL");
        reject(new Error("Test Lab runner did not settle after SIGINT"));
      }, 8000);
      runnerProcess.stdout.on("data", (chunk) => {
        output += chunk;
        const match = /running-pid=(\d+)/.exec(output);
        if (!sent && match) {
          childPid = Number(match[1]);
          sent = true;
          runnerProcess.kill("SIGINT");
        }
      });
      runnerProcess.stderr.on("data", (chunk) => { stderr += chunk; });
      runnerProcess.on("error", (error) => { clearTimeout(timer); reject(error); });
      runnerProcess.on("close", (code) => { clearTimeout(timer); resolve({ code }); });
    });
    assert.ok(Number.isSafeInteger(childPid) && childPid > 0, "Interrupted child must be identified");
    assert.equal(result.code, 1, stderr + output);
    const evidenceRoot = path.join(root, "test-results", "test-lab");
    const sessions = readdirSync(evidenceRoot);
    assert.equal(sessions.length, 1);
    const summary = JSON.parse(readFileSync(path.join(evidenceRoot, sessions[0], "summary.json"), "utf8"));
    assert.equal(summary.status, "failed");
    assert.equal(summary.steps[0].interruptedSignal, "SIGINT");
    assert.equal(summary.steps[0].timedOut, false);
    assert.equal(summary.steps[1].status, "not-run");
    const noLongerRunning = () => {
      const probe = spawnSync("ps", ["-o", "stat=", "-p", String(childPid)], { encoding: "utf8" });
      assert.equal(probe.error, undefined, "ps must be available for signal verification");
      assert.ok(probe.status === 0 || probe.status === 1, "ps inspection failed unexpectedly");
      return probe.status === 1 || probe.stdout.trim().startsWith("Z");
    };
    const deadline = Date.now() + 2000;
    while (!noLongerRunning() && Date.now() < deadline) {
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
    childGone = noLongerRunning();
    assert.ok(childGone, "The interrupted Test Lab command must no longer be running");
  } finally {
    // A successful reaping check must never send another signal to a recycled PID.
    if (!childGone && childPid && process.platform !== "win32") {
      const probe = spawnSync("ps", ["-o", "pgid=,args=", "-p", String(childPid)], { encoding: "utf8" });
      const match = /^\s*(\d+)\s+(.*)$/.exec(probe.stdout);
      if (probe.status === 0 && match && Number(match[1]) === childPid &&
          match[2].includes("running-pid=")) {
        try { process.kill(-childPid, "SIGKILL"); } catch {}
      }
    }
    if (runnerProcess?.exitCode === null) {
      runnerProcess.kill("SIGKILL");
    }
    removeFixtureRoot(root);
  }
});

test("timeout followed by interrupt uses a single cleanup deadline", {skip:process.platform==="win32"}, () => {
  // Inject an interrupt immediately after the real timeout callback returns,
  // before the real child's close event is delivered. No wall-clock race.
  const preload = [
    "const schedule = globalThis.setTimeout;",
    "globalThis.setTimeout = (fn, delay, ...args) => {",
    "  if (delay === 2000) console.log('fixture-cleanup-timer');",
    "  if (delay === 137) return schedule((...values)=>{fn(...values);process.emit('SIGINT');}, delay, ...args);",
    "  return schedule(fn, delay, ...args);",
    "};",
  ].join("\n");
  const result = executeFixture({ race: {description:"Timeout then interrupt",steps:[
    {id:"hang",kind:"command",command:process.execPath,args:["-e","setInterval(()=>{},1000)"],timeoutMs:137},
    {id:"after",kind:"command",command:process.execPath,args:["-e","process.exit(0)"]},
  ]}}, "run","race",{preload});
  assert.equal(result.status,1,result.stderr);
  assert.equal(result.summary?.steps[0].timedOut,true);
  assert.equal(result.summary?.steps[0].interruptedSignal,"SIGINT");
  assert.equal(result.summary?.steps[1].status,"not-run");
  assert.equal((result.stdout.match(/fixture-cleanup-timer/g)||[]).length,1);
});

function batchCommand(id, script = "process.exit(0)") {
  return { id, kind: "command", command: process.execPath, args: ["-e", script] };
}

function batchScenario(id, steps, extra = {}) {
  return { description: `Batch fixture: ${id}`, steps, ...extra };
}

function noFixtureEvidence(result, root) {
  assert.equal(result.summary, null);
  assert.equal(existsSync(path.join(root, "test-results")), false);
  assert.equal(existsSync(path.join(root, "started")), false);
}

test("Test Lab batch preserves each scenario order and runs inherited shared steps once", () => {
  const stage = (id) => batchScenario(id, [
    batchCommand(id, `require('node:fs').appendFileSync('order.txt', '${id}\\n')`),
  ]);
  const scenarios = {
    prepare: stage("prepare"),
    common: stage("common"),
    finish: stage("finish"),
    trail: batchScenario("trail", [], { includes: ["common", "finish"] }),
    lead: batchScenario("lead", [], { includes: ["prepare", "common"] }),
  };
  const result = executeFixture(scenarios, "run", ["trail", "lead"], {
    onResult: (_, root) => {
      assert.equal(readFileSync(path.join(root, "order.txt"), "utf8"), "prepare\ncommon\nfinish\n");
    },
  });
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.summary.scenario, null);
  assert.deepEqual(result.summary.scenarios, [
    { id: "trail", status: "passed" }, { id: "lead", status: "passed" },
  ]);
  assert.deepEqual(result.summary.steps.map(({ id, ownerScenario, requestedBy }) => [id, ownerScenario, requestedBy]), [
    ["prepare", "prepare", ["lead"]],
    ["common", "common", ["trail", "lead"]],
    ["finish", "finish", ["trail"]],
  ]);
});

test("Test Lab batch uses its selected Node executable even without Node on PATH", () => {
  const command = {
    id: "node-version", kind: "command", command: "node",
    args: ["-p", "JSON.stringify({ executable: process.execPath, version: process.version })"],
  };
  const scenarios = {
    common: batchScenario("common", [command]),
    first: batchScenario("first", [], { includes: ["common"] }),
    second: batchScenario("second", [], { includes: ["common"] }),
  };
  const options = { env: { ...Object.fromEntries(Object.entries(process.env)
    .filter(([key]) => key.toLowerCase() !== "path")), PATH: "" } };
  const doctor = executeFixture(scenarios, "doctor", ["first", "second", "--json"], options);
  assert.equal(doctor.status, 0, doctor.stderr);
  const nodeCheck = JSON.parse(doctor.stdout).checks.find(({ id }) => id === "command:node");
  assert.equal(nodeCheck.status, "available");
  assert.equal(nodeCheck.path, process.execPath);

  const result = executeFixture(scenarios, "run", ["first", "second"], { ...options, keepLogs: true });
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.summary.steps.length, 1);
  assert.deepEqual(result.summary.steps[0].requestedBy, ["first", "second"]);
  assert.deepEqual(JSON.parse(result.logs[0]), { executable: process.execPath, version: process.version });
});

test("Test Lab batch keeps independently declared same-ID commands and their separate logs", () => {
  const step = batchCommand("common", "console.log('separate invocation')");
  const scenarios = {
    alpha: batchScenario("alpha", [step]), beta: batchScenario("beta", [step]),
  };
  const result = executeFixture(scenarios, "run", ["alpha", "beta"], { keepLogs: true });
  assert.equal(result.status, 0, result.stderr);
  const steps = result.summary.steps;
  assert.deepEqual(steps.map(({ id, ownerScenario, requestedBy }) => [id, ownerScenario, requestedBy]), [
    ["common", "alpha", ["alpha"]], ["common", "beta", ["beta"]],
  ]);
  assert.equal(new Set(steps.map(({ logFile }) => logFile)).size, 2);
  assert.deepEqual(result.logs.map((line) => line.trim()), ["separate invocation", "separate invocation"]);
});

test("Test Lab batch plan reports deduplication and never launches a scheduled command", () => {
  const scenarios = {
    basic: batchScenario("basic", [batchCommand("noop", "require('node:fs').writeFileSync('started', '')")]),
    aggregate: batchScenario("aggregate", [], { includes: ["basic"] }),
  };
  const result = executeFixture(scenarios, "plan", ["basic", "aggregate"], { onResult: noFixtureEvidence });
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /1 unique; 1 duplicate invocation/);
  assert.equal((result.stdout.match(/\[command\]/g) ?? []).length, 1);

  const invalid = executeFixture(scenarios, "run", ["basic", "missing"], { onResult: noFixtureEvidence });
  assert.equal(invalid.status, 1);
  assert.match(invalid.stderr, /Unknown Test Lab scenario: missing/);
});

test("Test Lab batch rejects conflicting precedence before launch or evidence", () => {
  const marked = "require('node:fs').writeFileSync('started', '')";
  const scenarios = {
    one: batchScenario("one", [batchCommand("step-one", marked)]),
    two: batchScenario("two", [batchCommand("step-two", marked)]),
    forward: batchScenario("forward", [], { includes: ["one", "two"] }),
    reverse: batchScenario("reverse", [], { includes: ["two", "one"] }),
  };
  for (const action of ["plan", "run"]) {
    const result = executeFixture(scenarios, action, ["forward", "reverse"], { onResult: noFixtureEvidence });
    assert.equal(result.status, 1);
    assert.match(result.stderr, /conflicting step order/i);
  }
});

test("Test Lab batch fail-fast receipt attributes failure only to scenarios sharing that step", () => {
  const scenarios = {
    complete: batchScenario("complete", [batchCommand("ready")]),
    boom: batchScenario("boom", [batchCommand("break", "console.log('expected failure');process.exit(7)")]),
    shared: batchScenario("shared", [batchCommand("later", "require('node:fs').writeFileSync('started', '')")], {
      includes: ["boom"],
    }),
    unrelated: batchScenario("unrelated", [batchCommand("unrelated", "require('node:fs').writeFileSync('started', '')")]),
  };
  const result = executeFixture(scenarios, "run", ["complete", "boom", "shared", "unrelated"], {
    onResult: (_, root) => assert.equal(existsSync(path.join(root, "started")), false),
  });
  assert.equal(result.status, 1);
  assert.deepEqual(result.summary.scenarios, [
    { id: "complete", status: "passed" }, { id: "boom", status: "failed" },
    { id: "shared", status: "failed" }, { id: "unrelated", status: "not-run" },
  ]);
  assert.deepEqual(result.summary.steps.map(({ id, status }) => [id, status]), [
    ["ready", "passed"], ["break", "failed"], ["later", "not-run"], ["unrelated", "not-run"],
  ]);
  assert.equal(result.summary.steps[1].exitCode, 7);
  assert.deepEqual(result.summary.steps[1].requestedBy, ["boom", "shared"]);
  assert.deepEqual(result.logs.map((log) => log.trim()), ["expected failure"]);
});

test("Test Lab preserves outstanding manual and external evidence after a command failure", () => {
  const manual = { id: "clean-windows", kind: "manual", reference: "field-evidence.md", reason: "Use the exact Release ZIP." };
  const external = { id: "physical-editors", kind: "external", reference: "field-evidence.md", reason: "Run on two physical Editors." };
  const scenarios = {
    release: batchScenario("release", [
      batchCommand("verify", "process.exit(7)"),
      manual,
      batchCommand("later", "require('node:fs').writeFileSync('started', '')"),
    ]),
    field: batchScenario("field", [external]),
  };
  for (const flags of [[], ["--keep-going"]]) {
    const result = executeFixture(scenarios, "run", ["release", "field", ...flags], {
      onResult: (_, root) => assert.equal(existsSync(path.join(root, "started")), false),
    });
    assert.equal(result.status, 1, result.stderr);
    assert.deepEqual(result.summary.scenarios, [
      { id: "release", status: "failed" }, { id: "field", status: "incomplete" },
    ]);
    for (const step of [manual, external]) {
      const saved = result.summary.steps.find(({ id }) => id === step.id);
      assert.deepEqual(
        { status: saved.status, reference: saved.reference, reason: saved.reason },
        { status: "not-run", reference: step.reference, reason: step.reason },
      );
      assert.ok(result.stdout.includes(step.reason), result.stdout);
    }
    assert.equal(result.summary.steps.find(({ id }) => id === "later").status, "not-run");
  }
});

test("Test Lab keep-going runs independent steps but propagates failed prerequisites across shared steps", () => {
  const mark = file => `require('node:fs').writeFileSync('${file}', '')`;
  const scenarios = {
    broken: batchScenario("broken", [batchCommand("break", "process.exit(7)")]),
    common: batchScenario("common", [batchCommand("shared", mark("shared"))]),
    dependent: batchScenario("dependent", [batchCommand("next", mark("next"))], {
      includes: ["broken", "common"],
    }),
    indirect: batchScenario("indirect", [batchCommand("next", mark("indirect"))], {
      includes: ["common"],
    }),
    independent: batchScenario("independent", [batchCommand("check", mark("independent"))]),
  };
  const result = executeFixture(scenarios, "run", ["dependent", "indirect", "independent", "--keep-going"], {
    onResult: (_, root) => {
      for (const file of ["shared", "next", "indirect"]) assert.equal(existsSync(path.join(root, file)), false);
      assert.equal(existsSync(path.join(root, "independent")), true);
    },
  });
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.summary.status, "failed");
  assert.equal(result.summary.policy.continueIndependentAfterFailure, true);
  assert.deepEqual(result.summary.scenarios, [
    { id: "dependent", status: "failed" },
    { id: "indirect", status: "not-run" },
    { id: "independent", status: "passed" },
  ]);
  assert.deepEqual(result.summary.steps.map(step => step.status), [
    "failed", "not-run", "not-run", "not-run", "passed",
  ]);
  assert.match(result.summary.steps[1].reason, /required predecessor/i);
});

test("Test Lab keep-going still stops every lane after timeout", () => {
  const scenarios = {
    slow: batchScenario("slow", [{ ...batchCommand("slow", "setInterval(() => {}, 1000)"), timeoutMs: 100 }]),
    independent: batchScenario("independent", [
      batchCommand("check", "require('node:fs').writeFileSync('started', '')"),
    ]),
  };
  const result = executeFixture(scenarios, "run", ["slow", "independent", "--keep-going"], {
    onResult: (_, root) => assert.equal(existsSync(path.join(root, "started")), false),
  });
  assert.equal(result.status, 1, result.stderr);
  assert.equal(result.summary.steps[0].timedOut, true);
  assert.equal(result.summary.steps[1].status, "not-run");
});

test("Test Lab keep-going requires two distinct scenario names", () => {
  const scenarios = {
    basic: batchScenario("basic", [batchCommand("check", "require('node:fs').writeFileSync('started', '')")]),
  };
  const result = executeFixture(scenarios, "run", ["basic", "basic", "--keep-going"], { onResult: noFixtureEvidence });
  assert.equal(result.status, 1);
  assert.match(result.stderr, /two distinct/i);
});

test("Test Lab doctor rejects multiple explicit Editor choices before discovery", () => {
  const scenarios = {
    unity: {
      description: "Editor discovery fixture",
      requires: ["unity-editor"],
      steps: [{ id: "editor-ci", kind: "external", reference: "field-evidence.md", reason: "Requires an Editor." }],
    },
  };
  const firstEditor = path.join(os.tmpdir(), "missing Workspace Editor");
  const secondEditor = process.execPath;
  for (const choices of [[firstEditor, secondEditor], [secondEditor, firstEditor], [secondEditor, secondEditor]]) {
    const result = executeFixture(scenarios, "doctor", ["unity", "--editor", choices[0], "--editor", choices[1], "--json"], {
      onResult: noFixtureEvidence,
    });
    assert.equal(result.status, 1, result.stdout);
    assert.match(result.stderr, /--editor may only be specified once/u);
    assert.equal(result.stdout, "");
  }

  const control = executeFixture(scenarios, "doctor",
    ["unity", "--unity-root", "missing root one", "--unity-root", "missing root two", "--editor", secondEditor, "--json"],
    { onResult: noFixtureEvidence });
  assert.equal(control.status, 2);
  const report = JSON.parse(control.stdout);
  assert.equal(report.status, "incomplete");
  assert.equal(report.testsExecuted, false);
  assert.ok(report.unity.editors.some(entry => entry.path === secondEditor && entry.source === "explicit"));
});

test("Test Lab batch keeps external and manual evidence incomplete; doctor never runs steps", () => {
  const scenarios = {
    local: batchScenario("local", [batchCommand("check")]),
    external: batchScenario("external", [{
      id: "external", kind: "external", reference: "field-evidence.md", reason: "Requires external evidence.",
    }], { includes: ["local"] }),
    manual: batchScenario("manual", [{
      id: "manual", kind: "manual", reference: "field-evidence.md", reason: "Requires manual evidence.",
    }]),
  };
  const result = executeFixture(scenarios, "run", ["local", "external", "manual"]);
  assert.equal(result.status, 2);
  assert.equal(result.summary.status, "incomplete");
  assert.deepEqual(result.summary.scenarios, [
    { id: "local", status: "passed" }, { id: "external", status: "incomplete" }, { id: "manual", status: "incomplete" },
  ]);
  assert.deepEqual(result.summary.steps.map(({ id, status }) => [id, status]), [
    ["check", "passed"], ["external", "not-run"], ["manual", "not-run"],
  ]);
  const doctor = executeFixture(scenarios, "doctor", ["local", "external", "manual", "--json"], {
    onResult: noFixtureEvidence,
  });
  assert.equal(doctor.status, 2);
  const report = JSON.parse(doctor.stdout);
  assert.deepEqual(report.scenarios, ["local", "external", "manual"]);
  assert.equal(report.testsExecuted, false);
  assert.deepEqual(report.scenarioReadiness, [
    { id: "local", status: "ready", blockedChecks: [], unverifiedChecks: [], externalOrManualNotRun: 0 },
    { id: "external", status: "incomplete", blockedChecks: [], unverifiedChecks: [], externalOrManualNotRun: 1 },
    { id: "manual", status: "incomplete", blockedChecks: [], unverifiedChecks: [], externalOrManualNotRun: 1 },
  ]);
  const human = executeFixture(scenarios, "doctor", ["local", "manual"], { onResult: noFixtureEvidence });
  assert.equal(human.status, 2);
  assert.match(human.stdout, /\[READY\] local/u);
  assert.match(human.stdout, /\[INCOMPLETE\] manual: 1 external\/manual/u);
  assert.deepEqual(report.external.map(({ id, status }) => [id, status]), [
    ["external", "not-run"], ["manual", "not-run"],
  ]);
});

test("Test Lab accepts options before or between scenarios without turning option arguments into scenarios", () => {
  const scenarios = {
    alpha: batchScenario("alpha", [batchCommand("check")]),
    beta: batchScenario("beta", [batchCommand("check")]),
  };
  const doctor = executeFixture(scenarios, "doctor",
    ["--json", "alpha", "--unity-root", "missing editor directory", "--editor", process.execPath, "beta"],
    { onResult: noFixtureEvidence });
  assert.equal(doctor.status, 0, doctor.stderr);
  const report = JSON.parse(doctor.stdout);
  assert.deepEqual(report.scenarios, ["alpha", "beta"]);
  assert.equal(report.testsExecuted, false);
  assert.ok(report.unity.editors.some(({ path: editorPath, source }) => editorPath === process.execPath && source === "explicit"));

  const run = executeFixture(scenarios, "run", ["--keep-logs", "alpha", "--keep-going", "beta"]);
  assert.equal(run.status, 0, run.stderr);
  assert.equal(run.summary.policy.continueIndependentAfterFailure, true);
  assert.deepEqual(run.summary.scenarios.map(({ id, status }) => [id, status]), [["alpha", "passed"], ["beta", "passed"]]);

  const missing = executeFixture(scenarios, "doctor", ["alpha", "--editor", "--json"], { onResult: noFixtureEvidence });
  assert.equal(missing.status, 1);
  assert.match(missing.stderr, /--editor requires a path/u);
  const unknown = executeFixture(scenarios, "run", ["alpha", "--unknown", "beta"], { onResult: noFixtureEvidence });
  assert.equal(unknown.status, 1);
  assert.match(unknown.stderr, /Unknown Test Lab option.*--unknown/u);
});

test("Test Lab rejects a batch containing an inherited physical-field requirement before any execution", () => {
  const scenarios = {
    local: batchScenario("local", [batchCommand("noop", "require('node:fs').writeFileSync('started', '')")]),
    field: batchScenario("field", [batchCommand("field-probe", "require('node:fs').writeFileSync('started', '')")], {
      requires: ["physical-field"],
    }),
    parent: batchScenario("parent", [], { includes: ["field"] }),
  };
  const result = executeFixture(scenarios, "run", ["local", "--keep-going", "parent"], { onResult: noFixtureEvidence });
  assert.equal(result.status, 1);
  assert.match(result.stderr, /physical-field/i);
  const plan = executeFixture(scenarios, "plan", ["local", "parent"], { onResult: noFixtureEvidence });
  assert.equal(plan.status, 0, plan.stderr);
  assert.match(plan.stdout, /field-probe/);
  const doctor = executeFixture(scenarios, "doctor", ["local", "parent", "--json"], { onResult: noFixtureEvidence });
  assert.equal(doctor.status, 2);
  const report = JSON.parse(doctor.stdout);
  assert.equal(report.testsExecuted, false);
  assert.ok(report.checks.some(({ id, status }) => id === "physical-field-setup" && status === "unverified"));
});

for (const [channel, childExit] of [["stdout", 0], ["stderr", 7]]) {
  test(`a closed ${channel} reader does not lose the Test Lab receipt`, { skip: process.platform === "win32" }, async () => {
    const root = mkdtempSync(path.join(os.tmpdir(), "teamforge-testlab-console-"));
    let child;
    let timer;
    try {
      mkdirSync(path.join(root, "scripts"));
      for (const script of ["test-lab.mjs", "test-lab-environment.mjs", "test-lab-command.mjs"]) {
        copyFileSync(new URL(`./${script}`, import.meta.url), path.join(root, "scripts", script));
      }
      copyFileSync(new URL("../release-contract.json", import.meta.url), path.join(root, "release-contract.json"));
      const marker = "verified step output";
      const step = { id: "run", kind: "command", command: process.execPath, timeoutMs: 2000,
        args: ["-e", `process.${channel}.write(${JSON.stringify(marker)}, () => { process.exitCode = ${childExit}; });`] };
      writeFileSync(path.join(root, "test-lab.json"), JSON.stringify({
        schemaVersion: 1, scenarios: { probe: { description: "Closed pipe", steps: [step] } },
      }));
      child = spawn(process.execPath, ["scripts/test-lab.mjs", "run", "probe", "--keep-logs"], {
        cwd: root, stdio: ["ignore", channel === "stdout" ? "pipe" : "ignore", channel === "stderr" ? "pipe" : "ignore"],
      });
      child[channel].destroy();
      const outcome = await new Promise((resolve, reject) => {
        child.once("error", reject);
        child.once("close", (code, signal) => resolve({ code, signal }));
        timer = setTimeout(() => reject(new Error("Test Lab did not finish after the output pipe closed")), 5000);
      });
      assert.deepEqual(outcome, { code: childExit === 0 ? 0 : 1, signal: null });
      const runRoot = path.join(root, "test-results", "test-lab");
      const [directory, ...extras] = readdirSync(runRoot);
      assert.equal(extras.length, 0);
      const evidence = path.join(runRoot, directory);
      const summary = JSON.parse(readFileSync(path.join(evidence, "summary.json"), "utf8"));
      assert.equal(summary.status, childExit === 0 ? "passed" : "failed");
      assert.equal(summary.steps[0].exitCode, childExit);
      assert.equal(readFileSync(path.join(evidence, summary.steps[0].logFile), "utf8"), marker);
    } finally {
      clearTimeout(timer);
      if (child && child.exitCode === null && child.signalCode === null) child.kill();
      removeFixtureRoot(root);
    }
  });
}

test("Test Lab durations use elapsed time even when the wall clock moves backward", () => {
  const preload = `
    const OriginalDate = Date;
    let wallReads = 0;
    globalThis.Date = class extends OriginalDate {
      constructor(...args) {
        super(...(args.length ? args : [OriginalDate.now() - 600_000 * wallReads++]));
      }
    };
  `;
  const result = executeFixture({
    clock: {
      description: "Clock correction fixture",
      steps: [{ id: "child", kind: "command", command: process.execPath, args: ["-e", ""] }],
    },
  }, "run", "clock", { preload });
  assert.equal(result.status, 0, result.stderr);
  const { summary } = result;
  assert.equal(summary.status, "passed");
  const [step] = summary.steps;
  for (const evidence of [summary, step]) {
    assert.ok(Date.parse(evidence.endedAtUtc) < Date.parse(evidence.startedAtUtc),
      "Control: UTC timestamps must show the simulated backward correction");
    assert.ok(Number.isSafeInteger(evidence.durationMs) && evidence.durationMs > 0,
      `Elapsed duration must be positive; got ${evidence.durationMs}`);
  }
  assert.ok(summary.durationMs >= step.durationMs);
});
