import assert from "node:assert/strict";
import fs from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { PassThrough } from "node:stream";
import { runGuestBridge } from "../src/guest-orchestrator-cli.mjs";
import { execFile, spawn } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import filesystem from "node:fs/promises";
import { mkdirSync, readdirSync, writeFileSync } from "node:fs";
import { EventEmitter, once } from "node:events";
import { createServer } from "node:http";
import test from "node:test";
import {
  access,
  cp,
  mkdir,
  readFile,
  readdir,
  realpath,
  rm,
  stat,
  writeFile,
} from "node:fs/promises";
import path from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { createBootstrapInvite } from "../src/bootstrap-invite.mjs";
import { CoordinatorClient, descriptorCoordinatorFields } from "../src/coordinator-client.mjs";
import { DirectTransferClient } from "../src/direct-transfer-client.mjs";
import { DirectTransferServer, createTransferToken } from "../src/direct-transfer-server.mjs";
import { guestErrorInfo, TeamForgeGuestOrchestrator } from "../src/guest-orchestrator.mjs";
import { sha256 } from "../src/hash.mjs";
import { listGuestSavedWork, recoverGuestSavedWork } from "../src/guest-recovery-action.mjs";
import { readGuestTrustPin, writeGuestTrustPin } from "../src/guest-trust.mjs";
import { createInvite } from "../src/invite.mjs";
import { generateIdentity, saveIdentity } from "../src/identity.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { unityProjectDescriptorFromBaseline } from "../src/unity-project-descriptor.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

function sessionCode({ projectId, projectUuid, sessionId, serverAddress, realtimePath }) {
  return `TF1.${Buffer.from(JSON.stringify({
    format: "teamforge-join-v1",
    productVersion: "0.5.1",
    serverAddress,
    realtimePath,
    projectId,
    projectUuid,
    sessionId,
    hostDisplayName: "Host",
    createdUtc: "2026-08-15T09:00:00.000Z",
    sceneBaseline: {
      scenePath: "Assets/Scenes/Main.unity",
      sceneGuid: "1".repeat(32),
      sha256: "2".repeat(64),
    },
  }), "utf8").toString("base64url")}`;
}

async function createHost(root) {
  const sourceRoot = path.join(root, "host-source");
  await createUnityProject(sourceRoot, {
    assetFiles: { "Assets/Guest.txt": "revision 1\n" },
    dependencies: { "com.eunsung.teamforge": "file:com.eunsung.teamforge" },
  });
  const packageRoot = path.join(sourceRoot, "Packages", "com.eunsung.teamforge");
  await mkdir(packageRoot, { recursive: true });
  await writeFile(path.join(packageRoot, "package.json"), `${JSON.stringify({
    name: "com.eunsung.teamforge",
    version: "0.5.1",
  })}\n`);
  return {
    sourceRoot,
    engine: new ProjectPeerEngine({ managedRoot: path.join(root, "host-managed") }),
    projectId: "guest-refresh-project",
    projectUuid: "",
  };
}

async function publish(host, baselineRevision, text, publisherIdentity = null) {
  await writeFile(path.join(host.sourceRoot, "Assets", "Guest.txt"), text, "utf8");
  let publisherKeyPath;
  if (publisherIdentity) {
    publisherKeyPath = path.join(
      path.dirname(host.sourceRoot),
      `publisher-${baselineRevision}-${publisherIdentity.keyId.slice(0, 12)}.json`,
    );
    await saveIdentity(publisherKeyPath, publisherIdentity);
  }
  const publication = await host.engine.preparePublication({
    projectRoot: host.sourceRoot,
    projectId: host.projectId,
    ...(host.projectUuid ? { projectUuid: host.projectUuid } : {}),
    baselineRevision,
    chunkSize: 65_536,
    ...(publisherKeyPath ? { publisherKeyPath } : {}),
  });
  host.projectUuid = publication.project.projectUuid;
  return publication;
}

function signedSessionInvite(publication, sessionId, serverAddress, realtimePath) {
  const projectInvite = createInvite({
    serverAddress,
    realtimePath,
    projectId: publication.project.projectId,
    projectUuid: publication.project.projectUuid,
    sessionId,
    ownerIdentity: publication.ownerIdentity,
  });
  const bootstrapInvite = createBootstrapInvite({
    projectInvite,
    sessionJoinCode: sessionCode({
      projectId: publication.project.projectId,
      projectUuid: publication.project.projectUuid,
      sessionId,
      serverAddress,
      realtimePath,
    }),
    ownerIdentity: publication.ownerIdentity,
  });
  return { projectInvite, bootstrapInvite };
}

async function sessionFixture(publication, sessionId, { failChunks = false, onChunkRead, onConnect, maxJsonBytes } = {}) {
  const { projectInvite, bootstrapInvite } = signedSessionInvite(publication, sessionId, "http://127.0.0.1:5080", "ws");
  const transferToken = createTransferToken();
  const store = failChunks || onChunkRead
    ? {
        inventory: (...arguments_) => publication.store.inventory(...arguments_),
        async read(hash, size) {
          if (failChunks) throw new Error("intentional rev2 chunk failure");
          onChunkRead(hash);
          return publication.store.read(hash, size);
        },
      }
    : publication.store;
  const seed = new DirectTransferServer({
    projectUuid: publication.project.projectUuid,
    sessionId,
    manifest: publication.manifest,
    descriptor: publication.descriptor,
    store,
    transferToken, maxJsonBytes,
  });
  const bound = await seed.start();
  const snapshot = {
    type: "project_registry_snapshot",
    protocolVersion: 1,
    projectId: publication.project.projectId,
    projectUuid: publication.project.projectUuid,
    baseline: {
      ...descriptorCoordinatorFields(publication.descriptor),
      projectId: publication.project.projectId,
      publishedConnectionId: "owner",
      publishedUserId: "owner-user",
      publishedAtUnixMs: Date.now(),
    },
    peers: [{
      connectionId: "owner-seed",
      projectUuid: publication.project.projectUuid,
      baselineRevision: publication.descriptor.baselineRevision,
      manifestHash: publication.manifest.manifestHash,
      seedRank: 0,
      endpoint: bound.endpoint,
      transferToken,
    }],
    serverTimestampUnixMs: Date.now(),
  };
  return {
    projectInvite,
    bootstrapInvite,
    seed,
    snapshot,
    coordinatorFactory: () => {
      let connectCount = 0;
      return {
        sessionId,
        snapshot,
        async connect() {
          await onConnect?.(++connectCount);
          return snapshot;
        },
        async announce() { return {}; },
        close() {},
      };
    },
  };
}

function trustDecision(orchestrator, events, approved = true) {
  orchestrator.on("guestEvent", (event) => {
    events.push(event);
    if (event.event === "trust") {
      orchestrator.trust({ challengeId: event.challengeId, approved });
    }
  });
}

async function receive({ session, managedRoot, stateRoot, approved = true, reviewProjectUpdate = false }) {
  const orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: session.coordinatorFactory });
  const events = [];
  trustDecision(orchestrator, events, approved);
  const result = await orchestrator.start({
    invite: JSON.stringify(session.bootstrapInvite),
    managedRoot,
    stateRoot, reviewProjectUpdate,
  });
  return { result, events };
}

async function previewHostChanges(root, host, approved) {
  const sourceDescriptorPath = path.join(host.sourceRoot, "ProjectSettings", "TeamForgeProject.json");
  const approvedPath = host.engine.publishedPointerPath(host.projectUuid);
  const { descriptor } = approved;
  const sourceBytes = JSON.stringify(unityProjectDescriptorFromBaseline(descriptor));
  const approvedBytes = JSON.stringify({
    schemaVersion: 1,
    projectUuid: host.projectUuid,
    baselineRevision: descriptor.baselineRevision,
    manifestHash: descriptor.manifestHash,
    descriptorHash: descriptor.descriptorHash,
    ownerKeyId: descriptor.ownerKeyId,
    approvedAtUnixMs: 1000,
  });
  await writeFile(sourceDescriptorPath, sourceBytes);
  await writeFile(approvedPath, approvedBytes);
  const launchPath = path.join(root, "host-preview-launch.json");
  const portableRelativeToRoot = filename => path.relative(root, filename).split(path.sep).join("/");
  const launchBytes = JSON.stringify({
    schemaVersion: 1,
    serverAddress: "http://127.0.0.1:1",
    realtimePath: "ws",
    projectId: host.projectId,
    projectUuid: host.projectUuid,
    sessionId: "host-preview",
    sourceProjectRelativePath: portableRelativeToRoot(host.sourceRoot),
    projectDescriptorRelativePath: portableRelativeToRoot(sourceDescriptorPath),
    managedProjectsRelativePath: portableRelativeToRoot(host.engine.managedRoot),
    realtimeProtocolVersion: 1,
    transferProtocolVersion: 1,
    manifestSchemaVersion: 1,
    authenticationTokenEnvironmentVariable: "TF_TEST_HOST_CODE",
    ownerKeyEnvironmentVariable: "TF_TEST_HOST_KEY",
    allowCurrentProjectAsSeedSource: true,
  });
  await writeFile(launchPath, launchBytes);

  const cli = fileURLToPath(new URL("../src/host-checkpoint-preview-cli.mjs", import.meta.url));
  const { stdout } = await promisify(execFile)(process.execPath, [
    cli, "--launch-settings", launchPath, "--launch-digest", sha256(launchBytes),
    "--project-uuid", host.projectUuid, "--baseline-revision", String(descriptor.baselineRevision),
    "--manifest-hash", descriptor.manifestHash, "--descriptor-hash", descriptor.descriptorHash,
  ], { timeout: 10_000, maxBuffer: 131_072 });
  const preview = JSON.parse(stdout);
  assert.equal(preview.state, "preview_ready", stdout);
  assert.equal(preview.review.previewTruncated, false);
  assert.equal(await readFile(approvedPath, "utf8"), approvedBytes);
  assert.equal(await readFile(sourceDescriptorPath, "utf8"), sourceBytes);
  return preview;
}

async function updateFixture(t, {
  publisher = null, onConnect, additionalFiles = 0, includeHostPreview = false,
  localDisplayPaths = [], modifiedPaths = [], removedPaths = [],
} = {}) {
  const root = await temporaryRoot();
  const seeds = [];
  t.after(async () => {
    for (const seed of seeds) await seed.stop();
    await cleanup(root);
  });
  const host = await createHost(root);
  const assets = path.join(host.sourceRoot, "Assets");
  await writeFile(path.join(assets, "Removed.txt"), "retired asset\n");
  for (const file of [...modifiedPaths, ...removedPaths]) await writeFile(path.join(assets, file), "before");
  const managedRoot = path.join(root, "TeamForge Projects");
  const stateRoot = path.join(root, "Launcher State");
  const revision1 = await publish(host, 1, "revision 1\n");
  const firstSession = await sessionFixture(revision1, "session-one");
  seeds.push(firstSession.seed);
  const first = await receive({ session: firstSession, managedRoot, stateRoot, reviewProjectUpdate: true });
  assert.equal(first.events.some((event) => event.event === "project_update_review"), false);

  await writeFile(path.join(first.result.activePath, "Assets", "Guest.txt"), "guest's unsent local changes\n");
  await writeFile(path.join(first.result.activePath, "Assets", "LocalOnly.txt"), "guest's new local asset\n");
  await rm(path.join(assets, "Removed.txt"));
  await writeFile(path.join(assets, "Added.txt"), "new approved Asset\n");
  await writeFile(path.join(assets, "Added.txt.meta"), "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\n");
  for (let index = 0; index < additionalFiles; index += 1) {
    await writeFile(path.join(assets, `NewAsset-${index}.txt`), "new imported asset\n");
  }
  for (const file of modifiedPaths) await writeFile(path.join(assets, file), "after");
  for (const file of removedPaths) await rm(path.join(assets, file));
  for (const file of localDisplayPaths) await writeFile(path.join(assets, file), "asset fixture\n");
  let hostPreview;
  if (includeHostPreview) {
    await writeFile(path.join(assets, "Guest.txt"), "revision 2\n");
    hostPreview = await previewHostChanges(root, host, revision1);
  }
  const revision2 = await publish(host, 2, "revision 2\n", publisher);
  const chunkReads = new Set();
  const secondSession = await sessionFixture(revision2, "session-two", {
    onChunkRead: (hash) => chunkReads.add(hash), onConnect,
  });
  seeds.push(secondSession.seed);
  const metadataRoot = path.join(managedRoot, host.projectUuid, "metadata");
  const currentPath = path.join(metadataRoot, "current.json");
  const publishedPath = new ProjectPeerEngine({ managedRoot }).publishedPointerPath(host.projectUuid);
  const currentBefore = await readFile(currentPath);
  const publishedBefore = await readFile(publishedPath);
  return {
    seeds, host, revision1, revision2, first, secondSession, chunkReads, managedRoot, stateRoot, hostPreview,
    metadataRoot, currentPath, publishedPath, currentBefore, publishedBefore,
  };
}

async function startUpdate(t, fixture, engineFactory, selectedMatchingCopy) {
  const orchestrator = new TeamForgeGuestOrchestrator({
    coordinatorFactory: fixture.secondSession.coordinatorFactory, engineFactory,
  });
  t.after(() => orchestrator.cancel());
  const events = [];
  trustDecision(orchestrator, events);
  const waiting = new Promise((resolve) => {
    orchestrator.on("guestEvent", (event) => {
      if (event.event === "project_update_review") resolve(event);
    });
  });
  const completion = orchestrator.start({
    invite: JSON.stringify(fixture.secondSession.bootstrapInvite),
    managedRoot: fixture.managedRoot,
    stateRoot: fixture.stateRoot,
    reviewProjectUpdate: true,
    selectedMatchingCopy,
  });
  const review = await Promise.race([
    waiting, completion.then(() => assert.fail("The update finished without a review.")),
  ]);
  return { orchestrator, events, review, completion };
}

