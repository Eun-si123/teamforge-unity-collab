#!/usr/bin/env node
import { mkdir } from "node:fs/promises";
import { createHash, timingSafeEqual } from "node:crypto";
import path from "node:path";
import process from "node:process";
import { createInterface } from "node:readline/promises";
import { ProjectPeerEngine, CoordinatorClient } from "./project-peer.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { validateMatchingCopySource } from "./matching-copy-preview.mjs";
import { loadInvite } from "./invite.mjs";
import { ChunkStore } from "./content-store.mjs";
import { inspectWp6ActiveSceneProvenance, inspectWp6ActivePrefabSource } from "./wp6-active-scene-provenance.mjs";
import { DOWNLOAD_STATES, PRODUCT_VERSION } from "./constants.mjs";
import { TeamForgePeerError, fail } from "./errors.mjs";
import { loadLaunchSettings } from "./launch-settings.mjs";
import { peerIdentity } from "./peer-client-identity.mjs";
import { integerOption } from "./cli-numeric.mjs";
import {
  LEGACY_CONNECTION_DEFAULTS,
  LEGACY_TRANSFER_DEFAULTS,
} from "./policy-profile.mjs";
import {
  assessWindowsUnityActivePath,
  enforceNoOpPublishPolicy,
  transferRateOption,
} from "./cli-policy.mjs";
import {
  createPublishReviewFingerprint,
  launchSettingsDigest,
  publicPublishReview,
} from "./publication-plan.mjs";

import { recoverDetachedSavedWork } from "./detached-saved-work-recovery.mjs";

const LIFECYCLE_CHANNEL = "teamforge-lifecycle-v1";
const lifecycleInstanceId = String(process.env.TEAMFORGE_LIFECYCLE_INSTANCE_ID ?? "");
const lifecycleToken = String(process.env.TEAMFORGE_LIFECYCLE_TOKEN ?? "");
const lifecycleEnabled = lifecycleInstanceId.length > 0 && lifecycleToken.length >= 32 &&
  typeof process.send === "function";

function lifecycleTokenMatches(candidate) {
  const left = Buffer.from(String(candidate), "utf8");
  const right = Buffer.from(lifecycleToken, "utf8");
  return left.length === right.length && timingSafeEqual(left, right);
}

function sendLifecycle(type, payload = {}) {
  if (!lifecycleEnabled || !process.connected) return;
  process.send({
    channel: LIFECYCLE_CHANNEL,
    type,
    kind: "seed",
    instanceId: lifecycleInstanceId,
    ...payload,
  }, () => {});
}

function parseArguments(argv) {
  const positional = [];
  const options = {};
  let valuedVerbose = false;
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    if (argument === "--") {
      for (const remaining of argv.slice(index + 1)) positional.push(remaining);
      break;
    }
    if (!argument.startsWith("--")) {
      positional.push(argument);
      continue;
    }
    const equals = argument.indexOf("=");
    if (equals >= 0) {
      const name = argument.slice(2, equals);
      if (name === "verbose") valuedVerbose = true;
      options[name] = argument.slice(equals + 1);
      continue;
    }
    const name = argument.slice(2);
    if (argv[index + 1] !== undefined && !argv[index + 1].startsWith("--")) {
      if (name === "verbose") valuedVerbose = true;
      options[name] = argv[index + 1];
      index += 1;
    } else {
      options[name] = true;
    }
  }
  return { positional, options, valuedVerbose };
}

function endgameModeOption(options) {
  const value = options["endgame-mode"] ?? "off";
  if (!["off", "hedged"].includes(value)) {
    fail("invalid_cli_option", "--endgame-mode must be off or hedged.");
  }
  return value;
}

function concurrencyModeOption(options) {
  const value = options["concurrency-mode"] ?? "fixed";
  if (!["fixed", "adaptive"].includes(value)) {
    fail("invalid_cli_option", "--concurrency-mode must be fixed or adaptive.");
  }
  return value;
}

function chunkOrderOption(options) {
  const value = options["chunk-order"] ?? "manifest";
  if (!["manifest", "rarest-first"].includes(value)) {
    fail("invalid_cli_option", "--chunk-order must be manifest or rarest-first.");
  }
  return value;
}

function peerSelectionOption(options) {
  const value = options["peer-selection"] ?? "balanced";
  if (!["balanced", "verified-throughput"].includes(value)) {
    fail("invalid_cli_option", "--peer-selection must be balanced or verified-throughput.");
  }
  return value;
}

