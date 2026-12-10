import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { delimiter, join } from "node:path";
import { pathToFileURL, fileURLToPath } from "node:url";
import test from "node:test";

// Regression matrix for the opt-in .githooks/pre-push secret scan scope.
// Synthetic repositories only: the scanner is a mock that records its arguments,
// so no real secret, no network and no published repository is involved.
const hookPath = fileURLToPath(new URL("../.githooks/pre-push", import.meta.url));
const posixShell = spawnSync("sh", ["-c", "exit 0"], { stdio: "ignore" }).status === 0;
const skip = posixShell ? false : "The opt-in pre-push hook requires a POSIX shell (Git Bash on Windows).";
const zeroOid = "0".repeat(40);

const mockScanner = [
  "#!/bin/sh",
  "if [ -n \"${MOCK_GITLEAKS_LOG:-}\" ]; then",
  "  {",
  "    printf 'call\\n'",
  "    for argument in \"$@\"; do printf 'arg\\t%s\\n' \"$argument\"; done",
  "  } >> \"${MOCK_GITLEAKS_LOG}\"",
  "fi",
  "if [ -n \"${MOCK_GITLEAKS_STDOUT:-}\" ]; then printf '%s\\n' \"${MOCK_GITLEAKS_STDOUT}\"; fi",
  "if [ -n \"${MOCK_GITLEAKS_STDERR:-}\" ]; then printf '%s\\n' \"${MOCK_GITLEAKS_STDERR}\" >&2; fi",
  "exit \"${MOCK_GITLEAKS_EXIT:-0}\"",
  "",
].join("\n");

function createFixture(t, label) {
  const root = mkdtempSync(join(tmpdir(), `teamforge-prepush-${label}-`));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const bin = join(root, "bin");
  mkdirSync(bin);
  const scanner = join(bin, "gitleaks");
  writeFileSync(scanner, mockScanner);
  chmodSync(scanner, 0o755);
  const emptyConfig = join(root, "gitconfig-empty");
  writeFileSync(emptyConfig, "");
  const env = {
    ...process.env,
    PATH: `${bin}${delimiter}${process.env.PATH ?? ""}`,
    MOCK_GITLEAKS_LOG: join(root, "gitleaks.log"),
    GIT_CONFIG_GLOBAL: emptyConfig,
    GIT_CONFIG_SYSTEM: emptyConfig,
    GIT_TERMINAL_PROMPT: "0",
    GIT_AUTHOR_NAME: "Synthetic Author",
    GIT_AUTHOR_EMAIL: "synthetic@example.com",
    GIT_COMMITTER_NAME: "Synthetic Author",
    GIT_COMMITTER_EMAIL: "synthetic@example.com",
  };
  writeFileSync(env.MOCK_GITLEAKS_LOG, "");
  const fixture = {
    root,
    env,
    origin: join(root, "origin.git"),
    repo: join(root, "repo"),
    logPath: env.MOCK_GITLEAKS_LOG,
  };
  git(fixture, ["init", "--bare", "--initial-branch=main", fixture.origin]);
  return fixture;
}

function git(fixture, args, options = {}) {
  const { cwd = fixture.root, env = {} } = options;
  const result = spawnSync("git", args, {
    cwd,
    encoding: "utf8",
    env: { ...fixture.env, ...env },
  });
  assert.equal(result.status, 0, `git ${args.join(" ")} failed: ${result.stderr || result.stdout}`);
  return result.stdout.trim();
}

const commit = (fixture, name) => {
  writeFileSync(join(fixture.repo, name), `${name}\n`);
  git(fixture, ["add", name], { cwd: fixture.repo });
  git(fixture, ["commit", "--quiet", "--message", `add ${name}`], { cwd: fixture.repo });
  return git(fixture, ["rev-parse", "HEAD"], { cwd: fixture.repo });
};

const revCount = (fixture, args, cwd = fixture.repo) => Number(git(fixture, ["rev-list", "--count", ...args], { cwd }));

function calls(fixture) {
  const text = readFileSync(fixture.logPath, "utf8");
  const result = [];
  for (const line of text.split("\n")) {
    if (line === "call") result.push([]);
    else if (line.startsWith("arg\t")) result.at(-1)?.push(line.slice(4));
  }
  return result;
}

const logOpts = (call) => call.find((argument) => argument.startsWith("--log-opts="))?.slice("--log-opts=".length);

function resetLog(fixture) {
  writeFileSync(fixture.logPath, "");
}

function runHook(fixture, updates, options = {}) {
  const { env = {}, cwd = fixture.repo } = options;
  return spawnSync("sh", [hookPath], {
    cwd,
    encoding: "utf8",
    input: updates,
    env: { ...fixture.env, ...env },
  });
}

