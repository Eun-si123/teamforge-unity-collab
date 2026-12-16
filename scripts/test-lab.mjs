import { spawn, spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { performance } from "node:perf_hooks";
import { fileURLToPath } from "node:url";
import { environmentRequirements, inspectEnvironment } from "./test-lab-environment.mjs";
import { resolveTestLabCommand } from "./test-lab-command.mjs";

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, "..");
const configPath = path.join(repoRoot, "test-lab.json");
const maxLogBytes = 2 * 1024 * 1024;
const defaultCommandTimeoutMs = 60 * 60 * 1000;
const timeoutCleanupGraceMs = 2000;
// Cold PowerShell startup plus Win32_Process/CIM enumeration can exceed the
// 2.5 s helper budget on busy Windows runners. Wait boundedly for exact-PID
// cleanup before forced stream close; a timeout is always FAILED evidence.
const windowsTimeoutCleanupGraceMs = 10000;

// Windows taskkill /T loses descendants after a short-lived parent exits
// while grandchildren still hold its stdout/stderr pipes open. Use the recorded
// Win32_Process parent IDs, bounded to the original command lifetime to
// avoid terminating unrelated processes if the original PID gets recycled.
function stopWindowsCommandTree(rootProcessId, startedAtMs, parentExitedAtMs, recordCleanupError) {
  if (!Number.isSafeInteger(rootProcessId) || rootProcessId <= 0) {
    recordCleanupError();
    return;
  }
  const script = [
    '$ErrorActionPreference = "Stop"',
    '$rootId = ' + rootProcessId,
    '$earliest = [DateTimeOffset]::FromUnixTimeMilliseconds(' + (startedAtMs - 2000) + ').UtcDateTime',
    '$originalParentExit = ' + (parentExitedAtMs === null ? '$null' :
      '[DateTimeOffset]::FromUnixTimeMilliseconds(' + parentExitedAtMs + ').UtcDateTime'),
    '$snapshot = @(Get-CimInstance Win32_Process | Where-Object { $null -ne $_.CreationDate -and $_.CreationDate.ToUniversalTime() -ge $earliest })',
    '$queue = New-Object "System.Collections.Generic.Queue[int]"',
    '$seen = New-Object "System.Collections.Generic.HashSet[int]"',
    '[void]$seen.Add($rootId)',
    '$queue.Enqueue($rootId)',
    '$descendants = New-Object "System.Collections.Generic.List[int]"',
    'while ($queue.Count -gt 0) {',
    '  $parentId = $queue.Dequeue()',
    '  foreach ($entry in $snapshot) {',
    '    $processId = [int]$entry.ProcessId',
    '    $isOriginalChild = $parentId -ne $rootId -or $null -eq $originalParentExit -or $entry.CreationDate.ToUniversalTime() -le $originalParentExit',
    '    if ($isOriginalChild -and [int]$entry.ParentProcessId -eq $parentId -and $seen.Add($processId)) {',
    '      [void]$descendants.Add($processId)',
    '      $queue.Enqueue($processId)',
    '    }',
    '  }',
    '}',
    '$targets = @($descendants.ToArray())',
    'for ($i = $descendants.Count - 1; $i -ge 0; $i--) {',
    '  Stop-Process -Id $descendants[$i] -Force -ErrorAction SilentlyContinue',
    '}',
    'if ($null -eq $originalParentExit) {',
    '  $original = $snapshot | Where-Object { $_.ProcessId -eq $rootId } | Select-Object -First 1',
    '  if ($null -ne $original) {',
    '    $targets += $rootId',
    '    Stop-Process -Id $rootId -Force -ErrorAction SilentlyContinue',
    '  }',
    '}',
    'Start-Sleep -Milliseconds 120',
    'foreach ($targetId in $targets) {',
    '  if ($null -ne (Get-Process -Id $targetId -ErrorAction SilentlyContinue)) { exit 1 }',
    '}',
  ].join("\n");
  // PowerShell CIM startup is not instant; leave headroom below the 10 s
  // overall grace to complete process-identity checks before stream teardown.
  const helperTimeoutMs = 8000;
  let cleanupErrorReported = false;
  const reportCleanupFailure = () => {
    if (cleanupErrorReported) return;
    cleanupErrorReported = true;
    recordCleanupError();
  };
  const runBounded = (command, args, onFailed) => {
    try {
      const processHandle = spawn(command, args, { windowsHide: true, stdio: "ignore" });
      let complete = false;
      const helperDeadline = setTimeout(() => {
        if (complete) return;
        complete = true;
        reportCleanupFailure();
        try { processHandle.kill("SIGKILL"); } catch {}
        // Do not keep the runner alive indefinitely if Windows refuses kill.
        processHandle.unref();
        onFailed();
      }, helperTimeoutMs);
      const settle = (ok) => {
        if (complete) return;
        complete = true;
        clearTimeout(helperDeadline);
        if (!ok) onFailed();
      };
      processHandle.once("error", () => settle(false));
      processHandle.once("close", (code) => settle(code === 0));
    } catch {
      onFailed();
    }
  };
  let fallbackStarted = false;
  const fallback = () => {
    if (fallbackStarted) return;
    fallbackStarted = true;
    reportCleanupFailure();
    // Original parent already exited: never run taskkill against a recycled PID.
    if (parentExitedAtMs !== null) return;
    runBounded("taskkill", ["/PID", String(rootProcessId), "/T", "/F"], reportCleanupFailure);
  };
  runBounded("powershell.exe", [
    "-NoProfile", "-NonInteractive", "-Command", script,
  ], fallback);
}