function required(options, name) {
  const value = options[name];
  if (typeof value !== "string" || value.trim().length === 0) {
    fail("missing_cli_option", `--${name} is required.`);
  }
  return value;
}

function defaultManagedRoot(options, launch = null) {
  return launch?.managedRoot ??
    path.resolve(options["managed-root"] || process.env.TEAMFORGE_MANAGED_ROOT || "TeamForgeProjects");
}

function coordinatorOptions(
  options,
  identity,
  projectId,
  sessionId,
  serverAddress,
  realtimePath,
  authenticationEnvironmentVariable = "TEAMFORGE_AUTH_TOKEN",
) {
  return {
    serverAddress,
    realtimePath,
    authenticationToken: String(
      options["auth-token"] ?? process.env[authenticationEnvironmentVariable] ?? "",
    ),
    userId: identity.userId,
    userName: identity.userName,
    projectId,
    sessionId,
  };
}



function rejectUnsafeLaunchOverrides(options) {
  for (const name of ["project-root", "project-id", "project-uuid", "session", "managed-root", "manifest-hash"]) {
    if (options[name] !== undefined) {
      fail(
        "unsafe_launch_override",
        `--${name} cannot override Unity-exported launch settings; export a new settings file instead.`,
      );
    }
  }
}

function print(value) {
  process.stdout.write(`${JSON.stringify(value, null, 2)}\n`);
}

async function waitForSignal(seedIdentity = null, statusDetails = () => ({})) {
  return new Promise((resolve) => {
    let settled = false;
    const finish = (reason, requestId = "") => {
      if (settled) return;
      settled = true;
      process.off("SIGINT", onSigint);
      process.off("SIGTERM", onSigterm);
      if (lifecycleEnabled) {
        process.off("message", onMessage);
        process.off("disconnect", onDisconnect);
      }
      resolve({ reason, requestId });
    };
    const onSigint = () => finish("SIGINT");
    const onSigterm = () => finish("SIGTERM");
    const onDisconnect = () => finish("parent_disconnect");
    const onMessage = (message) => {
      if (!message || message.channel !== LIFECYCLE_CHANNEL ||
          message.instanceId !== lifecycleInstanceId || !lifecycleTokenMatches(message.token)) {
        return;
      }
      if (message.type === "status") {
        sendLifecycle("status", {
          requestId: message.requestId ?? "",
          identity: seedIdentity,
          stopping: false,
          ...statusDetails(),
        });
      } else if (message.type === "stop") {
        finish("ipc", message.requestId ?? "");
      }
    };
    process.once("SIGINT", onSigint);
    process.once("SIGTERM", onSigterm);
    if (lifecycleEnabled) {
      process.on("message", onMessage);
      process.once("disconnect", onDisconnect);
    }
  });
}

async function trustApproval(options, summary) {
  process.stdout.write(
    `Publisher fingerprint: ${summary.publisherFingerprint}\n` +
    `Owner fingerprint:     ${summary.ownerKeyId}\n` +
    `Files: ${summary.totalFiles}, bytes: ${summary.totalBytes}, scripts: ${summary.containsScripts}, packages: ${summary.containsPackages}\n`,
  );
  if (typeof options["approve-publisher"] === "string") {
    return options["approve-publisher"] === summary.publisherFingerprint;
  }
  if (!process.stdin.isTTY || !process.stdout.isTTY) {
    return false;
  }
  const prompt = createInterface({ input: process.stdin, output: process.stdout });
  try {
    const answer = await prompt.question("Type the complete Publisher fingerprint to activate this project: ");
    return answer.trim() === summary.publisherFingerprint;
  } finally {
    prompt.close();
  }
}

async function waitForLifecyclePublishConfirmation(fingerprint) {
  sendLifecycle("publish_review", { fingerprint });
  return new Promise((resolve, reject) => {
    const finish = (callback, value) => {
      process.off("message", onMessage);
      process.off("disconnect", onDisconnect);
      callback(value);
    };
    const onDisconnect = () => finish(
      reject,
      new TeamForgePeerError("publish_cancelled", "Publish parent disconnected before confirmation."),
    );
    const onMessage = (message) => {
      if (!message || message.channel !== LIFECYCLE_CHANNEL ||
          message.instanceId !== lifecycleInstanceId || !lifecycleTokenMatches(message.token)) {
        return;
      }
      if (message.type === "cancel_publish") {
        finish(reject, new TeamForgePeerError("publish_cancelled", "Publish review was cancelled."));
      } else if (message.type === "confirm_publish") {
        if (message.fingerprint !== fingerprint || message.confirmation !== "PUBLISH") {
          finish(reject, new TeamForgePeerError(
            "source_changed",
            "Publish confirmation did not match the exact current review fingerprint.",
          ));
          return;
        }
        finish(resolve);
      }
    };
    process.on("message", onMessage);
    process.once("disconnect", onDisconnect);
  });
}