async function assertNoUpdateWrites(fixture) {
  assert.equal(fixture.chunkReads.size, 0);
  assert.deepEqual(await readFile(fixture.currentPath), fixture.currentBefore);
  assert.deepEqual(await readFile(fixture.publishedPath), fixture.publishedBefore);
  await assert.rejects(access(path.join(fixture.metadataRoot, "manifests", `${fixture.revision2.manifest.manifestHash}.json`)), {
    code: "ENOENT",
  });
}

test("Guest receives beside a damaged sibling and reopens after target repair (#678)",
  t => receiveBesideDamagedSibling(t, { oversized: false }));

test("Guest receives beside oversized sibling metadata and reopens without repairing it (#678)",
  t => receiveBesideDamagedSibling(t, { oversized: true }));

async function receiveBesideDamagedSibling(t, { oversized }) {
  const { host, managedRoot, stateRoot, secondSession, metadataRoot, currentPath, chunkReads } = await updateFixture(t);
  const guest = new ProjectPeerEngine({ managedRoot });
  const sibling = await guest.ensureProject({ projectId: "unrelated-project" });
  const siblingRecord = path.join(guest.metadataRoot(sibling.projectUuid), "project.json");
  const siblingBytes = oversized ? JSON.stringify(sibling).padEnd(65_537, " ") : "{";
  await writeFile(siblingRecord, siblingBytes);
  const invite = JSON.stringify(secondSession.bootstrapInvite);
  const options = { managedRoot, stateRoot, invite };
  const orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: secondSession.coordinatorFactory });
  trustDecision(orchestrator, []);

  assert.equal((await orchestrator.inspect(options)).activeRevision, 1);
  const received = await orchestrator.start(options);
  assert.equal(received.baselineRevision, 2);
  assert.equal(await readFile(siblingRecord, "utf8"), siblingBytes);
  await assert.rejects(orchestrator.inspect({ ...options, managedRoot: path.dirname(metadataRoot) }),
    { code: "destination_is_project_directory" });

  const unrelatedFile = path.join(managedRoot, "unmanaged.txt");
  await writeFile(unrelatedFile, "user-owned data");
  await assert.rejects(orchestrator.inspect(options), { code: "destination_contains_unmanaged_content" });
  await rm(unrelatedFile);

  const unrelatedInvite = createInvite({
    serverAddress: "http://127.0.0.1:5080", realtimePath: "ws",
    projectId: "new-project", projectUuid: randomUUID(), sessionId: "session-two",
    ownerIdentity: generateIdentity("Different synthetic owner"),
  });
  await assert.rejects(orchestrator.inspect({ ...options, invite: JSON.stringify(unrelatedInvite) }),
    { code: "destination_contains_unmanaged_content" });

  await writeFile(siblingRecord, JSON.stringify({ ...sibling, productVersion: "0.5.0" }));
  assert.equal((await orchestrator.inspect(options)).activeRevision, 2);
  await writeFile(siblingRecord, JSON.stringify({ ...sibling, productVersion: "0.5.0", projectId: host.projectId }));
  await assert.rejects(orchestrator.inspect(options), { code: "invite_conflict" });
  await writeFile(siblingRecord, oversized ? siblingBytes : JSON.stringify(sibling));

  const targetRecord = path.join(metadataRoot, "project.json");
  const targetBackup = await readFile(targetRecord);
  const siblingBefore = await readFile(siblingRecord);
  const current = await readFile(currentPath);
  const activeRoot = path.dirname(received.activePath);
  const activeEntries = (await readdir(activeRoot)).sort();
  const localAsset = path.join(received.activePath, "Assets", "LocalAfterReceive.txt");
  await writeFile(localAsset, "keep local work\n");
  chunkReads.clear();
  await writeFile(targetRecord, "");
  await assert.rejects(orchestrator.inspect(options), { code: "invalid_project_metadata" });
  await assert.rejects(orchestrator.start(options), { code: "invalid_project_metadata" });
  assert.deepEqual(await readFile(currentPath), current);
  assert.equal(await readFile(targetRecord, "utf8"), "");
  assert.equal(chunkReads.size, 0);

  // Simulate restoring the exact owned record from a verified backup.
  await writeFile(targetRecord, targetBackup);
  const reopened = await receive({ session: secondSession, managedRoot, stateRoot });
  assert.equal(reopened.result.activePath, received.activePath);
  assert.equal(reopened.result.baselineRevision, 2);
  assert.equal(reopened.events.some(event => event.event === "trust"), false);
  assert.equal(chunkReads.size, 0);
  assert.equal(await readFile(localAsset, "utf8"), "keep local work\n");
  assert.deepEqual((await readdir(activeRoot)).sort(), activeEntries);
  assert.deepEqual(await readFile(currentPath), current);
  assert.deepEqual(await readFile(targetRecord), targetBackup);
  assert.deepEqual(await readFile(siblingRecord), siblingBefore);
}

test("Launcher refuses a signed revision without TeamForge before replacing the verified Active (#651)", async (t) => {
  const fixture = await updateFixture(t);
  const { host, managedRoot, stateRoot, first, currentPath, currentBefore, seeds } = fixture;
  const packages = path.join(host.sourceRoot, "Packages");
  await rm(path.join(packages, "com.eunsung.teamforge"), { recursive: true });
  await writeFile(path.join(packages, "manifest.json"), JSON.stringify({ dependencies: {} }));
  const publication = await publish(host, 3, "revision with no TeamForge package\n");
  const session = await sessionFixture(publication, "session-without-package");
  seeds.push(session.seed);
  const orchestrator = new TeamForgeGuestOrchestrator({ coordinatorFactory: session.coordinatorFactory });
  const events = [];
  trustDecision(orchestrator, events);
  await assert.rejects(orchestrator.start({
    invite: JSON.stringify(session.bootstrapInvite), managedRoot, stateRoot,
  }), { code: "active_teamforge_package_missing" });
  assert.deepEqual(await readFile(currentPath), currentBefore);
  assert.equal(await readFile(path.join(first.result.activePath, "Assets", "LocalOnly.txt"), "utf8"),
    "guest's new local asset\n");
  assert.equal(orchestrator.diagnostics().previousVerifiedActiveAvailable, true);
  assert.equal(events.some(event => event.state === "Complete"), false);
  assert.equal((await readdir(path.join(managedRoot, host.projectUuid, "active"))).length, 1);
});

test("signed Project invite refresh accepts only the same Project UUID and Owner", async () => {
  const root = await temporaryRoot();
  try {
    const managedRoot = path.join(root, "projects");
    const engine = new ProjectPeerEngine({ managedRoot });
    const owner = generateIdentity("Pinned Owner");
    const projectUuid = randomUUID().toLowerCase();
    const first = createInvite({
      serverAddress: "http://127.0.0.1:5080",
      projectId: "refresh-project",
      projectUuid,
      sessionId: "session-one",
      ownerIdentity: owner,
    });
    await engine.importInviteValue({ invite: first });

    const refreshed = createInvite({
      serverAddress: "http://192.168.1.20:5080",
      projectId: first.projectId,
      projectUuid,
      sessionId: "session-two",
      ownerIdentity: owner,
    });
    await engine.importInviteValue({ invite: refreshed });
    const invitePath = path.join(managedRoot, projectUuid, "metadata", "invite.json");
    assert.deepEqual(JSON.parse(await readFile(invitePath, "utf8")), refreshed);

    const otherOwner = generateIdentity("Other Owner");
    const changedOwner = createInvite({
      ...refreshed,
      sessionId: "changed-owner",
      ownerIdentity: otherOwner,
    });
    await assert.rejects(() => engine.importInviteValue({ invite: changedOwner }), { code: "untrusted_owner" });
    assert.deepEqual(JSON.parse(await readFile(invitePath, "utf8")), refreshed);

    const tampered = { ...refreshed, sessionId: "tampered-without-resigning" };
    await assert.rejects(() => engine.importInviteValue({ invite: tampered }), { code: "invalid_invite" });
    assert.deepEqual(JSON.parse(await readFile(invitePath, "utf8")), refreshed);

    const changedUuid = randomUUID().toLowerCase();
    const changedProject = createInvite({
      ...refreshed,
      projectUuid: changedUuid,
      sessionId: "changed-project",
      ownerIdentity: owner,
    });
    await assert.rejects(() => engine.importInviteValue({ invite: changedProject }), {
      code: "project_uuid_conflict",
    });
    await assert.rejects(() => access(path.join(managedRoot, changedUuid)));
    assert.deepEqual(JSON.parse(await readFile(invitePath, "utf8")), refreshed);
  } finally {
    await cleanup(root);
  }
});

test("rev1 Fresh Guest rejoins a restarted Host session in the same managed root", async () => {
  const root = await temporaryRoot();
  const seeds = [];
  try {
    const host = await createHost(root);
    const revision1 = await publish(host, 1, "revision 1\n");
    const managedRoot = path.join(root, "TeamForge Projects");
    const stateRoot = path.join(root, "Launcher State");
    const firstSession = await sessionFixture(revision1, "session-one");
    seeds.push(firstSession.seed);
    const first = await receive({ session: firstSession, managedRoot, stateRoot });
    assert.equal(first.events.filter((event) => event.event === "trust").length, 1);
    const pointerPath = path.join(managedRoot, host.projectUuid, "metadata", "current.json");
    const pointerBefore = await readFile(pointerPath, "utf8");
    const activeBefore = (await readdir(path.join(managedRoot, host.projectUuid, "active"))).sort();

    const restartedSession = await sessionFixture(revision1, "session-two");
    seeds.push(restartedSession.seed);
    const rejoined = await receive({ session: restartedSession, managedRoot, stateRoot });
    assert.equal(rejoined.result.activePath, first.result.activePath);
    assert.equal(rejoined.events.some((event) => event.event === "trust"), false);
    assert.equal(await readFile(pointerPath, "utf8"), pointerBefore);
    assert.deepEqual((await readdir(path.join(managedRoot, host.projectUuid, "active"))).sort(), activeBefore);
    const handoff = JSON.parse(await readFile(rejoined.result.handoffPath, "utf8"));
    assert.equal(handoff.baselineRevision, 1);
    assert.equal(handoff.sessionJoinCode, restartedSession.bootstrapInvite.sessionJoinCode);
    const stored = JSON.parse(await readFile(path.join(
      managedRoot, host.projectUuid, "metadata", "invite.json",
    ), "utf8"));
    assert.equal(stored.sessionId, "session-two");
  } finally {
    for (const seed of seeds) await seed.stop();
    await cleanup(root);
  }
});

test("rev2 signed refresh activates a new immutable Active and preserves rev1", async () => {
  const root = await temporaryRoot();
  const seeds = [];
  try {
    const host = await createHost(root);
    const revision1 = await publish(host, 1, "revision 1\n");
    const managedRoot = path.join(root, "TeamForge Projects");
    const stateRoot = path.join(root, "Launcher State");
    const firstSession = await sessionFixture(revision1, "session-one");
    seeds.push(firstSession.seed);
    const first = await receive({ session: firstSession, managedRoot, stateRoot });

    const revision2 = await publish(host, 2, "revision 2\n");
    const secondSession = await sessionFixture(revision2, "session-two");
    seeds.push(secondSession.seed);
    const second = await receive({ session: secondSession, managedRoot, stateRoot });
    assert.notEqual(second.result.activePath, first.result.activePath);
    assert.equal(await readFile(path.join(first.result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 1\n");
    assert.equal(await readFile(path.join(second.result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 2\n");
    assert.equal(second.events.some((event) => event.event === "trust"), false);
    const pointer = JSON.parse(await readFile(path.join(
      managedRoot, host.projectUuid, "metadata", "current.json",
    ), "utf8"));
    assert.equal(pointer.baselineRevision, 2);
    assert.equal(pointer.manifestHash, revision2.manifest.manifestHash);
    assert.equal((await readdir(path.join(managedRoot, host.projectUuid, "active"))).length, 2);
    const handoff = JSON.parse(await readFile(second.result.handoffPath, "utf8"));
    assert.equal(handoff.baselineRevision, 2);
    assert.equal(handoff.activeProjectPath, second.result.activePath);
    assert.equal(handoff.sessionJoinCode, secondSession.bootstrapInvite.sessionJoinCode);
  } finally {
    for (const seed of seeds) await seed.stop();
    await cleanup(root);
  }
});

test("Guest update preview includes modified and removed paths even after many additions", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t, { additionalFiles: 15 });
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  try {
    assert.deepEqual([review.addedCount, review.modifiedCount, review.removedCount], [17, 1, 1]);
    assert.equal(review.changes.length, 12);
    assert.deepEqual(review.changes.filter(({ kind }) => kind !== "added"), [
      { kind: "modified", path: "Assets/Guest.txt" },
      { kind: "removed", path: "Assets/Removed.txt" },
    ]);
    await assertNoUpdateWrites(fixture);
  } finally {
    orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: false });
    await assert.rejects(completion, { code: "project_update_declined" });
  }
});

test("Guest preview fills its slots with paths the Launcher can display", { timeout: 10_000 }, async (t) => {
  const hidden = Array.from({ length: 13 }, (_, index) => `0-${index}-ملف\u200f.txt`);
  const plain = Array.from({ length: 13 }, (_, index) => `Z-${String(index).padStart(2, "0")}.txt`);
  const fixture = await updateFixture(t, { localDisplayPaths: [...hidden, ...plain] });
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  try {
    assert.deepEqual([review.addedCount, review.modifiedCount, review.removedCount], [28, 1, 1]);
    assert.equal(review.changes.length, 12);
    assert.ok(review.changes.some(({ path }) => path === "Assets/Z-00.txt"));
    assert.ok(review.changes.every(({ path }) => !path.includes("\u200f")));
    assert.deepEqual(review.changes.filter(({ kind }) => kind !== "added"), [
      { kind: "modified", path: "Assets/Guest.txt" },
      { kind: "removed", path: "Assets/Removed.txt" },
    ]);
    await assertNoUpdateWrites(fixture);
  } finally {
    orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: false });
    await assert.rejects(completion, { code: "project_update_declined" });
  }
});