function fail(message) {
  throw new Error(message);
}

function loadConfig() {
  const config = JSON.parse(fs.readFileSync(configPath, "utf8"));
  if (config.schemaVersion !== 1) fail(`Unsupported test-lab schemaVersion: ${config.schemaVersion}`);
  if (!config.scenarios || typeof config.scenarios !== "object" || Array.isArray(config.scenarios)) {
    fail("test-lab.json must contain a scenarios object.");
  }
  return config;
}

function validateConfig(config) {
  const ids = Object.keys(config.scenarios);
  if (ids.length === 0) fail("Test Lab must define at least one scenario.");

  for (const [scenarioId, scenario] of Object.entries(config.scenarios)) {
    if (!/^[a-z0-9][a-z0-9-]*$/.test(scenarioId)) fail(`Invalid scenario id: ${scenarioId}`);
    if (!scenario || typeof scenario !== "object") fail(`Scenario ${scenarioId} must be an object.`);
    if (typeof scenario.description !== "string" || scenario.description.trim().length === 0) {
      fail(`Scenario ${scenarioId} requires a description.`);
    }
    if (scenario.includes !== undefined && (!Array.isArray(scenario.includes) || scenario.includes.some((id) => typeof id !== "string"))) {
      fail(`Scenario ${scenarioId}.includes must be a string array.`);
    }
    if (!Array.isArray(scenario.steps)) fail(`Scenario ${scenarioId}.steps must be an array.`);
    if (scenario.requires !== undefined && (!Array.isArray(scenario.requires) ||
        scenario.requires.some((requirement) => !environmentRequirements.has(requirement)))) {
      fail(`Scenario ${scenarioId}.requires contains an unsupported environment requirement.`);
    }

    const localStepIds = new Set();
    for (const step of scenario.steps) {
      if (!step || typeof step !== "object") fail(`Scenario ${scenarioId} contains an invalid step.`);
      if (typeof step.id !== "string" || !/^[a-z0-9][a-z0-9-]*$/.test(step.id)) {
        fail(`Scenario ${scenarioId} contains an invalid step id.`);
      }
      if (localStepIds.has(step.id)) fail(`Scenario ${scenarioId} duplicates step id ${step.id}.`);
      localStepIds.add(step.id);

      if (step.kind === "command") {
        if (typeof step.command !== "string" || step.command.length === 0) fail(`Command step ${scenarioId}/${step.id} requires command.`);
        if (!Array.isArray(step.args) || step.args.some((arg) => typeof arg !== "string")) {
          fail(`Command step ${scenarioId}/${step.id} requires a string args array.`);
        }
        if (step.timeoutMs !== undefined && (!Number.isSafeInteger(step.timeoutMs) || step.timeoutMs < 1 || step.timeoutMs > defaultCommandTimeoutMs)) {
          fail(`Command step ${scenarioId}/${step.id} timeoutMs must be an integer between 1 and ${defaultCommandTimeoutMs}.`);
        }
      } else if (step.kind === "external" || step.kind === "manual") {
        if (typeof step.reference !== "string" || step.reference.length === 0) fail(`${step.kind} step ${scenarioId}/${step.id} requires reference.`);
        if (typeof step.reason !== "string" || step.reason.length === 0) fail(`${step.kind} step ${scenarioId}/${step.id} requires reason.`);
        const referencePath = path.resolve(repoRoot, step.reference);
        if (!fs.existsSync(referencePath)) fail(`${step.kind} step ${scenarioId}/${step.id} references missing path: ${step.reference}`);
      } else {
        fail(`Scenario ${scenarioId}/${step.id} has unsupported kind: ${step.kind}`);
      }
    }
  }

  for (const scenarioId of ids) {
    if (expandScenario(config, scenarioId, []).length === 0) {
      fail(`Scenario ${scenarioId} must expand to at least one step.`);
    }
  }
}

