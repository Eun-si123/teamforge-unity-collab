import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { chmod, mkdir, mkdtemp, readFile, realpath, rm, writeFile } from "node:fs/promises";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { parsePreflightArguments } from "../src/preflight-cli.mjs";
import {
  inspectPreflight,
  resolveNpmCli,
  runProcess,
  probePort,
  repairDependencies,
} from "../src/unified-preflight.mjs";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { discoverProjectContent } from "../src/path-policy.mjs";

async function temporaryRoot() {
  return mkdtemp(path.join(os.tmpdir(), "teamforge-wp1-"));
}

async function writeJson(destination, value) {
  await mkdir(path.dirname(destination), { recursive: true });
  await writeFile(destination, `${JSON.stringify(value, null, 2)}\n`);
}

async function createDependencyTarget(root, target, { installed = true } = {}) {
  const packageRoot = path.join(root, target);
  const manifest = {
    name: target === "server" ? "unity-teamforge-server" : "@eunsung/teamforge-project-peer",
    version: "0.5.1",
    engines: { node: ">=22.23.2 <23 || >=24.18.1 <25" },
    dependencies: { ws: "8.21.3" },
  };
  const lockfile = {
    name: manifest.name,
    version: manifest.version,
    lockfileVersion: 3,
    requires: true,
    packages: {
      "": manifest,
      "node_modules/ws": { version: "8.21.3" },
    },
  };
  await writeJson(path.join(packageRoot, "package.json"), manifest);
  await writeJson(path.join(packageRoot, "package-lock.json"), lockfile);
  if (installed) {
    await writeJson(path.join(packageRoot, "node_modules", "ws", "package.json"), {
      name: "ws",
      version: "8.21.3",
    });
  }
}

async function createWorkspace({ serverInstalled = true, peerInstalled = true } = {}) {
  const root = await temporaryRoot();
  await createDependencyTarget(root, "server", { installed: serverInstalled });
  await createDependencyTarget(root, "project-peer", { installed: peerInstalled });
  await writeJson(path.join(root, "package-lock.json"), {
    name: "unity-teamforge-workspace",
    version: "0.5.1",
    lockfileVersion: 3,
    packages: {
      "": { workspaces: ["server", "project-peer"] },
      server: { name: "unity-teamforge-server" },
      "project-peer": { name: "@eunsung/teamforge-project-peer" },
    },
  });
  return root;
}

const passPortProbe = async ({ host, port }) => ({
  id: `port.${host}:${port}`,
  status: port === 0 ? "not_requested" : "pass",
  message: port === 0 ? "No fixed port was requested." : "No listener.",
  host,
  port,
  state: port === 0 ? "not_requested" : "no_listener",
});

const runtimeRunner = async (_executable, args) => {
  assert(args[0].endsWith("npm-cli.js"));
  assert.deepEqual(args.slice(1), ["--version"]);
  return { code: 0, stdout: "11.16.0" };
};

function runtimeOptions(root) {
  return {
    workspaceRoot: root,
    nodePath: path.join(root, "runtime", "node.exe"),
    nodeVersion: "24.18.1",
    npmCliPath: path.join(root, "runtime", "npm-cli.js"),
    commandRunner: runtimeRunner,
    portProbe: passPortProbe,
  };
}

