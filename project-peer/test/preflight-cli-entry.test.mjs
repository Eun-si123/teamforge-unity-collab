import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync, symlinkSync } from "node:fs";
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