function expandScenario(config, scenarioId, stack) {
  const scenario = config.scenarios[scenarioId];
  if (!Object.hasOwn(config.scenarios, scenarioId)) fail(`Unknown Test Lab scenario: ${scenarioId}`);
  if (stack.includes(scenarioId)) fail(`Test Lab include cycle: ${[...stack, scenarioId].join(" -> ")}`);

  const expanded = [];
  for (const includeId of scenario.includes ?? []) {
    if (!Object.hasOwn(config.scenarios, includeId)) fail(`Scenario ${scenarioId} includes unknown scenario ${includeId}.`);
    expanded.push(...expandScenario(config, includeId, [...stack, scenarioId]));
  }
  expanded.push(...scenario.steps.map((step) => ({ ...step, ownerScenario: scenarioId })));

  const seen = new Set();
  for (const step of expanded) {
    if (seen.has(step.id)) fail(`Expanded scenario ${scenarioId} duplicates step id ${step.id}.`);
    seen.add(step.id);
  }
  return expanded;
}

// Merge only shared declarations, not similarly named commands. The adjacent
// edges in each expansion preserve that scenario's full order in the batch.
function selectScenarios(config, requestedIds) {
  const scenarioIds = [...new Set(requestedIds)];
  const expansions = new Map(scenarioIds.map(id => [id, expandScenario(config, id, [])]));
  if (requestedIds.length === 1) {
    return {
      scenarioId: scenarioIds[0], scenarioIds, steps: expansions.get(scenarioIds[0]),
      description: config.scenarios[scenarioIds[0]].description,
    };
  }

  const graph = new Map();
  for (const [id, expanded] of expansions) {
    let previous;
    for (const step of expanded) {
      const key = JSON.stringify([step.ownerScenario, step.id]);
      if (!graph.has(key)) {
        graph.set(key, { step: { ...step, requestedBy: [] }, after: new Set(), before: new Set(), incoming: 0 });
      }
      const entry = graph.get(key);
      entry.step.requestedBy.push(id);
      if (previous && !previous.after.has(entry)) {
        previous.after.add(entry);
        entry.before.add(previous.step);
        entry.incoming += 1;
      }
      previous = entry;
    }
  }

  const steps = [];
  const pending = new Set(graph.values());
  while (pending.size > 0) {
    let next;
    for (const entry of pending) {
      if (entry.incoming === 0) {
        next = entry;
        break;
      }
    }
    if (!next) {
      fail(`Test Lab batch has conflicting step order for: ${scenarioIds.join(", ")}. Run them separately.`);
    }
    pending.delete(next);
    steps.push(next.step);
    for (const following of next.after) following.incoming -= 1;
  }

  const unmergedCommands = requestedIds.reduce((count, id) =>
    count + expansions.get(id).filter(step => step.kind === "command").length, 0);
  const commandCount = steps.filter(step => step.kind === "command").length;
  return {
    scenarioId: null, scenarioIds, steps, commandCount,
    predecessors: new Map([...graph.values()].map(({ step, before }) => [step, before])),
    savedCommands: unmergedCommands - commandCount,
    description: `Combined Test Lab scenarios: ${scenarioIds.join(", ")}`,
  };
}

function selectedRequirements(config, scenarioIds) {
  const requirements = new Set();
  const seen = new Set();
  function include(id) {
    if (seen.has(id)) return;
    seen.add(id);
    for (const requirement of config.scenarios[id].requires ?? []) requirements.add(requirement);
    for (const included of config.scenarios[id].includes ?? []) include(included);
  }
  scenarioIds.forEach(include);
  return [...requirements];
}

function scenarioStatus(id, results) {
  const relevant = results.filter(step => step.requestedBy.includes(id));
  if (relevant.some(step => step.status === "failed")) return "failed";
  if (relevant.some(step => step.kind === "command" && step.status === "not-run")) return "not-run";
  if (relevant.some(step => step.status === "not-run")) return "incomplete";
  return "passed";
}

function compactTimestamp(date = new Date()) {
  return date.toISOString().replace(/[-:]/g, "").replace(/\.\d{3}Z$/, "Z");
}

function displayCommand(step) {
  return [step.command, ...step.args].map((part) => (/\s/.test(part) ? JSON.stringify(part) : part)).join(" ");
}

