import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { configFromEnv, DEFAULTS, normalizeHttpPath, profileFromEnv } from "../src/config.mjs";
import { LegacyPhase4Compatible, PROFILE_NAME } from "../src/policy-profile.mjs";

test("LegacyPhase4Compatible freezes every Phase 4 server default", () => {
  assert.equal(LegacyPhase4Compatible.name, PROFILE_NAME);
  assert.deepEqual({ ...LegacyPhase4Compatible.connectionPolicy }, DEFAULTS);
  assert(Object.isFrozen(LegacyPhase4Compatible));
  assert(Object.isFrozen(LegacyPhase4Compatible.connectionPolicy));
});

test("environment resolution preserves the legacy config surface and keeps credentials outside policy", () => {
  const env = {
    TEAMFORGE_HOST: " 0.0.0.0 ",
    TEAMFORGE_PORT: "5099",
    TEAMFORGE_WS_PATH: "/custom-ws/",
    TEAMFORGE_LOCK_LEASE_MS: "22000",
    TEAMFORGE_AUTH_TOKEN: "sentinel-secret",
  };
  const profile = profileFromEnv(env);
  const config = configFromEnv(env);

  assert.equal(profile.name, PROFILE_NAME);
  assert.equal(profile.connectionPolicy.host, "0.0.0.0");
  assert.equal(profile.connectionPolicy.port, 5099);
  assert.equal(profile.connectionPolicy.wsPath, "/custom-ws");
  assert.equal(profile.connectionPolicy.lockLeaseMilliseconds, 22_000);
  assert.equal("authToken" in profile.connectionPolicy, false);
  assert.deepEqual(
    { ...config, authToken: undefined },
    { ...profile.connectionPolicy, authToken: undefined },
  );
  assert.equal(config.authToken, "sentinel-secret");
});


test("whitespace-only port configuration fails instead of selecting an ephemeral port", () => {
  assert.throws(
    () => configFromEnv({ TEAMFORGE_PORT: "  \t  " }),
    /TEAMFORGE_PORT must be an integer between 0 and 65535/,
  );
  assert.equal(configFromEnv({ TEAMFORGE_PORT: "0" }).port, 0, "explicit port 0 remains supported");
  assert.equal(configFromEnv({ TEAMFORGE_PORT: " 5099 " }).port, 5099);
});

test("server numeric settings reject fractions rounded to otherwise valid integers", () => {
  for (const [setting, text] of [
    ["TEAMFORGE_PORT", "1e-400"],
    ["TEAMFORGE_PORT", "5099.0000000000001"],
    ["TEAMFORGE_MAX_MESSAGE_BYTES", "1048576.0000000000000001"],
  ]) {
    assert.throws(() => configFromEnv({ [setting]: text }), new RegExp(setting + " must be an integer"), text);
  }
  for (const [text, expected] of [
    ["0", 0], ["0e-400", 0], ["5000.000", 5000], ["5.099e3", 5099], ["0x13eb", 5099],
  ]) {
    assert.equal(configFromEnv({ TEAMFORGE_PORT: text }).port, expected, text);
  }
});

test("standalone Server permits exact zero but refuses fractional underflow before listening", { timeout: 15_000 }, async () => {
  const executable = fileURLToPath(new URL("../src/index.mjs", import.meta.url));
  for (const setting of ["1e-400", "0e-400"]) {
    const env = { TEAMFORGE_HOST: "127.0.0.1", TEAMFORGE_PORT: setting };
    if (process.platform === "win32" && process.env.SystemRoot) env.SystemRoot = process.env.SystemRoot;
    const child = spawn(process.execPath, [executable], { env, stdio: ["ignore", "pipe", "pipe"] });
    const closed = once(child, "close");
    let stdout = "", stderr = "", timeout;
    const ready = new Promise((resolve) => {
      child.stdout.setEncoding("utf8").on("data", (data) => {
        stdout += data;
        const url = /^Health: (http:\/\/127\.0\.0\.1:[0-9]+\/health)\r?$/m.exec(stdout)?.[1];
        if (url) resolve({ url });
      });
    });
    child.stderr.setEncoding("utf8").on("data", (data) => { stderr += data; });
    try {
      const outcome = await Promise.race([
        ready,
        closed.then(([code, signal]) => ({ code, signal })),
        new Promise((_, reject) => {
          timeout = setTimeout(() => reject(new Error("Server fixture did not listen or exit in time.")), 5000);
        }),
      ]);
      if (setting === "1e-400") {
        assert.deepEqual(outcome, { code: 1, signal: null });
        assert.match(stderr, /TEAMFORGE_PORT must be an integer/);
        assert.doesNotMatch(stdout, /Health:/);
      } else {
        assert.ok(outcome.url, stderr);
        assert.notEqual(new URL(outcome.url).port, "0");
        const response = await fetch(outcome.url, { signal: AbortSignal.timeout(2000) });
        assert.equal(response.status, 200);
        assert.equal((await response.json()).status, "ok");
      }
    } finally {
      clearTimeout(timeout);
      if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
      await closed.catch(() => {});
    }
  }
});