async function createLaunchFixture(root, serverAddress = "http://127.0.0.1:5080") {
  const projectRoot = path.join(root, "Unity Project");
  const managedRoot = path.join(root, "TeamForgeProjects");
  await mkdir(path.join(projectRoot, "ProjectSettings"), { recursive: true });
  await writeFile(
    path.join(projectRoot, "ProjectSettings", "ProjectVersion.txt"),
    "m_EditorVersion: 6000.3.21f1\n",
  );
  await writeJson(path.join(projectRoot, "Packages", "manifest.json"), { dependencies: {} });
  await writeJson(path.join(projectRoot, "Packages", "packages-lock.json"), { dependencies: {} });
  const launchPath = path.join(root, "teamforge-project-peer.launch.json");
  await writeJson(launchPath, {
    schemaVersion: 1,
    serverAddress,
    realtimePath: "ws",
    projectId: "wp1-project",
    sessionId: "editors",
    projectUuid: randomUUID(),
    sourceProjectRelativePath: "Unity Project",
    projectDescriptorRelativePath: "Unity Project/ProjectSettings/TeamForgeProject.json",
    managedProjectsRelativePath: "TeamForgeProjects",
    realtimeProtocolVersion: 1,
    transferProtocolVersion: 1,
    manifestSchemaVersion: 1,
    authenticationTokenEnvironmentVariable: "TEAMFORGE_AUTH_TOKEN",
    ownerKeyEnvironmentVariable: "TEAMFORGE_OWNER_PRIVATE_KEY",
    allowCurrentProjectAsSeedSource: true,
  });
  return { launchPath, projectRoot, managedRoot };
}

