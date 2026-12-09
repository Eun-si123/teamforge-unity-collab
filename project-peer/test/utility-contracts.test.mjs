// Characterization of the shared Project Peer utility contracts (#750).
//
// These tests pin what the consolidated seams already did before they were
// shared: the exact own-key-set question, each trust boundary's own error
// contract, and the CLI entry seam. They are regression evidence for a
// structural change, not a new behavior request.
import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { randomUUID } from "node:crypto";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import test from "node:test";
import {
  createBootstrapInvite,
  parseSessionJoinCode,
  validateBootstrapInvite,
  validateStrictProjectInvite,
} from "../src/bootstrap-invite.mjs";
import { isCliEntry } from "../src/cli-entry.mjs";
import { hasExactOwnKeys } from "../src/exact-keys.mjs";
import { GUEST_TRUST_FORMAT, validateGuestTrustPin } from "../src/guest-trust.mjs";
import { createInvite } from "../src/invite.mjs";
import { generateIdentity } from "../src/identity.mjs";
import { isWindowsProjectIdentityCompatibilityFence } from "../src/project-identity-lock.mjs";

const runProcess = promisify(execFile);
const inviteFieldRejection = { message: "Invite contains missing or unsupported fields." };

test("the exact own-key predicate keeps the shared key-set contract", () => {
  const expected = ["b", "a"];
  assert.equal(hasExactOwnKeys({ b: 1, a: 2 }, expected), true);
  assert.equal(hasExactOwnKeys({ a: 2, b: 1 }, expected), true);
  assert.equal(hasExactOwnKeys({ a: 2, b: 1, c: 3 }, expected), false);
  assert.equal(hasExactOwnKeys({ a: 2 }, expected), false);
  assert.equal(hasExactOwnKeys([2, 1], expected), false);
  assert.equal(hasExactOwnKeys(null, expected), false);
  assert.equal(hasExactOwnKeys(undefined, expected), false);
  assert.equal(hasExactOwnKeys("ab", expected), false);
  assert.equal(hasExactOwnKeys(new Map([["a", 1], ["b", 2]]), expected), false);

  // Inherited properties are not own keys. An own "__proto__" key is one, because
  // a signed or hashed record must not silently lose it.
  const inherited = Object.create({ c: 3 });
  inherited.a = 1;
  inherited.b = 2;
  assert.equal(hasExactOwnKeys(inherited, expected), true);
  const withOwnProto = JSON.parse('{"__proto__":0,"a":1,"b":2}');
  assert.equal(hasExactOwnKeys(withOwnProto, expected), false);
  assert.equal(hasExactOwnKeys(withOwnProto, ["__proto__", "a", "b"]), true);
});

test("Guest trust pins keep the exact stored-field contract", () => {
  const pin = {
    approvedAtUnixMs: 1_700_000_000_000,
    format: GUEST_TRUST_FORMAT,
    ownerKeyId: "a".repeat(64),
    projectUuid: randomUUID(),
    publisherKeyId: "b".repeat(64),
    schemaVersion: 1,
  };
  const rejection = {
    code: "invalid_guest_trust_record",
    message: "Stored Guest Publisher trust is invalid.",
  };
  assert.equal(validateGuestTrustPin(pin), pin);
  assert.throws(() => validateGuestTrustPin({ ...pin, extra: true }), rejection);
  const { publisherKeyId: _omitted, ...missingField } = pin;
  assert.throws(() => validateGuestTrustPin(missingField), rejection);
  assert.throws(() => validateGuestTrustPin([pin]), rejection);
  assert.throws(() => validateGuestTrustPin(null), rejection);
  // Field formats stay this module's contract rather than the shared key question.
  assert.throws(() => validateGuestTrustPin({ ...pin, schemaVersion: 2 }), rejection);
  assert.throws(() => validateGuestTrustPin({ ...pin, projectUuid: pin.projectUuid.toUpperCase() }), rejection);
});