const updateLine = (localRef, localOid, remoteRef, remoteOid) => `${localRef} ${localOid} ${remoteRef} ${remoteOid}\n`;

function seedPushedMain(fixture, count = 3) {
  let head = "";
  for (let index = 1; index <= count; index += 1) head = commit(fixture, `tracked-${index}.txt`);
  git(fixture, ["push", "--quiet", "origin", "main"], { cwd: fixture.repo });
  assert.equal(head, git(fixture, ["rev-parse", "origin/main"], { cwd: fixture.repo }));
  return head;
}

function installHook(fixture) {
  const hooks = join(fixture.repo, ".githooks");
  mkdirSync(hooks, { recursive: true });
  writeFileSync(join(hooks, "pre-push"), readFileSync(hookPath));
  chmodSync(join(hooks, "pre-push"), 0o755);
  git(fixture, ["config", "core.hooksPath", ".githooks"], { cwd: fixture.repo });
}

test("fast-forward push scans only the commits it introduces", { skip }, (t) => {
  const fixture = createFixture(t, "fast-forward");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  const pushed = seedPushedMain(fixture);
  const local = commit(fixture, "local-1.txt");
  commit(fixture, "local-2.txt");
  const head = git(fixture, ["rev-parse", "HEAD"], { cwd: fixture.repo });
  assert.equal(revCount(fixture, ["--all"]), 5, "the fixture keeps five local commits");

  const result = runHook(fixture, updateLine("refs/heads/main", head, "refs/heads/main", pushed));
  assert.equal(result.status, 0, result.stderr);
  const recorded = calls(fixture);
  assert.equal(recorded.length, 1, "one scanner invocation per push");
  assert.equal(logOpts(recorded[0]), `${pushed}..${head}`);
  assert.equal(revCount(fixture, [`${pushed}..${head}`]), 2, "scope covers exactly the two new commits");
  assert.deepEqual(recorded[0].slice(-2), ["--redact=100", "--no-banner"], "redaction and banner policy are preserved");
  assert.equal(logOpts(recorded[0]).includes("--all"), false, "a fast-forward never falls back to full history");
  assert.match(result.stderr, /2 newly introduced commit\(s\)/);
  assert.match(result.stdout, /^$/, "the hook keeps the scanner output as the only stdout");
  assert.ok(local);
});

test("a push that introduces nothing does not invoke the scanner", { skip }, (t) => {
  const fixture = createFixture(t, "same-tip");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  const pushed = seedPushedMain(fixture);

  const result = runHook(fixture, updateLine("refs/heads/main", pushed, "refs/heads/main", pushed));
  assert.equal(result.status, 0, result.stderr);
  assert.equal(calls(fixture).length, 0);
  assert.match(result.stderr, /nothing newly introduced by this push/);
});

test("multiple ref updates are scanned in one invocation without narrowing each other", { skip }, (t) => {
  const fixture = createFixture(t, "multi-ref");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  const pushed = seedPushedMain(fixture);
  const mainHead = commit(fixture, "main-only.txt");
  const featureHead = commit(fixture, "feature-only.txt");

  const updates = updateLine("refs/heads/main", mainHead, "refs/heads/main", pushed)
    + updateLine("refs/heads/feature", featureHead, "refs/heads/feature", zeroOid);
  const result = runHook(fixture, updates);
  assert.equal(result.status, 0, result.stderr);
  const recorded = calls(fixture);
  assert.equal(recorded.length, 1);
  const scope = logOpts(recorded[0]);
  assert.ok(scope.includes(`${pushed}..${mainHead}`), scope);
  assert.ok(scope.includes(`${featureHead} --not --remotes`), scope);
  assert.equal(revCount(fixture, scope.split(" ")), 2, "the union covers both new commits exactly once");
  assert.match(result.stderr, /2 ref update\(s\)/);
});

test("deletion-only input scans nothing and reports the reason", { skip }, (t) => {
  const fixture = createFixture(t, "deletion");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  const pushed = seedPushedMain(fixture);

  const result = runHook(fixture, updateLine("(delete)", zeroOid, "refs/heads/main", pushed));
  assert.equal(result.status, 0, result.stderr);
  assert.equal(calls(fixture).length, 0);
  assert.match(result.stderr, /No commit introduced by the deletion of refs\/heads\/main/);
});

