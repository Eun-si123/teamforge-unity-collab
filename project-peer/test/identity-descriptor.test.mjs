import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import path from "node:path";
import { randomUUID } from "node:crypto";
import {
  baselinePayload,
  calculateDescriptorHash,
  createDescriptor,
  createOwnerProof,
  ownerProofPayload,
  verifyOwnerProof,
  validateDescriptor,
} from "../src/descriptor.mjs";
import { createInvite, validateInvite } from "../src/invite.mjs";
import { generateIdentity, loadIdentity, saveIdentity, signText } from "../src/identity.mjs";
import { sha256 } from "../src/hash.mjs";
import { validateLaunchSettings } from "../src/launch-settings.mjs";
import { cleanup, temporaryRoot } from "./helpers.mjs";

const goldenCompatibility = JSON.parse(await readFile(new URL(
  "../../unity-package/com.eunsung.teamforge/Tests/Fixtures/teamforge-compatibility-v1.json",
  import.meta.url,
), "utf8"));

test("WP1 shared golden fixture validates Descriptor canonical bytes and signed Project Invite", () => {
  const descriptor = goldenCompatibility.descriptor;
  assert.equal(baselinePayload(descriptor), goldenCompatibility.canonicalPayload);
  assert.equal(calculateDescriptorHash(descriptor), descriptor.descriptorHash);
  assert.equal(validateDescriptor(descriptor), descriptor);
  assert.equal(validateInvite(goldenCompatibility.invite), goldenCompatibility.invite);
  assert.equal(goldenCompatibility.invite.projectUuid, descriptor.projectUuid);
  assert.equal(goldenCompatibility.invite.ownerKeyId, descriptor.ownerKeyId);
});

test("Project Peer uses the shared published Baseline revision bounds for new descriptors", () => {
  const rows = goldenCompatibility.publishedBaselineRevisionCases;
  assert.equal(rows.length, 6);
  const owner = generateIdentity("Revision fixture");
  const input = {
    projectId: "golden-project",
    projectUuid: goldenCompatibility.descriptor.projectUuid,
    manifestHash: goldenCompatibility.descriptor.manifestHash,
    unityVersion: goldenCompatibility.descriptor.unityVersion,
    ownerIdentity: owner,
  };
  for (const { id, revision, accepted } of rows) {
    const baselineRevision = Number(revision);
    const create = () => createDescriptor({ ...input, baselineRevision });
    if (accepted) assert.equal(create().baselineRevision, baselineRevision, id);
    else assert.throws(create, { code: "invalid_descriptor" }, id);
  }
});

test("Project Peer launch uses the shared Project UUID contract", () => {
  const cases = goldenCompatibility.launchProjectUuidCases;
  assert.equal(cases.length, 12);
  const settings = {
    schemaVersion: 1, serverAddress: "https://teamforge.example.com", coordinatorListenHost: "127.0.0.1",
    realtimePath: "ws", projectId: "golden-project", sessionId: "golden-session",
    sourceProjectRelativePath: "", projectDescriptorRelativePath: "",
    managedProjectsRelativePath: "TeamForgeProjects",
    realtimeProtocolVersion: 1, transferProtocolVersion: 1, manifestSchemaVersion: 1,
    authenticationTokenEnvironmentVariable: "TEAMFORGE_AUTH_TOKEN",
    ownerKeyEnvironmentVariable: "TEAMFORGE_OWNER_PRIVATE_KEY", allowCurrentProjectAsSeedSource: false,
  };
  for (const { id, projectUuid, accepted } of cases) {
    const input = { ...settings, projectUuid };
    if (accepted) assert.equal(validateLaunchSettings(input), input, id);
    else assert.throws(() => validateLaunchSettings(input), { code: "invalid_launch_settings" }, id);
  }
});

test("Ed25519 Owner and authorized Publisher produce a server-compatible signed descriptor", () => {
  const owner = generateIdentity("Owner");
  const publisher = generateIdentity("Publisher");
  const projectUuid = randomUUID();
  const descriptor = createDescriptor({
    projectId: "signed-project",
    projectUuid,
    baselineRevision: 3,
    manifestHash: "a".repeat(64),
    unityVersion: "6000.3.21f1",
    ownerIdentity: owner,
    publisherIdentity: publisher,
  });
  assert.equal(validateDescriptor(descriptor), descriptor);
  const fixtureHash = sha256(Buffer.from(baselinePayload(descriptor), "utf8"));
  assert.equal(descriptor.descriptorHash, fixtureHash);
  assert.equal(calculateDescriptorHash(descriptor), fixtureHash);
  assert.equal(descriptor.ownerPublicKey, owner.publicKey);
  assert.equal(descriptor.publisherPublicKey, publisher.publicKey);
  assert.notEqual(descriptor.publisherAuthorization, "");

  const tampered = { ...descriptor, baselineRevision: 4 };
  assert.throws(() => validateDescriptor(tampered));
});