test("Guest update preview keeps Scene and Prefab examples across bulk asset changes", { timeout: 15_000 }, async t => {
  const paths = label => [
    ...Array.from({ length: 13 }, (_, index) => `A-${label}-${index}.txt`),
    `0-${label}-hidden\u200f.unity`, `0-${label}-hidden\u200f.prefab`, `0-${label}.unity.meta`,
    `Z-${label}-Main.UNITY`, `Z-${label}-Player.Prefab`,
  ];
  const fixture = await updateFixture(t, {
    localDisplayPaths: paths("added"), modifiedPaths: paths("modified"), removedPaths: paths("removed"),
  });
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  try {
    assert.deepEqual([review.addedCount, review.modifiedCount, review.removedCount], [20, 19, 19]);
    assert.equal(review.changes.length, 12);
    assert.equal(new Set(review.changes.map(change => change.path)).size, 12);
    assert.ok(review.changes.every(change => !change.path.includes("\u200f")));
    for (const kind of ["added", "modified", "removed"]) {
      const examples = review.changes.filter(change => change.kind === kind).map(change => change.path);
      assert.ok(examples.includes(`Assets/Z-${kind}-Main.UNITY`), kind + " Scene");
      assert.ok(examples.includes(`Assets/Z-${kind}-Player.Prefab`), kind + " Prefab");
    }
    await assertNoUpdateWrites(fixture);
  } finally {
    orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: false });
    await assert.rejects(completion, { code: "project_update_declined" });
  }
  await assertNoUpdateWrites(fixture);
});

test("Host checkpoint and signed Guest review agree; refresh reuses chunks and keeps local edits", { timeout: 15_000 }, async (t) => {
  const fixture = await updateFixture(t, { includeHostPreview: true });
  const { orchestrator, events, review, completion } = await startUpdate(t, fixture);
  assert.equal(review.currentRevision, 1);
  assert.equal(review.proposedRevision, 2);
  assert.equal(review.currentManifestHash, fixture.revision1.manifest.manifestHash);
  assert.equal(review.proposedManifestHash, fixture.revision2.manifest.manifestHash);
  assert.deepEqual(review.savedWork, { state: "compared", localOnly: 1, sameAsHost: 0, differentOnBoth: 1 });
  assert.ok(!JSON.stringify(review.savedWork).includes("LocalOnly.txt"));
  assert.deepEqual([review.addedCount, review.modifiedCount, review.removedCount], [2, 1, 1]);
  const { baseline: hostBaseline, review: hostReview } = fixture.hostPreview;
  assert.equal(hostBaseline.revision, review.currentRevision);
  assert.equal(hostBaseline.manifestHash, review.currentManifestHash);
  assert.deepEqual(
    [hostReview.added, hostReview.changed, hostReview.deleted],
    [review.addedCount, review.modifiedCount, review.removedCount],
  );
  assert.deepEqual(
    [...hostReview.addedPreview.map(path => ({ kind: "added", path })),
      ...hostReview.changedPreview.map(path => ({ kind: "modified", path })),
      ...hostReview.deletedPreview.map(path => ({ kind: "removed", path }))],
    review.changes,
  );

  assert.deepEqual(review.changes, [
    { kind: "added", path: "Assets/Added.txt" },
    { kind: "added", path: "Assets/Added.txt.meta" },
    { kind: "modified", path: "Assets/Guest.txt" },
    { kind: "removed", path: "Assets/Removed.txt" },
  ]);
  await assertNoUpdateWrites(fixture);
  assert.throws(() => orchestrator.reviewProjectUpdate({ challengeId: "older-run", approved: true }), {
    code: "invalid_project_update_decision",
  });
  assert.deepEqual(orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true }), {
    accepted: true, approved: true,
  });
  assert.throws(() => orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: false }), {
    code: "invalid_project_update_decision",
  });
  const fresh = await completion;
  assert.equal(fresh.baselineRevision, 2);
  const progress = events.filter(event => event.event === "progress");
  const copies = progress.filter(event => event.state === "Materializing");
  const fileCount = fixture.revision2.manifest.totalFiles;
  assert.equal(copies[0]?.completedFiles, 0);
  assert.equal(copies.at(-1).completedFiles, fileCount);
  assert(copies.every((event, index) => event.totalFiles === fileCount && event.totalBytes === undefined &&
    (index === 0 || copies[index - 1].completedFiles < event.completedFiles)));
  assert.equal(progress[progress.indexOf(copies.at(-1)) + 1].state, "Verifying");
  assert.equal(progress.at(-1).state, "Activating");
  const oldChunks = new Set(fixture.revision1.manifest.files.flatMap((file) => file.chunks.map((chunk) => chunk.hash)));
  const missingChunks = new Set(fixture.revision2.manifest.files
    .flatMap((file) => file.chunks.map((chunk) => chunk.hash)).filter((hash) => !oldChunks.has(hash)));
  assert(missingChunks.size > 0, "actual new chunks are required");
  assert.deepEqual(fixture.chunkReads, missingChunks);
  const sizes = new Map(fixture.revision2.manifest.files.flatMap(file => file.chunks.map(chunk => [chunk.hash, chunk.size])));
  const totalUniqueBytes = [...sizes.values()].reduce((sum, size) => sum + size, 0);
  const newlyReceivedBytes = [...fixture.chunkReads].reduce((sum, hash) => sum + sizes.get(hash), 0);
  const verifiedTransfer = progress.findLast(event => event.state === "Verifying" &&
    Number.isInteger(event.completedChunks));
  assert.ok(verifiedTransfer, "completed transfer verification must expose byte counters");
  assert.equal(verifiedTransfer.totalBytes, totalUniqueBytes);
  assert.equal(verifiedTransfer.completedBytes, totalUniqueBytes);
  assert.equal(verifiedTransfer.transferredBytes, newlyReceivedBytes);
  assert.equal(verifiedTransfer.resumedBytes, totalUniqueBytes - newlyReceivedBytes);
  assert.ok(verifiedTransfer.resumedBytes > 0 && verifiedTransfer.transferredBytes > 0);
  assert.ok(copies.every(event => event.resumedBytes === undefined && event.transferredBytes === undefined));

  assert.equal(await readFile(path.join(fresh.activePath, "Assets", "Guest.txt"), "utf8"), "revision 2\n");
  assert.equal(await readFile(path.join(fresh.activePath, "Assets", "Added.txt.meta"), "utf8"),
    "fileFormatVersion: 2\nguid: 33333333333333333333333333333333\n");
  await assert.rejects(access(path.join(fresh.activePath, "Assets", "Removed.txt")), { code: "ENOENT" });
  assert.equal(await readFile(path.join(fixture.first.result.activePath, "Assets", "Guest.txt"), "utf8"),
    "guest's unsent local changes\n");
  assert.equal(await readFile(path.join(fixture.first.result.activePath, "Assets", "LocalOnly.txt"), "utf8"),
    "guest's new local asset\n");
});

test("Guest compares saved additions, deletions and identical Host changes without changing either Project", { timeout: 10_000 }, async t => {
  const fixture = await updateFixture(t);
  const root = fixture.first.result.activePath;
  const assets = path.join(root, "Assets");
  await writeFile(path.join(assets, "Guest.txt"), "revision 2\n");
  await rm(path.join(assets, "Removed.txt"));
  await writeFile(path.join(assets, "Added.txt"), "different local addition");
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  assert.deepEqual(review.savedWork, { state: "compared", localOnly: 1, sameAsHost: 2, differentOnBoth: 1 });
  await assertNoUpdateWrites(fixture);
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: false });
  await assert.rejects(completion, { code: "project_update_declined" });
  assert.equal(await readFile(path.join(assets, "Added.txt"), "utf8"), "different local addition");
  await assert.rejects(access(path.join(assets, "Removed.txt")), { code: "ENOENT" });
});

test("Guest reports unavailable local comparison rather than zero edits when local packages cannot be scanned", { timeout: 10_000 }, async t => {
  const fixture = await updateFixture(t);
  const packageFile = path.join(fixture.first.result.activePath, "Packages", "manifest.json");
  const local = JSON.parse(await readFile(packageFile, "utf8"));
  local.dependencies["com.fixture.external"] = "file:../../missing-package";
  await writeFile(packageFile, JSON.stringify(local));
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  assert.deepEqual(review.savedWork, { state: "unavailable" });
  await assertNoUpdateWrites(fixture);
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: false });
  await assert.rejects(completion, { code: "project_update_declined" });
  assert.deepEqual(JSON.parse(await readFile(packageFile, "utf8")), local);
});

test("declining a revision review after trusting a replacement Publisher keeps the prior pin and Active", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t, { publisher: generateIdentity("Replacement Publisher") });
  const { orchestrator, events, review, completion } = await startUpdate(t, fixture);
  assert.deepEqual(events.filter((event) => ["trust", "project_update_review"].includes(event.event)).map((event) => event.event),
    ["trust", "project_update_review"]);
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: false });
  await assert.rejects(completion, { code: "project_update_declined" });
  await assertNoUpdateWrites(fixture);
  const trust = await readGuestTrustPin(path.join(fixture.stateRoot, "guest-core"), fixture.host.projectUuid);
  assert.equal(trust.pin.publisherKeyId, fixture.revision1.descriptor.publisherKeyId);
  assert.equal(await readFile(path.join(fixture.first.result.activePath, "Assets", "LocalOnly.txt"), "utf8"),
    "guest's new local asset\n");
});

test("replacement Publisher approval cannot change the old pin when activation aborts before pointer commit", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t, { publisher: generateIdentity("M5 Interrupted Replacement") });
  const guestStateRoot = path.join(fixture.stateRoot, "guest-core");
  const originalPin = await readGuestTrustPin(guestStateRoot, fixture.host.projectUuid);
  assert.equal(originalPin.state, "valid");
  const engineFactory = managedRoot => {
    const engine = new ProjectPeerEngine({ managedRoot });
    const original = engine.syncFromSnapshot.bind(engine);
    engine.syncFromSnapshot = options => original({
      ...options,
      onActivationCommitStart: () => {
        options.onActivationCommitStart?.();
        throw new Error("injected failure before Active promotion");
      },
    });
    return engine;
  };
  const { orchestrator, events, review, completion } = await startUpdate(t, fixture, engineFactory);
  assert.equal(events.some(event => event.event === "trust" && event.reason === "mismatch"), true);
  assert.equal((await readGuestTrustPin(guestStateRoot, fixture.host.projectUuid)).pin.publisherKeyId,
    originalPin.pin.publisherKeyId, "approval before review must not persist a replacement pin");
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
  await assert.rejects(completion, /injected failure before Active promotion/u);
  assert.deepEqual(await readFile(fixture.currentPath), fixture.currentBefore,
    "Active pointer must still select the old verified Project");
  assert.equal((await readGuestTrustPin(guestStateRoot, fixture.host.projectUuid)).pin.publisherKeyId,
    originalPin.pin.publisherKeyId, "failed activation cannot promote replacement Publisher trust");
  const inspected = await new TeamForgeGuestOrchestrator({
    coordinatorFactory: fixture.secondSession.coordinatorFactory,
  }).inspect({
    invite: JSON.stringify(fixture.secondSession.bootstrapInvite),
    managedRoot: fixture.managedRoot, stateRoot: fixture.stateRoot,
  });
  assert.equal(inspected.trustedPublisherFingerprint, originalPin.pin.publisherKeyId);
});