function printPlan({ scenarioId, scenarioIds, description, steps, commandCount, savedCommands }, physical) {
  const batch = scenarioId === null;
  console.log(batch ? `Test Lab batch: ${scenarioIds.join(", ")}` : `Test Lab scenario: ${scenarioId}`);
  console.log(description);
  if (batch) {
    console.log(`Command steps: ${commandCount} unique; ${savedCommands} duplicate invocation(s) avoided.`);
    if (physical) console.log("This batch includes physical-field work: plan and doctor are available; run it separately.");
  }
  console.log("");
  for (const [index, step] of steps.entries()) {
    const name = batch ? `${step.ownerScenario}/${step.id}` : step.id;
    if (step.kind === "command") {
      console.log(`${index + 1}. [command] ${name}: ${displayCommand(step)}`);
    } else {
      console.log(`${index + 1}. [${step.kind}] ${name}: ${step.reference}`);
      console.log(`   ${step.reason}`);
    }
    if (batch) console.log(`   Requested by: ${step.requestedBy.join(", ")}`);
  }
  if (steps.length === 0) console.log("(no steps)");
}

function printStepName(step) {
  const label = step.requestedBy ? `${step.ownerScenario}/${step.id}` : step.id;
  console.log(`\n=== ${label} ===`);
}

