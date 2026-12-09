import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { discoverUnityEditors, findCommand, inspectEnvironment } from "./test-lab-environment.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const contract = JSON.parse(fs.readFileSync(path.join(root, "release-contract.json"), "utf8"));

function fixture(t) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), "teamforge-doctor-"));
  t.after(() => fs.rmSync(directory, { recursive: true, force: true }));
  fs.writeFileSync(path.join(directory, "release-contract.json"), JSON.stringify(contract));
  return directory;
}

function fakeExecutable(file) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, "This fixture must never be executed by Editor discovery.");
  fs.chmodSync(file, 0o755);
  return file;
}

function inspect(directory, overrides = {}) {
  return inspectEnvironment({ repoRoot: directory, scenario: "fixture", steps: [], requirements: [],
    env: { PATH: "" }, platform: "linux", nodeVersion: contract.node.version, unityRoots: [], ...overrides });
}

test("Hub discovery covers Windows, macOS and Linux layouts without starting Editors", (t) => {
  const directory = fixture(t);
  for (const [platform, relative] of [
    ["win32", ["Editor", "Unity.exe"]],
    ["darwin", ["Unity.app", "Contents", "MacOS", "Unity"]],
    ["linux", ["Editor", "Unity"]],
  ]) {
    const hub = path.join(directory, platform, "Hub Editors with spaces");
    const file = fakeExecutable(path.join(hub, contract.unity.testedEditor, ...relative));
    fakeExecutable(path.join(hub, "not-a-version", ...relative));
    const result = discoverUnityEditors({ roots: [hub, hub, path.join(hub, "missing")], env: {}, platform });
    assert.equal(result.editors.length, 1);
    assert.equal(result.editors[0].path, file);
    assert.equal(result.editors[0].versionHint, contract.unity.testedEditor);
    assert.equal(result.editors[0].versionVerified, false);
    assert.deepEqual(result.issues, []);
  }
});

test("explicit invalid or different Editor never falls back to a discovered baseline", (t) => {
  const directory = fixture(t);
  const hub = path.join(directory, "hub");
  fakeExecutable(path.join(hub, contract.unity.testedEditor, "Editor", "Unity"));
  const other = fakeExecutable(path.join(hub, "6000.6.7f1", "Editor", "Unity"));
  for (const editor of [path.join(directory, "missing"), "relative-editor", other]) {
    const report = inspect(directory, { unityRoots: [hub], editor, requirements: ["unity-editor"] });
    assert.equal(report.status, "blocked");
    assert.equal(report.checks.find((entry) => entry.id === "unity-editor").status, "blocked");
    assert.equal(report.testsExecuted, false);
    assert.equal(report.unity.editors.length >= 1, true);
  }
});

test("an installed baseline folder and an external lane stay INCOMPLETE, never test PASS", (t) => {
  const directory = fixture(t);
  const hub = path.join(directory, "hub");
  const editor = fakeExecutable(path.join(hub, contract.unity.testedEditor, "Editor", "Unity"));
  const report = inspect(directory, { unityRoots: [hub], editor, requirements: ["unity-editor"],
    steps: [{ id: "unity-ci", kind: "external", reference: ".github/workflows/unity-tests.yml", reason: "Needs Unity execution." }] });
  assert.equal(report.status, "incomplete");
  assert.equal(report.external[0].status, "not-run");
  assert.equal(report.unity.editors[0].source, "explicit");
  assert.equal(report.testsExecuted, false);
  assert.equal(report.checks.some((entry) => entry.status === "passed"), false);
});

test("explicit standalone Editor with unknown version remains unverified", (t) => {
  const directory = fixture(t);
  const editor = fakeExecutable(path.join(directory, "standalone", "Editor", "Unity"));
  const report = inspect(directory, { editor, requirements: ["unity-editor"] });
  assert.equal(report.status, "incomplete");
  assert.equal(report.unity.editors[0].versionHint, null);
  assert.equal(report.checks.find((entry) => entry.id === "unity-editor").status, "unverified");
});

