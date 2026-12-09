import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, readdirSync, rmSync, symlinkSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parsePreflightArguments } from "../src/preflight-cli.mjs";

test("preflight bin reports its result when invoked through a POSIX npm-style link", {
  skip: process.platform === "win32",
}, (t) => {
  const root = mkdtempSync(join(tmpdir(), "teamforge preflight # bin "));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const source = fileURLToPath(new URL("../src/preflight-cli.mjs", import.meta.url));
  const bin = join(root, "teamforge-preflight");
  symlinkSync(source, bin);
  const direct = spawnSync(process.execPath, [source], { cwd: root, encoding: "utf8", timeout: 10_000 });
  const linked = spawnSync(process.execPath, [bin], { cwd: root, encoding: "utf8", timeout: 10_000 });
  assert.ifError(direct.error);
  assert.ifError(linked.error);
  assert.equal(direct.status, 2);
  assert.equal(linked.status, 2);
  const result = JSON.parse(linked.stdout);
  assert.equal(result.operation, "preflight");
  assert.equal(result.failure.rawCode, "invalid_preflight_command");
  assert.deepEqual(result, JSON.parse(direct.stdout));
});

test("preflight rejects fractional numbers even when Number rounds to a legal value", () => {
  for (const [option, value] of [
    ["server-port", "5080.0000000000000001"],
    ["seed-port", "1e-999"],
    ["timeout-ms", "10000.000000000000000001"],
    ["seed-port", "   "],
  ]) {
    assert.throws(() => parsePreflightArguments(["inspect", "--" + option, value]), {
      code: "invalid_preflight_option",
      message: new RegExp("^--" + option + " must be an integer"),
    });
  }
  assert.equal(parsePreflightArguments(["inspect", "--seed-port", "0e-999"]).options.seedPort, 0);
  assert.equal(parsePreflightArguments(["inspect", "--server-port", " 0x13d8 "]).options.serverPort, 5080);
  assert.equal(parsePreflightArguments(["inspect", "--timeout-ms", "5e1"]).options.timeoutMilliseconds, 50);
});

test("preflight rejects repeated options instead of silently choosing the later value", () => {
  for (const [option, first, second] of [
    ["workspace-root", "./owner selected", "./different checkout"],
    ["project-root", "./shared Project", "./another Project"],
    ["server-port", "5080", "5081"],
    ["seed-port", "0", "5081"],
  ]) {
    assert.throws(() => parsePreflightArguments(["inspect", "--" + option, first, "--" + option, second]), {
      code: "invalid_preflight_option",
      message: `--${option} may only be specified once.`,
    });
  }
  assert.throws(() => parsePreflightArguments(["repair-dependencies", "--confirm-repair", "--confirm-repair"]), {
    code: "invalid_preflight_option",
    message: "--confirm-repair may only be specified once.",
  });
  assert.equal(parsePreflightArguments(["inspect", "--seed-port", "0", "--server-port", "5080"]).options.serverPort, 5080);
});

test("repeated repair workspace root is rejected through the CLI before touching either directory", (t) => {
  const root = mkdtempSync(join(tmpdir(), "teamforge-preflight-duplicate-root-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const source = fileURLToPath(new URL("../src/preflight-cli.mjs", import.meta.url));
  // No manifests are present and --confirm-repair is deliberately omitted. A
  // parse failure, not a downstream dependency check, must explain the error.
  const result = spawnSync(process.execPath, [
    source, "repair-dependencies", "--workspace-root", join(root, "first"),
    "--workspace-root", join(root, "second"),
  ], { cwd: root, encoding: "utf8", timeout: 10_000 });
  assert.ifError(result.error);
  assert.equal(result.status, 2);
  const report = JSON.parse(result.stdout);
  assert.equal(report.failure.rawCode, "invalid_preflight_option");
  assert.match(report.failure.message, /--workspace-root may only be specified once/);
  assert.deepEqual(readdirSync(root), []);
});

test("unrecognized Preflight arguments are not copied into structured diagnostics", (t) => {
  const root = mkdtempSync(join(tmpdir(), "teamforge-preflight-unknown-option-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const source = fileURLToPath(new URL("../src/preflight-cli.mjs", import.meta.url));
  const fixtureValue = "sample-user-input";
  for (const token of [fixtureValue, `--not-an-option=${fixtureValue}`, `--${fixtureValue}`]) {
    const result = spawnSync(process.execPath, [
      source, "repair-dependencies", "--workspace-root", join(root, "not-created"), token,
    ], { cwd: root, encoding: "utf8", timeout: 10_000 });
    assert.ifError(result.error);
    assert.equal(result.status, 2);
    const report = JSON.parse(result.stdout);
    assert.equal(report.state, "failed");
    assert.equal(report.failure.rawCode, "invalid_preflight_option");
    assert.match(report.failure.message, /^Unknown preflight option\./u);
    assert.equal(result.stdout.includes(fixtureValue), false);
    assert.equal(result.stderr.includes(fixtureValue), false);
  }
  const known = spawnSync(process.execPath, [
    source, "inspect", "--server-port",
  ], { cwd: root, encoding: "utf8", timeout: 10_000 });
  assert.ifError(known.error);
  assert.equal(known.status, 2);
  assert.match(JSON.parse(known.stdout).failure.message, /^--server-port requires a value\./u);
  assert.deepEqual(readdirSync(root), []);
});