async function runCommandStep(step, directory, keepLogs, logName = `${step.id}.log`) {
  const startedAt = new Date();
  // Keep UTC evidence timestamps, but measure elapsed time independently.
  const startedElapsed = performance.now();
  const logPath = path.join(directory, logName);
  const writer = fs.createWriteStream(logPath, { encoding: "utf8", flags: "wx" });
  let writtenBytes = 0;
  let truncated = false;
  let logWriteError = null;
  let stopAfterLogError = () => {};
  const logClosed = new Promise(resolve => writer.once("close", resolve));
  const bestEffortStderr = message => {
    try { fs.writeSync(2, message); } catch { /* Keep cleanup independent of a failing output sink. */ }
  };
  writer.once("error", (error) => {
    logWriteError = typeof error?.code === "string" ? error.code : "EIO";
    stopAfterLogError();
    bestEffortStderr("\n[Test Lab could not write step evidence]\n");
  });

  function record(chunk, target) {
    if (truncated || logWriteError) return;
    const buffer = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    const remaining = maxLogBytes - writtenBytes;
    const slice = buffer.subarray(0, Math.max(0, remaining));
    if (slice.length > 0) {
      writer.write(slice);
      if (target.writable) target.write(slice);
      writtenBytes += slice.length;
    }
    if (slice.length < buffer.length) {
      truncated = true;
      const marker = "\n[TeamForge Test Lab: log truncated at 2 MiB]\n";
      writer.write(marker);
      if (target.writable) target.write(marker);
    }
  }

  printStepName(step);
  console.log(`$ ${displayCommand(step)}`);

  const result = await new Promise((resolve) => {
    let spawnError = null;
    let timedOut = false;
    let interruptedSignal = null;
    const launchedAtMs = Date.now();
    let commandExitedAtMs = null;
    let onSigint = null;
    let onSigterm = null;
    let onSighup = null;
    let deadline;
    let cleanup;
    let settled = false;
    const finish = (code, signal) => {
      if (settled) return;
      settled = true;
      clearTimeout(deadline);
      clearTimeout(cleanup);
      if (onSigint) process.off("SIGINT", onSigint);
      if (onSigterm) process.off("SIGTERM", onSigterm);
      if (onSighup) process.off("SIGHUP", onSighup);
      if (!writer.destroyed) writer.end();
      // Include errors reported during final flush; never mark a lost log as retained.
      void logClosed.then(() => resolve({ code, signal, spawnError, timedOut, interruptedSignal, logWriteError }));
    };
    const recordSpawnError = (error) => {
      spawnError = error;
      record(Buffer.from(`\n[Test Lab could not start command: ${error.message}]\n`), process.stderr);
    };
    let child;
    try {
      const invocation = resolveTestLabCommand(step.command, step.args);
      child = spawn(invocation.command, invocation.args, {
        cwd: repoRoot,
        env: process.env,
        shell: false,
        windowsHide: true,
        detached: process.platform !== "win32",
        stdio: ["inherit", "pipe", "pipe"],
      });
    } catch (error) {
      recordSpawnError(error);
      finish(null, null);
      return;
    }

    child.stdout.on("data", (chunk) => record(chunk, process.stdout));
    child.stderr.on("data", (chunk) => record(chunk, process.stderr));
    child.on("error", recordSpawnError);
    child.once("exit", () => { commandExitedAtMs = Date.now(); });
    child.on("close", finish);
    // The first stop reason owns the one bounded cleanup window. A later
    // interrupt may update evidence, but must not start another process-tree
    // cleanup or replace the timer before finish can clear it.
    const beginCleanup = (signal, errorLabel) => {
      if (settled || cleanup !== undefined) return;
      cleanup = setTimeout(() => {
        child.stdout?.destroy();
        child.stderr?.destroy();
        finish(null, signal);
      }, process.platform === "win32" ? windowsTimeoutCleanupGraceMs : timeoutCleanupGraceMs);
      if (process.platform === "win32") {
        stopWindowsCommandTree(child.pid, launchedAtMs, commandExitedAtMs, () => {
          if (settled) return;
          const warning = "\n[Test Lab Windows " + errorLabel + " cleanup could not be verified]\n";
          if (logWriteError) bestEffortStderr(warning);
          else record(Buffer.from(warning), process.stderr);
        });
      } else {
        try { process.kill(-child.pid, "SIGKILL"); }
        catch { try { child.kill("SIGKILL"); } catch {} }
      }
    };
    stopAfterLogError = () => {
      clearTimeout(deadline);
      beginCleanup("LOG_WRITE_ERROR", "log-write");
    };
    const interrupt = (signal) => {
      if (settled || interruptedSignal) return;
      interruptedSignal = signal;
      clearTimeout(deadline);
      record(Buffer.from("\n[Test Lab command interrupted by " + signal + "]\n"), process.stderr);
      beginCleanup(signal, "interrupt");
    };
    onSigint = () => interrupt("SIGINT");
    onSigterm = () => interrupt("SIGTERM");
    process.on("SIGINT", onSigint);
    process.on("SIGTERM", onSigterm);
    if (process.platform !== "win32") {
      onSighup = () => interrupt("SIGHUP");
      process.on("SIGHUP", onSighup);
    }
    deadline = setTimeout(() => {
      if (settled || interruptedSignal) return;
      timedOut = true;
      record(Buffer.from(`\n[Test Lab command timed out after ${step.timeoutMs ?? defaultCommandTimeoutMs} ms]\n`), process.stderr);
      beginCleanup("TIMEOUT", "process-tree");
    }, step.timeoutMs ?? defaultCommandTimeoutMs);
  });

  const endedAt = new Date();
  const durationMs = Math.round(performance.now() - startedElapsed);
  const passed = !result.timedOut && !result.interruptedSignal && !result.spawnError &&
    !result.logWriteError && result.code === 0;
  let logCleanupError = null;
  let retainedAfterCleanupFailure = false;
  if (passed && !keepLogs) {
    try {
      fs.rmSync(logPath, { force: true });
    } catch (error) {
      logCleanupError = typeof error?.code === "string" && /^E[A-Z0-9_]{1,31}$/u.test(error.code)
        ? error.code : "UNKNOWN";
      retainedAfterCleanupFailure = fs.existsSync(logPath);
      bestEffortStderr(`Test Lab could not remove an optional passed log (${logCleanupError}). Check the evidence folder.\n`);
    }
  }
  const logRetained = !result.logWriteError && (!passed || keepLogs || retainedAfterCleanupFailure);

  return {
    id: step.id,
    ownerScenario: step.ownerScenario,
    kind: step.kind,
    command: step.command,
    args: step.args,
    status: passed ? "passed" : "failed",
    exitCode: result.code,
    signal: result.signal,
    spawnError: result.spawnError?.message ?? null,
    timedOut: result.timedOut,
    interruptedSignal: result.interruptedSignal,
    startedAtUtc: startedAt.toISOString(),
    endedAtUtc: endedAt.toISOString(),
    durationMs,
    ...(result.logWriteError ? { logWriteError: result.logWriteError } : {}),
    ...(logCleanupError ? { logCleanupError } : {}),
    logRetained,
    logFile: logRetained ? path.basename(logPath) : null,
    logTruncated: truncated,
  };
}