test("server endpoint configuration rejects paths rewritten by its request router", () => {
  for (const value of [
    "/a/../ws", "/a/./ws", "/a/%2E%2E/ws", "/a/%2e/ws",
    "/a\\\\ws", "/ws with space", "/a/\\tws", "/a/é",
  ]) {
    assert.throws(() => normalizeHttpPath(value, "/ws"),
      /Endpoint paths must not be rewritten by URL parsing/, JSON.stringify(value));
  }
  for (const [value, expected] of [
    ["/ws", "/ws"], ["/ws/", "/ws"], ["health", "/health"],
    ["/a//b", "/a//b"], ["/a/%2F/b", "/a/%2F/b"],
  ]) {
    assert.equal(normalizeHttpPath(value, "/ws"), expected, JSON.stringify(value));
    assert.equal(new URL(expected, "http://teamforge.invalid").pathname, expected);
  }
});

test("Editor-bound message budgets cannot exceed the Unity Editor receive limit (#658)", async () => {
  const { readFile } = await import("node:fs/promises");
  const { configFromEnv } = await import("../src/config.mjs");
  const { createTeamForgeServer } = await import("../src/teamforge-server.mjs");
  const policy = await import("../src/policy-profile.mjs");
  // The constant must track the actual Unity transport, not a guess.
  const transport = await readFile(new URL(
    "../../unity-package/com.eunsung.teamforge/Editor/Transport/ClientWebSocketTransport.cs", import.meta.url), "utf8");
  const match = /MaximumReceivedMessageBytes\s*=\s*(\d+)\s*\*\s*(\d+)\s*;/u.exec(transport);
  assert.ok(match, "Unity transport receive limit must stay a literal product");
  assert.equal(Number(match[1]) * Number(match[2]), policy.UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES);

  const limit = policy.UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES;
  for (const [env, option] of [
    ["TEAMFORGE_MAX_MESSAGE_BYTES", "maxMessageBytes"],
    ["TEAMFORGE_MAX_HIERARCHY_SNAPSHOT_BYTES", "maxHierarchySnapshotBytes"],
    ["TEAMFORGE_MAX_SNAPSHOT_BYTES", "maxSnapshotBytes"],
  ]) {
    assert.equal(configFromEnv({ [env]: String(limit) })[option], limit, "the exact limit is accepted");
    assert.throws(
      () => configFromEnv({ [env]: String(limit + 1) }),
      new RegExp(`${env}.*${limit} bytes.*Unity Editors.*lower byte budget`, "u"),
    );
    const minimum = env === "TEAMFORGE_MAX_MESSAGE_BYTES" ? 1_024 : 16_384;
    for (const invalid of ["1", "1.5", "not a number", " \t"]) {
      assert.throws(() => configFromEnv({ [env]: invalid }),
        new RegExp(`${env} must be an integer between ${minimum} and ${limit}`, "u"));
    }
    assert.throws(() => createTeamForgeServer({ [option]: 4 * limit, logger: { info() {}, warn() {}, error() {} } }),
      new RegExp(`${option}.*Unity Editors`));
  }
  assert.equal(configFromEnv({ TEAMFORGE_MAX_MESSAGE_BYTES: "" }).maxMessageBytes, DEFAULTS.maxMessageBytes);
  let reads = 0;
  const numericSetting = { valueOf: () => ++reads === 1 ? limit : limit + 1 };
  assert.equal(profileFromEnv({ TEAMFORGE_MAX_MESSAGE_BYTES: numericSetting }).connectionPolicy.maxMessageBytes, limit);
  assert.equal(reads, 1, "a programmatic numeric setting is resolved once");
  // The send buffer is not a per-message budget and keeps its own range.
  assert.equal(configFromEnv({ TEAMFORGE_MAX_BUFFERED_BYTES: String(4 * limit) }).maxBufferedBytes, 4 * limit);
});