async function confirmPublish(options, review, fingerprint = "") {
  print({
    publishReview: publicPublishReview(review),
  });
  if (lifecycleEnabled) {
    await waitForLifecyclePublishConfirmation(fingerprint);
    return;
  }
  if (options["confirm-publish"] === true) {
    return;
  }
  if (options["confirm-publish"] !== undefined) {
    fail("invalid_publish_confirmation", "Use --confirm-publish as a flag without a value.");
  }
  if (!process.stdin.isTTY || !process.stdout.isTTY) {
    fail(
      "publish_confirmation_required",
      "Non-interactive Publish requires the explicit --confirm-publish flag after reviewing the diff.",
    );
  }
  const prompt = createInterface({ input: process.stdin, output: process.stdout });
  try {
    const answer = await prompt.question("Type PUBLISH to publish this Baseline: ");
    if (answer.trim() !== "PUBLISH") {
      fail("publish_cancelled", "Publish confirmation was not provided; no Baseline was sent.");
    }
  } finally {
    prompt.close();
  }
}

function help() {
  process.stdout.write(`TeamForge Project Peer ${PRODUCT_VERSION}

Commands:
  publish --launch-settings FILE
  publish --project-root PATH --project-id NAME --session NAME [--server URL]
  seed --launch-settings FILE
  seed --project-id NAME --session NAME [--server URL]
  repair-source-descriptor --launch-settings FILE
  sync --invite FILE [--approve-publisher FINGERPRINT]
    [--reuse-matching-copy ABSOLUTE_PROJECT_PATH] (first receive; separate exact signed Project copy)
    Specify a new --managed-root under an existing directory. The pilot checks up
    to 64 MiB of signed files and reuses up to 8 MiB. Retry without this option
    to use the network and any verified chunks already cached.
  status --project-id NAME [--project-uuid UUID] [--verbose]
  wp6-scene-source --project-uuid UUID --scene-path Assets/.../Name.unity --scene-guid LOWERCASE_HEX32
  wp6-prefab-source --project-uuid UUID --scene-path Assets/.../Name.unity --scene-guid LOWERCASE_HEX32
  invite create --project-id NAME --session NAME --server URL --output FILE
  invite import --file FILE
  owner-key backup --project-id NAME --output FILE
  init-owner --output FILE                         (advanced)
  recover-saved-work --project-uuid UUID --previous-revision NUMBER
    --previous-manifest-hash SHA256 --previous-descriptor-hash SHA256 --output-parent PATH
    [--take-guest TOKEN[,TOKEN]] (advanced local draft; explicit whole-Scene choices)

Connection and transfer options:
  --managed-root PATH  --realtime-path PATH  --auth-token TOKEN
  --host ADDRESS  --port NUMBER  --endpoint PUBLIC_DIRECT_ENDPOINT
  --advertised-host HOST (keeps the actual bound port/path; mutually exclusive with --endpoint)
  --concurrency NUMBER (default 4)  --retry-rounds NUMBER (default 3)
  --concurrency-mode fixed|adaptive (default fixed; experimental)
  --endgame-mode off|hedged (default off; experimental)
  --retry-base-ms NUMBER  --retry-max-ms NUMBER
  --max-bytes-per-second NUMBER (seed upload limiter; legacy sync alias)
  --partial-seed-max-bytes-per-second NUMBER (sync partial-seed upload limiter)
  --force-new-revision (allow a no-content-change Publish to advance revision)
  --confirm-publish (required for non-interactive Publish)

Raw UUID, revision, hashes, and public keys are intentionally not normal inputs.
Key rotation and ownership transfer are unsupported and fail closed in v0.5.1.
`);
}