test("cancel during saved-work discovery stops the scan and a fresh review can be accepted", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t);
  const assets = path.join(fixture.first.result.activePath, "Assets");
  const first = path.join(assets, "A-empty-local.txt");
  const next = path.join(assets, "B-empty-local.txt");
  await writeFile(first, "");
  await writeFile(next, "");
  const orchestrator = new TeamForgeGuestOrchestrator({
    coordinatorFactory: fixture.secondSession.coordinatorFactory,
  });
  t.after(() => orchestrator.cancel());
  const events = [];
  trustDecision(orchestrator, events);
  const options = {
    invite: JSON.stringify(fixture.secondSession.bootstrapInvite),
    managedRoot: fixture.managedRoot, stateRoot: fixture.stateRoot,
    reviewProjectUpdate: true,
  };
  let cancellation;
  let continued = false;
  const original = fs.lstat;
  fs.lstat = async (file, ...args) => {
    const info = await original(file, ...args);
    // Managed-pointer validation uses number stats; the saved-work scan uses bigint.
    if (file === first && args[0]?.bigint && !cancellation) cancellation = orchestrator.cancel();
    if (file === next && args[0]?.bigint && cancellation) continued = true;
    return info;
  };
  syncBuiltinESMExports();
  try {
    await assert.rejects(orchestrator.start(options), { code: "guest_cancelled" });
  } finally {
    fs.lstat = original;
    syncBuiltinESMExports();
  }
  assert.deepEqual(cancellation, { accepted: true, state: "Cancelling" });
  assert.equal(continued, false, "no more saved files may be inspected after cancellation");
  assert.equal(events.some(event => event.event === "project_update_review"), false);
  await assertNoUpdateWrites(fixture);

  const approve = (event) => {
    if (event.event === "project_update_review") {
      assert.equal(event.savedWork.state, "compared");
      orchestrator.reviewProjectUpdate({ challengeId: event.challengeId, approved: true });
    }
  };
  orchestrator.on("guestEvent", approve);
  try {
    const result = await orchestrator.start(options);
    assert.equal(result.baselineRevision, 2);
    assert.equal(await readFile(next, "utf8"), "", "prior saved work remains in the earlier Project");
  } finally {
    orchestrator.off("guestEvent", approve);
  }
});

test("cancelling during revision review invalidates the challenge before any Project update writes", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t);
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  orchestrator.cancel();
  assert.throws(() => orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true }), {
    code: "invalid_project_update_decision",
  });
  await assert.rejects(completion, { code: "guest_cancelled" });
  const diagnostic = orchestrator.diagnostics();
  assert.equal(diagnostic.transferState, "Cancelled");
  assert.equal(diagnostic.activeRevision, 1);
  assert.equal(diagnostic.previousVerifiedActiveAvailable, true);
  await assertNoUpdateWrites(fixture);
});

test("the Guest can cancel file preparation without activating the signed update", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t);
  const { orchestrator, events, review, completion } = await startUpdate(t, fixture);
  let cancellation;
  orchestrator.on("guestEvent", event => {
    if (event.event === "progress" && event.state === "Materializing") cancellation = orchestrator.cancel();
  });
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
  await assert.rejects(completion, { code: "guest_cancelled" });
  assert.equal(cancellation?.accepted, true);
  assert.equal(events.some(event => event.state === "Activating" || event.state === "Complete"), false);
  assert.deepEqual(await readFile(fixture.currentPath), fixture.currentBefore);
  assert.equal(await readFile(path.join(fixture.first.result.activePath, "Assets", "LocalOnly.txt"), "utf8"),
    "guest's new local asset\n");
});

test("cancel and pause are refused once a reviewed Project activation starts its irreversible commit", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t);
  let orchestrator;
  let commitGateSeen = 0;
  const engineFactory = (managedRoot) => {
    const engine = new ProjectPeerEngine({ managedRoot });
    const original = engine.syncFromSnapshot.bind(engine);
    engine.syncFromSnapshot = (options) => original({
      ...options,
      onActivationCommitStart: () => {
        // Preserve the production callback and simulate UI events exactly at
        // the last pre-rename cancellation boundary (no intervening await).
        options.onActivationCommitStart?.();
        commitGateSeen += 1;
        assert.deepEqual(orchestrator.cancel(), { accepted: false, state: "Committing" },
          "Cancelling after directory activation starts must not be reported successful.");
        assert.throws(() => orchestrator.pause(), { code: "guest_not_receiving" },
          "Pausing at this point would abort an already committing Project.");
      },
    });
    return engine;
  };
  const started = await startUpdate(t, fixture, engineFactory);
  orchestrator = started.orchestrator;
  orchestrator.reviewProjectUpdate({ challengeId: started.review.challengeId, approved: true });
  const activated = await started.completion;
  assert.equal(commitGateSeen, 1);
  assert.equal(activated.baselineRevision, 2);
  assert.equal(await readFile(path.join(activated.activePath, "Assets", "Guest.txt"), "utf8"), "revision 2\n");
  assert.equal(await readFile(path.join(fixture.first.result.activePath, "Assets", "Guest.txt"), "utf8"),
    "guest's unsent local changes\n");
  const pointer = JSON.parse(await readFile(fixture.currentPath, "utf8"));
  assert.equal(pointer.baselineRevision, 2, "Committed pointer and UI must agree.");
});

test("pausing a revision review retires its challenge and resume offers a fresh decision", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t);
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  function nextEvent(type) {
    return new Promise((resolve) => {
      function listener(event) {
        if (event.event !== type) return;
        orchestrator.off("guestEvent", listener);
        resolve(event);
      }
      orchestrator.on("guestEvent", listener);
    });
  }
  const paused = nextEvent("paused");
  orchestrator.pause();
  await paused;
  assert.throws(() => orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true }), {
    code: "invalid_project_update_decision",
  });
  const nextReview = nextEvent("project_update_review");
  orchestrator.resume();
  const fresh = await nextReview;
  assert.equal(fresh.operationId, review.operationId);
  assert.notEqual(fresh.challengeId, review.challengeId);
  assert.equal(fresh.proposedManifestHash, review.proposedManifestHash);
  orchestrator.reviewProjectUpdate({ challengeId: fresh.challengeId, approved: false });
  await assert.rejects(completion, { code: "project_update_declined" });
  await assertNoUpdateWrites(fixture);
});

test("review does not proceed if the Coordinator advances past the exact signed revision being reviewed", { timeout: 10_000 }, async (t) => {
  const fixture = await updateFixture(t);
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  const revision3 = await publish(fixture.host, 3, "revision 3\n");
  fixture.secondSession.snapshot.baseline = descriptorCoordinatorFields(revision3.descriptor);
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
  await assert.rejects(completion, { code: "project_update_stale" });
  await assertNoUpdateWrites(fixture);
});

for (const [disconnected, testName] of [
  [false, "a real Coordinator publication change during Publisher approval blocks first Guest activation"],
  [true, "Coordinator loss during Publisher approval blocks activation but lets the Guest retry the same revision"],
]) test(testName, { timeout: 15_000 }, async (t) => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({
    host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} },
  });
  const seeds = [];
  let orchestrator;
  let completion;
  t.after(async () => {
    orchestrator?.cancel();
    await completion?.catch(() => {});
    for (const seed of seeds.reverse()) await seed.stop();
    await server.stop();
    await cleanup(root);
  });

  const endpoint = await server.start();
  const serverAddress = `http://127.0.0.1:${endpoint.port}`;
  const realtimePath = endpoint.wsPath;
  const sessionId = "first-guest-approval";
  const host = await createHost(root);
  const publishLive = async (revision) => {
    const publication = await publish(host, revision, `revision ${revision}\n`);
    seeds.push(await host.engine.startSeed({
      publication, sessionId, publish: true,
      coordinatorOptions: {
        serverAddress, realtimePath, projectId: host.projectId, sessionId,
        userId: `host-${revision}`, userName: "Host",
      },
    }));
    return publication;
  };
  const revision1 = await publishLive(1);
  const reads = t.mock.method(revision1.store, "read");
  const { bootstrapInvite } = signedSessionInvite(revision1, sessionId, serverAddress, realtimePath);
  const managedRoot = path.join(root, "Projects");
  let coordinator;
  orchestrator = new TeamForgeGuestOrchestrator({
    coordinatorFactory: (options) => {
      coordinator = new CoordinatorClient(options);
      return coordinator;
    },
  });
  const trustRequested = new Promise((resolve) => {
    orchestrator.on("guestEvent", (event) => {
      if (event.event === "trust") resolve(event);
    });
  });
  completion = orchestrator.start({
    invite: JSON.stringify(bootstrapInvite), managedRoot, stateRoot: path.join(root, "State"), reviewProjectUpdate: true,
  });
  const trust = await Promise.race([
    trustRequested, completion.then(() => assert.fail("First Guest activation finished without Publisher approval.")),
  ]);
  assert.equal(trust.baselineRevision, 1);
  assert.equal(trust.publisherFingerprint, revision1.descriptor.publisherKeyId);

  if (disconnected) {
    const closed = once(coordinator, "close", { signal: AbortSignal.timeout(5_000) });
    coordinator.socket.terminate();
    await closed;
    assert.equal(coordinator.snapshot, null);
  } else {
    const [[message], revision2] = await Promise.all([
      once(coordinator, "project_baseline_changed", { signal: AbortSignal.timeout(10_000) }), publishLive(2),
    ]);
    assert.equal(message.baseline.descriptorHash, revision2.descriptor.descriptorHash);
  }
  orchestrator.trust({ challengeId: trust.challengeId, approved: true });

  await assert.rejects(completion, error => {
    assert.equal(error.code, disconnected ? "coordinator_closed" : "project_update_stale");
    if (disconnected) assert.equal(guestErrorInfo(error).userMessage, "Host cannot be reached.");
    return true;
  });
  const projectRoot = path.join(managedRoot, host.projectUuid);
  await assert.rejects(access(path.join(projectRoot, "metadata", "current.json")), { code: "ENOENT" });
  assert.deepEqual(await readdir(path.join(projectRoot, "active")), []);
  if (disconnected) {
    const initialReads = reads.mock.callCount();
    assert.ok(initialReads > 0);
    const retry = await receive({
      session: { bootstrapInvite }, managedRoot, stateRoot: path.join(root, "State"), reviewProjectUpdate: true,
    });
    assert.equal(retry.result.baselineRevision, 1);
    assert.equal(await readFile(path.join(retry.result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 1\n");
    assert.equal(reads.mock.callCount(), initialReads, "retry should reuse verified chunks");
    assert.ok(retry.events.some(e => e.event === "progress" && e.totalChunks > 0 && e.resumedChunks === e.totalChunks));
  }
});

test("real Coordinator refresh preserves Active on authority, connection or destination failure", { timeout: 110_000 }, async (t) => {
  // Each phase starts and cleans up its own real Coordinator and Guest; don't
  // spend the final phase's timeout on the five earlier setups.
  for (const phase of ["review", "staging", "trust decision", "final saved-work scan",
    "disconnect after download", "disconnect at activation", "destination collision"]) {
    await t.test(phase, { timeout: 15_000 }, async (context) => {
      const root = await temporaryRoot();
      const server = createTeamForgeServer({
        host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} },
      });
      const seeds = [];
      context.after(async () => {
        for (const seed of seeds.reverse()) await seed.stop();
        await server.stop();
        await cleanup(root);
      });
      const endpoint = await server.start();
      const serverAddress = `http://127.0.0.1:${endpoint.port}`;
      const realtimePath = endpoint.wsPath;
      const sessionId = "revision-review";
      const host = await createHost(root);
      const publishLive = async (revision) => {
        const publication = await publish(host, revision, `revision ${revision}\n`);
        seeds.push(await host.engine.startSeed({
          publication, sessionId, publish: true,
          coordinatorOptions: {
            serverAddress, realtimePath, projectId: host.projectId, sessionId,
            userId: `host-${revision}`, userName: "Host",
          },
        }));
        return publication;
      };
      const managedRoot = path.join(root, "Projects");
      const stateRoot = path.join(root, "State");
      const revision1 = await publishLive(1);
      const first = await receive({
        session: signedSessionInvite(revision1, sessionId, serverAddress, realtimePath),
        managedRoot, stateRoot, reviewProjectUpdate: true,
      });
      const priorActiveAsset = path.join(first.result.activePath, "Assets", "Guest.txt");
      await writeFile(priorActiveAsset, "locally edited\n");
      const metadataRoot = path.join(managedRoot, host.projectUuid, "metadata");
      const currentPath = path.join(metadataRoot, "current.json");
      const pointerBefore = await readFile(currentPath);
      const revision2 = await publishLive(2);
      let coordinator;
      async function advanceHost() {
        const changed = once(coordinator, "project_baseline_changed");
        const next = await publishLive(3);
        const [message] = await changed;
        assert.equal(message.baseline.descriptorHash, next.descriptor.descriptorHash);
      }
      const secondSession = {
        ...signedSessionInvite(revision2, sessionId, serverAddress, realtimePath),
        coordinatorFactory: (options) => {
          coordinator = new CoordinatorClient(options);
          const connect = coordinator.connect.bind(coordinator);
          let snapshots = 0;
          coordinator.connect = async () => {
            // The third read occurs after materializing the staged Project.
            if (++snapshots === 3 && phase === "staging") await advanceHost();
            return connect();
          };
          return coordinator;
        },
      };
      const engineFactory = phase === "trust decision" ? root => {
        const engine = new ProjectPeerEngine({ managedRoot: root });
        const sync = engine.syncFromSnapshot.bind(engine);
        engine.syncFromSnapshot = options => sync({ ...options, async trustApproval(summary) {
          const approved = await options.trustApproval(summary);
          await advanceHost();
          return approved;
        } });
        return engine;
      } : undefined;
      const { orchestrator, review, completion } = await startUpdate(context,
        { secondSession, managedRoot, stateRoot }, engineFactory);
      assert.equal(review.proposedManifestHash, revision2.manifest.manifestHash);
      if (phase === "destination collision") {
        const originalHandoff = await readFile(first.result.handoffPath);
        const stage = path.join(managedRoot, host.projectUuid, "staging");
        const before = new Set(await readdir(stage));
        let collision;
        orchestrator.on("guestEvent", (event) => {
          if (collision || event.event !== "progress" || event.state !== "Materializing") return;
          const fresh = readdirSync(stage).filter(name => !before.has(name));
          assert.equal(fresh.length, 1);
          collision = path.join(stage, fresh[0]);
          mkdirSync(path.join(collision, "project"));
        });
        const inspectB = async () => {
          const observer = new CoordinatorClient({
            serverAddress, realtimePath, projectId: host.projectId, sessionId,
            userId: "independent-observer", userName: "Observer",
          });
          try {
            assert.equal((await observer.connect()).baseline.descriptorHash, revision2.descriptor.descriptorHash);
          } finally { observer.close(); }
        };
        const stillA = async () => {
          assert.deepEqual(await readFile(currentPath), pointerBefore);
          assert.deepEqual(await readFile(first.result.handoffPath), originalHandoff);
          assert.equal(await readFile(priorActiveAsset, "utf8"), "locally edited\n");
          assert.deepEqual(await readdir(path.join(managedRoot, host.projectUuid, "active")),
            [path.basename(first.result.activePath)]);
          await inspectB();
        };
        await inspectB();
        orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
        await assert.rejects(completion, { code: "EEXIST" });
        assert.ok(collision);
        const status = JSON.parse(await readFile(path.join(collision, "status.json"), "utf8"));
        assert.equal(status.state, "Rejected");
        assert.equal(status.code, "EEXIST");
        await stillA();
        const retry = await startUpdate(context, { secondSession, managedRoot, stateRoot });
        assert.equal(retry.review.currentRevision, 1);
        assert.equal(retry.review.proposedManifestHash, revision2.manifest.manifestHash);
        assert.notEqual(retry.review.challengeId, review.challengeId);
        assert.throws(() => retry.orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true }),
          { code: "invalid_project_update_decision" });
        await stillA();
        retry.orchestrator.reviewProjectUpdate({ challengeId: retry.review.challengeId, approved: true });
        const active = await retry.completion;
        assert.equal(active.baselineRevision, 2);
        assert.equal(await readFile(path.join(active.activePath, "Assets", "Guest.txt"), "utf8"), "revision 2\n");
        assert.equal(await readFile(priorActiveAsset, "utf8"), "locally edited\n");
        const handoff = JSON.parse(await readFile(active.handoffPath, "utf8"));
        assert.equal(handoff.baselineRevision, 2);
        assert.equal(handoff.activeProjectPath, active.activePath);
        await inspectB();
        return;
      }
      if (phase === "review") await advanceHost();
      const originalRead = filesystem.readdir;
      const v1Assets = await realpath(path.dirname(priorActiveAsset));
      let activating = false, advancedDuringScan = false;
      const disconnect = phase === "disconnect at activation" || phase === "disconnect after download";
      let disconnected = false;
      const onEvent = event => {
        if (event.event !== "progress") return;
        if (event.state === "Activating") activating = true;
        if ((phase === "disconnect at activation" && activating) ||
            (phase === "disconnect after download" && event.state === "Verifying" &&
              event.totalChunks > 0 && event.completedChunks === event.totalChunks)) {
          coordinator.close();
          disconnected = true;
        }
      };
      orchestrator.on("guestEvent", onEvent);
      if (phase === "final saved-work scan") {
        filesystem.readdir = async function(file, ...args) {
          const result = await originalRead(file, ...args);
          if (activating && !advancedDuringScan && file === v1Assets) {
            advancedDuringScan = true;
            await advanceHost();
          }
          return result;
        };
        syncBuiltinESMExports();
      }
      try {
        orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
        await assert.rejects(completion, { code: disconnect ? "coordinator_closed" : "project_update_stale" });
        if (disconnect) {
          assert.equal(disconnected, true);
          assert.equal(activating, phase === "disconnect at activation");
        }
        if (phase === "final saved-work scan") assert.equal(advancedDuringScan, true);
      } finally {
        orchestrator.removeListener("guestEvent", onEvent);
        if (phase === "final saved-work scan") {
          filesystem.readdir = originalRead;
          syncBuiltinESMExports();
        }
      }
      assert.deepEqual(await readFile(currentPath), pointerBefore);
      assert.equal(await readFile(priorActiveAsset, "utf8"), "locally edited\n");
      assert.equal((await readdir(path.join(managedRoot, host.projectUuid, "active"))).length, 1);
      if (phase === "review") {
        await assert.rejects(access(path.join(metadataRoot, "manifests", `${revision2.manifest.manifestHash}.json`)), {
          code: "ENOENT",
        });
      }
    });
  }
});