function observeSource() {
  // An exported source tree may sit inside an unrelated Git checkout.
  const gitEntry = path.join(repoRoot, ".git");
  let entry;
  try {
    entry = fs.lstatSync(gitEntry);
  } catch {
    return null;
  }
  if (!entry.isDirectory() && !entry.isFile()) return null;

  const env = { ...process.env };
  for (const name of ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR",
    "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES"]) delete env[name];

  const git = (...args) => {
    const result = spawnSync("git", ["--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false", ...args], {
      cwd: repoRoot, env, encoding: "utf8", windowsHide: true,
      timeout: 2_500, killSignal: "SIGKILL", maxBuffer: 1024 * 1024,
    });
    return !result.error && result.status === 0 ? result.stdout : null;
  };

  // A Git root has an empty prefix; let Git identify it without decoding a
  // host-specific absolute path (which may use a Windows short-path spelling).
  if (git("rev-parse", "--is-inside-work-tree", "--show-prefix")?.trimEnd() !== "true") return null;
  if (entry.isFile()) {
    // A linked worktree has a back-reference to its own .git file.
    const linkPath = git("rev-parse", "--git-path", "gitdir")?.trimEnd();
    if (!linkPath) return null;
    try {
      const file = path.resolve(repoRoot, linkPath);
      const link = fs.lstatSync(file);
      if (!link.isFile() || link.size > 64 * 1024) return null;
      const assignedEntry = path.resolve(path.dirname(file), fs.readFileSync(file, "utf8").trimEnd());
      if (path.relative(fs.realpathSync.native(assignedEntry), fs.realpathSync.native(gitEntry)) !== "") return null;
    } catch {
      return null;
    }
  }

  // Resolve HEAD only once, so a concurrent ref move cannot mix commit and tree.
  const identity = git("log", "-1", "--format=%H%n%T", "--no-show-signature", "--no-notes", "HEAD");
  if (identity === null) return null;
  const [commit, tree, ...extra] = identity.trimEnd().split(/\r?\n/u);
  const objectId = /^(?:[a-f0-9]{40}|[a-f0-9]{64})$/u;
  if (extra.length || !objectId.test(commit) || !objectId.test(tree) || commit.length !== tree.length) return null;
  // Git status can suppress evidence for sparse files or stat-ignore hints.
  // We cannot certify a full checkout with these index flags, even if an
  // otherwise passing command did not touch those paths.
  const tracked = git("ls-files", "-v", "-z");
  if (tracked === null || /(?:^|\0)[a-zS] /u.test(tracked)) return null;
  const changes = git("status", "--porcelain=v1", "--untracked-files=normal", "--ignore-submodules=none");
  return changes === null ? null : { commit, tree, clean: changes.length === 0 };
}

function describeSource(before, after) {
  const status = !before || !after ? "unavailable"
    : before.commit !== after.commit || before.tree !== after.tree || before.clean !== after.clean ? "changed"
    : before.clean ? "same-clean-checkout" : "dirty";
  return { status, before, after };
}