test("unified inspect validates runtime, locked dependencies, launch paths, Unity version, and managed root without writing", async () => {
  const root = await createWorkspace();
  try {
    const fixture = await createLaunchFixture(root);
    const result = await inspectPreflight({
      ...runtimeOptions(root),
      launchSettingsPath: fixture.launchPath,
    });
    assert.equal(result.state, "idle");
    assert.equal(result.mutatesLocalState, false);
    assert.equal(result.mutatesRemoteState, false);
    assert.equal(result.resolved.projectRoot, fixture.projectRoot);
    assert.equal(result.resolved.managedRoot, fixture.managedRoot);
    assert.equal(result.checks.find((item) => item.id === "project.version").status, "pass");
    assert.equal(result.checks.find((item) => item.id === "managed_root").state, "creatable_parent_writable");
    await assert.rejects(() => readFile(fixture.managedRoot), { code: "ENOENT" });
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("a writable but unsearchable managed directory is not ready", async (t) => {
  if (process.platform === "win32" || process.getuid?.() === 0) {
    return t.skip("requires unprivileged POSIX directory permission checks");
  }
  const root = await createWorkspace();
  const parent = path.join(root, "restricted");
  const missing = path.join(parent, "not-created");
  await mkdir(parent, { mode: 0o700 });
  try {
    await chmod(parent, 0o600);
    await assert.rejects(mkdir(missing), { code: "EACCES" });
    for (const managedRoot of [parent, missing]) {
      const inspected = await inspectPreflight({ ...runtimeOptions(root), managedRoot });
      const check = inspected.checks.find((item) => item.id === "managed_root");
      assert.equal(check.status, "fail");
      assert.equal(check.failure?.rawCode, "managed_root_not_writable");
    }
    await chmod(parent, 0o700);
    await assert.rejects(readFile(missing), { code: "ENOENT" });
    for (const managedRoot of [parent, missing]) {
      const inspected = await inspectPreflight({ ...runtimeOptions(root), managedRoot });
      assert.equal(inspected.checks.find((item) => item.id === "managed_root").status, "pass");
    }
  } finally {
    await chmod(parent, 0o700);
    await rm(root, { recursive: true, force: true });
  }
});

test("host-only preflight override still probes the Coordinator port from launch settings", async () => {
  const root = await createWorkspace();
  const listener = net.createServer((socket) => socket.end());
  try {
    await new Promise((resolve, reject) => {
      listener.once("error", reject);
      listener.listen(0, "127.0.0.1", resolve);
    });
    const { port } = listener.address();
    const fixture = await createLaunchFixture(root, `http://localhost:${port}`);
    const seen = [];
    const result = await inspectPreflight({
      ...runtimeOptions(root),
      launchSettingsPath: fixture.launchPath,
      serverHost: "127.0.0.1",
      portProbe: async (target) => {
        seen.push([target.host, target.port]);
        // Only connect to this test's owned socket; never touch port 5080 from the old code.
        return target.port === port && target.host === "127.0.0.1"
          ? probePort(target)
          : passPortProbe(target);
      },
    });
    assert.deepEqual(seen, [["127.0.0.1", port], ["127.0.0.1", 0]]);
    assert.equal(result.checks.find((item) => item.id === `port.127.0.0.1:${port}`).state, "occupied_unverified");
    assert.equal(result.state, "needs_action");
  } finally {
    if (listener.listening) await new Promise((resolve) => listener.close(resolve));
    await rm(root, { recursive: true, force: true });
  }
});

test("preflight keeps explicit-port precedence and defaults when no launch port applies", async () => {
  const root = await createWorkspace();
  try {
    const fixture = await createLaunchFixture(root, "https://localhost");
    for (const [overrides, expected] of [
      [{ launchSettingsPath: fixture.launchPath, serverHost: "127.0.0.1" }, ["127.0.0.1", 443]],
      [{ launchSettingsPath: fixture.launchPath, serverPort: 9999 }, ["127.0.0.1", 9999]],
      [{ serverHost: "127.0.0.1" }, ["127.0.0.1", 5080]],
      [{ launchSettingsPath: fixture.launchPath, serverHost: "" }, ["localhost", 443]],
      [{ serverHost: "" }, ["127.0.0.1", 5080]],
    ]) {
      const result = await inspectPreflight({ ...runtimeOptions(root), ...overrides });
      const [probe] = result.checks.filter((item) => item.id.startsWith("port."));
      assert.deepEqual([probe.host, probe.port], expected);
    }
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("unified inspect requires stable Node 22 and 24 releases at the supported floors", async () => {
  const root = await createWorkspace();
  try {
    const fixture = await createLaunchFixture(root);
    for (const nodeVersion of [
      "22.23.1", "24.18.0", "22.23.2-rc.1", "24.19.0-nightly.1", "24.18.1+", "24.18.1\n",
    ]) {
      const result = await inspectPreflight({
        ...runtimeOptions(root),
        nodeVersion,
        launchSettingsPath: fixture.launchPath,
      });
      const runtimeCheck = result.checks.find((item) => item.id === "runtime.node");
      assert.equal(result.state, "needs_action", JSON.stringify(nodeVersion));
      assert.equal(runtimeCheck.status, "fail", JSON.stringify(nodeVersion));
      assert.equal(runtimeCheck.failure.rawCode, "unsupported_node_version");
    }
    for (const nodeVersion of ["22.23.2", "24.18.1", "24.18.1+local.1"]) {
      const result = await inspectPreflight({
        ...runtimeOptions(root),
        nodeVersion,
        launchSettingsPath: fixture.launchPath,
      });
      assert.equal(result.checks.find((item) => item.id === "runtime.node").status, "pass");
    }
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("preflight fails closed on non-object dependency JSON instead of reporting ready", async () => {
  const root = await createWorkspace();
  try {
    for (const [target, filename, source] of [
      ["server", "package.json", "null"],
      ["server", "package.json", "[]"],
      ["server", "package.json", "false"],
      ["project-peer", "package-lock.json", "null"],
      ["project-peer", "package-lock.json", "[]"],
    ]) {
      const destination = path.join(root, target, filename);
      const original = await readFile(destination, "utf8");
      try {
        await writeFile(destination, source);
        const result = await inspectPreflight(runtimeOptions(root));
        const dependency = result.dependencyTargets.find((item) => item.target === target);
        const checkId = `${target}.${filename === "package.json" ? "manifest" : "lockfile"}`;
        assert.equal(result.state, "needs_action", `${checkId}: ${source}`);
        assert.equal(dependency.ready, false, `${checkId}: ${source}`);
        assert.equal(dependency.repairable, false, `${checkId}: ${source}`);
        assert.equal(dependency.checks.find((item) => item.id === checkId).status, "fail");
      } finally {
        await writeFile(destination, original);
      }
    }
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("dependency repair refuses a JSON-null manifest without changing local state", async () => {
  const root = await createWorkspace();
  let repairCalls = 0;
  try {
    await writeFile(path.join(root, "server", "package.json"), "null");
    const result = await repairDependencies({
      ...runtimeOptions(root),
      confirmRepair: true,
      commandRunner: async (_executable, args) => {
        if (args.at(-1) === "--version") return { code: 0, stdout: "11.16.0" };
        repairCalls += 1;
        return { code: 0, stdout: "" };
      },
    });
    assert.equal(result.state, "needs_action");
    assert.equal(result.changed, false);
    assert.equal(result.mutatesLocalState, false);
    assert.equal(repairCalls, 0);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("missing ws is normalized to the frozen dependencies_not_ready action", async () => {
  const root = await createWorkspace({ peerInstalled: false });
  try {
    const result = await inspectPreflight(runtimeOptions(root));
    assert.equal(result.state, "needs_action");
    const missing = result.checks.find((item) => item.id === "project-peer.dependency.ws");
    assert.equal(missing.failure.kind, "dependencies_not_ready");
    assert.equal(missing.failure.action, "repair_dependencies");
    assert.equal(result.dependencyTargets.find((item) => item.target === "server").ready, true);
    assert.equal(result.dependencyTargets.find((item) => item.target === "project-peer").ready, false);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("bundled runtime inspect never resolves or executes npm and reports package discovery", async () => {
  const root = await createWorkspace();
  let calls = 0;
  try {
    const result = await inspectPreflight({
      ...runtimeOptions(root),
      runtimeKind: "bundled_package",
      commandRunner: async () => { calls += 1; throw new Error("must not execute"); },
    });
    assert.equal(result.state, "idle");
    assert.equal(result.runtimeStrategy.kind, "bundled_package");
    assert.equal(result.runtimeStrategy.npmCli, null);
    assert.equal(result.runtimeStrategy.bundledRuntime, "verified_by_package_discovery");
    assert.equal(result.checks.find((item) => item.id === "runtime.npm").status, "not_requested");
    assert.equal(calls, 0);
    const installed = await inspectPreflight({
      ...runtimeOptions(root),
      runtimeKind: "installed_package_runtime",
      commandRunner: async () => { calls += 1; throw new Error("must not execute"); },
    });
    assert.equal(installed.state, "idle");
    assert.equal(installed.runtimeStrategy.kind, "installed_package_runtime");
    assert.equal(installed.runtimeStrategy.npmCli, null);
    assert.equal(calls, 0);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("bundled runtime refuses dependency repair and never mutates a corrupt payload", async () => {
  const root = await createWorkspace({ peerInstalled: false });
  let calls = 0;
  try {
    const result = await repairDependencies({
      ...runtimeOptions(root),
      runtimeKind: "bundled_package",
      confirmRepair: true,
      commandRunner: async () => { calls += 1; throw new Error("must not execute"); },
    });
    assert.equal(result.state, "needs_action");
    assert.equal(result.changed, false);
    assert.equal(result.mutatesLocalState, false);
    assert.equal(result.failures[0].rawCode, "runtime_bundle_corrupt");
    assert.equal(calls, 0);
    await assert.rejects(() => readFile(path.join(root, ".teamforge-dependency-repair.lock")), { code: "ENOENT" });
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("dependency repair is a no-op when both locked installations are already ready", async () => {
  const root = await createWorkspace();
  let calls = 0;
  try {
    const result = await repairDependencies({
      ...runtimeOptions(root),
      confirmRepair: true,
      commandRunner: async (_executable, args) => {
        calls += 1;
        assert.deepEqual(args.slice(1), ["--version"]);
        return { code: 0, stdout: "11.16.0" };
      },
    });
    assert.equal(result.state, "idle");
    assert.equal(result.changed, false);
    assert.equal(result.mutatesLocalState, false);
    assert.equal(calls, 1, "only the read-only npm version probe should run");
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("explicit dependency repair runs locked npm ci only for the missing workspace and rechecks it", async () => {
  const root = await createWorkspace({ peerInstalled: false });
  const calls = [];
  try {
    const result = await repairDependencies({
      ...runtimeOptions(root),
      confirmRepair: true,
      commandRunner: async (executable, args, processOptions = {}) => {
        calls.push({ executable, args, cwd: processOptions.cwd });
        if (args.at(-1) === "--version") return { code: 0, stdout: "11.16.0" };
        await writeJson(path.join(processOptions.cwd, "node_modules", "ws", "package.json"), {
          name: "ws",
          version: "8.21.3",
        });
        return { code: 0, stdout: "" };
      },
    });
    assert.equal(result.state, "idle");
    assert.equal(result.changed, true);
    assert.equal(result.mutatesRemoteState, false);
    assert.deepEqual(result.repairs.map((item) => item.target), ["project-peer"]);
    assert.deepEqual(calls[1].args.slice(1), [
      "ci", "--ignore-scripts", "--no-audit", "--no-fund", "--workspaces=false",
    ]);
    await assert.rejects(
      () => readFile(path.join(root, ".teamforge-dependency-repair.lock")),
      { code: "ENOENT" },
    );
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("confirmed dependency repair refuses prerelease Node before touching the workspace", async () => {
  const root = await createWorkspace({ peerInstalled: false });
  const packagePath = path.join(root, "project-peer", "node_modules", "ws", "package.json");
  const lockPath = path.join(root, "package-lock.json");
  try {
    const before = await readFile(lockPath);
    const calls = [];
    const options = {
      ...runtimeOptions(root),
      confirmRepair: true,
      commandRunner: async (executable, args, processOptions = {}) => {
        calls.push(args.slice(1));
        if (args.at(-1) === "--version") return runtimeRunner(executable, args);
        assert.equal(processOptions.cwd, path.join(root, "project-peer"));
        await writeJson(packagePath, { name: "ws", version: "8.21.3" });
        return { code: 0, stdout: "" };
      },
    };
    const refused = await repairDependencies({ ...options, nodeVersion: "24.18.1-rc.1" });
    assert.equal(refused.state, "needs_action");
    assert.equal(refused.changed, false);
    assert.equal(refused.mutatesLocalState, false);
    assert.equal(refused.failures[0].rawCode, "unsupported_node_version");
    assert.deepEqual(refused.repairs, []);
    assert.deepEqual(calls, [["--version"]]);
    await assert.rejects(readFile(packagePath), { code: "ENOENT" });
    await assert.rejects(readFile(path.join(root, ".teamforge-dependency-repair.lock")), { code: "ENOENT" });
    assert.deepEqual(await readFile(lockPath), before);

    const allowed = await repairDependencies({ ...options, nodeVersion: "24.18.1+local.1" });
    assert.equal(allowed.state, "idle");
    assert.equal(allowed.changed, true);
    assert.equal(calls.filter(args => args[0] === "ci").length, 1);
    assert.deepEqual(await readFile(lockPath), before);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("dependency repair refuses to mutate while a configured TeamForge port is occupied", async () => {
  const root = await createWorkspace({ peerInstalled: false });
  let installCalled = false;
  try {
    const result = await repairDependencies({
      ...runtimeOptions(root),
      confirmRepair: true,
      commandRunner: async (_executable, args) => {
        if (args.at(-1) === "--version") return { code: 0, stdout: "11.16.0" };
        installCalled = true;
        return { code: 0, stdout: "" };
      },
      portProbe: async ({ host, port }) => port === 5080
        ? {
          id: `port.${host}:${port}`,
          status: "fail",
          message: "occupied",
          failure: {
            kind: "port_conflict",
            rawCode: "port_occupied_unverified",
            message: "occupied",
            recoverable: true,
            action: "inspect_port_owner",
          },
        }
        : passPortProbe({ host, port }),
    });
    assert.equal(result.state, "needs_action");
    assert.equal(result.changed, false);
    assert.equal(installCalled, false);
    assert.equal(result.failures[0].kind, "port_conflict");
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("real TCP probe reports an accepting listener as occupied without claiming ownership", async () => {
  const server = net.createServer();
  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  try {
    const address = server.address();
    const result = await probePort({ host: "127.0.0.1", port: address.port });
    assert.equal(result.status, "fail");
    assert.equal(result.state, "occupied_unverified");
    assert.equal(result.failure.kind, "port_conflict");
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
});

test("preflight CLI keeps paths absolute and requires explicit repair confirmation", () => {
  const parsed = parsePreflightArguments([
    "repair-dependencies",
    "--workspace-root", ".",
    "--server-port", "5080",
    "--seed-port", "0",
    "--confirm-repair",
  ]);
  assert.equal(parsed.command, "repair-dependencies");
  assert.equal(path.isAbsolute(parsed.options.workspaceRoot), true);
  assert.equal(parsed.options.confirmRepair, true);
  assert.throws(
    () => parsePreflightArguments(["inspect", "--confirm-repair"]),
    { code: "invalid_preflight_option" },
  );
});

test("preflight rejects whitespace-only seed port rather than selecting ephemeral port", () => {
  for (const raw of [" ", "\t", " \r\n "]) {
    assert.throws(
      () => parsePreflightArguments(["inspect", "--seed-port", raw]),
      { code: "invalid_preflight_option" },
      JSON.stringify(raw),
    );
  }
  assert.equal(parsePreflightArguments(["inspect", "--seed-port", "0"]).options.seedPort, 0);
  assert.equal(parsePreflightArguments(["inspect", "--seed-port", " 5081 "]).options.seedPort, 5081);
});


test("npm discovery accepts a canonical PATH symlink outside the Node installation", async (t) => {
  if (process.platform === "win32") return t.skip("Unix PATH symlink case");
  const root = await temporaryRoot();
  try {
    const { symlink } = await import("node:fs/promises");
    const cli = path.join(root, "lib", "node_modules", "npm", "bin", "npm-cli.js");
    const bin = path.join(root, "bin");
    await mkdir(path.dirname(cli), { recursive: true });
    await mkdir(bin);
    await writeFile(cli, "// fixture\n");
    await symlink(cli, path.join(bin, "npm"));
    assert.equal(await resolveNpmCli({ nodePath: path.join(root, "isolated", "deep", "node"), env: { PATH: bin } }), await realpath(cli));
    await writeFile(path.join(bin, "npm-wrapper"), "// unrelated\n");
    await rm(path.join(bin, "npm"));
    await symlink(path.join(bin, "npm-wrapper"), path.join(bin, "npm"));
    assert.equal(await resolveNpmCli({ nodePath: path.join(root, "isolated", "deep", "node"), env: { PATH: bin } }), "");
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});


test("npm discovery returns a valid existing CLI before reading unrelated PATH entries", async () => {
  const root = await temporaryRoot();
  try {
    const cli = path.join(root, "npm", "bin", "npm-cli.js");
    await mkdir(path.dirname(cli), { recursive: true });
    await writeFile(cli, "// fixture\n");
    let pathAccesses = 0;
    const env = { npm_execpath: cli };
    Object.defineProperty(env, "PATH", {
      get() { pathAccesses += 1; throw new Error("PATH scan should be unnecessary"); },
    });
    assert.equal(await resolveNpmCli({ nodePath: path.join(root, "isolated", "node"), env }), await realpath(cli));
    assert.equal(pathAccesses, 0);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("a stalled npm version probe reports an actionable check and continues preflight", async (t) => {
  const root = await createWorkspace();
  t.after(() => rm(root, { recursive: true, force: true }));
  const script = path.join(root, "slow-npm.cjs");
  await writeFile(script, 'process.on("SIGTERM", () => {}); setTimeout(() => console.log("11.16.0"), 400);');
  let actualProbeSignal;
  const result = await inspectPreflight({
    ...runtimeOptions(root),
    nodePath: process.execPath,
    npmCliPath: script,
    runtimeKind: "external_development",
    commandRunner: (executable, args, options) => {
      actualProbeSignal = options?.signal;
      // Use the real child/abort path with a short test budget; the fixture
      // exits on its own in the old version rather than hanging the suite.
      return runProcess(executable, args, options?.signal
        ? { ...options, signal: AbortSignal.timeout(75) }
        : options);
    },
  });
  assert.equal(result.state, "needs_action");
  assert.ok(actualProbeSignal instanceof AbortSignal);
  const npm = result.checks.find(({ id }) => id === "runtime.npm");
  assert.equal(npm.failure.rawCode, "npm_unavailable");
  assert.match(npm.message, /within five seconds/);
  assert.ok(result.checks.some(({ id }) => id === "port.127.0.0.1:5080"));
});

test("preflight CLI catches missing or malformed Unity package metadata before Host publication", async (t) => {
  const root = await createWorkspace();
  t.after(() => rm(root, { recursive: true, force: true }));
  const project = path.join(root, "Incomplete Unity Project");
  await mkdir(path.join(project, "Assets"), { recursive: true });
  await mkdir(path.join(project, "ProjectSettings"), { recursive: true });
  await writeFile(path.join(project, "ProjectSettings", "ProjectVersion.txt"),
    "m_EditorVersion: 6000.3.21f1\n");
  // Keep the assigned listener owned through all subprocess calls. Closing
  // it early lets a concurrent test reuse the port and change the CLI's result.
  const listener = net.createServer((socket) => socket.destroy());
  await new Promise((resolve, reject) => {
    listener.once("error", reject);
    listener.listen(0, "127.0.0.1", resolve);
  });
  const { port } = listener.address();
  t.after(() => new Promise((resolve) => listener.close(resolve)));
  const script = fileURLToPath(new URL("../src/preflight-cli.mjs", import.meta.url));
  const invoke = () => {
    const execution = spawnSync(process.execPath, [
      script, "inspect", "--workspace-root", root, "--project-root", project,
      "--server-port", String(port), "--timeout-ms", "100",
    ], {
      encoding: "utf8", timeout: 10_000,
      env: { ...process.env, TEAMFORGE_RUNTIME_KIND: "bundled_package" },
    });
    assert.ifError(execution.error);
    return { status: execution.status, result: JSON.parse(execution.stdout) };
  };
  function expectOnlyOwnedPortFailure(status, result) {
    assert.equal(status, 2, JSON.stringify(result.failures));
    assert.equal(result.state, "needs_action");
    assert.equal(result.mutatesLocalState, false);
    assert.deepEqual(result.failures.map(({ rawCode }) => rawCode), ["port_occupied_unverified"]);
    assert.equal(result.checks.find(({ id }) => id === `port.127.0.0.1:${port}`).state, "occupied_unverified");
  }
  async function expectPackageFailure(code, bom = false) {
    await assert.rejects(discoverProjectContent(project), { code });
    const { status, result } = invoke();
    assert.equal(status, 2, JSON.stringify(result.failures));
    assert.equal(result.state, "needs_action");
    assert.equal(result.mutatesLocalState, false);
    assert.equal(result.checks.find(({ id }) => id === "project.version").status, "pass");
    const check = result.checks.find(({ id }) => id === "project.packages");
    assert.equal(check.failure.rawCode, code);
    assert.equal(check.message.includes("Save it as UTF-8 without BOM"), bom);
  }
  await expectPackageFailure("required_packages_manifest_missing");
  await writeJson(path.join(project, "Packages", "manifest.json"), { dependencies: {} });
  await expectPackageFailure("required_packages_lock_missing");
  await writeFile(path.join(project, "Packages", "packages-lock.json"), "[");
  await expectPackageFailure("invalid_packages_lock");
  await writeFile(path.join(project, "Packages", "packages-lock.json"), '\uFEFF{"dependencies":{}}');
  await expectPackageFailure("invalid_packages_lock", true);
  await writeJson(path.join(project, "Packages", "packages-lock.json"), { dependencies: {} });
  await writeJson(path.join(project, "Packages", "manifest.json"), []);
  await expectPackageFailure("invalid_packages_manifest");
  await writeFile(path.join(project, "Packages", "manifest.json"), '\uFEFF{"dependencies":{}}');
  await expectPackageFailure("invalid_packages_manifest", true);
  await writeJson(path.join(project, "Packages", "manifest.json"), { dependencies: {} });
  const { status, result } = invoke();
  expectOnlyOwnedPortFailure(status, result);
  assert.equal(result.checks.find(({ id }) => id === "project.packages").status, "pass");

  // The quick-inspection boundary is inclusive and is not a publication limit.
  const lockPath = path.join(project, "Packages", "packages-lock.json");
  const makeLock = (size) => {
    const empty = JSON.stringify({ dependencies: {}, padding: "" });
    return JSON.stringify({ dependencies: {}, padding: "x".repeat(size - Buffer.byteLength(empty)) });
  };
  const limit = 256 * 1024;
  await writeFile(lockPath, makeLock(limit));
  assert.equal(invoke().result.checks.find(({ id }) => id === "project.packages").status, "pass");
  await writeFile(lockPath, makeLock(limit + 1));
  const large = invoke();
  expectOnlyOwnedPortFailure(large.status, large.result);
  const check = large.result.checks.find(({ id }) => id === "project.packages");
  assert.equal(check.status, "not_requested");
  assert.equal(check.state, "shape_deferred");
  await discoverProjectContent(project);
  await writeJson(path.join(project, "Packages", "manifest.json"), []);
  await expectPackageFailure("invalid_packages_manifest");
});

test("Host and preflight diagnose only a repairable leading package JSON BOM without changing bytes", async (t) => {
  const root = await createWorkspace();
  t.after(() => rm(root, { recursive: true, force: true }));
  const { projectRoot, launchPath } = await createLaunchFixture(root);
  await mkdir(path.join(projectRoot, "Assets"));
  const bom = Buffer.from("\uFEFF");
  const object = Buffer.from('{"dependencies":{},"note":"한글\uFEFF"}\r\n');
  for (const [name, code] of [["manifest.json", "invalid_packages_manifest"], ["packages-lock.json", "invalid_packages_lock"]]) {
    const file = path.join(projectRoot, "Packages", name);
    for (const [bytes, expected] of [
      [Buffer.concat([bom, object]), "bom"],
      [Buffer.concat([bom, bom, object]), "invalid"],
      [Buffer.from('\uFEFF{"private-fixture":'), "invalid"],
      [Buffer.from("\uFEFF[]"), "invalid"],
      [Buffer.from("\uFEFFnull"), "invalid"],
      [Buffer.concat([bom, Buffer.from('{"x":"'), Buffer.from([0xff]), Buffer.from('"}')]), "invalid"],
      [object, "pass"],
    ]) {
      await writeFile(file, bytes);
      const result = await inspectPreflight({ ...runtimeOptions(root), launchSettingsPath: launchPath });
      const check = result.checks.find(({ id }) => id === "project.packages");
      if (expected === "pass") {
        assert.equal(check.status, "pass");
        await discoverProjectContent(projectRoot);
      } else {
        assert.equal(check.failure.rawCode, code);
        const advice = "Save it as UTF-8 without BOM";
        assert.equal(check.message.includes(advice), expected === "bom");
        assert.ok(check.message.includes("Packages/" + name));
        assert.ok(!check.message.includes("private-fixture"));
        await assert.rejects(discoverProjectContent(projectRoot), (error) =>
          error.code === code && error.message.includes(advice) === (expected === "bom") &&
          !error.message.includes("private-fixture") &&
          (expected === "bom" || error.message === "Packages/" + name + " is not valid JSON."));
      }
      assert.deepEqual(await readFile(file), bytes);
    }
  }
});