test("the Project identity fence accepts only the exact fence record", () => {
  const fence = {
    schemaVersion: 2,
    kind: "teamforge-project-identity-lock-fence",
    mechanism: "windows-named-pipe",
  };
  assert.equal(isWindowsProjectIdentityCompatibilityFence(fence), true);
  assert.equal(isWindowsProjectIdentityCompatibilityFence({ ...fence, extra: 1 }), false);
  const { mechanism: _omitted, ...missingField } = fence;
  assert.equal(isWindowsProjectIdentityCompatibilityFence(missingField), false);
  assert.equal(isWindowsProjectIdentityCompatibilityFence([fence]), false);
  assert.equal(isWindowsProjectIdentityCompatibilityFence(null), false);
  // The fence values themselves remain this module's contract.
  assert.equal(isWindowsProjectIdentityCompatibilityFence({ ...fence, kind: "other" }), false);
  assert.equal(isWindowsProjectIdentityCompatibilityFence({ ...fence, schemaVersion: 1 }), false);
});

test("invite field rejection keeps each protocol's error code and message", () => {
  const owner = generateIdentity("Owner");
  const projectUuid = randomUUID();
  const projectInvite = createInvite({
    serverAddress: "https://teamforge.example.com/base",
    realtimePath: "ws",
    projectId: "highway-95",
    projectUuid,
    sessionId: "artists",
    ownerIdentity: owner,
  });
  const sessionJoinCode = `TF1.${Buffer.from(JSON.stringify({
    format: "teamforge-join-v1",
    serverAddress: "https://teamforge.example.com/base",
    realtimePath: "ws",
    projectId: "highway-95",
    sessionId: "artists",
    projectUuid,
    productVersion: "0.5.1",
    hostDisplayName: "Host",
    createdUtc: "2026-08-14T07:30:00.000Z",
    sceneBaseline: { scenePath: "Assets/Scenes/Main.unity", sceneGuid: "1".repeat(32), sha256: "2".repeat(64) },
  }), "utf8").toString("base64url")}`;

  assert.throws(
    () => validateStrictProjectInvite({ ...projectInvite, ownerSignature: undefined, extra: true }),
    { code: "invalid_invite", ...inviteFieldRejection },
  );

  const envelope = createBootstrapInvite({ projectInvite, sessionJoinCode, ownerIdentity: owner });
  assert.throws(
    () => validateBootstrapInvite({ ...envelope, extra: true }),
    { code: "invalid_bootstrap_invite", ...inviteFieldRejection },
  );

  const decoded = parseSessionJoinCode(sessionJoinCode);
  const nestedExtra = `TF1.${Buffer.from(JSON.stringify({
    ...decoded,
    sceneBaseline: { ...decoded.sceneBaseline, extra: true },
  }), "utf8").toString("base64url")}`;
  assert.throws(() => parseSessionJoinCode(nestedExtra), { code: "invalid_join_code", ...inviteFieldRejection });
});

test("the CLI entry seam starts a bridge only for its own script path", () => {
  const entryUrl = new URL("../src/preflight-cli.mjs", import.meta.url).href;
  const entryPath = fileURLToPath(entryUrl);
  assert.equal(isCliEntry(entryUrl, ["node", entryPath]), true);
  assert.equal(isCliEntry(entryUrl, ["node", path.relative(process.cwd(), entryPath)]), true);
  assert.equal(isCliEntry(entryUrl, ["node", entryPath, "--workspace-root", "."]), true);
  assert.equal(isCliEntry(entryUrl, ["node", fileURLToPath(new URL("../src/cli.mjs", import.meta.url))]), false);
  assert.equal(isCliEntry(entryUrl, []), false);
  assert.equal(isCliEntry(entryUrl, ["node"]), false);
});

test("executing a bridge script still reaches its CLI", { timeout: 30_000 }, async () => {
  const entryPath = fileURLToPath(new URL("../src/preflight-cli.mjs", import.meta.url));
  await assert.rejects(runProcess(process.execPath, [entryPath]), (error) => {
    assert.equal(error.code, 2);
    const output = JSON.parse(error.stdout);
    assert.equal(output.operation, "preflight");
    assert.equal(output.state, "failed");
    return true;
  });
});

test("importing a bridge module keeps it inert", { timeout: 60_000 }, async () => {
  for (const moduleName of ["preflight-cli", "guest-orchestrator-cli", "host-orchestrator-cli"]) {
    const moduleUrl = new URL(`../src/${moduleName}.mjs`, import.meta.url).href;
    const { stdout } = await runProcess(process.execPath, [
      "--input-type=module",
      "-e",
      `await import(${JSON.stringify(moduleUrl)}); process.stdout.write("imported\\n");`,
    ]);
    assert.equal(stdout, "imported\n", `${moduleName} produced output when imported`);
  }
});