test("reviewed refresh cannot replace a newer Active committed by a second receive during staging", { timeout: 10_000 }, async (t) => {
  let concurrentUpdate;
  const fixture = await updateFixture(t, {
    onConnect: async (connectionRead) => {
      if (connectionRead === 3) await concurrentUpdate();
    },
  });
  const revision3 = await publish(fixture.host, 3, "revision 3\n");
  const thirdSession = await sessionFixture(revision3, "session-three");
  fixture.seeds.push(thirdSession.seed);
  concurrentUpdate = () => receive({ session: thirdSession, managedRoot: fixture.managedRoot, stateRoot: fixture.stateRoot });

  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
  await assert.rejects(completion, { code: "project_update_stale" });
  assert(fixture.chunkReads.size > 0, "Concurrent receive must commit after rev2 starts staging");
  const current = JSON.parse(await readFile(fixture.currentPath, "utf8"));
  assert.equal(current.manifestHash, revision3.manifest.manifestHash);
  const revision2Name = `2-${fixture.revision2.manifest.manifestHash.slice(0, 12)}`;
  await assert.rejects(access(path.join(fixture.managedRoot, fixture.host.projectUuid, "active", revision2Name)), { code: "ENOENT" });
  assert.equal(await readFile(path.join(fixture.first.result.activePath, "Assets", "Guest.txt"), "utf8"),
    "guest's unsent local changes\n");
});