test("a delegated publisher and its descriptor use the same canonical Project UUID", () => {
  const owner = generateIdentity("Owner");
  const publisher = generateIdentity("Publisher");
  const lower = "123e4567-e89b-72d3-a456-426614174000";
  const input = { projectId: "signed-project", projectUuid: lower, baselineRevision: 1,
    manifestHash: "a".repeat(64), unityVersion: "6000.3.21f1", ownerIdentity: owner,
    publisherIdentity: publisher };
  const canonical = createDescriptor(input);
  const provided = createDescriptor({ ...input, projectUuid: lower.toUpperCase(),
    publisherAuthorization: canonical.publisherAuthorization });
  assert.deepEqual(provided, canonical, "Using preapproved canonical authorization remains unchanged.");
  assert.deepEqual(createDescriptor({ ...input, projectUuid: lower.toUpperCase() }), canonical);
  assert.throws(() => createDescriptor({ ...input,
    publisherAuthorization: createDescriptor({ ...input, publisherIdentity: generateIdentity("Other") }).publisherAuthorization,
  }), { code: "invalid_publisher_authorization" });
});

test("signed descriptor text fields enforce raw length even when padded with spaces", () => {
  const owner = generateIdentity("Owner");
  const descriptor = createDescriptor({
    projectId: "bounded-project",
    projectUuid: randomUUID(),
    baselineRevision: 1,
    manifestHash: "c".repeat(64),
    unityVersion: "6000.3.21f1",
    ownerIdentity: owner,
  });
  for (const [field, maximumLength] of [["projectId", 128], ["unityVersion", 64]]) {
    const signed = (value) => {
      const candidate = { ...descriptor, [field]: value };
      candidate.baselineSignature = signText(owner, baselinePayload(candidate));
      candidate.descriptorHash = calculateDescriptorHash(candidate);
      return candidate;
    };
    const allowed = signed(descriptor[field].padEnd(maximumLength, " "));
    assert.equal(validateDescriptor(allowed), allowed);
    const oversized = signed(descriptor[field].padEnd(maximumLength + 1, " "));
    assert.throws(() => validateDescriptor(oversized), { code: "invalid_descriptor" });
  }
});

test("Owner proof binds connection, endpoint, token, and baseline", () => {
  const owner = generateIdentity();
  const context = {
    projectId: "proof-project",
    projectUuid: randomUUID(),
    connectionId: randomUUID(),
    baselineRevision: 2,
    manifestHash: "b".repeat(64),
    endpoint: "http://127.0.0.1:5091/teamforge-transfer/v1",
    transferToken: "one-time-token-value-123456",
  };
  assert.equal(
    ownerProofPayload(context),
    [
      "teamforge-owner-proof-v1", context.projectId, context.projectUuid, context.connectionId,
      "2", context.manifestHash, context.endpoint, context.transferToken,
    ].join("\n"),
  );
  const signature = createOwnerProof(owner, context);
  assert.equal(verifyOwnerProof(owner.publicKey, context, signature), true);
  assert.equal(verifyOwnerProof(owner.publicKey, { ...context, connectionId: randomUUID() }, signature), false);
  assert.equal(verifyOwnerProof(owner.publicKey, { ...context, transferToken: "different-token-value" }, signature), false);
});

test("signed invite schema is stable and tampering is rejected", () => {
  const owner = generateIdentity();
  const invite = createInvite({
    serverAddress: "https://teamforge.example.com/base",
    realtimePath: "ws",
    projectId: "invite-project",
    projectUuid: randomUUID(),
    sessionId: "artists",
    ownerIdentity: owner,
  });
  assert.deepEqual(Object.keys(invite).sort(), [
    "format", "ownerKeyId", "ownerPublicKey", "ownerSignature", "projectId", "projectUuid",
    "realtimePath", "serverAddress", "sessionId",
  ]);
  assert.equal(validateInvite(invite), invite);
  assert.throws(() => validateInvite({ ...invite, sessionId: "other" }));
});

test("identity save is private best-effort and never overwrites an Owner key", async () => {
  const root = await temporaryRoot();
  try {
    const destination = path.join(root, "private", "owner.json");
    const first = generateIdentity("First");
    const second = generateIdentity("Second");
    await saveIdentity(destination, first);
    assert.equal((await loadIdentity(destination)).keyId, first.keyId);
    await assert.rejects(() => saveIdentity(destination, second), { code: "identity_exists" });
    assert.equal((await loadIdentity(destination)).keyId, first.keyId);
  } finally {
    await cleanup(root);
  }
});