test("unreadable roots and non-executable Editor candidates do not establish readiness", (t) => {
  const directory = fixture(t);
  const file = path.join(directory, "not-a-directory");
  fs.writeFileSync(file, "file");
  const hub = path.join(directory, "hub");
  const editor = fakeExecutable(path.join(hub, contract.unity.testedEditor, "Editor", "Unity"));
  // Unix execution permissions are checked; Windows uses file presence.
  if (process.platform !== "win32") fs.chmodSync(editor, 0o644);
  const report = inspect(directory, { unityRoots: [file, hub], requirements: ["unity-editor"] });
  assert.equal(report.unity.issues[0].code, "unity_root_unreadable");
  if (process.platform !== "win32") assert.equal(report.status, "blocked");
});

test("runtime minimums and missing tools block preflight without running scenario commands", (t) => {
  const directory = fixture(t);
  const steps = [{ id: "no-start", kind: "command", command: "missing-test-command", args: ["never-run"] }];
  assert.equal(inspect(directory, { steps }).status, "blocked");
  for (const nodeVersion of ["22.23.1", "24.18.0", "25.0.0"]) {
    assert.equal(inspect(directory, { nodeVersion }).checks[0].status, "blocked");
  }
  for (const nodeVersion of ["22.23.2", "24.18.1", "24.19.0"]) {
    assert.equal(inspect(directory, { nodeVersion }).checks[0].status, "available");
  }
});

test("Test Lab Node readiness follows the stable workspace engine range", (t) => {
  const directory = fixture(t);
  const cases = [
    ["22.23.2-rc.1", "blocked"], ["22.24.0-nightly", "blocked"], ["24.19.0-rc.1", "blocked"],
    ["24.20.0-nightly", "blocked"], ["24.19", "blocked"], ["024.19.0", "blocked"],
    ["24.19.0.extra", "blocked"], ["24.19.0+build..7", "blocked"], ["24.19.0\n", "blocked"],
    ["24.9007199254740993.0", "blocked"], ["25.0.0", "blocked"],
    ["22.23.2+vendor.1", "available"], ["24.18.1+build.7", "available"],
    ["24.19.0", "available"], ["24.20.0", "available"],
  ];
  for (const [nodeVersion, status] of cases) {
    const report = inspect(directory, { nodeVersion });
    assert.equal(report.checks.find((check) => check.id === "node").status, status, nodeVersion);
    assert.equal(report.status, status === "available" ? "ready" : "blocked", nodeVersion);
  }
});

test("core requires installed pinned dependencies in both workspaces", (t) => {
  const directory = fixture(t);
  const options = { requirements: ["locked-dependencies"] };
  assert.equal(inspect(directory, options).status, "blocked");
  for (const workspace of ["server", "project-peer"]) {
    const module = path.join(directory, workspace, "node_modules", "ws");
    fs.mkdirSync(module, { recursive: true });
    fs.writeFileSync(path.join(module, "package.json"), JSON.stringify({ name: "ws", version: contract.ws.version }));
  }
  assert.equal(inspect(directory, options).status, "ready");
  fs.writeFileSync(path.join(directory, "server", "node_modules", "ws", "package.json"), JSON.stringify({ name: "ws", version: "0.0.0" }));
  assert.equal(inspect(directory, options).status, "blocked");
});

test("Windows npm preflight uses the same CLI resolution as the scenario runner", (t) => {
  const directory = fixture(t);
  const npmCli = path.join(directory, "npm installation", "npm-cli.js");
  fs.mkdirSync(path.dirname(npmCli));
  fs.writeFileSync(npmCli, "Fixture must not be executed by doctor.");
  const report = inspect(directory, { platform: "win32", env: { PATH: "", npm_execpath: npmCli },
    steps: [{ id: "npm-version", kind: "command", command: "npm", args: ["--version"] }] });
  const check = report.checks.find((entry) => entry.id === "command:npm");
  assert.equal(check.status, "available");
  assert.equal(check.path, npmCli);
  assert.equal(report.testsExecuted, false);
});