test("one snapshot message is bounded by both its own budget and the wire budget (#658)", async () => {
  const { createTeamForgeServer } = await import("../src/teamforge-server.mjs");
  const policy = await import("../src/policy-profile.mjs");
  const limit = policy.UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES;
  // Individually legal, jointly wider than the single frame the server sends.
  const config = configFromEnv({
    TEAMFORGE_MAX_MESSAGE_BYTES: "65536",
    TEAMFORGE_MAX_HIERARCHY_SNAPSHOT_BYTES: String(limit),
  });
  assert.equal(config.maxHierarchySnapshotBytes, limit, "the per-kind budget itself stays as configured");
  assert.equal(policy.effectiveSnapshotBudget(config, "maxHierarchySnapshotBytes"), 65_536);
  assert.equal(policy.effectiveSnapshotBudget(config, "maxSnapshotBytes"), 65_536);

  const warnings = policy.budgetAlignmentWarnings(config);
  assert.equal(warnings.length, 2);
  assert.match(warnings[0], /maxHierarchySnapshotBytes \(1048576\) is above maxMessageBytes \(65536\)/u);
  assert.match(warnings[0], /effective limit is 65536 bytes/u);
  assert.match(warnings[0], new RegExp(`${limit}-byte Unity Editor receive limit`, "u"));

  // A config that omits one side is bounded by the value that is present.
  assert.equal(policy.effectiveSnapshotBudget({ maxSnapshotBytes: 4_096 }, "maxSnapshotBytes"), 4_096);
  assert.equal(policy.effectiveSnapshotBudget({ maxMessageBytes: 2_048 }, "maxSnapshotBytes"), 2_048);
  assert.deepEqual(policy.budgetAlignmentWarnings({
    maxMessageBytes: limit, maxHierarchySnapshotBytes: limit, maxSnapshotBytes: 921_600,
  }), [], "the defaults are already aligned");

  // The server reports the misalignment at startup instead of failing later.
  const warningsSeen = [];
  const server = createTeamForgeServer({
    maxMessageBytes: 65_536, maxHierarchySnapshotBytes: limit,
    logger: { info() {}, warn: (message) => warningsSeen.push(message), error() {} },
  });
  assert.equal(server.config.maxMessageBytes, 65_536);
  assert.equal(warningsSeen.length, 2, JSON.stringify(warningsSeen));
});

test("the inbound read budget is separate from the Editor receive limit (#658)", async () => {
  const { createTeamForgeServer } = await import("../src/teamforge-server.mjs");
  const policy = await import("../src/policy-profile.mjs");
  const limit = policy.UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES;
  assert.equal(DEFAULTS.maxInboundMessageBytes, DEFAULTS.maxMessageBytes);
  assert.equal(configFromEnv({}).maxInboundMessageBytes, limit);
  // Legacy behaviour: an unset inbound budget follows maxMessageBytes.
  assert.equal(configFromEnv({ TEAMFORGE_MAX_MESSAGE_BYTES: "65536" }).maxInboundMessageBytes, 65_536);
  // An operator may read larger client messages without widening what an
  // Editor must receive.
  const raised = configFromEnv({
    TEAMFORGE_MAX_MESSAGE_BYTES: "65536",
    TEAMFORGE_MAX_INBOUND_MESSAGE_BYTES: String(4 * limit),
  });
  assert.equal(raised.maxInboundMessageBytes, 4 * limit);
  assert.equal(raised.maxMessageBytes, 65_536);
  assert.equal(policy.inboundMessageBudget(raised), 4 * limit);
  assert.equal(policy.inboundMessageBudget({ maxMessageBytes: 2_048 }), 2_048);

  for (const invalid of [String(policy.MAX_INBOUND_MESSAGE_BYTES + 1), "1", "1.5", "not a number", " \t"]) {
    assert.throws(() => configFromEnv({ TEAMFORGE_MAX_INBOUND_MESSAGE_BYTES: invalid }),
      new RegExp(`TEAMFORGE_MAX_INBOUND_MESSAGE_BYTES must be an integer between 1024 and ${policy.MAX_INBOUND_MESSAGE_BYTES}`, "u"));
  }
  assert.throws(
    () => createTeamForgeServer({ maxInboundMessageBytes: policy.MAX_INBOUND_MESSAGE_BYTES + 1,
      logger: { info() {}, warn() {}, error() {} } }),
    new RegExp(`maxInboundMessageBytes .* between 1024 and ${policy.MAX_INBOUND_MESSAGE_BYTES}`, "u"),
  );
});