async function runScenario({ scenarioId, scenarioIds, description, steps, predecessors }, keepLogs, keepGoing) {
  const batch = scenarioId === null;
  const resultsRoot = path.join(repoRoot, "test-results", "test-lab");
  fs.mkdirSync(resultsRoot, { recursive: true });
  // Atomic unique directory prevents concurrent runs from sharing or overwriting evidence.
  const directory = fs.mkdtempSync(path.join(resultsRoot, `${compactTimestamp()}-${batch ? "batch" : scenarioId}-`));

  const sourceBefore = observeSource();
  const startedAt = new Date();
  const startedElapsed = performance.now();
  const results = [];
  let commandFailed = false;
  let stopBatch = false;
  const blockedSteps = new Set();
  let incomplete = false;

  for (const [index, step] of steps.entries()) {
    const membership = batch ? { requestedBy: step.requestedBy } : {};
    const blocked = keepGoing && [...predecessors.get(step)].some(prior => blockedSteps.has(prior));
    if (step.kind !== "command") {
      // These steps never execute. Preserve the required follow-up and its
      // instructions even when a failed command interrupts local execution.
      if (stopBatch || blocked) blockedSteps.add(step);
      incomplete = true;
      results.push({
        id: step.id,
        ownerScenario: step.ownerScenario,
        kind: step.kind,
        ...membership,
        status: "not-run",
        reference: step.reference,
        reason: step.reason,
      });
      printStepName(step);
      console.log(`[${step.kind}] NOT RUN: ${step.reference}`);
      console.log(step.reason);
      continue;
    }

    if (stopBatch || blocked) {
      blockedSteps.add(step);
      results.push({
        id: step.id,
        ownerScenario: step.ownerScenario,
        kind: step.kind,
        ...membership,
        status: "not-run",
        reason: blocked ? "A required predecessor did not pass." : "A previous command step failed.",
      });
      continue;
    }

    const logName = batch ? `${index + 1}-${step.id}.log` : undefined;
    const result = await runCommandStep(step, directory, keepLogs, logName);
    results.push({ ...result, ...membership });
    if (result.status !== "passed") {
      commandFailed = true;
      blockedSteps.add(step);
      // After timeout, interruption or an abnormal process exit, leave remaining checks unrun.
      stopBatch = !keepGoing || result.timedOut || Boolean(
        result.interruptedSignal || result.signal || result.spawnError || result.logWriteError || result.exitCode === null
      );
    }
  }

  const endedAt = new Date();
  const durationMs = Math.round(performance.now() - startedElapsed);
  const source = describeSource(sourceBefore, observeSource());
  const status = commandFailed ? "failed" : incomplete ? "incomplete" : "passed";
  const summary = {
    schemaVersion: 1,
    source,
    scenario: scenarioId,
    ...(batch ? { scenarios: scenarioIds.map(id => ({ id, status: scenarioStatus(id, results) })) } : {}),
    description,
    status,
    startedAtUtc: startedAt.toISOString(),
    endedAtUtc: endedAt.toISOString(),
    durationMs,
    keepLogs,
    policy: {
      automaticRetries: false,
      ...(keepGoing ? { continueIndependentAfterFailure: true } : {}),
      passedCommandLogsRetainedByDefault: false,
      maximumRetainedLogBytesPerStep: maxLogBytes,
      externalOrManualStepsNeverCountAsPassed: true,
    },
    steps: results,
  };
  fs.writeFileSync(path.join(directory, "summary.json"), JSON.stringify(summary, null, 2) + "\n");

  console.log(`\nTest Lab result: ${status.toUpperCase()}`);
  if (batch) {
    for (const scenario of summary.scenarios) console.log(`[${scenario.status.toUpperCase()}] ${scenario.id}`);
  }
  console.log(source.status === "same-clean-checkout"
    ? `Source: observed the same clean checkout at start and end (${source.before.commit})`
    : `Source: ${source.status}; do not attribute this result to a pinned tree.`);
  console.log(`Evidence: ${path.relative(repoRoot, directory)}`);
  if (status === "incomplete") {
    console.log("External/manual evidence is still required. Test Lab intentionally does not convert those lanes into a PASS.");
  }

  process.exitCode = status === "passed" ? 0 : status === "failed" ? 1 : 2;
}

function parseScenarioArguments(command, args) {
  const scenarioIds = [];
  const unityRoots = [];
  const flags = new Set();
  let editor;

  for (let index = 0; index < args.length; index += 1) {
    const arg = args[index];
    if (!arg.startsWith("-")) {
      scenarioIds.push(arg);
    } else if (command === "doctor" && (arg === "--unity-root" || arg === "--editor")) {
      const value = args[++index];
      if (!value || value.startsWith("--")) fail(`${arg} requires a path.`);
      if (arg === "--editor") {
        if (editor !== undefined) fail("--editor may only be specified once.");
        editor = value;
      } else unityRoots.push(path.resolve(value));
    } else if ((command === "doctor" && arg === "--json") ||
               (command === "run" && (arg === "--keep-logs" || arg === "--keep-going"))) {
      flags.add(arg);
    } else {
      fail(`Unknown Test Lab option for ${command}: ${arg}`);
    }
  }
  if (scenarioIds.length === 0) fail(`${command} requires a scenario id.`);
  return { scenarioIds, unityRoots, editor, flags };
}

function usage() {
  console.log("TeamForge Test Lab");
  console.log("");
  console.log("Usage:");
  console.log("  node scripts/test-lab.mjs list");
  console.log("  node scripts/test-lab.mjs plan <scenario> [scenario...]");
  console.log("  node scripts/test-lab.mjs doctor <scenario> [scenario...] [--json] [--unity-root <path>] [--editor <path>]");
  console.log("  node scripts/test-lab.mjs run <scenario> [scenario...] [--keep-logs] [--keep-going]");
  console.log("  node scripts/test-lab.mjs field-sheet <published-candidate-zip>");
  console.log("  node scripts/test-lab.mjs field-review <local-worksheet>");
  console.log("  node scripts/test-lab.mjs validate");
  console.log("Options may appear before, between, or after scenario names.");
}

const config = loadConfig();
validateConfig(config);