test("Windows Test Lab doctor rejects batch and script shims that shell-free spawn cannot execute", (t) => {
  const directory = fixture(t);
  const bin = path.join(directory, "bin");
  for (const extension of [".cmd", ".bat", ".ps1"]) {
    fakeExecutable(path.join(bin, `field-tool${extension}`));
  }
  const env = { PATH: bin };
  assert.equal(findCommand("field-tool", { platform: "win32", env }), null);
  assert.equal(findCommand("field-tool.cmd", { platform: "win32", env }), null);
  const report = inspect(directory, { platform: "win32", env,
    steps: [{ id: "field-tool-step", kind: "command", command: "field-tool", args: [] }] });
  assert.equal(report.checks.find((check) => check.id === "command:field-tool").status, "blocked");

  const executable = fakeExecutable(path.join(bin, "field-tool.exe"));
  assert.equal(findCommand("field-tool", { platform: "win32", env }), executable);
  assert.equal(findCommand("field-tool.exe", { platform: "win32", env }), executable);
  assert.equal(inspect(directory, { platform: "win32", env,
    steps: [{ id: "field-tool-step", kind: "command", command: "field-tool", args: [] }] }).status, "ready");
});

test(".NET SDK selection uses the checkout and blocks missing, wrong, failed or timed-out probes", (t) => {
  const directory = fixture(t);
  const bin = path.join(directory, "bin");
  fakeExecutable(path.join(bin, process.platform === "win32" ? "dotnet.exe" : "dotnet"));
  const options = { platform: process.platform, env: { PATH: bin }, requirements: ["dotnet-sdk"], probe: (file, args, config) => {
    assert.deepEqual(args, ["--version"]);
    assert.equal(config.cwd, directory);
    assert.equal(config.shell, false);
    assert.equal(config.timeout, 5000);
    assert.equal(config.maxBuffer, 64 * 1024);
    return { status: 0, stdout: "10.0.303\n" };
  } };
  assert.equal(inspect(directory, options).status, "ready");
  for (const result of [{ status: 0, stdout: "9.0.300\n" }, { status: 0, stdout: "10.0.303 [/sdk]\n" },
    { status: 0, stdout: "" }, { status: 1, stdout: "10.0.303\n" },
    { status: null, stdout: "10.0.303\n", error: new Error("ETIMEDOUT") }]) {
    assert.equal(inspect(directory, { ...options, probe: () => result }).status, "blocked");
  }
  assert.equal(inspect(directory, { requirements: ["dotnet-sdk"] }).status, "blocked");
});

test("doctor resolves a relative SDK PATH from the checkout, not the caller", (t) => {
  const directory = fixture(t);
  assert.notEqual(process.cwd(), directory);
  for (const platform of ["linux", "win32"]) {
    const folder = `doctor-detached-sdk-fixture-${platform}`;
    const name = platform === "win32" ? "dotnet.exe" : "dotnet";
    const executable = fakeExecutable(path.join(directory, folder, name));
    let called = 0;
    const report = inspect(directory, {
      platform, env: { PATH: folder }, requirements: ["dotnet-sdk"],
      steps: [{ id: "launcher-core", kind: "command", command: "dotnet" }],
      probe(file, args, config) {
        called += 1;
        assert.equal(file, executable);
        assert.deepEqual(args, ["--version"]);
        assert.equal(config.cwd, directory);
        return { status: 0, stdout: "10.0.303\n" };
      },
    });
    assert.equal(called, 1);
    assert.equal(report.status, "ready");
    assert.equal(report.checks.find(check => check.id === "command:dotnet").path, executable);
  }
});