test("a new branch scans unpushed local commits even when another local ref holds them", { skip }, (t) => {
  const fixture = createFixture(t, "new-branch");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  const pushed = seedPushedMain(fixture);
  commit(fixture, "unpushed-1.txt");
  commit(fixture, "unpushed-2.txt");
  git(fixture, ["checkout", "--quiet", "-b", "feature"], { cwd: fixture.repo });
  const head = commit(fixture, "feature-only.txt");

  const result = runHook(fixture, updateLine("refs/heads/feature", head, "refs/heads/feature", zeroOid));
  assert.equal(result.status, 0, result.stderr);
  const recorded = calls(fixture);
  assert.equal(recorded.length, 1);
  assert.equal(logOpts(recorded[0]), `${head} --not --remotes`);
  assert.equal(revCount(fixture, [head, "--not", "--remotes"]), 3,
    "all three commits that no remote ref reaches stay in scope");
  assert.equal(revCount(fixture, [head, "--not", `refs/heads/main`]), 1,
    "excluding local branches instead would have narrowed the scope to one commit");
  assert.ok(pushed);
});

test("a force push falls back to the pushed tip's full history", { skip }, (t) => {
  const fixture = createFixture(t, "force-push");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  seedPushedMain(fixture);
  const remote = git(fixture, ["rev-parse", "origin/main"], { cwd: fixture.repo });
  git(fixture, ["reset", "--quiet", "--hard", "HEAD~1"], { cwd: fixture.repo });
  const head = commit(fixture, "rewritten.txt");
  assert.notEqual(spawnSync("git", ["merge-base", "--is-ancestor", remote, head], { cwd: fixture.repo }).status, 0);

  const result = runHook(fixture, updateLine("refs/heads/main", head, "refs/heads/main", remote));
  assert.equal(result.status, 0, result.stderr);
  const recorded = calls(fixture);
  assert.equal(logOpts(recorded[0]), head, "an unprovable range scans the whole pushed tip");
  assert.equal(revCount(fixture, [head]), 3);
  assert.match(result.stderr, /not a verifiable ancestor; scanning the pushed tip's full history/);
});

test("a remote tip missing from the local object store falls back instead of skipping", { skip }, (t) => {
  const fixture = createFixture(t, "missing-remote");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  seedPushedMain(fixture);
  const absent = "1234567890abcdef1234567890abcdef12345678";
  const head = commit(fixture, "local.txt");

  const result = runHook(fixture, updateLine("refs/heads/main", head, "refs/heads/main", absent));
  assert.equal(result.status, 0, result.stderr);
  assert.equal(logOpts(calls(fixture)[0]), head);
  assert.match(result.stderr, new RegExp(`remote tip ${absent} is not a verifiable ancestor`));
});

test("a detached local source and a tag push are scoped from the sent commit", { skip }, (t) => {
  const fixture = createFixture(t, "detached");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  seedPushedMain(fixture);
  const head = commit(fixture, "detached.txt");
  git(fixture, ["tag", "--annotate", "v-test", "--message", "synthetic"], { cwd: fixture.repo });

  const detached = runHook(fixture, updateLine("HEAD", head, "refs/heads/detached", zeroOid));
  assert.equal(detached.status, 0, detached.stderr);
  assert.equal(logOpts(calls(fixture)[0]), `${head} --not --remotes`);

  resetLog(fixture);
  const tagOid = git(fixture, ["rev-parse", "v-test"], { cwd: fixture.repo });
  const tag = runHook(fixture, updateLine("refs/tags/v-test", tagOid, "refs/tags/v-test", zeroOid));
  assert.equal(tag.status, 0, tag.stderr);
  assert.equal(logOpts(calls(fixture)[0]), `${tagOid} --not --remotes`,
    "an annotated tag is accepted as a pushed revision instead of being rejected");
  assert.equal(revCount(fixture, [tagOid]), 4, "the tag resolves to the commits it points at");
});

test("the hook refuses a push it cannot verify before running the scanner", { skip }, (t) => {
  const fixture = createFixture(t, "refusals");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  seedPushedMain(fixture);
  const head = git(fixture, ["rev-parse", "HEAD"], { cwd: fixture.repo });
  const cases = [
    [updateLine("refs/heads/main", "not-a-hash", "refs/heads/main", head), /Cannot verify the commit ID sent to pre-push/],
    [updateLine("refs/heads/main", "a".repeat(39), "refs/heads/main", head), /Invalid pre-push object ID length/],
    [updateLine("refs/heads/main", "f".repeat(40), "refs/heads/main", head), /Cannot verify a pushed Git commit object/],
    [updateLine("refs/heads/main", head, "refs/heads/main", "not-a-hash"), /Cannot verify the remote commit ID sent to pre-push/],
  ];
  for (const [updates, expected] of cases) {
    const result = runHook(fixture, updates);
    assert.equal(result.status, 1, updates);
    assert.match(result.stderr, expected);
    assert.equal(calls(fixture).length, 0, "refusal happens before the scan");
  }
});

test("scanner findings, scanner absence and full-scan override keep fail-closed behaviour", { skip }, (t) => {
  const fixture = createFixture(t, "fail-closed");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  const pushed = seedPushedMain(fixture);
  const head = commit(fixture, "local.txt");
  const updates = updateLine("refs/heads/main", head, "refs/heads/main", pushed);

  const finding = runHook(fixture, updates, { env: { MOCK_GITLEAKS_EXIT: "1", MOCK_GITLEAKS_STDOUT: "finding: redacted" } });
  assert.equal(finding.status, 1, "a finding blocks the push");
  assert.match(finding.stdout, /finding: redacted/);

  resetLog(fixture);
  // Start the chosen POSIX shell with its normal environment, then hide the
  // installed scanner only inside this test process. A developer's PATH must
  // not determine whether the missing-scanner branch is exercised.
  const noScannerBin = join(fixture.root, "no-scanner-bin");
  mkdirSync(noScannerBin);
  const absent = spawnSync("sh", ["-c", 'PATH=$(cd "$1" && pwd -P) || exit 3; export PATH; . "$2"', "test", noScannerBin, hookPath], {
    cwd: fixture.repo,
    encoding: "utf8",
    input: updates,
    env: fixture.env,
  });
  assert.equal(absent.status, 1);
  assert.match(absent.stderr, /Gitleaks is required by this opt-in pre-push hook/);
  assert.equal(calls(fixture).length, 0);

  resetLog(fixture);
  const full = runHook(fixture, updates, { env: { TEAMFORGE_PREPUSH_FULL_SCAN: "1" } });
  assert.equal(full.status, 0, full.stderr);
  assert.equal(logOpts(calls(fixture)[0]), "--all");
});

test("a shallow clone states what it cannot cover instead of scanning silently", { skip }, (t) => {
  const fixture = createFixture(t, "shallow");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  seedPushedMain(fixture);
  const shallow = join(fixture.root, "shallow");
  git(fixture, ["clone", "--quiet", "--depth", "1", pathToFileURL(fixture.origin).href, shallow]);
  writeFileSync(join(shallow, "shallow.txt"), "shallow\n");
  git(fixture, ["add", "shallow.txt"], { cwd: shallow });
  git(fixture, ["commit", "--quiet", "--message", "shallow commit"], { cwd: shallow });
  const head = git(fixture, ["rev-parse", "HEAD"], { cwd: shallow });
  const boundary = git(fixture, ["rev-parse", "origin/main"], { cwd: shallow });
  assert.notEqual(boundary, head);

  const result = runHook(fixture, updateLine("refs/heads/main", head, "refs/heads/main", boundary), { cwd: shallow });
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stderr, /shallow repository/);
  assert.equal(logOpts(calls(fixture)[0]), `${boundary}..${head}`);
});