test("changed Publisher requires explicit trust and a decline preserves rev1", async () => {
  const root = await temporaryRoot();
  const seeds = [];
  try {
    const host = await createHost(root);
    const revision1 = await publish(host, 1, "revision 1\n");
    const managedRoot = path.join(root, "TeamForge Projects");
    const stateRoot = path.join(root, "Launcher State");
    const firstSession = await sessionFixture(revision1, "session-one");
    seeds.push(firstSession.seed);
    const first = await receive({ session: firstSession, managedRoot, stateRoot });
    const pointerPath = path.join(managedRoot, host.projectUuid, "metadata", "current.json");
    const pointerBefore = await readFile(pointerPath, "utf8");

    const replacementPublisher = generateIdentity("Replacement Publisher");
    const revision2 = await publish(host, 2, "publisher revision 2\n", replacementPublisher);
    const secondSession = await sessionFixture(revision2, "publisher-session");
    seeds.push(secondSession.seed);
    const declined = new TeamForgeGuestOrchestrator({ coordinatorFactory: secondSession.coordinatorFactory });
    const declinedEvents = [];
    trustDecision(declined, declinedEvents, false);
    await assert.rejects(() => declined.start({
      invite: JSON.stringify(secondSession.bootstrapInvite), managedRoot, stateRoot,
    }), { code: "publisher_not_trusted" });
    assert.equal(declinedEvents.some((event) => event.event === "trust" && event.reason === "mismatch"), true);
    assert.equal(await readFile(pointerPath, "utf8"), pointerBefore);
    assert.equal(await readFile(path.join(first.result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 1\n");

    const approved = await receive({ session: secondSession, managedRoot, stateRoot });
    assert.equal(approved.events.some((event) => event.event === "trust" && event.reason === "mismatch"), true);
    const trust = await readGuestTrustPin(path.join(stateRoot, "guest-core"), host.projectUuid);
    // Replacement approval is stored with the verified current Active pointer;
    // the old separate bootstrap pin cannot run ahead of activation.
    assert.equal(trust.pin.publisherKeyId, revision1.descriptor.publisherKeyId);
    const activePointer = JSON.parse(await readFile(pointerPath, "utf8"));
    assert.equal(activePointer.publisherKeyId, replacementPublisher.keyId);
    const inspected = await new TeamForgeGuestOrchestrator({
      coordinatorFactory: secondSession.coordinatorFactory,
    }).inspect({
      invite: JSON.stringify(secondSession.bootstrapInvite), managedRoot, stateRoot,
    });
    assert.equal(inspected.trustState, "valid");
    assert.equal(inspected.trustedPublisherFingerprint, replacementPublisher.keyId);
    const reopened = await receive({
      session: secondSession, managedRoot, stateRoot, reviewProjectUpdate: true,
    });
    assert.equal(reopened.events.some(event => event.event === "trust"), false,
      "A restarted Guest reads trust from its verified Active, not the older standalone bootstrap pin");
    assert.equal(await readFile(path.join(approved.result.activePath, "Assets", "Guest.txt"), "utf8"),
      "publisher revision 2\n");
  } finally {
    for (const seed of seeds) await seed.stop();
    await cleanup(root);
  }
});

test("failed rev2 transfer retains failure staging and preserves verified rev1 Active", async () => {
  const root = await temporaryRoot();
  const seeds = [];
  try {
    const host = await createHost(root);
    const revision1 = await publish(host, 1, "revision 1\n");
    const managedRoot = path.join(root, "TeamForge Projects");
    const stateRoot = path.join(root, "Launcher State");
    const firstSession = await sessionFixture(revision1, "session-one");
    seeds.push(firstSession.seed);
    const first = await receive({ session: firstSession, managedRoot, stateRoot });
    const metadataRoot = path.join(managedRoot, host.projectUuid, "metadata");
    const pointerBefore = await readFile(path.join(metadataRoot, "current.json"), "utf8");

    const revision2 = await publish(host, 2, "failed revision 2\n");
    const failedSession = await sessionFixture(revision2, "failed-session", { failChunks: true });
    seeds.push(failedSession.seed);
    const failed = new TeamForgeGuestOrchestrator({
      coordinatorFactory: failedSession.coordinatorFactory,
      syncOptions: { retryRounds: 0 },
    });
    await assert.rejects(() => failed.start({
      invite: JSON.stringify(failedSession.bootstrapInvite), managedRoot, stateRoot,
    }), { code: "direct_transfer_unavailable" });

    assert.equal(await readFile(path.join(metadataRoot, "current.json"), "utf8"), pointerBefore);
    assert.equal(await readFile(path.join(first.result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 1\n");
    const activeEntries = await readdir(path.join(managedRoot, host.projectUuid, "active"));
    assert.equal(activeEntries.length, 1);
    const stagingRoot = path.join(managedRoot, host.projectUuid, "staging");
    const failedStaging = await readdir(stagingRoot);
    assert(failedStaging.length >= 1);
    const states = await Promise.all(failedStaging.map(async (entry) => JSON.parse(await readFile(
      path.join(stagingRoot, entry, "status.json"), "utf8",
    ))));
    assert(states.some((status) => status.baselineRevision === 2 &&
      ["DirectTransferUnavailable", "Rejected"].includes(status.state)));
  } finally {
    for (const seed of seeds) await seed.stop();
    await cleanup(root);
  }
});

test("first Guest retains signed revision identity after live Coordinator advances mid-transfer", { timeout: 20000 }, async t => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const seeds = [];
  const receivers = [];
  let advance;
  t.after(async () => {
    for (const receiver of receivers) receiver.cancel();
    await advance?.catch(() => {});
    for (const seed of seeds.reverse()) await seed.stop();
    await server.stop();
    await cleanup(root);
  });
  const endpoint = await server.start();
  const serverAddress = `http://127.0.0.1:${endpoint.port}`;
  const realtimePath = endpoint.wsPath;
  const sessionId = "revision-after-first-chunk";
  const host = await createHost(root);
  await writeFile(path.join(host.sourceRoot, "Assets", "Stable.bin"), Buffer.alloc(65536, 42));
  const publishLive = async revision => {
    const publication = await publish(host, revision, `revision ${revision}\n`);
    seeds.push(await host.engine.startSeed({ publication, sessionId, publish: true,
      coordinatorOptions: { serverAddress, realtimePath, projectId: host.projectId, sessionId,
        userId: `host-${revision}`, userName: "Host" } }));
    return publication;
  };
  const first = await publishLive(1);
  const { bootstrapInvite } = signedSessionInvite(first, sessionId, serverAddress, realtimePath);
  const managedRoot = path.join(root, "Projects");
  const options = { invite: JSON.stringify(bootstrapInvite), managedRoot, stateRoot: path.join(root, "State"), reviewProjectUpdate: true };
  let coordinator;
  let firstProgress;
  const receiver = new TeamForgeGuestOrchestrator({
    coordinatorFactory(options) { return coordinator = new CoordinatorClient(options); },
    engineFactory(root) {
      const engine = new ProjectPeerEngine({ managedRoot: root });
      const sync = engine.syncFromSnapshot.bind(engine);
      engine.syncFromSnapshot = options => sync({ ...options, maxConcurrency: 1, onProgress(progress) {
        options.onProgress?.(progress);
        if (progress.transferredChunks === 1 && !advance) {
          firstProgress = progress;
          advance = Promise.all([
            once(coordinator, "project_baseline_changed", {signal: AbortSignal.timeout(7000)}), publishLive(2),
          ]).then(([[message], publication]) => {
            assert.equal(message.baseline.descriptorHash, publication.descriptor.descriptorHash);
            return publication;
          });
          void advance.catch(() => {});
        }
      } });
      return engine;
    }
  });
  receivers.push(receiver);
  const chunk = DirectTransferClient.prototype.chunk;
  const requests = [];
  t.mock.method(DirectTransferClient.prototype, "chunk", async function (...args) {
    const seedIndex = seeds.findIndex(seed => seed.transferToken === this.transferToken);
    const revision = ["A", "B"][seedIndex] ?? "unexpected seed";
    requests.push(revision);
    if (advance && revision === "A") await advance;
    return chunk.apply(this, args);
  });
  function approve(orchestrator, observed = []) {
    orchestrator.on("guestEvent", event => {
      if (event.event === "trust") {
        observed.push(event.baselineRevision);
        orchestrator.trust({ challengeId: event.challengeId, approved: true });
      }
    });
  }
  const seen = [];
  approve(receiver, seen);
  await assert.rejects(receiver.start(options), { code: "project_update_stale" });
  assert.ok(firstProgress);
  const second = await advance;
  assert.deepEqual(seen, [1]);
  assert.ok(requests.length >= 2);
  assert.ok(requests.every(revision => revision === "A"));
  const boundary = requests.length;
  const projectRoot = path.join(managedRoot, host.projectUuid);
  await assert.rejects(access(path.join(projectRoot, "metadata", "current.json")), { code: "ENOENT" });
  assert.deepEqual(await readdir(path.join(projectRoot, "active")), []);
  const retry = new TeamForgeGuestOrchestrator();
  receivers.push(retry);
  approve(retry);
  const result = await retry.start(options);
  assert.ok(requests.slice(boundary).includes("B"));
  assert.ok(requests.slice(boundary).every(revision => revision === "B"));
  const handoff = JSON.parse(await readFile(result.handoffPath, "utf8"));
  assert.equal(result.baselineRevision, 2);
  assert.equal(handoff.descriptorHash, second.descriptor.descriptorHash);
  assert.equal(handoff.manifestHash, second.manifest.manifestHash);
  assert.equal(await readFile(path.join(result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 2\n");
});

test("cancelling the Guest bridge before its first chunk allows an explicit receive on the same child", { timeout: 30_000 }, async (t) => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const { promise: firstRead, resolve: reportRead } = Promise.withResolvers();
  const { promise: holdFirstReceive, resolve: release } = Promise.withResolvers();
  let child, closed, seed;
  t.after(async () => {
    release();
    if (child && child.exitCode === null && child.signalCode === null && child.pid) child.kill("SIGKILL");
    if (closed) await closed.catch(() => {});
    await seed?.stop();
    await server.stop();
    await cleanup(root);
  });

  const endpoint = await server.start();
  const serverAddress = `http://127.0.0.1:${endpoint.port}`;
  const realtimePath = endpoint.wsPath;
  const sessionId = "cancel-before-first-chunk";
  const host = await createHost(root);
  const payload = Buffer.concat([Buffer.alloc(65_536, 42), Buffer.alloc(65_536, 43), Buffer.alloc(4_091, 44)]);
  await writeFile(path.join(host.sourceRoot, "Assets", "Cancel.bin"), payload);
  const publication = await publish(host, 1, "ordinary signed revision\n");
  const expectedHashes = [...new Set(publication.manifest.files.flatMap((file) => file.chunks.map(({ hash }) => hash)))].sort();
  const retryReads = [];
  let retry = false;
  const read = publication.store.read.bind(publication.store);
  t.mock.method(publication.store, "read", async (hash, ...args) => {
    if (retry) retryReads.push(hash);
    else {
      reportRead();
      await holdFirstReceive;
    }
    return read(hash, ...args);
  });
  seed = await host.engine.startSeed({
    publication, sessionId, publish: true,
    coordinatorOptions: { serverAddress, realtimePath, projectId: host.projectId, sessionId, userId: "host-fixture", userName: "Host" },
  });
  const { bootstrapInvite } = signedSessionInvite(publication, sessionId, serverAddress, realtimePath);
  const managedRoot = path.join(root, "Projects 한글");
  const stateRoot = path.join(root, "State with space");
  const metadataRoot = new ProjectPeerEngine({ managedRoot }).metadataRoot(host.projectUuid);
  const pointer = path.join(metadataRoot, "current.json");
  const chunkRoot = path.join(metadataRoot, "chunks");

  const cli = fileURLToPath(new URL("../src/guest-orchestrator-cli.mjs", import.meta.url));
  child = spawn(process.execPath, [cli], { stdio: ["pipe", "pipe", "pipe"] });
  closed = once(child, "close");
  const changed = new EventEmitter();
  const frames = [];
  let failure, exited = false;
  child.stderr.resume();
  child.stdin.on("error", () => { failure = "Guest child input closed unexpectedly."; changed.emit("frame"); });
  closed.then(() => { exited = true; changed.emit("frame"); }, () => {
    failure = "Guest child could not start."; changed.emit("frame");
  });
  const send = (frame) => child.stdin.write(JSON.stringify(frame) + "\n");
  createInterface({ input: child.stdout }).on("line", (line) => {
    try {
      const frame = JSON.parse(line);
      frames.push(frame);
      if (frame.event === "trust" && (frame.id === "start-cancel" || frame.id === "start-retry")) {
        send({ id: `approve-${frame.id}`, type: "trust", challengeId: frame.challengeId, approved: true });
      }
    } catch {
      failure = "Guest child emitted invalid JSON.";
    }
    changed.emit("frame");
  });
  async function terminal(id) {
    const signal = AbortSignal.timeout(10_000);
    while (!failure) {
      const frame = frames.find((entry) => entry.id === id && (entry.event === "complete" || entry.event === "error"));
      if (frame) return frame;
      if (exited) break;
      await once(changed, "frame", { signal });
    }
    throw new Error(failure || "Guest child exited before a terminal event.");
  }

  const options = { type: "start", invite: JSON.stringify(bootstrapInvite), managedRoot, stateRoot, reviewProjectUpdate: true };
  send({ ...options, id: "start-cancel" });
  // The real Seed has entered the first read, but sends no bytes until after cancellation.
  await Promise.race([firstRead, closed.then(() => { throw new Error("Guest child exited before the first Seed read."); })]);
  send({ id: "cancel", type: "cancel" });
  const cancelled = await terminal("cancel");
  assert.equal(cancelled.event, "complete");
  assert.deepEqual(cancelled.result, { accepted: true, state: "Cancelling" });
  const stopped = await terminal("start-cancel");
  assert.equal(stopped.event, "error");
  assert.equal(stopped.error.code, "guest_cancelled");
  assert.equal(stopped.error.diagnostics.transferState, "Cancelled");
  assert.equal(stopped.error.diagnostics.previousVerifiedActiveAvailable, false);
  await access(metadataRoot);
  await assert.rejects(access(pointer), { code: "ENOENT" });
  const cached = await readdir(chunkRoot, { recursive: true }).catch((error) => {
    if (error.code === "ENOENT") return [];
    throw error;
  });
  assert.deepEqual(cached, []);
  assert.equal(frames.some((frame) => frame.id === "start-cancel" && frame.event === "progress" && frame.completedChunks > 0), false);

  retry = true;
  release();
  send({ ...options, id: "start-retry" });
  const received = await terminal("start-retry");
  assert.equal(received.event, "complete");
  assert.equal(received.result.baselineRevision, 1);
  await access(pointer);
  assert.deepEqual(retryReads.sort(), expectedHashes, "retry must fetch each missing manifest hash exactly once");
  assert.deepEqual(await readFile(path.join(received.result.activePath, "Assets", "Cancel.bin")), payload);
  const handoff = await readFile(received.result.handoffPath);
  assert.equal(createHash("sha256").update(handoff).digest("hex"), received.result.handoffSha256);
  assert.equal(JSON.parse(handoff).manifestHash, publication.manifest.manifestHash);
  send({ id: "shutdown", type: "shutdown" });
  assert.equal((await terminal("shutdown")).event, "complete");
  assert.deepEqual(await closed, [0, null]);
  for (const id of ["start-cancel", "start-retry"]) {
    assert.equal(frames.filter((frame) => frame.id === id && (frame.event === "complete" || frame.event === "error")).length, 1);
  }
});

for (const [scenario, name] of Object.entries({
  unchanged: "actual Guest metadata rejection preserves prior verified Active",
  healthy: "actual Guest can use a healthy exact-baseline Seed advertised during metadata failure",
  limited: "actual Guest recognizes metadata limits in both registry rounds",
  mixed: "actual Guest keeps generic recovery when only the final registry round is metadata-limited",
})) {
  test(name, { timeout: 15_000 }, async t => {
    const fixture = await updateFixture(t);
    const { first, host, revision2, seeds } = fixture;
    const asset = path.join(first.result.activePath, "Assets", "Guest.txt");
    const before = await readFile(asset);
    const maxJsonBytes = Math.max(1_024, Buffer.byteLength(JSON.stringify(revision2.descriptor)));
    assert.ok(Buffer.byteLength(JSON.stringify(revision2.manifest)) > maxJsonBytes);
    const sessionId = "metadata-stage";
    const limited = await sessionFixture(revision2, sessionId, { maxJsonBytes });
    seeds.push(limited.seed);
    const other = await sessionFixture(revision2, sessionId, { maxJsonBytes });
    seeds.push(other.seed);
    limited.snapshot.peers.push({ ...other.snapshot.peers[0], connectionId: "second-known-seed", seedRank: 1 });
    limited.snapshot.peers.push({ ...fixture.secondSession.snapshot.peers[0],
      connectionId: "stale-view", baselineRevision: 1, seedRank: 2 });
    const replacement = scenario === "unchanged" ? null
      : await sessionFixture(revision2, sessionId, scenario === "healthy" ? {} : { maxJsonBytes });
    if (replacement) seeds.push(replacement.seed);
    let transientRequests = 0;
    if (scenario === "mixed") {
      const transient = createServer((_request, response) => {
        transientRequests += 1;
        response.writeHead(503, { "content-type": "application/json" });
        response.end(JSON.stringify({ error: "temporarily_unavailable" }));
      });
      transient.listen(0, "127.0.0.1");
      await once(transient, "listening");
      t.after(() => new Promise(resolve => transient.close(resolve)));
      const index = limited.snapshot.peers.findIndex(peer => peer.connectionId === "second-known-seed");
      limited.snapshot.peers[index] = { ...limited.snapshot.peers[index],
        endpoint: `http://127.0.0.1:${transient.address().port}` };
    }

    const { endpoint, transferToken } = limited.snapshot.peers[0];
    const probe = new DirectTransferClient({ endpoint, transferToken, sessionId, projectUuid: host.projectUuid,
      manifestHash: revision2.manifest.manifestHash });
    assert.equal((await probe.descriptor()).baselineRevision, 2);
    await assert.rejects(probe.manifest(), {
      code: "peer_http_error",
      details: { status: 413, serverErrorCode: "metadata_too_large", retryable: false, retryAfterMilliseconds: 0 },
    });

    // Use the production live-registry contract in the scenarios that
    // introduce a replacement Seed. The signed HTTP Seeds remain real.
    const coordinator = replacement
      ? Object.assign(new EventEmitter(), limited.coordinatorFactory())
      : limited.coordinatorFactory();
    const orchestrator = new TeamForgeGuestOrchestrator({
      coordinatorFactory: () => coordinator,
      syncOptions: { retryRounds: 0, seedRegistryWaitMilliseconds: 250 },
    });
    const input = new PassThrough();
    const output = new PassThrough();
    const send = frame => input.write(JSON.stringify(frame) + "\n");
    let terminal;
    const diagnostics = [];
    const reader = createInterface({ input: output });
    t.after(() => { reader.close(); input.destroy(); output.destroy(); });
    reader.on("line", line => {
      const frame = JSON.parse(line);
      if (frame.event === "diagnostic") {
        diagnostics.push(frame);
        // The downloader now waits on the existing Coordinator connection.
        // Advertise the replacement after that subscription is installed;
        // don't pretend a changed plain snapshot is a live registry event.
        if (replacement && frame.operation === "seed_registry_wait") {
          if (scenario === "mixed") {
            const index = limited.snapshot.peers.findIndex(peer => peer.connectionId === "second-known-seed");
            limited.snapshot.peers.splice(index, 1);
          }
          const ready = { ...replacement.snapshot.peers[0], connectionId: "replacement-ready", seedRank: 3 };
          limited.snapshot.peers.push(ready);
          coordinator.emit("project_peer_joined", ready);
        }
      }
      if (frame.event === "project_update_review") {
        send({ id: "review", type: "review_project_update", challengeId: frame.challengeId, approved: true });
      }
      if (frame.event === "trust") send({ id: "trust", type: "trust", challengeId: frame.challengeId, approved: true });
      if (frame.id === "refresh" && ["error", "complete"].includes(frame.event)) {
        terminal = frame;
        input.end();
      }
    });
    const bridge = runGuestBridge({ input, output, orchestrator });
    send({ id: "refresh", type: "start", invite: JSON.stringify(limited.bootstrapInvite),
      managedRoot: fixture.managedRoot, stateRoot: fixture.stateRoot, reviewProjectUpdate: true });
    await bridge;
    assert.deepEqual(await readFile(asset), before);
    assert.equal(diagnostics.filter(frame => frame.operation === "seed_registry_wait").length, replacement ? 1 : 0);
    if (scenario === "healthy") {
      assert.equal(terminal?.event, "complete");
      assert.equal(terminal.result.baselineRevision, 2);
      assert.equal(await readFile(path.join(terminal.result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 2\n");
      return;
    }
    assert.equal(terminal?.event, "error");
    if (scenario === "mixed") {
      assert.equal(transientRequests, 1);
      assert.equal(terminal.error.code, "direct_transfer_unavailable");
      assert.match(terminal.error.recoveryAction, /retry|try again/iu);
    } else {
      assert.equal(terminal.error.code, "metadata_too_large");
      assert.doesNotMatch(terminal.error.recoveryAction, /retry|try again|new invite/iu);
    }
    assert.equal(terminal.error.diagnostics.previousVerifiedActiveAvailable, true);
    assert.equal(terminal.error.diagnostics.activeRevision, 1);
    assert.equal(terminal.error.diagnostics.baselineRevision, 2);
    assert.equal(diagnostics.filter(frame => frame.code === "peer_http_error" && frame.operation === "baseline_metadata").length, replacement ? (scenario === "mixed" ? 4 : 5) : 2);
    await assertNoUpdateWrites(fixture);
  });
}
test("Guest refuses to activate after saved work changes during inbound staging", { timeout: 10_000 }, async t => {
  const fixture = await updateFixture(t);
  const originalActive = fixture.first.result.activePath;
  const edited = path.join(originalActive, "Assets", "Guest.txt");
  const saved = "Unity saved new local work during staging\n";
  const { orchestrator, review, completion } = await startUpdate(t, fixture);
  let wrote = false;
  const listener = event => {
    if (event.event === "progress" && event.state === "Activating" && !wrote) {
      wrote = true;
      writeFileSync(edited, saved);
    }
  };
  orchestrator.on("guestEvent", listener);
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
  try { await assert.rejects(completion, { code: "guest_saved_work_changed" }); }
  finally { orchestrator.removeListener("guestEvent", listener); }
  assert.equal(wrote, true, "the edit really happened after transfer and staging");
  assert.ok(fixture.chunkReads.size > 0, "this is not an early refusal before download");
  assert.deepEqual(await readFile(fixture.currentPath), fixture.currentBefore);
  assert.equal(await readFile(edited, "utf8"), saved);
  assert.equal((await readdir(path.dirname(originalActive))).length, 1);

  const accepted = await startUpdate(t, fixture);
  assert.equal(accepted.review.savedWork.state, "compared");
  assert.notEqual(accepted.review.challengeId, review.challengeId);
  accepted.orchestrator.reviewProjectUpdate({ challengeId: accepted.review.challengeId, approved: true });
  const result = await accepted.completion;
  assert.equal(result.baselineRevision, 2);
  assert.notEqual(result.activePath, originalActive);
  assert.equal(await readFile(edited, "utf8"), saved);
});

test("Guest reuses a chosen copy without activating over work saved after approval", { timeout: 10_000 }, async t => {
  const fixture = await updateFixture(t);
  const { first, revision2, host, chunkReads, currentPath, currentBefore } = fixture;
  const retained = path.join(first.result.activePath, "Assets", "Guest.txt");
  const selectedMatchingCopy = path.join(path.dirname(host.sourceRoot), "Selected donor");
  await cp(host.sourceRoot, selectedMatchingCopy, { recursive: true });
  await writeFile(path.join(selectedMatchingCopy, "ProjectSettings", "TeamForgeProject.json"),
    JSON.stringify(unityProjectDescriptorFromBaseline(revision2.descriptor)));
  const donorEdited = path.join(selectedMatchingCopy, "Assets", "Guest.txt");
  await writeFile(donorEdited, "different donor content");
  const donorBefore = await stat(donorEdited);
  const sourceHash = (asset) => revision2.manifest.files.find(file => file.path === asset).chunks[0].hash;
  const reused = sourceHash("Assets/Added.txt");
  const fetched = sourceHash("Assets/Guest.txt");
  assert.notEqual(reused, fetched);
  const saved = "Guest saved after approval while receiving the chosen copy";
  const firstTry = await startUpdate(t, fixture, undefined, selectedMatchingCopy);
  assert.equal(firstTry.review.savedWork.state, "compared");
  let wrote = false;
  const editDuringActivation = event => {
    if (event.event === "progress" && event.state === "Activating" && !wrote) {
      wrote = true;
      writeFileSync(retained, saved);
    }
  };
  firstTry.orchestrator.on("guestEvent", editDuringActivation);
  firstTry.orchestrator.reviewProjectUpdate({ challengeId: firstTry.review.challengeId, approved: true });
  try { await assert.rejects(firstTry.completion, { code: "guest_saved_work_changed" }); }
  finally { firstTry.orchestrator.removeListener("guestEvent", editDuringActivation); }
  assert.equal(wrote, true);
  assert.equal(chunkReads.has(fetched), true, "a changed donor file must be downloaded");
  assert.equal(chunkReads.has(reused), false, "the new and matching asset must come from the chosen copy");
  assert.deepEqual(await readFile(currentPath), currentBefore);
  assert.equal(await readFile(retained, "utf8"), saved);
  assert.equal((await readdir(path.dirname(first.result.activePath))).length, 1);
  const retry = await startUpdate(t, fixture, undefined, selectedMatchingCopy);
  assert.equal(retry.review.savedWork.state, "compared");
  assert.notEqual(retry.review.challengeId, firstTry.review.challengeId);
  retry.orchestrator.reviewProjectUpdate({ challengeId: retry.review.challengeId, approved: true });
  const result = await retry.completion;
  assert.equal(result.baselineRevision, 2);
  assert.notEqual(result.activePath, first.result.activePath);
  assert.equal(await readFile(path.join(result.activePath, "Assets", "Guest.txt"), "utf8"), "revision 2\n");
  assert.equal(await readFile(path.join(result.activePath, "Assets", "Added.txt"), "utf8"), "new approved Asset\n");
  assert.equal(await readFile(retained, "utf8"), saved);
  assert.equal(await readFile(donorEdited, "utf8"), "different donor content");
  assert.equal((await stat(donorEdited)).mtimeMs, donorBefore.mtimeMs);
});

test("Guest cancellation during the final saved-work scan preserves the active project", { timeout: 10_000 }, async t => {
  const fixture = await updateFixture(t);
  const originalActive = fixture.first.result.activePath;
  const assets = await realpath(path.join(originalActive, "Assets"));
  const { orchestrator, events, review, completion } = await startUpdate(t, fixture);
  const originalRead = filesystem.readdir;
  const originalStat = filesystem.lstat;
  let activating = false, cancellation, subsequentAssetStats = 0;
  const onEvent = event => {
    if (event.event === "progress" && event.state === "Activating") activating = true;
  };
  orchestrator.on("guestEvent", onEvent);
  filesystem.readdir = async function(file, ...args) {
    const result = await originalRead(file, ...args);
    if (activating && !cancellation && file === assets) cancellation = orchestrator.cancel();
    return result;
  };
  filesystem.lstat = async function(file, ...args) {
    if (cancellation && typeof file === "string" && file.startsWith(assets + path.sep)) subsequentAssetStats++;
    return originalStat(file, ...args);
  };
  syncBuiltinESMExports();
  try {
    orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
    await assert.rejects(completion, { code: "guest_cancelled" });
  } finally {
    filesystem.readdir = originalRead;
    filesystem.lstat = originalStat;
    syncBuiltinESMExports();
    orchestrator.removeListener("guestEvent", onEvent);
  }
  assert.equal(cancellation?.accepted, true, "the final scan must reach the original Assets directory");
  assert.equal(subsequentAssetStats, 0, "do not start another asset stat after cancellation");
  assert.deepEqual(await readFile(fixture.currentPath), fixture.currentBefore);
  assert.equal(await readFile(path.join(assets, "LocalOnly.txt"), "utf8"), "guest's new local asset\n");
  assert.equal(events.some(event => event.state === "Complete"), false);
  assert.equal((await readdir(path.dirname(originalActive))).length, 1);
  const retry = await startUpdate(t, fixture);
  retry.orchestrator.reviewProjectUpdate({ challengeId: retry.review.challengeId, approved: true });
  const received = await retry.completion;
  assert.equal(received.baselineRevision, 2, "the activation lock must be released for a fresh review");
  assert.notEqual(received.activePath, originalActive);
});

test("Guest bridge preflights a transient chosen copy before any Guest state writes and retains trust and handoff", { timeout: 20_000 }, async (t) => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const input = new PassThrough();
  const output = new PassThrough();
  const reader = createInterface({ input: output });
  let seed;
  let bridge;
  t.after(async () => {
    input.end();
    await bridge?.catch(() => {});
    reader.close();
    output.destroy();
    await seed?.stop();
    await server.stop();
    await cleanup(root);
  });
  const endpoint = await server.start();
  const serverAddress = "http://127.0.0.1:" + endpoint.port;
  const realtimePath = endpoint.wsPath;
  const sessionId = "guest-matching-copy";
  const host = await createHost(root);
  const asset = "Assets/Selected.bin";
  const chunk = 65_536;
  const exact = Buffer.concat([Buffer.alloc(chunk, 12), Buffer.alloc(chunk, 34)]);
  await writeFile(path.join(host.sourceRoot, asset), exact);
  const publication = await publish(host, 1, "matching revision\n");
  const seen = [];
  const read = publication.store.read.bind(publication.store);
  t.mock.method(publication.store, "read", async (hash, ...args) => {
    seen.push(hash);
    return await read(hash, ...args);
  });
  seed = await host.engine.startSeed({ publication, sessionId, publish: true,
    coordinatorOptions: { serverAddress, realtimePath, projectId: host.projectId, sessionId,
      userId: "donor-owner", userName: "Host" } });
  const { bootstrapInvite } = signedSessionInvite(publication, sessionId, serverAddress, realtimePath);
  const selectedMatchingCopy = path.join(root, "선택한 로컬 복사본");
  await cp(host.sourceRoot, selectedMatchingCopy, { recursive: true });
  await writeFile(path.join(selectedMatchingCopy, "ProjectSettings", "TeamForgeProject.json"),
    JSON.stringify(unityProjectDescriptorFromBaseline(publication.descriptor)));
  const edited = Buffer.from(exact);
  edited[chunk] = 56;
  const donorFile = path.join(selectedMatchingCopy, asset);
  await writeFile(donorFile, edited);
  const donorBefore = await stat(donorFile);
  const managedRoot = path.join(root, "Managed Projects");
  const stateRoot = path.join(root, "Launcher state");
  const start = { type: "start", invite: JSON.stringify(bootstrapInvite), managedRoot, stateRoot,
    selectedMatchingCopy, reviewProjectUpdate: true };
  const send = (frame) => input.write(JSON.stringify(frame) + "\n");
  const events = new EventEmitter();
  const frames = [];
  reader.on("line", line => {
    const frame = JSON.parse(line);
    frames.push(frame);
    events.emit("frame");
  });
  bridge = runGuestBridge({ input, output });
  const next = async predicate => {
    const signal = AbortSignal.timeout(10_000);
    for (;;) {
      const frame = frames.find(predicate);
      if (frame) return frame;
      await once(events, "frame", { signal });
    }
  };
  send({ ...start, id: "bad-type", selectedMatchingCopy: true });
  assert.equal((await next(f => f.event === "error")).error.code, "invalid_guest_request");
  send({ ...start, id: "overlap", stateRoot: path.join(selectedMatchingCopy, "not-created") });
  const overlap = await next(f => f.event === "error" && f.id === "overlap");
  assert.equal(overlap.error.code, "matching_copy_path_unavailable");
  await assert.rejects(access(managedRoot), { code: "ENOENT" });
  await assert.rejects(access(path.join(selectedMatchingCopy, "not-created")), { code: "ENOENT" });
  assert.deepEqual(seen, []);
  send({ ...start, id: "receive" });
  const trust = await next(f => f.id === "receive" && ["trust", "error"].includes(f.event));
  assert.equal(trust.event, "trust", JSON.stringify(trust.error));
  const changedHash = publication.manifest.files.find(file => file.path === asset).chunks[1].hash;
  assert.deepEqual(seen, [changedHash]);
  await assert.rejects(access(path.join(managedRoot, host.projectUuid, "metadata", "current.json")), { code: "ENOENT" });
  send({ id: "confirm", type: "trust", challengeId: trust.challengeId, approved: true });
  const finished = await next(f => f.id === "receive" && ["complete", "error"].includes(f.event));
  assert.equal(finished.event, "complete", JSON.stringify(finished.error));
  const handoff = JSON.parse(await readFile(finished.result.handoffPath, "utf8"));
  assert.equal(handoff.descriptorHash, publication.descriptor.descriptorHash);
  assert.deepEqual(await readFile(path.join(finished.result.activePath, asset)), exact);
  assert.deepEqual(await readFile(donorFile), edited);
  assert.equal((await stat(donorFile)).mtimeMs, donorBefore.mtimeMs);
  assert.equal(JSON.stringify(frames).includes(selectedMatchingCopy), false);
  assert.equal((await readdir(selectedMatchingCopy)).includes("not-created"), false);
});

test("a real Host republish while the selected copy is being read blocks cache reuse and activation", { timeout: 20_000 }, async t => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const seeds = [];
  const previousOpen = filesystem.open;
  const endpoint = await server.start();
  const serverAddress = "http://127.0.0.1:" + endpoint.port;
  const realtimePath = endpoint.wsPath;
  const sessionId = "matching-copy-live-republish";
  const host = await createHost(root);
  const publishLive = async (revision) => {
    const publication = await publish(host, revision, "revision " + revision + "\n");
    seeds.push(await host.engine.startSeed({
      publication, sessionId, publish: true,
      coordinatorOptions: { serverAddress, realtimePath, projectId: host.projectId, sessionId,
        userId: "host-" + revision, userName: "Host" },
    }));
    return publication;
  };
  t.after(async () => {
    filesystem.open = previousOpen;
    syncBuiltinESMExports();
    for (const seed of seeds.reverse()) await seed.stop();
    await server.stop();
    await cleanup(root);
  });
  const first = await publishLive(1);
  const { bootstrapInvite } = signedSessionInvite(first, sessionId, serverAddress, realtimePath);
  const managedRoot = path.join(root, "Managed");
  const stateRoot = path.join(root, "State");
  const selectedMatchingCopy = path.join(root, "Selected");
  await cp(host.sourceRoot, selectedMatchingCopy, { recursive: true });
  await writeFile(path.join(selectedMatchingCopy, "ProjectSettings", "TeamForgeProject.json"),
    JSON.stringify(unityProjectDescriptorFromBaseline(first.descriptor)));
  const sourceAsset = path.join(selectedMatchingCopy, "Assets", "Guest.txt");
  const canonicalAsset = await realpath(sourceAsset);
  const sourceBefore = await stat(sourceAsset);
  let coordinator, advanced = false, trustCount = 0;
  const orchestrator = new TeamForgeGuestOrchestrator({
    coordinatorFactory: (options) => {
      coordinator = new CoordinatorClient(options);
      return coordinator;
    },
  });
  orchestrator.on("guestEvent", event => { if (event.event === "trust") trustCount++; });
  filesystem.open = async function(file, ...args) {
    const handle = await previousOpen(file, ...args);
    if (file !== canonicalAsset) return handle;
    const read = handle.read.bind(handle);
    handle.read = async (...readArgs) => {
      const receipt = await read(...readArgs);
      if (advanced) return receipt;
      advanced = true;
      const [second, [message]] = await Promise.all([
        publishLive(2),
        once(coordinator, "project_baseline_changed", { signal: AbortSignal.timeout(10_000) }),
      ]);
      assert.equal(message.baseline.descriptorHash, second.descriptor.descriptorHash);
      return receipt;
    };
    return handle;
  };
  syncBuiltinESMExports();
  await assert.rejects(orchestrator.start({
    invite: JSON.stringify(bootstrapInvite), managedRoot, stateRoot, selectedMatchingCopy, reviewProjectUpdate: true,
  }), { code: "project_update_stale" });
  assert.equal(advanced, true);
  assert.equal(trustCount, 0);
  const metadata = path.join(managedRoot, first.project.projectUuid, "metadata");
  await assert.rejects(access(path.join(metadata, "current.json")), { code: "ENOENT" });
  await assert.rejects(access(path.join(metadata, "published.json")), { code: "ENOENT" });
  await assert.rejects(access(path.join(metadata, "chunks")), { code: "ENOENT" });
  assert.equal(await readFile(sourceAsset, "utf8"), "revision 1\n");
  assert.equal((await stat(sourceAsset)).mtimeMs, sourceBefore.mtimeMs);
});

test("Guest recovers saved work after each approved Publisher change, but not with a foreign trust pin", { timeout: 30_000 }, async t => {
  const f = await updateFixture(t, { publisher: generateIdentity("Second Publisher") });
  const { orchestrator, review, completion } = await startUpdate(t, f);
  const guestStateRoot = path.join(f.stateRoot, "guest-core");
  const roots = { managedRoot: f.managedRoot, stateRoot: f.stateRoot };
  const outputParent = path.join(path.dirname(f.managedRoot), "Recovered");
  await mkdir(outputParent);
  const list = async () => {
    const { revisions, unavailable } = await listGuestSavedWork(roots, []);
    return { revisions: revisions.map(row => row.previousRevision), unavailable };
  };
  const recover = previousProjectPath => recoverGuestSavedWork(
    { ...roots, type: "recover_saved_work", previousProjectPath, outputParent }, []);
  const saved = ({ output }, file) => readFile(path.join(output, file), "utf8");
  const first = f.first.result.activePath;

  // Trusting the new Publisher is not yet activating its revision.
  assert.deepEqual(await list(), { revisions: [], unavailable: 0 });
  await assert.rejects(recover(first), { code: "invalid_recovery_selection" });
  orchestrator.reviewProjectUpdate({ challengeId: review.challengeId, approved: true });
  const second = (await completion).activePath;
  assert.deepEqual(await list(), { revisions: [1], unavailable: 0 });
  const draft = await recover(first);
  assert.equal(await saved(draft, "candidate/Assets/Guest.txt"), "revision 2\n");
  assert.equal(await saved(draft, "unmerged-local/Assets/Guest.txt"), "guest's unsent local changes\n");
  assert.equal(await saved(draft, "candidate/Assets/LocalOnly.txt"), "guest's new local asset\n");

  // After another change the pin names neither the current nor the recovered revision's Publisher.
  await writeFile(path.join(second, "Assets", "SecondLocal.txt"), "saved on revision 2\n");
  const revision3 = await publish(f.host, 3, "revision 3\n", generateIdentity("Third Publisher"));
  const session = await sessionFixture(revision3, "session-three");
  f.seeds.push(session.seed);
  await receive({ session, managedRoot: f.managedRoot, stateRoot: f.stateRoot });
  assert.deepEqual(await list(), { revisions: [2, 1], unavailable: 0 });
  assert.equal(await saved(await recover(second), "candidate/Assets/SecondLocal.txt"), "saved on revision 2\n");

  const { pin } = await readGuestTrustPin(guestStateRoot, f.host.projectUuid);
  assert.equal(pin.publisherKeyId, f.revision1.descriptor.publisherKeyId, "recovery must not rewrite the pin");
  const outputs = await readdir(outputParent);
  const refused = async () => {
    assert.deepEqual(await list(), { revisions: [], unavailable: 1 });
    await assert.rejects(recover(first), { code: "recovery_trust_unavailable" });
    assert.deepEqual(await readdir(outputParent), outputs);
  };
  for (const foreign of [{ publisherKeyId: generateIdentity("Never received").keyId },
    { ownerKeyId: generateIdentity("Other Owner").keyId }]) {
    await writeGuestTrustPin(guestStateRoot, { ...pin, ...foreign });
    await refused();
  }
  // The history that links the pin to this Project must still carry a valid signature.
  await writeGuestTrustPin(guestStateRoot, pin);
  const proof = path.join(f.metadataRoot, "descriptors", `${f.revision1.descriptor.descriptorHash}.json`);
  const signed = await readFile(proof, "utf8");
  await writeFile(proof, JSON.stringify({ ...JSON.parse(signed), unityVersion: "6000.0.1f1" }));
  await refused();
  await writeFile(proof, signed);
  assert.deepEqual(await list(), { revisions: [2, 1], unavailable: 0 });
});

test("a previously verified Guest with complete cached content can reopen the same live Baseline without an external Seed", { timeout: 20_000 }, async t => {
  const root = await temporaryRoot();
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const listening = await server.start();
  const serverAddress = "http://127.0.0.1:" + listening.port;
  const realtimePath = listening.wsPath;
  const sessionId = "cached-guest-return";
  const host = await createHost(root);
  const publication = await publish(host, 1, "approved baseline\n");
  const seed = await host.engine.startSeed({ publication, sessionId, publish: true,
    coordinatorOptions: { serverAddress, realtimePath, projectId: host.projectId, sessionId,
      userId: "cached-return-host", userName: "Host" } });
  const observer = new CoordinatorClient({ serverAddress, realtimePath, projectId: host.projectId, sessionId,
    userId: "cached-return-observer", userName: "Observer" });
  t.after(async () => { observer.close(); await seed.stop(); await server.stop(); await cleanup(root); });
  const { bootstrapInvite } = signedSessionInvite(publication, sessionId, serverAddress, realtimePath);
  const managedRoot = path.join(root, "Projects");
  const stateRoot = path.join(root, "State");
  const options = { invite: JSON.stringify(bootstrapInvite), managedRoot, stateRoot, reviewProjectUpdate: true };
  const first = new TeamForgeGuestOrchestrator();
  const events = [];
  trustDecision(first, events);
  const received = await first.start(options);
  const currentPath = path.join(managedRoot, host.projectUuid, "metadata", "current.json");
  const current = await readFile(currentPath);
  const edited = path.join(received.activePath, "Assets", "Guest.txt");
  await writeFile(edited, "preserve local work\n");
  await observer.connect();
  const gone = once(observer, "project_peer_left", { signal: AbortSignal.timeout(5_000) });
  await seed.stop();
  await gone;
  const latest = await observer.connect();
  assert.equal(latest.baseline.descriptorHash, publication.descriptor.descriptorHash);
  assert.equal(latest.peers.filter(peer => peer.endpoint && peer.transferToken && peer.seedRank < 99).length, 0);
  const rerun = new TeamForgeGuestOrchestrator({ syncOptions: { seedRegistryWaitMilliseconds: 0 } });
  const retryEvents = [];
  trustDecision(rerun, retryEvents);
  const reopened = await rerun.start(options);
  assert.equal(reopened.activePath, received.activePath);
  assert.equal(reopened.baselineRevision, received.baselineRevision);
  assert.deepEqual(await readFile(currentPath), current);
  assert.equal(await readFile(edited, "utf8"), "preserve local work\n");
  assert.equal(retryEvents.some(event => event.event === "trust" || event.event === "project_update_review"), false);
  const verified = retryEvents.findLast(event => event.event === "progress" && event.state === "Verifying" && Number.isInteger(event.completedChunks));
  assert.ok(verified);
  assert.equal(verified.transferredBytes, 0);
  assert.equal(verified.completedChunks, verified.totalChunks);

  let reentryCoordinator, interruptedHandoff;
  const interrupted = new TeamForgeGuestOrchestrator({
    syncOptions: { seedRegistryWaitMilliseconds: 0 },
    coordinatorFactory: opts => (reentryCoordinator = new CoordinatorClient(opts)),
    handoffWriter: async (guestStateRoot, value) => {
      const handoffRoot = path.join(guestStateRoot, "handoff");
      await mkdir(handoffRoot, { recursive: true });
      interruptedHandoff = path.join(handoffRoot, randomUUID() + ".json");
      const bytes = Buffer.from(JSON.stringify(value));
      await writeFile(interruptedHandoff, bytes, { flag: "wx", mode: 0o600 });
      reentryCoordinator.close();
      return { handoffPath: interruptedHandoff, handoffSha256: sha256(bytes) };
    },
  });
  const interruptedEvents = [];
  trustDecision(interrupted, interruptedEvents);
  await assert.rejects(interrupted.start(options), { code: "coordinator_closed" });
  assert.ok(interruptedHandoff);
  await assert.rejects(access(interruptedHandoff), { code: "ENOENT" });
  assert.equal(interruptedEvents.some(event => event.state === "Complete"), false);
  assert.deepEqual(await readFile(currentPath), current);
  assert.equal(await readFile(edited, "utf8"), "preserve local work\n");

  const fresh = new TeamForgeGuestOrchestrator({ syncOptions: { seedRegistryWaitMilliseconds: 0 } });
  const freshEvents = [];
  trustDecision(fresh, freshEvents);
  await assert.rejects(fresh.start({ ...options, managedRoot: path.join(root, "Fresh"), stateRoot: path.join(root, "Fresh State") }),
    { code: "baseline_unavailable" });
  assert.equal(freshEvents.some(event => event.state === "Complete"), false);

  const chunk = publication.manifest.files.find(file => file.path === "Assets/Guest.txt").chunks[0];
  const chunkPath = path.join(path.dirname(currentPath), "chunks", chunk.hash.slice(0, 2), chunk.hash);
  const original = await readFile(chunkPath);
  const corrupted = Buffer.from(original);
  corrupted[0] ^= 1;
  await writeFile(chunkPath, corrupted);
  const incomplete = new TeamForgeGuestOrchestrator({ syncOptions: { seedRegistryWaitMilliseconds: 0 } });
  const incompleteEvents = [];
  trustDecision(incomplete, incompleteEvents);
  await assert.rejects(incomplete.start(options), { code: "baseline_unavailable" });
  assert.equal(incompleteEvents.some(event => event.state === "Complete"), false);
  assert.deepEqual(await readFile(currentPath), current);
  assert.equal(await readFile(edited, "utf8"), "preserve local work\n");
  await writeFile(chunkPath, original);

  // Even a complete old cache must not stand in for a different current signed Baseline.
  const second = await publish(host, 2, "new approved baseline\n");
  const changed = once(observer, "project_baseline_changed", { signal: AbortSignal.timeout(5_000) });
  const newerSeed = await host.engine.startSeed({ publication: second, sessionId, publish: true,
    coordinatorOptions: { serverAddress, realtimePath, projectId: host.projectId, sessionId,
      userId: "cached-return-host-2", userName: "Host" } });
  t.after(() => newerSeed.stop());
  await changed;
  const newerGone = once(observer, "project_peer_left", { signal: AbortSignal.timeout(5_000) });
  await newerSeed.stop();
  await newerGone;
  const stale = new TeamForgeGuestOrchestrator({ syncOptions: { seedRegistryWaitMilliseconds: 0 } });
  const staleEvents = [];
  trustDecision(stale, staleEvents);
  await assert.rejects(stale.start(options), { code: "baseline_unavailable" });
  assert.equal(staleEvents.some(event => event.state === "Complete"), false);
  assert.deepEqual(await readFile(currentPath), current);
  assert.equal(await readFile(edited, "utf8"), "preserve local work\n");
});