test("batch doctor distinguishes ready, blocked and incomplete lanes with only one shared SDK probe", (t) => {
  const directory = fixture(t);
  const bin = path.join(directory, "bin");
  fakeExecutable(path.join(bin, "dotnet"));
  let probes = 0;
  const result = inspect(directory, {
    scenario: null,
    env: { PATH: bin },
    requirements: ["dotnet-sdk", "windows", "physical-field"],
    selections: [
      { id: "portable", requirements: [] },
      { id: "first-sdk", requirements: ["dotnet-sdk"] },
      { id: "native-ui", requirements: ["windows", "dotnet-sdk"] },
      { id: "hosted", requirements: [] },
      { id: "field", requirements: ["physical-field"] },
    ],
    steps: [
      { id: "shared", kind: "command", command: "node", requestedBy: ["portable", "hosted"] },
      { id: "sdk", kind: "command", command: "dotnet", requestedBy: ["first-sdk", "native-ui"] },
      { id: "gui", kind: "command", command: "missing-teamforge-fixture-executable", requestedBy: ["native-ui"] },
      { id: "ci", kind: "external", reference: "synthetic", reason: "Remote.", requestedBy: ["hosted"] },
      { id: "physical", kind: "manual", reference: "synthetic", reason: "Physical.", requestedBy: ["field"] },
    ],
    probe(file, args, config) {
      assert.equal(config.cwd, directory);
      probes += 1;
      assert.equal(file, path.join(bin, "dotnet"));
      assert.deepEqual(args, ["--version"]);
      return { status: 0, stdout: "10.0.303\n" };
    },
  });
  assert.equal(probes, 1);
  assert.equal(result.checks.filter(check => check.id === "command:dotnet").length, 1);
  assert.equal(result.status, "blocked");
  assert.equal(result.testsExecuted, false);
  assert.deepEqual(result.scenarioReadiness, [
    { id: "portable", status: "ready", blockedChecks: [], unverifiedChecks: [], externalOrManualNotRun: 0 },
    { id: "first-sdk", status: "ready", blockedChecks: [], unverifiedChecks: [], externalOrManualNotRun: 0 },
    { id: "native-ui", status: "blocked", blockedChecks: ["command:missing-teamforge-fixture-executable", "windows"], unverifiedChecks: [], externalOrManualNotRun: 0 },
    { id: "hosted", status: "incomplete", blockedChecks: [], unverifiedChecks: [], externalOrManualNotRun: 1 },
    { id: "field", status: "blocked", blockedChecks: ["field-command:git", "field-command:ssh"], unverifiedChecks: ["physical-field-setup"], externalOrManualNotRun: 1 },
  ]);
});

test("physical setup cannot be READY from tool discovery or disclose field configuration", (t) => {
  const directory = fixture(t);
  const bin = path.join(directory, "bin");
  for (const name of ["git.exe", "ssh.exe"]) fakeExecutable(path.join(bin, name));
  const report = inspect(directory, { platform: "win32", env: { PATH: bin, TEAMFORGE_FIELD_ACCESS_CODE: "private-fixture-never-print" },
    requirements: ["windows", "physical-field"] });
  assert.equal(report.status, "incomplete");
  assert.equal(report.checks.find((entry) => entry.id === "physical-field-setup").status, "unverified");
  assert.equal(JSON.stringify(report).includes("private-fixture-never-print"), false);
  assert.equal(inspect(directory, { requirements: ["physical-field"] }).status, "blocked");
});

test("CLI doctor inherits aggregate requirements, rejects invalid options and never writes test evidence", (t) => {
  const directory = fixture(t);
  fs.mkdirSync(path.join(directory, "scripts"));
  for (const file of ["test-lab.mjs", "test-lab-environment.mjs", "test-lab-command.mjs"]) fs.copyFileSync(path.join(root, "scripts", file), path.join(directory, "scripts", file));
  const config = { schemaVersion: 1, scenarios: {
    base: { description: "Cannot run", requires: ["windows"], steps: [{ id: "noop", kind: "command", command: "node", args: ["-e", "process.exit(99)"] }] },
    aggregate: { description: "Inherited requirements", includes: ["base"], steps: [] },
  } };
  fs.writeFileSync(path.join(directory, "test-lab.json"), JSON.stringify(config));
  const run = (...args) => spawnSync(process.execPath, ["scripts/test-lab.mjs", "doctor", ...args], { cwd: directory, encoding: "utf8", timeout: 10000 });
  const result = run("aggregate", "--json");
  const report = JSON.parse(result.stdout);
  assert.equal(report.checks.some((entry) => entry.id === "windows"), true);
  assert.equal(report.testsExecuted, false);
  assert.equal(result.status, process.platform === "win32" ? 0 : 2);
  assert.equal(fs.existsSync(path.join(directory, "test-results")), false);
  for (const args of [["aggregate", "--editor"], ["aggregate", "--unknown"], ["missing"], []]) assert.notEqual(run(...args).status, 0);
  config.scenarios.base.requires = ["imaginary-requirement"];
  fs.writeFileSync(path.join(directory, "test-lab.json"), JSON.stringify(config));
  assert.match(run("aggregate").stderr, /unsupported environment requirement/);
});