async function main() {
  const { positional, options, valuedVerbose } = parseArguments(process.argv.slice(2));
  // Both local diagnostics have the same argument and offline-only contract.
  const inspectPrefabs = positional[0] === "wp6-prefab-source";
  const command = inspectPrefabs ? "wp6-scene-source" : positional[0];
  if (!command || command === "help" || command === "-h" || options.help) {
    help();
    return;
  }
  // Only nested command families take a second positional word. Refuse
  // trailing words before even loading settings or constructing the engine.
  const positionalLimit = command === "owner-key" || command === "invite" ? 2 :
    ["init-owner", "status", "recover-saved-work", "wp6-scene-source", "repair-source-descriptor", "publish", "seed", "sync"]
      .includes(command) ? 1 : Infinity;
  if (positional.length > positionalLimit) {
    fail("invalid_cli_argument", "Unexpected positional argument. Use --help for supported command syntax.");
  }
  if (command === "status" && valuedVerbose) {
    fail("invalid_cli_option", "--verbose does not take a value.");
  }
  if (options["reuse-matching-copy"] !== undefined && command !== "sync") {
    fail("invalid_cli_option", "--reuse-matching-copy is supported only by sync.");
  }
  let launch = null;
  if (options["launch-settings"] !== undefined) {
    if (!["publish", "seed", "repair-source-descriptor"].includes(command)) {
      fail(
        "invalid_launch_settings_command",
        "--launch-settings is supported only by publish, seed, and repair-source-descriptor.",
      );
    }
    rejectUnsafeLaunchOverrides(options);
    launch = await loadLaunchSettings(required(options, "launch-settings"), { requireSeedSource: true });
  }
  const managedRoot = defaultManagedRoot(options, launch);
  const engine = new ProjectPeerEngine({ managedRoot });

  if (command === "init-owner") {
    print(await engine.initOwner({ outputPath: required(options, "output"), label: options.label }));
    return;
  }
  if (command === "owner-key") {
    if (positional[1] !== "backup") {
      fail("unsupported_key_operation", "Only 'owner-key backup' is supported; rotation and transfer fail closed.");
    }
    print(await engine.backupOwnerKey({
      projectId: required(options, "project-id"),
      outputPath: required(options, "output"),
    }));
    return;
  }
  if (command === "invite") {
    if (positional[1] === "create") {
      const created = await engine.createInvite({
        projectId: required(options, "project-id"),
        serverAddress: required(options, "server"),
        realtimePath: options["realtime-path"] || LEGACY_CONNECTION_DEFAULTS.realtimePath,
        sessionId: required(options, "session"),
        outputPath: required(options, "output"),
      });
      print({
        created: true,
        projectId: created.invite.projectId,
        ownerFingerprint: created.invite.ownerKeyId,
        outputPath: created.outputPath,
      });
      return;
    }
    if (positional[1] === "import") {
      const imported = await engine.importInvite({ invitePath: required(options, "file") });
      print({ imported: true, projectId: imported.project.projectId, storedAt: imported.destination });
      return;
    }
    fail("invalid_command", "Use 'invite create' or 'invite import'.");
  }
  if (command === "status") {
    print(await engine.status({
      projectId: required(options, "project-id"),
      projectUuid: options["project-uuid"],
      verbose: options.verbose === true,
    }));
    return;
  }

  if (command === "recover-saved-work") {
    const previousRevision = required(options, "previous-revision");
    if (!/^[1-9][0-9]*$/u.test(previousRevision))
      fail("invalid_recovery_selection", "The previous revision must be a positive integer.");
    print(await recoverDetachedSavedWork({
      managedRoot, projectUuid: required(options, "project-uuid"),
      previousRevision: Number(previousRevision),
      previousManifestHash: required(options, "previous-manifest-hash"),
      previousDescriptorHash: required(options, "previous-descriptor-hash"),
      outputParent: required(options, "output-parent"),
      takeGuestTokens: options["take-guest"] === undefined ? [] : required(options,"take-guest").split(","),
    }));
    return;
  }

  if (command === "wp6-scene-source") {
    // Read-only offline diagnostic; no client identity creation/network.
    const projectUuid = required(options, "project-uuid");
    const managed = new ManagedProjectStore({
      managedRoot, projectUuid,
      chunkStore: new ChunkStore(path.join(managedRoot, projectUuid, "metadata", "chunks")),
    });
    const inspect = inspectPrefabs ? inspectWp6ActivePrefabSource : inspectWp6ActiveSceneProvenance;
    print(await inspect({
      managed,
      scenePath: required(options, "scene-path"),
      sceneGuid: required(options, "scene-guid"),
    }));
    return;
  }

  if (command === "repair-source-descriptor") {
    if (!launch) {
      fail("missing_cli_option", "repair-source-descriptor requires --launch-settings FILE.");
    }
    const identity = await peerIdentity(managedRoot);
    const settings = launch.settings;
    const source = await engine.resolveSourceProject({
      projectRoot: launch.sourceProjectRoot,
      projectId: settings.projectId,
      expectedProjectUuid: settings.projectUuid,
      projectDescriptorPath: launch.projectDescriptorPath,
      requireDescriptor: false,
    });
    const coordinator = new CoordinatorClient(coordinatorOptions(
      options,
      identity,
      settings.projectId,
      settings.sessionId,
      options.server || settings.serverAddress,
      options["realtime-path"] || settings.realtimePath,
      settings.authenticationTokenEnvironmentVariable,
    ));
    try {
      const snapshot = await coordinator.connect();
      if (snapshot.projectUuid && snapshot.projectUuid !== source.project.projectUuid) {
        fail("project_uuid_conflict", "Coordinator Project UUID conflicts with the source Project.");
      }
      const repaired = await engine.repairSourceDescriptor({
        projectId: settings.projectId,
        source,
        coordinatorBaseline: snapshot.baseline,
        readCoordinatorBaseline: () => coordinator.snapshot?.baseline,
      });
      print({ repaired: repaired.repaired, projectId: repaired.projectId, destination: repaired.destination });
    } finally {
      coordinator.close();
    }
    return;
  }
  if (command === "publish") {
    const maxBytesPerSecond = transferRateOption(options);
    const projectId = launch?.settings.projectId ?? required(options, "project-id");
    const sessionId = launch?.settings.sessionId ?? required(options, "session");
    const serverAddress = options.server || launch?.settings.serverAddress ||
      LEGACY_CONNECTION_DEFAULTS.serverAddress;
    const realtimePath = options["realtime-path"] || launch?.settings.realtimePath ||
      LEGACY_CONNECTION_DEFAULTS.realtimePath;
    const projectRoot = launch?.sourceProjectRoot ?? required(options, "project-root");
    const chunkSize = integerOption(options, "chunk-size", undefined, 65_536, 4_194_304);
    const port = integerOption(options, "port", LEGACY_TRANSFER_DEFAULTS.port, 0, 65_535);
    const identity = await peerIdentity(managedRoot);
    const expectedProjectUuid = launch?.settings.projectUuid;
    const projectDescriptorPath = launch?.projectDescriptorPath;
    const source = await engine.resolveSourceProject({
      projectRoot,
      projectId,
      expectedProjectUuid,
      projectDescriptorPath,
      requireDescriptor: Boolean(launch),
    });
    const authEnvironment = launch?.settings.authenticationTokenEnvironmentVariable;
    const discovery = new CoordinatorClient(
      coordinatorOptions(
        options, identity, projectId, sessionId, serverAddress, realtimePath, authEnvironment,
      ),
    );
    let snapshot;
    let publishBase;
    try {
      snapshot = await discovery.connect();
      if (snapshot.projectUuid && snapshot.projectUuid !== source.project.projectUuid) {
        fail("project_uuid_conflict", "Coordinator Project UUID conflicts with the local Owner project.");
      }
      publishBase = await engine.validatePublishBase({
        projectId,
        source,
        coordinatorBaseline: snapshot.baseline,
      });
    } finally {
      discovery.close();
    }
    const baselineRevision = snapshot.baseline ? snapshot.baseline.baselineRevision + 1 : 1;
    const ownerEnvironment = launch?.settings.ownerKeyEnvironmentVariable;
    const ownerKeyPath = options["owner-key"] ||
      (ownerEnvironment ? process.env[ownerEnvironment] : undefined);
    const publication = await engine.preparePublication({
      projectRoot,
      projectId,
      projectUuid: source.project.projectUuid,
      baselineRevision,
      publisherKeyPath: options["publisher-key"],
      ownerKeyPath,
      projectDescriptorPath,
      requireSourceDescriptor: Boolean(launch),
      expectedOwnerKeyId: snapshot.baseline?.ownerKeyId ?? "",
      chunkSize,
    });
    const review = engine.summarizePublicationChanges(
      publication.manifest,
      publishBase.previousPublication?.manifest ?? null,
      publication.embeddedPackages,
    );
    review.requiresCompactGuest = publication.requiresCompactGuest;
    review.lfsUnverifiedPaths = publication.lfsUnverifiedPaths;
    enforceNoOpPublishPolicy(options, review);
    const fingerprint = launch
      ? createPublishReviewFingerprint({
          launchDigest: await launchSettingsDigest(launch.filePath),
          sourceDescriptorDigest: publication.sourceDescriptorState.digest,
          baselineRevision: publication.descriptor.baselineRevision,
          manifestHash: publication.manifest.manifestHash,
          review,
        })
      : "";
    await confirmPublish(options, review, fingerprint);
    const running = await engine.startSeed({
      publication,
      host: options.host || LEGACY_TRANSFER_DEFAULTS.host,
      port,
      advertisedEndpoint: options.endpoint,
      advertisedHost: options["advertised-host"],
      maxBytesPerSecond,
      sessionId,
      coordinatorOptions: coordinatorOptions(
        options, identity, projectId, sessionId, serverAddress, realtimePath, authEnvironment,
      ),
      publish: true,
    });
    const boundAddress = running.transferServer.httpServer.address();
    const seedIdentity = {
      projectId,
      projectUuid: publication.project.projectUuid,
      sessionId,
      baselineRevision: publication.descriptor.baselineRevision,
      manifestHash: publication.manifest.manifestHash,
      endpoint: running.endpoint,
      boundHost: running.transferServer.host,
      boundPort: boundAddress && typeof boundAddress !== "string" ? boundAddress.port : null,
      transferTokenFingerprint: createHash("sha256").update(running.transferToken).digest("hex"),
    };
    sendLifecycle("ready", { identity: seedIdentity, published: true });
    print({ published: true, projectId, endpoint: running.endpoint, sourceDescriptorUpdated: true });
    let stopRequest = { reason: "once", requestId: "" };
    if (options.once === true) {
      await new Promise((resolve) => setTimeout(resolve, 500));
    } else {
      stopRequest = await waitForSignal(seedIdentity, () => ({
        coordinatorConnected: running.coordinatorReady,
        reconnectAttempts: running.reconnectState.attempts,
        seedAvailability: running.seedAvailability,
      }));
    }
    await running.stop();
    sendLifecycle("stopped", {
      reason: stopRequest.reason,
      requestId: stopRequest.requestId,
      graceful: true,
    });
    if (lifecycleEnabled && process.connected) process.disconnect();
    return;
  }

  if (command === "seed") {
    const maxBytesPerSecond = transferRateOption(options);
    const projectId = launch?.settings.projectId ?? required(options, "project-id");
    const sessionId = launch?.settings.sessionId ?? required(options, "session");
    const port = integerOption(options, "port", LEGACY_TRANSFER_DEFAULTS.port, 0, 65_535);
    const identity = await peerIdentity(managedRoot);
    const serverAddress = options.server || launch?.settings.serverAddress ||
      LEGACY_CONNECTION_DEFAULTS.serverAddress;
    const realtimePath = options["realtime-path"] || launch?.settings.realtimePath ||
      LEGACY_CONNECTION_DEFAULTS.realtimePath;
    const publication = await engine.loadPublication({
      projectId,
      projectUuid: launch?.settings.projectUuid ?? (lifecycleEnabled ? options["project-uuid"] : undefined),
      manifestHash: options["manifest-hash"],
      requireApproved: true,
    });
    if (launch && publication.project.projectUuid !== launch.settings.projectUuid) {
      fail("project_uuid_conflict", "Launch settings UUID conflicts with the managed publication.");
    }
    const authEnvironment = launch?.settings.authenticationTokenEnvironmentVariable;
    const running = await engine.startSeed({
      publication,
      host: options.host || LEGACY_TRANSFER_DEFAULTS.host,
      port,
      advertisedEndpoint: options.endpoint,
      advertisedHost: options["advertised-host"],
      maxBytesPerSecond,
      sessionId,
      coordinatorOptions: coordinatorOptions(
        options, identity, projectId, sessionId, serverAddress, realtimePath, authEnvironment,
      ),
    });
    const boundAddress = running.transferServer.httpServer.address();
    const seedIdentity = {
      projectId,
      projectUuid: publication.project.projectUuid,
      sessionId,
      baselineRevision: publication.descriptor.baselineRevision,
      manifestHash: publication.manifest.manifestHash,
      endpoint: running.endpoint,
      boundHost: running.transferServer.host,
      boundPort: boundAddress && typeof boundAddress !== "string" ? boundAddress.port : null,
      transferTokenFingerprint: createHash("sha256").update(running.transferToken).digest("hex"),
    };
    sendLifecycle("ready", { identity: seedIdentity });
    print({ seeding: true, projectId, endpoint: running.endpoint });
    let stopRequest = { reason: "once", requestId: "" };
    if (options.once === true) {
      await new Promise((resolve) => setTimeout(resolve, 500));
    } else {
      stopRequest = await waitForSignal(seedIdentity, () => ({
        coordinatorConnected: running.coordinatorReady,
        reconnectAttempts: running.reconnectState.attempts,
        seedAvailability: running.seedAvailability,
      }));
    }
    await running.stop();
    sendLifecycle("stopped", {
      reason: stopRequest.reason,
      requestId: stopRequest.requestId,
      graceful: true,
    });
    if (lifecycleEnabled && process.connected) process.disconnect();
    return;
  }

  if (command === "sync") {
    const maxBytesPerSecond = transferRateOption(options, { sync: true });
    const peerSelectionMode = peerSelectionOption(options);
    const chunkOrder = chunkOrderOption(options);
    const concurrencyMode = concurrencyModeOption(options);
    const endgameMode = endgameModeOption(options);
    const invitePath = required(options, "invite");
    const port = integerOption(options, "port", LEGACY_TRANSFER_DEFAULTS.port, 0, 65_535);
    const maxConcurrency = integerOption(
      options, "concurrency", LEGACY_TRANSFER_DEFAULTS.maxConcurrency, 1, 64,
    );
    const retryRounds = integerOption(
      options, "retry-rounds", LEGACY_TRANSFER_DEFAULTS.retryRounds, 0, 10,
    );
    const retryBaseMilliseconds = integerOption(
      options, "retry-base-ms", LEGACY_TRANSFER_DEFAULTS.retryBaseMilliseconds, 1, 60_000,
    );
    const retryMaximumMilliseconds = integerOption(
      options, "retry-max-ms", LEGACY_TRANSFER_DEFAULTS.retryMaximumMilliseconds, 1, 60_000,
    );
    const selectedMatchingCopy = options["reuse-matching-copy"] === undefined
      ? undefined
      : await validateMatchingCopySource(required(options, "reuse-matching-copy"), managedRoot);
    let matchingCopyInvite;
    if (selectedMatchingCopy) {
      required(options, "managed-root");
      matchingCopyInvite = await loadInvite(invitePath);
      // Claim the destination without adopting existing contents. A retry
      // without this option can use the verified cache at this location.
      await mkdir(managedRoot, { mode: 0o700 }).catch(error => {
        if (error.code === "EEXIST") {
          fail("matching_copy_destination_exists", "Select a new managed destination or retry without local copy reuse.");
        }
        if (error.code === "ENOENT") {
          fail("matching_copy_parent_missing", "Choose a new managed destination under an existing directory.");
        }
        throw error;
      });
    }
    const identity = await peerIdentity(managedRoot);
    const imported = matchingCopyInvite
      ? await engine.importInviteValue({ invite: matchingCopyInvite })
      : await engine.importInvite({ invitePath });
    const invite = imported.invite;
    const coordinator = new CoordinatorClient(
      coordinatorOptions(
        options,
        identity,
        invite.projectId,
        invite.sessionId,
        invite.serverAddress,
        invite.realtimePath,
      ),
    );
    const snapshot = await coordinator.connect();
    let progressWidth = 0;
    function writeProgress(message) {
      if (!process.stdout.isTTY) return;
      process.stdout.write(`\r${message.padEnd(progressWidth)}`);
      progressWidth = message.length;
    }
    function finishProgress() {
      if (progressWidth === 0) return;
      process.stdout.write("\n");
      progressWidth = 0;
    }
    try {
      if (snapshot?.baseline) {
        const pathPreflight = assessWindowsUnityActivePath({
          managedRoot,
          projectUuid: snapshot.baseline.projectUuid ?? snapshot.projectUuid,
          baselineRevision: snapshot.baseline.baselineRevision,
          manifestHash: snapshot.baseline.manifestHash,
        });
        if (pathPreflight.highRisk) {
          process.stderr.write(
            `[preflight] windows_unity_path_risk activePathLength=${pathPreflight.activePathLength} ` +
            `estimatedGeneratedPathLength=${pathPreflight.estimatedGeneratedPathLength} ` +
            `activePath=${pathPreflight.activePath}\n` +
            `[preflight] ${pathPreflight.recommendation}\n`,
          );
        }
      }
      const synced = await engine.syncFromSnapshot({
        selectedMatchingCopy,
        projectId: invite.projectId,
        snapshot,
        coordinator,
        sessionId: invite.sessionId,
        host: options.host || LEGACY_TRANSFER_DEFAULTS.host,
        port,
        advertisedEndpoint: options.endpoint,
        advertisedHost: options["advertised-host"],
        maxConcurrency,
        peerSelectionMode,
        chunkOrder,
        concurrencyMode,
        endgameMode,
        retryRounds,
        retryBaseMilliseconds,
        retryMaximumMilliseconds,
        maxBytesPerSecond,
        trustApproval: (summary) => {
          finishProgress();
          return trustApproval(options, summary);
        },
        onProgress: (progress) => writeProgress(
          `${progress.state}: ${progress.completedChunks}/${progress.totalChunks} chunks, ` +
          `${progress.remainingBytes} bytes remaining`,
        ),
        onActivationProgress: process.stdout.isTTY ? ({ state, completedFiles, totalFiles }) => {
          if (state === DOWNLOAD_STATES.Materializing) {
            writeProgress(`Materializing: ${completedFiles}/${totalFiles} files`);
          } else if (state === DOWNLOAD_STATES.Verifying) {
            writeProgress("Verifying materialized project files");
          } else if (state === DOWNLOAD_STATES.Activating) {
            writeProgress("Activating verified project");
          }
        } : undefined,
        onDiagnostic: (diagnostic) => {
          finishProgress();
          process.stderr.write(
            `[transfer] operation=${diagnostic.operation} chunk=${diagnostic.chunkHashPrefix || "-"} ` +
            `peer=${diagnostic.peerId || "-"} endpoint=${diagnostic.peerEndpoint || "-"} ` +
            `status=${diagnostic.httpStatus || "-"} kind=${diagnostic.errorKind} ` +
            `attempt=${diagnostic.attempt}/${diagnostic.maxAttempts} ` +
            `retryMs=${diagnostic.retryInMilliseconds || 0} switched=${Boolean(diagnostic.switchedPeer)} ` +
            `resumed=${diagnostic.resumedChunks || 0} remainingBytes=${diagnostic.remainingBytes || 0}\n`,
          );
        },
      });
      finishProgress();
      print({
        state: synced.activation.state,
        projectId: invite.projectId,
        activePath: synced.activation.activePath ?? "",
        stagingPath: synced.activation.stagingPath ?? "",
        warnings: synced.activation.warnings,
        ...(synced.matchingCopy ? { matchingCopy: synced.matchingCopy } : {}),
        totalChunks: synced.download.totalChunks,
        transferredChunks: synced.download.transferredChunks,
        resumedChunks: synced.download.resumedChunks,
        totalBytes: synced.download.totalBytes,
        transferredBytes: synced.download.transferredBytes,
        resumedBytes: synced.download.resumedBytes,
        peerInventoryHealth: synced.download.peerInventoryHealth,
        concurrencyControl: synced.download.concurrencyControl,
        endgame: synced.download.endgame,
        peerMetrics: synced.download.peers.map((peer) => ({
          peerId: peer.id,
          chunkAttempts: peer.chunkAttempts,
          verifiedBytes: peer.verifiedBytes,
          successfulRequestMilliseconds: peer.successfulRequestMilliseconds,
          requestServiceBytesPerSecond: peer.requestServiceBytesPerSecond,
        })),
      });
      await synced.partialServer.stop();
      if (synced.activation.state === "AwaitingTrust") {
        process.exitCode = 3;
      }
    } finally {
      finishProgress();
      coordinator.close();
    }
    return;
  }

  fail("invalid_command", `Unknown command '${command}'.`);
}

main().catch((error) => {
  const code = error instanceof TeamForgePeerError
    ? error.code
    : typeof error?.code === "string" && error.code.length <= 64
      ? error.code
      : "unexpected_error";
  sendLifecycle("failure", { code });
  process.stderr.write(`${code}: ${error.message}\n`);
  if (error.details?.stagingPath) {
    process.stderr.write(`Failure staging retained at: ${error.details.stagingPath}\n`);
  }
  process.exitCode = 1;
  if (lifecycleEnabled && process.connected) process.disconnect();
});