const [command = "", ...arguments_] = process.argv.slice(2);
if (command === "validate") {
  console.log(`PASS Test Lab configuration (${Object.keys(config.scenarios).length} scenarios)`);
} else if (command === "field-sheet") {
  if (arguments_.length !== 1) fail("field-sheet requires exactly one local archive path.");
  try {
    const { createFieldWorksheet } = await import("./test-lab-field-sheet.mjs");
    const worksheet = await createFieldWorksheet(repoRoot, arguments_[0]);
    process.stdout.write(worksheet);
  } catch (error) {
    console.error(`Test Lab field-sheet: ${error?.code ? "Could not read the candidate archive or repository references." : error.message}`);
    process.exitCode = 1;
  }
} else if (command === "field-review") {
  if (arguments_.length !== 1) fail("field-review requires exactly one local worksheet path.");
  try {
    const { inspectFieldWorksheet } = await import("./test-lab-field-sheet.mjs");
    const review = await inspectFieldWorksheet(repoRoot, arguments_[0]);
    console.log("Worksheet review only. No tests ran and reported outcomes were not verified.");
    if (review.missingSetup) {
      console.log("Unfilled setup fields: " + review.missingSetup);
      for (const field of review.missingSetupFields) console.log("  - " + field);
    }
    for (const row of review.results) {
      console.log(row.title + ": " + row.status + (row.missingObservation ? " (missing observation)" : ""));
    }
    console.log(review.filled ? "All rows marked PASS with observations." : "Worksheet incomplete or reports an unsuccessful outcome.");
    process.exitCode = review.filled ? 0 : 2;
  } catch (error) {
    console.error("Test Lab field-review: " + (error?.code ? "Could not read the worksheet or repository references." : error.message));
    process.exitCode = 1;
  }
} else if (command === "list") {
  for (const [id, scenario] of Object.entries(config.scenarios)) {
    console.log(`${id.padEnd(18)} ${scenario.description}`);
  }
} else if (["plan", "doctor", "run"].includes(command)) {
  const { scenarioIds, unityRoots, editor, flags } = parseScenarioArguments(command, arguments_);
  const selection = selectScenarios(config, scenarioIds);
  const batch = selection.scenarioId === null;
  const requirements = selectedRequirements(config, selection.scenarioIds);
  const physical = requirements.includes("physical-field");

  if (command === "plan") {
    printPlan(selection, physical);
  } else if (command === "doctor") {
    const report = inspectEnvironment({
      repoRoot, scenario: selection.scenarioId, steps: selection.steps, requirements,
      selections: batch ? selection.scenarioIds.map(id => ({ id, requirements: selectedRequirements(config, [id]) })) : undefined,
      unityRoots: unityRoots.length ? unityRoots : undefined, editor,
    });
    if (batch) report.scenarios = selection.scenarioIds;
    if (flags.has("--json")) console.log(JSON.stringify(report, null, 2));
    else {
      const label = batch ? selection.scenarioIds.join(", ") : selection.scenarioId;
      console.log(`Test Lab preflight: ${report.status.toUpperCase()} (${label}; tests NOT RUN)`);
      for (const { id, status, blockedChecks, unverifiedChecks, externalOrManualNotRun } of report.scenarioReadiness ?? []) {
        const detail = [...blockedChecks, ...unverifiedChecks, ...(externalOrManualNotRun ? [`${externalOrManualNotRun} external/manual lane(s)`] : [])];
        console.log(`[${status.toUpperCase()}] ${id}${detail.length ? `: ${detail.join(", ")}` : ""}`);
      }
      for (const check of report.checks) console.log(`[${check.status}] ${check.id}: ${check.detail}`);
      for (const candidate of report.unity.editors) console.log(`[discovered; version unverified] Unity ${candidate.versionHint ?? "unknown"}: ${candidate.path}`);
      for (const issue of report.unity.issues) console.log(`[discovery warning] ${issue.code}: ${issue.message}`);
      for (const external of report.external) console.log(`[NOT RUN] ${external.id}: ${external.reference}`);
      for (const limitation of report.limitations) console.log(limitation);
    }
    process.exitCode = report.status === "ready" ? 0 : 2;
  } else {
    if (batch && physical) {
      fail("Test Lab batch run cannot include physical-field scenarios. Plan the batch or run a field scenario separately.");
    }
    const keepGoing = flags.has("--keep-going");
    if (keepGoing && selection.scenarioIds.length < 2) fail("--keep-going requires two distinct Test Lab scenarios.");
    // Terminal output mirrors the step log. A closed pipe or failed redirect
    // must not abandon an owned command or prevent the on-disk result.
    for (const stream of [process.stdout, process.stderr]) {
      stream.on("error", () => { /* Stream failure does not invalidate the evidence file. */ });
    }
    await runScenario(selection, flags.has("--keep-logs"), keepGoing);
  }
} else {
  usage();
  process.exitCode = command ? 1 : 0;
}