test("a real git push runs the hook and blocks a finding end to end", { skip }, (t) => {
  const fixture = createFixture(t, "end-to-end");
  git(fixture, ["clone", "--quiet", fixture.origin, fixture.repo]);
  installHook(fixture);
  const pushed = seedPushedMain(fixture);
  commit(fixture, "clean.txt");
  resetLog(fixture);

  const accepted = spawnSync("git", ["push", "--quiet", "origin", "main"], { cwd: fixture.repo, encoding: "utf8", env: fixture.env });
  assert.equal(accepted.status, 0, accepted.stderr);
  const recorded = calls(fixture);
  assert.equal(recorded.length, 1, "Git ran the hook for the push");
  const head = git(fixture, ["rev-parse", "HEAD"], { cwd: fixture.repo });
  assert.equal(logOpts(recorded[0]), `${pushed}..${head}`);
  assert.equal(git(fixture, ["rev-parse", "origin/main"], { cwd: fixture.repo }), head);

  const remoteBeforeRejection = head;
  commit(fixture, "blocked.txt");
  resetLog(fixture);
  const rejected = spawnSync("git", ["push", "--quiet", "origin", "main"], {
    cwd: fixture.repo,
    encoding: "utf8",
    env: { ...fixture.env, MOCK_GITLEAKS_EXIT: "1", MOCK_GITLEAKS_STDERR: "finding: redacted" },
  });
  assert.notEqual(rejected.status, 0, "a finding stops the real push");
  assert.match(rejected.stderr, /finding: redacted/);
  assert.equal(git(fixture, ["rev-parse", "origin/main"], { cwd: fixture.repo }), remoteBeforeRejection,
    "the rejected push published nothing");
  assert.equal(calls(fixture).length, 1);
});
