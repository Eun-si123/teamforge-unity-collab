import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, existsSync, rmSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import {
  assessWindowsUnityActivePath,
  enforceNoOpPublishPolicy,
  isNoOpPublicationReview,
  transferRateOption,
} from "../src/cli-policy.mjs";

function review(overrides = {}) {
  return { firstPublish: false, addedCount: 0, changedCount: 0, deletedCount: 0, ...overrides };
}

test("no-op publish review is detected and requires explicit force", () => {
  assert.equal(isNoOpPublicationReview(review()), true);
  assert.throws(() => enforceNoOpPublishPolicy({}, review()), (error) => error.code === "no_content_changes");
  assert.doesNotThrow(() => enforceNoOpPublishPolicy({ "force-new-revision": true }, review()));
  assert.equal(isNoOpPublicationReview(review({ changedCount: 1 })), false);
});

test("sync partial-seed limiter keeps legacy alias and rejects conflicting values", () => {
  assert.equal(transferRateOption({ "max-bytes-per-second": "65536" }, { sync: true }), 65536);
  assert.equal(transferRateOption({ "partial-seed-max-bytes-per-second": "131072" }, { sync: true }), 131072);
  assert.throws(
    () => transferRateOption({ "max-bytes-per-second": "65536", "partial-seed-max-bytes-per-second": "131072" }, { sync: true }),
    (error) => error.code === "conflicting_cli_options",
  );
});

test("Windows Unity path preflight flags the field-reproduced long Active path but not short root", () => {
  const common = {
    projectUuid: "ccf4e312-29f6-419b-9548-68c1aaf5fe4d",
    baselineRevision: 2,
    manifestHash: "87401117d0ad0000000000000000000000000000000000000000000000000000",
    platform: "win32",
  };
  const longPath = assessWindowsUnityActivePath({
    ...common,
    managedRoot: "C:\\Users\\Dev\\Desktop\\TeamForge-v041-E2E-Receiver",
  });
  const shortPath = assessWindowsUnityActivePath({ ...common, managedRoot: "C:\\Users\\Dev\\TF-R" });
  assert.equal(longPath.highRisk, true);
  assert.equal(shortPath.highRisk, false);
  assert.ok(longPath.estimatedGeneratedPathLength >= 260);
});

test("transfer rate options reject blank values rather than silently disabling limits", () => {
  for (const name of ["max-bytes-per-second", "partial-seed-max-bytes-per-second"]) {
    for (const value of ["", " ", "\t", "\r\n"]) {
      assert.throws(
        () => transferRateOption({ [name]: value }, { sync: true }),
        { code: "invalid_cli_option" },
        `${name}=${JSON.stringify(value)}`,
      );
    }
  }
  assert.equal(transferRateOption({ "max-bytes-per-second": "0" }), 0);
  assert.equal(transferRateOption({ "max-bytes-per-second": " 65536 " }), 65536);
  assert.equal(transferRateOption({ "partial-seed-max-bytes-per-second": "65536" }, { sync: true }), 65536);
});

test("invalid upload rate options fail before the CLI initializes a managed root", (t) => {
  const scratch = mkdtempSync(path.join(os.tmpdir(), "teamforge-rate-preflight-"));
  t.after(() => rmSync(scratch, { recursive: true, force: true }));
  const cli = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));
  for (const [label, command, options, code] of [
    ["publish", "publish", ["--max-bytes-per-second", "1"], "invalid_cli_option"],
    ["seed", "seed", ["--max-bytes-per-second", " "], "invalid_cli_option"],
    ["sync", "sync", ["--partial-seed-max-bytes-per-second", "65535"], "invalid_cli_option"],
    ["alias-conflict", "sync", ["--max-bytes-per-second", "65536",
      "--partial-seed-max-bytes-per-second", "131072"], "conflicting_cli_options"],
  ]) {
    const managedRoot = path.join(scratch, label);
    const result = spawnSync(process.execPath, [cli, command, "--managed-root", managedRoot, ...options],
      { cwd: scratch, encoding: "utf8", timeout: 5000 });
    assert.ifError(result.error);
    assert.equal(result.status, 1, result.stderr);
    assert.match(result.stderr, new RegExp(`^${code}:`, "m"), label);
    assert.equal(existsSync(managedRoot), false, `${label} wrote a managed peer identity`);
  }
});
