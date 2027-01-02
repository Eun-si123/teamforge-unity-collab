import { assertHydratedLfsSources } from "./git-lfs-source.mjs";
import { createHash, randomUUID } from "node:crypto";
import { lstat, mkdir, readFile, realpath, rename } from "node:fs/promises";
import { createServer, isIP } from "node:net";
import path from "node:path";
import { parseSessionJoinCode, withSceneBaseline } from "./bootstrap-invite.mjs";
import { enforceNoOpPublishPolicy } from "./cli-policy.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { TeamForgePeerError } from "./errors.mjs";
import { loadLaunchSettings } from "./launch-settings.mjs";
import { assertPublicationManifestFits } from "./publication-metadata.mjs";
import { uniqueManifestChunks } from "./manifest.mjs";
import { assertGuestsCanOpen } from "./managed-project.mjs";
import { normalizeOrchestratorFailure, ORCHESTRATOR_API_VERSION } from "./orchestrator-contract.mjs";
import {
  createPublishReviewFingerprint,
  launchSettingsDigest,
  publicPublishReview,
} from "./publication-plan.mjs";
import { TeamForgeProcessLifecycleManager } from "./process-lifecycle.mjs";
import { persistPrivateClosedA, persistWindowsPrivateClosedA, persistPrivateOfflineTransition, persistWindowsPrivateOfflineTransition, preparePrivateOfflineGeneration, prepareWindowsPrivateOfflineGeneration, stageWindowsPrivateManagedDraft, reviewPrivateHostReadiness, reviewWindowsPrivateHostReadiness, stagePrivateManagedDraft, verifyPrivateSuccessorStart, verifyWindowsPrivateSuccessorStart } from "./host-private-checkpoint.mjs";
import { reconcilePrivateCommittedSuccessor } from "./private-successor-publication.mjs";
import { CoordinatorClient, ProjectPeerEngine } from "./project-peer.mjs";
import { inspectPreflight, repairDependencies } from "./unified-preflight.mjs";
import { assertUnityProjectDescriptorUnchanged } from "./unity-project-descriptor.mjs";
import { hasMalformedNumericIpv4Host } from "./url-policy.mjs";
import { readSignedSceneMetaGuid } from "./wp6-signed-scene-source.mjs";

export const DEFAULT_LAN_SEED_PORT = 5091;

// Stop may only report Idle from verified child exit. A child that never
// answers an authenticated stop would otherwise leave no reachable cleanup
// path, because every retry waits on the same silent child while it still
// holds its listener. The lifecycle manager proves ownership by fork, so this
// is the same owned-only force fallback that already covers a failed startup;
// an external or unproven listener is still never adopted, signalled or killed.
const OWNED_STOP_OPTIONS = Object.freeze({ forceOwnedAfterTimeout: true });

// The Host-owned Coordinator keeps its durable Session store beside the Host's
// managed Project store, outside every Project UUID directory and source root.
const HOST_SESSION_DIRECTORY = ".teamforge-coordinator";

// Durable checks refuse any aliased ancestor, so place the store under the
// managed root's canonical path (a Windows junction or symlink in the Unity
// Project path must not disable Host start).
async function hostSessionLocation(managedRoot) {
  await mkdir(managedRoot, { recursive: true });
  const root = path.join(await realpath(managedRoot), HOST_SESSION_DIRECTORY);
  return { root, sessions: path.join(root, "sessions") };
}

export async function hostDurableSessionDatabase(managedRoot) {
  return path.join((await hostSessionLocation(managedRoot)).sessions, "durable-sessions.sqlite");
}

async function assertRealDirectory(directory) {
  const entry = await lstat(directory, { bigint: true }).catch((error) => {
    if (error.code === "ENOENT") return null;
    throw error;
  });
  if (entry && (entry.isSymbolicLink() || !entry.isDirectory())) {
    throw new TeamForgePeerError(
      "invalid_managed_root",
      "The Host Session store must be a real directory inside the managed Project store.",
    );
  }
  return entry;
}

async function hasRealDirectoryChain(directories) {
  for (const directory of directories) if (!(await assertRealDirectory(directory))) return false;
  return true;
}

// Bind an owned Session route to a reviewed signed
// Baseline without moving legacy Session files or overriding operator paths.
async function plannedGenerationPath(plan) {
  const descriptor = plan.publication.descriptor;
  validateDescriptor(descriptor, { expectedProjectUuid: plan.publication.project.projectUuid });
  const { root } = await hostSessionLocation(plan.launch.managedRoot);
  const namespace = path.join(root, "generations");
  // The signed descriptor hash includes the project UUID. Avoid a redundant
  // path segment so Windows SQLite has room for journal and WAL sidecars.
  const directory = path.join(namespace, descriptor.descriptorHash);
  const database = path.join(directory, "durable-sessions.sqlite");
  // Record the selection outside the database directory so removal of the
  // generation cannot, by itself, trigger a legacy database fallback.
  const routes = path.join(root, "generation-routes");
  const projectRoutes = path.join(routes, descriptor.projectUuid);
  const route = path.join(projectRoutes, descriptor.descriptorHash);
  if (plan.mode === "existing_baseline") {
    const hasRoute = await hasRealDirectoryChain([root, routes, projectRoutes, route]);
    const hasGeneration = await hasRealDirectoryChain([root, namespace, directory]);
    if (!hasRoute) {
      if (hasGeneration) {
        throw new TeamForgePeerError("owner_metadata_mismatch", "Approved Session generation route is unavailable. Existing Session data was preserved.");
      }
      return null;
    }
    if (!hasGeneration) {
      throw new TeamForgePeerError("owner_metadata_mismatch", "Approved Session generation directory is unavailable.");
    }
    const published = await plan.engine.publishedBaseline(descriptor.projectUuid);
    if (!published || published.ownerKeyId !== descriptor.ownerKeyId ||
        published.baselineRevision !== descriptor.baselineRevision ||
        published.descriptorHash !== descriptor.descriptorHash ||
        published.manifestHash !== descriptor.manifestHash) {
      throw new TeamForgePeerError("owner_metadata_mismatch", "Session generation does not match the approved Baseline.");
    }
    const entry = await lstat(database).catch(error => { if (error.code === "ENOENT") return null; throw error; });
    if (!entry?.isFile() || entry.isSymbolicLink() || entry.size === 0) {
      throw new TeamForgePeerError("owner_metadata_mismatch", "Approved Session generation database is unavailable.");
    }
    return database;
  }
  const published = await plan.engine.publishedBaseline(descriptor.projectUuid);
  if (!plan.previousPublication) {
    if (published) {
      throw new TeamForgePeerError("owner_metadata_mismatch", "First publication has an existing approved Baseline.");
    }
    // Always isolate a new owned publication, even if no legacy directory
    // exists yet. A different Host can open that directory before we bind.
  } else {
    const previous = plan.previousPublication.descriptor;
    if (!published || published.ownerKeyId !== previous.ownerKeyId ||
        published.baselineRevision !== previous.baselineRevision ||
        published.descriptorHash !== previous.descriptorHash ||
        published.manifestHash !== previous.manifestHash) {
      throw new TeamForgePeerError("owner_metadata_mismatch", "Source does not match the previously approved Baseline.");
    }
  }
  for (const ancestor of [root, namespace, directory, routes, projectRoutes, route]) {
    await mkdir(ancestor, { mode: 0o700 }).catch(error => { if (error.code !== "EEXIST") throw error; });
    await assertRealDirectory(ancestor);
  }
  return database;
}

// A compatible Coordinator may still have this Session database open.
// Check the actual bind address (including wildcard interfaces), not just
// loopback health. This does not reserve the port or prove store ownership.
async function checkPublishEndpoint({ host, port }) {
  const probe = createServer(socket => socket.destroy());
  try {
    await new Promise((resolve, reject) => {
      probe.once("error", reject);
      probe.listen({ host, port, exclusive: true }, () => {
        probe.close(error => error ? reject(error) : resolve());
      });
    });
  } catch (error) {
    throw new TeamForgePeerError(
      "lifecycle_identity_mismatch",
      (error?.code === "EADDRINUSE" ? "The Coordinator endpoint is occupied. " : "Could not verify a free Coordinator endpoint. ") +
        "The previous Session was left in place. Check that its Host has stopped before republishing.",
    );
  }
}

// Legacy maintenance helper. Normal Host publication does not archive.
// Move the whole legacy Session directory so its database and WAL/SHM travel
// together. Callers must stop the old writer first.
export async function archiveHostDurableSessions(managedRoot, now = new Date(), expectedDirectory = undefined) {
  const { root, sessions } = await hostSessionLocation(managedRoot);
  const directory = await assertRealDirectory(root) && await assertRealDirectory(sessions);
  if (expectedDirectory !== undefined &&
      (expectedDirectory?.dev !== directory?.dev || expectedDirectory?.ino !== directory?.ino)) {
    throw new TeamForgePeerError(
      "lifecycle_identity_mismatch",
      "The Session directory changed during review and was not archived. Verify the previous Host has stopped.",
    );
  }
  if (!directory) return null;
  const archive = path.join(root, "archived-sessions");
  await mkdir(archive, { recursive: true });
  await assertRealDirectory(archive);
  const destination = path.join(archive, `${now.toISOString().replace(/[:.]/gu, "-")}-${randomUUID().slice(0, 8)}`);
  try {
    await rename(sessions, destination);
  } catch (error) {
    throw new TeamForgePeerError(
      "durable_session_archive_failed",
      "The previous collaboration Session store could not be archived before publishing a new Baseline. " +
        "Close any other TeamForge Coordinator for this Project and start collaboration again.",
      { causeCode: typeof error?.code === "string" ? error.code : "" },
    );
  }
  return destination;
}

// Packaged Hosts enable M1-M4 by default. M1-M3 follow the Host Editor's own
// negotiated capabilities: a Coordinator that requires a capability this Editor
// cannot offer (for example shared primitives outside the built-in render
// pipeline) would refuse the Host's own connection. An explicit
// TEAMFORGE_DURABLE_SESSION_DB in the Editor's environment (empty turns M4 off)
// stays an operator decision and is never archived by the Host.
export async function hostCoordinatorEnvironment({
  managedRoot,
  componentPropertySync = true,
  componentStructureSync = true,
  primitiveTemplateSync = true,
}, environment = process.env) {
  for (const [name, value] of Object.entries({ componentPropertySync, componentStructureSync, primitiveTemplateSync })) {
    if (typeof value !== "boolean") {
      throw new TeamForgePeerError("invalid_lifecycle_config", `${name} must be a boolean.`);
    }
  }
  const property = componentPropertySync;
  const structure = property && componentStructureSync;
  const primitive = structure && primitiveTemplateSync;
  const operatorDatabase = Object.hasOwn(environment, "TEAMFORGE_DURABLE_SESSION_DB");
  return {
    hostOwnedDatabase: !operatorDatabase,
    variables: {
      TEAMFORGE_COMPONENT_PROJECT_ROOT: managedRoot,
      TEAMFORGE_COMPONENT_PROPERTY_SYNC: property ? "1" : "0",
      TEAMFORGE_COMPONENT_STRUCTURE_SYNC: structure ? "1" : "0",
      TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC: primitive ? "1" : "0",
      TEAMFORGE_DURABLE_SESSION_DB: operatorDatabase
        ? String(environment.TEAMFORGE_DURABLE_SESSION_DB)
        : await hostDurableSessionDatabase(managedRoot),
    },
  };
}

function normalizePreferredSeedPort(value) {
  if (value === undefined || value === null) return DEFAULT_LAN_SEED_PORT;
  if (!Number.isInteger(value) || value < 1 || value > 65_535) {
    throw new TeamForgePeerError(
      "invalid_lifecycle_config",
      "Preferred LAN Seed port must be an integer between 1 and 65535.",
    );
  }
  return value;
}

function canFallbackSeedPort(error) {
  if (error?.code === "EADDRINUSE" || error?.code === "transfer_bind_unavailable") {
    return true;
  }
  if (error?.code !== "port_conflict") return false;
  if (error?.details?.causeCode === "EADDRINUSE") return true;
  return /^Direct Seed (?:publish )?port is occupied\b/u.test(String(error.message ?? ""));
}

async function startWithPreferredSeedPort(preferredPort, start) {
  try {
    return await start(preferredPort);
  } catch (error) {
    if (!canFallbackSeedPort(error)) throw error;
    return start(0);
  }
}

function failureResult(operationId, operation, error, stage = "") {
  const failure = normalizeOrchestratorFailure(error);
  return Object.freeze({
    apiVersion: ORCHESTRATOR_API_VERSION,
    operationId,
    operation,
    state: "needs_action",
    failure: stage
      ? Object.freeze({ ...failure, stage })
      : failure,
  });
}

function normalizedHost(value) {
  const host = String(value ?? "").trim();
  return host.startsWith("[") && host.endsWith("]") ? host.slice(1, -1) : host;
}

function isLoopbackHost(value) {
  const host = normalizedHost(value).toLowerCase();
  if (host === "localhost" || host.endsWith(".localhost") || host === "::1") return true;
  if (isIP(host) === 4) return host.split(".")[0] === "127";
  return false;
}

function isWildcardHost(value) {
  const host = normalizedHost(value);
  return host === "0.0.0.0" || host === "::";
}

export function resolveCoordinatorEndpoint(settings, authToken = "") {
  if (hasMalformedNumericIpv4Host(settings.serverAddress)) {
    throw new TeamForgePeerError("invalid_launch_settings", "Coordinator IPv4 Host address must have four decimal octets; check the Host address before starting.");
  }
  let url;
  try {
    url = new URL(settings.serverAddress);
  } catch {
    throw new TeamForgePeerError("invalid_launch_settings", "Coordinator address is invalid.");
  }
  if (url.protocol !== "http:" || url.username || url.password || url.search || url.hash ||
      (url.pathname !== "/" && url.pathname !== "")) {
    throw new TeamForgePeerError(
      "invalid_launch_settings",
      "WP3 managed Coordinator requires a credential-free HTTP origin; export updated launch settings.",
    );
  }
  const advertisedHost = normalizedHost(url.hostname);
  const listenHost = normalizedHost(settings.coordinatorListenHost ?? advertisedHost);
  if (hasMalformedNumericIpv4Host(`http://${listenHost}`)) {
    throw new TeamForgePeerError("invalid_launch_settings",
      "Coordinator listen IPv4 address must have four decimal octets; correct Manual connection settings.");
  }
  const advertisedLocalOnly = isLoopbackHost(advertisedHost);
  const listenLocalOnly = isLoopbackHost(listenHost);
  const listenExposed = isWildcardHost(listenHost) || !listenLocalOnly;
  if (isWildcardHost(advertisedHost) || (listenExposed && advertisedLocalOnly) ||
      (listenLocalOnly && !advertisedLocalOnly)) {
    throw new TeamForgePeerError(
      "invalid_launch_settings",
      "Coordinator listen address and advertised Guest endpoint are inconsistent. " +
        "Use an explicit LAN Guest address for LAN hosting or explicit loopback for local-only hosting.",
    );
  }
  if (listenExposed && !String(authToken ?? "").trim()) {
    throw new TeamForgePeerError(
      "invalid_launch_settings",
      "LAN hosting requires a separately shared Coordinator access code before any non-loopback listener is started.",
    );
  }
  // Unlike a standalone lifecycle child, the managed Host must already know
  // its control and invitation routes before moving a previous Session.
  const healthPath = "/health";
  const wsPath = `/${settings.realtimePath.replace(/^\/+|\/+$/gu, "")}`;
  if (url.port === "0" || wsPath === healthPath) {
    throw new TeamForgePeerError(
      "invalid_launch_settings",
      "Use a fixed Coordinator port and a realtime path other than /health, then export updated launch settings.",
    );
  }
  return {
    host: listenHost,
    advertisedHost,
    port: url.port ? Number(url.port) : 80,
    healthPath,
    wsPath,
  };
}

// Host-owned processes should contact the Coordinator on its actual local
// listener, not the advertised Guest address. Public/DNS/NAT hairpin paths
// may be unreachable from this same machine even while the local listener
// and signed Project remain healthy. Only the signed Invite uses the external
// address, and Host Ready is not a remote Guest reachability claim.
export function ownedCoordinatorControlAddress(endpoint) {
  const localHost = endpoint.host === "0.0.0.0" ? "127.0.0.1"
    : endpoint.host === "::" ? "::1" : endpoint.host;
  const authority = localHost.includes(":") ? "[" + localHost + "]" : localHost;
  return "http://" + authority + ":" + endpoint.port;
}

// A legacy Editor has a local Session name but no signed Baseline pin.
// Only an actual checkpoint in the already approved owned generation can
// establish that connection; a name or a nonempty database alone cannot.
async function verifiedPreviousHostedSession(plan, sessionId) {
  if (!plan.previousPublication || typeof sessionId !== "string" || !sessionId.trim()) return "";
  try {
    const prior = { ...plan, mode: "existing_baseline", publication: plan.previousPublication };
    const database = await plannedGenerationPath(prior);
    if (!database) return "";
    const { hasClosedDurableSessionCheckpoint } = await import("../../server/src/durable-session-store.mjs");
    const descriptor = prior.publication.descriptor;
    return hasClosedDurableSessionCheckpoint(database, descriptor.descriptorHash, {
      projectId: prior.launch.settings.projectId, projectUuid: descriptor.projectUuid, sessionId: sessionId.trim(),
    }) ? sessionId.trim() : "";
  } catch {
    // Unavailable evidence does not block a normal publication review.
    // It does prevent treating an unverified legacy Session as recovered.
    return "";
  }
}

async function buildLocalPlan(launch, { forceNewRevision = false } = {}) {
  const engine = new ProjectPeerEngine({ managedRoot: launch.managedRoot });
  const settings = launch.settings;
  const source = await engine.resolveSourceProject({
    projectRoot: launch.sourceProjectRoot,
    projectId: settings.projectId,
    expectedProjectUuid: settings.projectUuid,
    projectDescriptorPath: launch.projectDescriptorPath,
    requireDescriptor: true,
  });
  const local = source.sourceDescriptorState.descriptor;
  let previousPublication = null;
  if (local.baselineRevision > 0) {
    // Keep the checked source identity pinned through rearm, republish and invite creation.
    previousPublication = await engine.loadPublication({
      projectId: settings.projectId,
      projectUuid: source.project.projectUuid,
      manifestHash: local.manifestHash,
      requireApproved: true,
    });
    if (previousPublication.descriptor.descriptorHash !== local.descriptorHash ||
        previousPublication.descriptor.baselineRevision !== local.baselineRevision ||
        previousPublication.descriptor.projectUuid !== local.projectUuid) {
      throw new TeamForgePeerError(
        "owner_metadata_mismatch",
        "Local approved metadata does not exactly match the source Project descriptor.",
      );
    }
  }
  const ownerEnvironment = settings.ownerKeyEnvironmentVariable;
  const publication = await engine.preparePublication({
    projectRoot: launch.sourceProjectRoot,
    projectId: settings.projectId,
    projectUuid: settings.projectUuid,
    baselineRevision: local.baselineRevision + 1,
    ownerKeyPath: ownerEnvironment ? process.env[ownerEnvironment] : undefined,
    projectDescriptorPath: launch.projectDescriptorPath,
    requireSourceDescriptor: true,
    expectedOwnerKeyId: previousPublication?.descriptor.ownerKeyId ?? "",
    retainSourceCheck: previousPublication !== null,
    allowUnhydratedLfsReview: previousPublication !== null,
  });
  await assertGuestsCanOpen(launch.sourceProjectRoot, publication.embeddedPackages);
  const review = engine.summarizePublicationChanges(
    publication.manifest,
    previousPublication?.manifest ?? null,
    publication.embeddedPackages,
  );
  const hasChanges = review.addedCount > 0 || review.changedCount > 0 || review.deletedCount > 0;
  const reuseExistingBaseline = !hasChanges && previousPublication && !forceNewRevision;
  if (!reuseExistingBaseline) {
    enforceNoOpPublishPolicy({ "force-new-revision": forceNewRevision || undefined }, review);
  }
  review.reuseExistingBaseline = Boolean(reuseExistingBaseline);
  review.omitted = publication.omitted;
  review.lfsUnverifiedPaths = publication.lfsUnverifiedPaths;
  review.lfsMissing = publication.lfsMissing;
  const selectedPublication = reuseExistingBaseline ? previousPublication : publication;
  review.requiresCompactGuest = reuseExistingBaseline
    ? assertPublicationManifestFits(selectedPublication.manifest) : publication.requiresCompactGuest;
  const mode = reuseExistingBaseline ? "existing_baseline" : "publish";
  if (await launchSettingsDigest(launch.filePath) !== launch.digest) {
    throw new TeamForgePeerError("source_changed", "Host launch settings changed while checking the saved source. Review again.");
  }
  const fingerprint = createPublishReviewFingerprint({
    launchDigest: launch.digest,
    sourceDescriptorDigest: publication.sourceDescriptorState.digest,
    baselineRevision: selectedPublication.descriptor.baselineRevision,
    manifestHash: selectedPublication.manifest.manifestHash,
    review,
    hostMode: mode,
  });
  return {
    engine,
    publication: selectedPublication,
    previousPublication,
    review,
    fingerprint,
    launch,
    mode,
    // Only this reviewed no-content-change publication needs the CLI opt-in.
    forceNoOpPublish: forceNewRevision && !review.firstPublish && !hasChanges,
  };
}

// A Seed reads and checks a Project of many gigabytes again before it is ready.
// The Editor waits ten minutes for the whole start.
const SEED_START_MILLISECONDS = 9 * 60_000;

function coordinatorOptions(settings, authToken, controlAddress = settings.serverAddress) {
  return {
    serverAddress: controlAddress,
    realtimePath: settings.realtimePath,
    authenticationToken: authToken,
    userId: `wp3-host-${randomUUID()}`,
    userName: "TeamForge Host Orchestrator",
    projectId: settings.projectId,
    sessionId: settings.sessionId,
  };
}

async function inspectCoordinatorSnapshot(settings, authToken, expectedProjectUuid, controlAddress) {
  const client = new CoordinatorClient(coordinatorOptions(settings, authToken, controlAddress));
  try {
    const snapshot = await client.connect();
    if (snapshot.projectUuid && snapshot.projectUuid !== expectedProjectUuid) {
      throw new TeamForgePeerError(
        "project_uuid_conflict",
        "Coordinator Project UUID conflicts with the local Owner project.",
      );
    }
    return snapshot;
  } finally {
    client.close();
  }
}

async function inspectCoordinatorBaseline(settings, authToken, expectedProjectUuid, controlAddress) {
  return (await inspectCoordinatorSnapshot(settings, authToken, expectedProjectUuid, controlAddress)).baseline ?? null;
}

function exactDirectPeerMatches(peer, expectedIdentity, seedHandle) {
  if (!peer || !seedHandle?.identity || typeof peer.transferToken !== "string") return false;
  const transferTokenFingerprint = createHash("sha256").update(peer.transferToken).digest("hex");
  return peer.projectUuid === expectedIdentity.projectUuid &&
    peer.baselineRevision === expectedIdentity.baselineRevision &&
    peer.manifestHash === expectedIdentity.manifestHash &&
    peer.endpoint === seedHandle.identity.endpoint &&
    transferTokenFingerprint === seedHandle.identity.transferTokenFingerprint;
}

function rejectIncompleteSeed() {
  throw new TeamForgePeerError(
    "baseline_unavailable",
    "The owned Seed cannot verify all approved Baseline chunks. Restore the exact signed chunks or use another complete Seed.",
  );
}

async function assertExactDirectPeerRegistered(
  settings,
  authToken,
  descriptor,
  expectedIdentity,
  seedHandle,
  controlAddress,
) {
  const snapshot = await inspectCoordinatorSnapshot(
    settings,
    authToken,
    expectedIdentity.projectUuid,
    controlAddress,
  );
  if (!exactBaselineMatches(descriptor, snapshot.baseline)) {
    throw new TeamForgePeerError(
      "host_direct_peer_unavailable",
      "Coordinator Baseline no longer matches the Host approved Baseline.",
    );
  }
  const peer = Array.isArray(snapshot.peers)
    ? snapshot.peers.find((candidate) => exactDirectPeerMatches(candidate, expectedIdentity, seedHandle))
    : null;
  if (peer?.completeBaseline === false) rejectIncompleteSeed();
  if (!peer || peer.completeBaseline !== true || !Number.isInteger(peer.seedRank) || peer.seedRank >= 99) {
    throw new TeamForgePeerError(
      "host_direct_peer_unavailable",
      "Coordinator does not currently advertise the exact owned Direct Seed.",
    );
  }
  return { snapshot, peer };
}

function exactBaselineMatches(descriptor, baseline) {
  return Boolean(baseline) && descriptor.projectUuid === baseline.projectUuid &&
    descriptor.baselineRevision === baseline.baselineRevision &&
    descriptor.manifestHash === baseline.manifestHash &&
    descriptor.descriptorHash === baseline.descriptorHash &&
    descriptor.ownerKeyId === baseline.ownerKeyId;
}

async function assertCompleteApprovedPublication(publication) {
  const chunks = uniqueManifestChunks(publication.manifest);
  const available = await publication.store.inventory(chunks.map((chunk) => chunk.hash));
  if (available.length !== chunks.length) {
    throw new TeamForgePeerError(
      "baseline_unavailable",
      "The signed approved Baseline is incomplete locally and cannot safely re-arm the Coordinator.",
    );
  }
}

async function assertRealtimeSceneMatchesPublication(realtimeJoinCode, publication) {
  const session = parseSessionJoinCode(realtimeJoinCode);
  const scene = session.sceneBaseline;
  const entry = scene
    ? publication?.manifest?.files?.find((file) => file.path === scene.scenePath)
    : null;
  if (!scene || !entry || entry.fileHash !== scene.sha256) {
    throw new TeamForgePeerError(
      "source_changed",
      "Realtime Scene fingerprint does not match the exact reviewed Project Baseline.",
    );
  }
  // Path + Scene bytes alone do not bind the Unity asset identity: Guests
  // resolve the Scene by GUID. Read it from the signed .meta chunks of the
  // reviewed publication (never the mutable source tree) and refuse Ready on
  // a missing, malformed or different GUID (#662).
  let signedGuid;
  try {
    signedGuid = await readSignedSceneMetaGuid({
      manifest: publication.manifest,
      store: publication.store,
      scenePath: scene.scenePath,
    });
  } catch (error) {
    throw new TeamForgePeerError(
      "source_changed",
      "The reviewed Project Baseline has no valid signed Unity metadata for the realtime Scene.",
      { signedMetadataFailure: error?.code ?? "unknown" },
    );
  }
  if (signedGuid !== scene.sceneGuid) {
    throw new TeamForgePeerError(
      "source_changed",
      "Realtime Scene GUID does not match the signed Scene metadata of the reviewed Project Baseline.",
    );
  }
  return session;
}

// A Session that goes on has the Project files it started from, and Guests get
// those. The open Scene can be another one by now, or have been saved since.
async function joinCodeOfPublication(realtimeJoinCode, { manifest, store }) {
  const open = parseSessionJoinCode(realtimeJoinCode).sceneBaseline?.scenePath;
  const scenes = manifest.files.filter((file) => file.path.startsWith("Assets/") && file.path.endsWith(".unity"));
  const scene = scenes.find((file) => file.path === open) ?? scenes[0];
  if (!scene) return realtimeJoinCode;
  const sceneGuid = await readSignedSceneMetaGuid({ manifest, store, scenePath: scene.path });
  return withSceneBaseline(realtimeJoinCode, { scenePath: scene.path, sceneGuid, sha256: scene.fileHash });
}

export class TeamForgeHostOrchestrator {
  #transition = null;
  #requiresStop = false;
  #privateOfflinePauseEnabled = false;

  constructor({ workspaceRoot, lifecycleManager = undefined, enablePrivateOfflinePause = false } = {}) {
    if (!workspaceRoot || !path.isAbsolute(workspaceRoot)) {
      throw new TeamForgePeerError("invalid_lifecycle_config", "Host orchestrator requires an absolute workspace root.");
    }
    if (typeof enablePrivateOfflinePause !== "boolean")
      throw new TeamForgePeerError("invalid_lifecycle_config","Private offline pause must be an explicit boolean.");
    this.#privateOfflinePauseEnabled=enablePrivateOfflinePause;
    this.workspaceRoot = path.resolve(workspaceRoot);
    this.lifecycle = lifecycleManager ?? new TeamForgeProcessLifecycleManager({ workspaceRoot: this.workspaceRoot });
    this.plans = new Map();
    this.coordinatorHandle = null;
    this.seedHandle = null;
    this.rearmSeedHandle = null;
    this.ready = null;
    this.healthContext = null;
  }

  async inspect({ launchSettingsPath = undefined } = {}) {
    return inspectPreflight({
      workspaceRoot: this.workspaceRoot,
      ...(launchSettingsPath ? { launchSettingsPath } : {}),
      serverPort: 0,
      seedPort: 0,
    });
  }

  async repairDependencies({ confirmed = false } = {}) {
    if (!confirmed) {
      throw new TeamForgePeerError("operation_cancelled", "Dependency repair requires explicit confirmation.");
    }
    return repairDependencies({
      workspaceRoot: this.workspaceRoot,
      confirmRepair: true,
      serverPort: 0,
      seedPort: 0,
    });
  }

  #transitionFailure(operationId, operation, requireStopped) {
    if (this.#transition) {
      return failureResult(operationId, operation, {
        code: "host_transition_busy",
        message: "A Host operation is in progress. Retry after it finishes.",
      });
    }
    if (requireStopped && this.#requiresStop) {
      return failureResult(operationId, operation, {
        code: "host_stop_required",
        message: "Stop the current Host and confirm cleanup before planning or publishing again.",
      });
    }
    return null;
  }

  async planHost({ launchSettingsPath, forceNewRevision = false, previousHostedSessionId = "" } = {}) {
    const operationId = randomUUID();
    const blocked = this.#transitionFailure(operationId, "planHost", true);
    if (blocked) return blocked;
    this.#transition = "planHost";
    // A newly admitted review replaces the previous approval even if this
    // attempt cannot produce a review. A busy/still-owned request is not admitted.
    this.plans.clear();
    try {
      if (typeof forceNewRevision !== "boolean") {
        throw new TeamForgePeerError("invalid_cli_option", "forceNewRevision must be a boolean.");
      }
      const preflight = await this.inspect({ launchSettingsPath });
      if (preflight.state !== "idle") {
        return Object.freeze({ ...preflight, operationId, operation: "planHost" });
      }
      const launch = await loadLaunchSettings(launchSettingsPath, { requireSeedSource: true });
      const plan = await buildLocalPlan(launch, { forceNewRevision });
      const verifiedPreviousSessionId = await verifiedPreviousHostedSession(plan, previousHostedSessionId);
      const planId = randomUUID();
      this.plans.set(planId, { ...plan, legacyHostedSessionId: typeof previousHostedSessionId === "string" ? previousHostedSessionId.trim() : "", verifiedPreviousSessionId });
      return Object.freeze({
        apiVersion: ORCHESTRATOR_API_VERSION,
        operationId,
        operation: "planHost",
        state: "awaiting_publish_confirmation",
        planId,
        reviewFingerprint: plan.fingerprint,
        // This is the verified approved publication, not the proposed new one.
        previousBaselineDescriptorHash: plan.previousPublication?.descriptor.descriptorHash ?? "",
        previousBaselineRevision: plan.previousPublication?.descriptor.baselineRevision ?? 0,
        verifiedPreviousSessionId,
        review: publicPublishReview(plan.review),
      });
    } catch (error) {
      return failureResult(operationId, "planHost", error);
    } finally {
      this.#transition = null;
    }
  }

  async commitHost({
    planId,
    reviewFingerprint,
    confirmation,
    realtimeJoinCode = undefined,
    requireRealtimeBootstrap = false,
    preferredSeedPort = DEFAULT_LAN_SEED_PORT,
    componentPropertySync = true,
    componentStructureSync = true,
    primitiveTemplateSync = true,
    continueSessionId = "",
    onlyThisSession = false,
  } = {}) {
    const operationId = randomUUID();
    const blocked = this.#transitionFailure(operationId, "commitHost", true);
    if (blocked) return blocked;
    let plan = this.plans.get(planId);
    if (!plan || plan.fingerprint !== reviewFingerprint || confirmation !== "PUBLISH") {
      return failureResult(operationId, "commitHost", {
        code: "publish_cancelled",
        message: "Exact Publish review confirmation is missing or stale.",
      });
    }
    this.plans.clear();
    this.#transition = "commitHost";
    this.#requiresStop = true;
    // Explicit, non-secret stage identifiers are scoped to this one Host
    // attempt. They describe the failed boundary, NOT its network root cause.
    let stage = "validate_approved_review";
    try {
      const currentLaunch = await loadLaunchSettings(plan.launch.filePath, { requireSeedSource: true });
      if (currentLaunch.digest !== plan.launch.digest) {
        throw new TeamForgePeerError("publish_review_stale", "Host launch settings changed after Publish review.");
      }
      if (requireRealtimeBootstrap === true &&
          (typeof realtimeJoinCode !== "string" || !realtimeJoinCode.trim())) {
        throw new TeamForgePeerError(
          "realtime_session_missing",
          "Unity Host Ready requires a fresh realtime session code for the signed Collaboration Invite.",
        );
      }
      if (typeof continueSessionId !== "string" || continueSessionId.length > 128 || /[\u0000-\u001f\u007f]/u.test(continueSessionId) ||
          (continueSessionId && !plan.previousPublication)) {
        throw new TeamForgePeerError("invalid_cli_option", "Only a Project that was published can continue its last Session.");
      }
      // A new client asking to resume an unpinned legacy name must have
      // verified the exact checkpoint in this review and again before start.
      // Older clients had no such field and retain their established protocol.
      if (continueSessionId.trim() && plan.legacyHostedSessionId &&
          (continueSessionId.trim() !== plan.verifiedPreviousSessionId ||
            await verifiedPreviousHostedSession(plan, continueSessionId) !== continueSessionId.trim())) {
        throw new TeamForgePeerError("owner_metadata_mismatch",
          "The previous Session checkpoint could not be verified. Its existing data was preserved; review again.");
      }
      // It goes on where it ended, from the files it started from. What was saved
      // since is shared by the Host's Editor, as after a lost connection.
      const continuesChanged = Boolean(continueSessionId.trim()) && plan.mode === "publish";
      // An unresolved new file must not prevent using the last approved
      // Session, but it must not be published. Reject before any lifecycle mutation.
      if (plan.mode === "publish" && !continuesChanged) assertHydratedLfsSources(plan.publication.lfsMissing);
      if (continuesChanged) {
        plan = { ...plan, mode: "existing_baseline", publication: plan.previousPublication };
        if (realtimeJoinCode !== undefined) realtimeJoinCode = await joinCodeOfPublication(realtimeJoinCode, plan.publication);
      }
      if (realtimeJoinCode !== undefined) {
        await assertRealtimeSceneMatchesPublication(realtimeJoinCode, plan.publication);
      }
      stage = "prepare_host_endpoint";
      let selectedSeedPort = normalizePreferredSeedPort(preferredSeedPort);
      const settings = continueSessionId.trim()
        ? { ...plan.launch.settings, sessionId: continueSessionId.trim() } : plan.launch.settings;
      const authToken = String(process.env[settings.authenticationTokenEnvironmentVariable] ?? "");
      const endpoint = resolveCoordinatorEndpoint(settings, authToken);
      const controlAddress = ownedCoordinatorControlAddress(endpoint);
      stage = "prepare_session_store";
      const coordinatorEnvironment = await hostCoordinatorEnvironment({
        managedRoot: plan.launch.managedRoot,
        componentPropertySync,
        componentStructureSync,
        primitiveTemplateSync,
      });
      if (plan.mode === "publish" && coordinatorEnvironment.hostOwnedDatabase) {
        // Fail before allocating a route or starting a child. The actual
        // rearm and publish still revalidate: these scans are not locks.
        if (plan.previousPublication) {
          stage = "restore_approved_baseline";
          await assertCompleteApprovedPublication(plan.previousPublication);
          stage = "prepare_session_store";
          await plan.publication.assertSourceUnchanged();
        }
        const { sourceProjectRoot, sourceDescriptorState } = plan.publication;
        await assertUnityProjectDescriptorUnchanged({
          projectRoot: sourceProjectRoot,
          explicitPath: sourceDescriptorState.destination,
          expectedDigest: sourceDescriptorState.digest,
        });
      }
      if (plan.mode === "publish" && plan.previousPublication && coordinatorEnvironment.hostOwnedDatabase) {
        stage = "start_coordinator";
        await checkPublishEndpoint(endpoint);
        stage = "prepare_session_store";
      }
      const generationPath = coordinatorEnvironment.hostOwnedDatabase
        ? await plannedGenerationPath(plan) : null;
      if (this.#privateOfflinePauseEnabled && !generationPath)
        throw new TeamForgePeerError("private_pause_unavailable","Private pause needs an owned Project generation.");
      if (generationPath) coordinatorEnvironment.variables.TEAMFORGE_DURABLE_SESSION_DB = generationPath;
      stage = "start_coordinator";
      this.coordinatorHandle = await this.lifecycle.ensureCoordinator({
        ...endpoint,
        authToken,
        environment: coordinatorEnvironment.variables,
        requireOwnedStore: coordinatorEnvironment.hostOwnedDatabase,
        ownedLegacyStore: coordinatorEnvironment.hostOwnedDatabase && !generationPath,
        ownedProjectId: generationPath ? settings.projectId : "",
        ownedSessionId: generationPath && onlyThisSession === true ? settings.sessionId : "",
        ownedProjectUuid: generationPath ? plan.publication.project.projectUuid : "",
        generationDescriptorHash: generationPath ? plan.publication.descriptor.descriptorHash : "",
        resumeOwnedStore: Boolean(generationPath && plan.mode === "existing_baseline"),
        expectedPublishedDescriptorHash:generationPath&&plan.mode==="publish"?
          plan.previousPublication?.descriptor.descriptorHash??"":"",
        enablePrivateOfflinePause:this.#privateOfflinePauseEnabled,
      });
      stage = "read_coordinator_baseline";
      let coordinatorBaseline = await inspectCoordinatorBaseline(
        settings,
        authToken,
        plan.publication.project.projectUuid,
        controlAddress,
      );
      const startExistingSeed = async (manifestHash, expectedIdentity) => {
        const handle = await startWithPreferredSeedPort(selectedSeedPort, (port) =>
          this.lifecycle.ensureSeed({
            arguments: [
              "seed",
              "--project-id", settings.projectId,
              "--project-uuid", expectedIdentity.projectUuid,
              "--session", settings.sessionId,
              "--server", controlAddress,
              "--realtime-path", settings.realtimePath,
              "--managed-root", plan.launch.managedRoot,
              "--manifest-hash", manifestHash,
              "--host", endpoint.host,
              "--port", String(port),
              "--advertised-host", endpoint.advertisedHost,
            ],
            expectedIdentity,
            host: endpoint.host,
            port,
            timeoutMilliseconds: 120_000,
            startMilliseconds: SEED_START_MILLISECONDS,
            environment: { TEAMFORGE_AUTH_TOKEN: authToken },
          }));
        selectedSeedPort = handle.endpoint.port;
        return handle;
      };
      const startPublishingSeed = async (expectedIdentity) => {
        const handle = await startWithPreferredSeedPort(selectedSeedPort, (port) =>
          this.lifecycle.ensurePublishingSeed({
            arguments: [
              "publish",
              ...(plan.forceNoOpPublish ? ["--force-new-revision"] : []),
              "--launch-settings", plan.launch.filePath,
              "--server", controlAddress,
              "--host", endpoint.host,
              "--port", String(port),
              "--advertised-host", endpoint.advertisedHost,
            ],
            expectedIdentity,
            publishReviewFingerprint: plan.fingerprint,
            host: endpoint.host,
            port,
            timeoutMilliseconds: 120_000,
            startMilliseconds: SEED_START_MILLISECONDS,
          }));
        selectedSeedPort = handle.endpoint.port;
        return handle;
      };
      stage = "restore_approved_baseline";
      if (!coordinatorBaseline && plan.previousPublication) {
        const previous = plan.previousPublication;
        await assertCompleteApprovedPublication(previous);
        const previousIdentity = {
          projectId: settings.projectId,
          projectUuid: previous.project.projectUuid,
          sessionId: settings.sessionId,
          baselineRevision: previous.descriptor.baselineRevision,
          manifestHash: previous.manifest.manifestHash,
        };
        this.rearmSeedHandle = await startExistingSeed(previous.manifest.manifestHash, previousIdentity);
        coordinatorBaseline = await inspectCoordinatorBaseline(
          settings,
          authToken,
          previous.project.projectUuid,
          controlAddress,
        );
        if (!exactBaselineMatches(previous.descriptor, coordinatorBaseline)) {
          throw new TeamForgePeerError(
            "lifecycle_identity_mismatch",
            "Coordinator registry was not rebuilt from the exact signed approved Baseline.",
          );
        }
      }

      stage = "verify_existing_baseline";
      if (plan.mode === "existing_baseline") {
        const refreshed = continuesChanged ? null : await buildLocalPlan(plan.launch);
        if (refreshed && (refreshed.mode !== "existing_baseline" || refreshed.fingerprint !== plan.fingerprint)) {
          throw new TeamForgePeerError(
            "source_changed",
            "Source changed after the existing Baseline review; re-review is required.",
          );
        }
        if (!exactBaselineMatches(plan.publication.descriptor, coordinatorBaseline)) {
          throw new TeamForgePeerError(
            "owner_sync_required",
            "Coordinator Baseline does not exactly match the local signed approved Baseline.",
          );
        }
        if (!this.rearmSeedHandle) {
          await assertCompleteApprovedPublication(plan.publication);
          this.rearmSeedHandle = await startExistingSeed(
            plan.publication.manifest.manifestHash,
            {
              projectId: settings.projectId,
              projectUuid: plan.publication.project.projectUuid,
              sessionId: settings.sessionId,
              baselineRevision: plan.publication.descriptor.baselineRevision,
              manifestHash: plan.publication.manifest.manifestHash,
            },
          );
        }
        this.seedHandle = this.rearmSeedHandle;
        this.rearmSeedHandle = null;
      }
      const expectedIdentity = {
        projectId: settings.projectId,
        projectUuid: plan.publication.project.projectUuid,
        sessionId: settings.sessionId,
        baselineRevision: plan.publication.descriptor.baselineRevision,
        manifestHash: plan.publication.manifest.manifestHash,
      };
      stage = "start_or_publish_seed";
      if (plan.mode === "publish") {
        // A temporary previous-Baseline rearm Seed and the newly publishing Seed
        // must not overlap on the currently selected direct-transfer listener.
        // Retire only the orchestrator-owned Seed, then prefer the same exact port
        // for the approved publication. If another process wins that port after
        // release, the bind helper falls back to one OS-assigned port instead of
        // terminating or adopting the unrelated listener.
        if (this.rearmSeedHandle) {
          const retired = await this.lifecycle.stopSeed(this.rearmSeedHandle);
          if (!retired.stopped) {
            throw new TeamForgePeerError(
              "port_conflict",
              "The previous Baseline Seed could not release its direct-transfer port safely.",
            );
          }
          this.rearmSeedHandle = null;
        }

        this.seedHandle = await startPublishingSeed(expectedIdentity);
      }

      stage = "verify_seed_registration";
      await assertExactDirectPeerRegistered(
        settings,
        authToken,
        plan.publication.descriptor,
        expectedIdentity,
        this.seedHandle,
        controlAddress,
      );

      stage = "create_collaboration_invite";
      const invitePath = path.join(
        plan.launch.managedRoot,
        expectedIdentity.projectUuid,
        "metadata",
        `host-invite-${randomUUID()}.json`,
      );
      const created = await plan.engine.createInvite({
        projectId: settings.projectId,
        projectUuid: expectedIdentity.projectUuid,
        serverAddress: settings.serverAddress,
        realtimePath: settings.realtimePath,
        sessionId: settings.sessionId,
        outputPath: invitePath,
      });
      const inviteJson = await readFile(created.outputPath, "utf8");
      const bootstrapInvite = realtimeJoinCode === undefined
        ? undefined
        : await plan.engine.createBootstrapInvite({
          projectId: settings.projectId,
          projectUuid: expectedIdentity.projectUuid,
          projectInvite: created.invite,
          sessionJoinCode: realtimeJoinCode,
        });
      stage = "finalize_host_ready";
      this.healthContext = Object.freeze({
        settings,
        authToken,
        controlAddress,
        descriptor: plan.publication.descriptor,
        expectedIdentity: Object.freeze({ ...expectedIdentity }),
        chunkStore: plan.publication.store,
        ...(this.#privateOfflinePauseEnabled ? {
          privatePin:Object.freeze({...plan.publication.descriptor, revision:expectedIdentity.baselineRevision,
            launchSettingsPath:plan.launch.filePath, launchSettingsDigest:plan.launch.digest}),
          restartSavedSeed:()=>startExistingSeed(expectedIdentity.manifestHash,expectedIdentity),
        } : {}),
        requiredChunks: Object.freeze(uniqueManifestChunks(plan.publication.manifest)
          .map((chunk) => Object.freeze({ hash: chunk.hash, size: chunk.size }))),
      });
      this.ready = Object.freeze({
        apiVersion: ORCHESTRATOR_API_VERSION,
        operationId,
        operation: "commitHost",
        state: "host_ready",
        server: Object.freeze({ ready: true, owned: this.coordinatorHandle.owned }),
        seed: Object.freeze({ ready: true, owned: true, port: this.seedHandle.endpoint.port }),
        baseline: Object.freeze({
          projectUuid: expectedIdentity.projectUuid,
          revision: expectedIdentity.baselineRevision,
          manifestHash: expectedIdentity.manifestHash,
          descriptorHash: plan.publication.descriptor.descriptorHash,
          launchSettingsDigest: plan.launch.digest,
        }),
        invite: inviteJson.trim(),
        invitePath: created.outputPath,
        ...(bootstrapInvite
          ? { bootstrapInvite: JSON.stringify(bootstrapInvite) }
          : {}),
      });
      return this.ready;
    } catch (error) {
      this.ready = null;
      this.healthContext = null;
      // Handles whose stop is not confirmed stay set, so a later stop() can
      // retry instead of reporting Idle over a live owned child (#667).
      const { complete } = await this.#stopOwnedChildren();
      this.#requiresStop = !complete;
      return failureResult(operationId, "commitHost", error, stage);
    } finally {
      this.#transition = null;
    }
  }

  // Owner-local development-only one-shot observation. It is deliberately
  // not a Host Bridge or CLI action, online pause protocol, or activation.
  // Even an exact readiness set is historical evidence, not proof of saves;
  // the explicit offline confirmation does not force an Editor to disconnect.
  async observePrivateOfflineCut(request = {}) {
    return this.#observePrivateOfflineCut(request,"observe");
  }

  // Owner-local only. The Bridge is never able to invoke this method; the
  // constructor opt-in and explicit offline confirmation remain mandatory.
  async preparePrivateOfflineTransition(request = {}) {
    return this.#observePrivateOfflineCut(request,"prepare");
  }

  // Owner-local historical record only. Separate from complete generation
  // preparation; a successful record never authorizes B admission.
  async recordPrivateOfflineTransition(request = {}) {
    return this.#observePrivateOfflineCut(request,"record");
  }

  // Development-only, separate explicit intent to STOP A. The B draft
  // remains unapproved and no Editor resume or publication is authorized.
  async closePrivateOfflineTransition(request = {}) {
    return this.#observePrivateOfflineCut(request,"close");
  }

  // Internal development-only stage. Start the exact B process with all
  // websocket admission closed. No Seed, publish, route or Editor may open.
  async startPrivateOfflineSuccessor({confirmation,pin,options}={}){
    const operation="startPrivateOfflineSuccessor",operationId=randomUUID();
    const blocked=this.#transitionFailure(operationId,operation,false);
    if(blocked)return blocked;
    if(!this.#privateOfflinePauseEnabled || !["START_REVIEWED_B_BLOCKED","RECOVER_REVIEWED_B_BLOCKED"].includes(confirmation) ||
       this.ready || this.healthContext || this.coordinatorHandle || this.seedHandle || this.rearmSeedHandle)
      return failureResult(operationId,operation,{code:"private_successor_unavailable",message:"A closed private review and a separate explicit successor start are required."});
    this.#transition=operation;
    this.#requiresStop=true;
    try{
      const windows=process.platform==="win32";
      if(windows&&confirmation==="RECOVER_REVIEWED_B_BLOCKED")
        throw new TeamForgePeerError("private_successor_unavailable","Windows interrupted successor recovery is not yet supported.");
      const selected=windows?await verifyWindowsPrivateSuccessorStart(structuredClone(pin),structuredClone(options))
        :await verifyPrivateSuccessorStart(structuredClone(pin),structuredClone(options),{recoverZeroWal:confirmation==="RECOVER_REVIEWED_B_BLOCKED"});
      const settings=selected.launch.settings;
      const authToken=String(process.env[settings.authenticationTokenEnvironmentVariable]??"");
      const endpoint=resolveCoordinatorEndpoint(settings,authToken);
      const environment=await hostCoordinatorEnvironment({managedRoot:selected.launch.managedRoot});
      if(!environment.hostOwnedDatabase)throw new TeamForgePeerError("private_successor_unavailable","An owned successor store is required.");
      environment.variables.TEAMFORGE_DURABLE_SESSION_DB=selected.database;
      this.coordinatorHandle=await this.lifecycle.ensureCoordinator({...endpoint,authToken,
        environment:environment.variables,requireOwnedStore:true,
        ownedProjectId:settings.projectId,ownedProjectUuid:selected.descriptor.projectUuid,generationDescriptorHash:selected.descriptor.descriptorHash,
        resumeOwnedStore:true,enablePrivateOfflinePause:true,privateSuccessorCut:selected.cut});
      if(!this.coordinatorHandle.owned)throw new TeamForgePeerError("private_successor_unavailable","The successor must be an exact owned process.");
      return Object.freeze({apiVersion:ORCHESTRATOR_API_VERSION,operationId,operation,state:"private_successor_started_blocked",
        candidateDescriptorHash:selected.descriptor.descriptorHash,admissionBlocked:true,commitPermitted:false,editorResumePermitted:false});
    }catch(error){
      await this.#stopOwnedChildren();
      return failureResult(operationId,operation,error);
    }finally{this.#transition=null;}
  }

  // Keep B blocked while the very process that owns A's exclusion commits
  // the exact reviewed publication. No remote Editor or Seed is authorized
  // by this result; the ordinary Host can resume only after explicit Stop.
  async commitPrivateOfflineSuccessor({confirmation,pin,options}={}){
    const operation="commitPrivateOfflineSuccessor",operationId=randomUUID();
    const blocked=this.#transitionFailure(operationId,operation,false);
    if(blocked)return blocked;
    if(!this.#privateOfflinePauseEnabled||confirmation!=="COMMIT_REVIEWED_B"||
       !this.coordinatorHandle?.owned||this.seedHandle||this.rearmSeedHandle||this.ready||this.healthContext)
      return failureResult(operationId,operation,{code:"private_successor_unavailable",message:"A live blocked successor and explicit reviewed commit are required."});
    this.#transition=operation;this.#requiresStop=true;
    try{
      const published=await this.lifecycle.commitCoordinatorPrivateSuccessor(this.coordinatorHandle,{confirmation,pin,options});
      return Object.freeze({...published,operation,operationId,apiVersion:ORCHESTRATOR_API_VERSION,
        state:"private_successor_committed_blocked",commitPermitted:false,editorResumePermitted:false});
    }catch(error){return Object.freeze({...failureResult(operationId,operation,error),commitOutcomeUnconfirmed:true,editorResumePermitted:false});}
    finally{this.#transition=null;}
  }

  async reconcilePrivateOfflineSuccessor({confirmation,pin,options}={}){
    const operation="reconcilePrivateOfflineSuccessor",operationId=randomUUID();
    const blocked=this.#transitionFailure(operationId,operation,false);
    if(blocked)return blocked;
    if(!this.#privateOfflinePauseEnabled||confirmation!=="RECONCILE_COMMITTED_B"||
       this.coordinatorHandle||this.seedHandle||this.rearmSeedHandle||this.ready||this.healthContext||
       [...(this.lifecycle.records?.values()??[])].some(record=>record.owned))
      return failureResult(operationId,operation,{code:"private_successor_unavailable",message:"Stop the owned Host before explicitly reconciling committed B."});
    this.#transition=operation;this.#requiresStop=true;
    try{
      const repaired=await reconcilePrivateCommittedSuccessor(structuredClone(pin),structuredClone(options));
      this.#requiresStop=false;
      return Object.freeze({...repaired,operation,operationId,apiVersion:ORCHESTRATOR_API_VERSION,
        state:"private_successor_reconciled",commitPermitted:false,editorResumePermitted:false});
    }catch(error){return failureResult(operationId,operation,error);}
    finally{this.#transition=null;}
  }

  async #observePrivateOfflineCut({confirmation, options, proof}, mode) {
    const persist=mode==="prepare", closeA=mode==="close", recordOnly=mode==="record";
    const operationId=randomUUID(), operation=closeA?"closePrivateOfflineTransition":"observePrivateOfflineCut";
    const blocked=this.#transitionFailure(operationId,operation,false);
    if (blocked) return blocked;
    const context=this.healthContext, savedReady=this.ready;
    if (!this.#privateOfflinePauseEnabled || confirmation!==(closeA?"CLOSE_REVIEWED_A":"ALL_PARTICIPANTS_SAVED_AND_LEFT") || !savedReady || !context?.privatePin ||
        !this.coordinatorHandle?.owned || !this.seedHandle?.owned || this.rearmSeedHandle)
      return failureResult(operationId,operation,{code:"private_pause_unavailable",
        message:"An exact Owner-confirmed offline review and live owned Host are required."});
    // A controlled close is an explicit, owner-local operation distinct
    // from preparing B. The Windows successor startup/publication does not
    // follow from the signed historical closed-A receipt.
    const windows=process.platform==="win32";
    this.#transition=operation;
    const coordinator=this.coordinatorHandle;
    const identity={projectId:context.settings.projectId,descriptorHash:context.descriptor.descriptorHash};
    let cut, observation, problem, reviewedOptions, seedStopped=false, seedStopAttempted=false, stopRequested=false;
    try {
      // Clone the review once; untrusted JS callers cannot swap roster or
      // candidate after validation. AbortSignal is not needed in this helper.
      reviewedOptions=structuredClone({
        ...(windows?{runtimeRoot:options?.runtimeRoot,manifestSha256:options?.manifestSha256,slotId:options?.slotId}
          :{directory:options?.directory}),
        expectedManifestHash:options?.expectedManifestHash,expectedDescriptorHash:options?.expectedDescriptorHash});
      const reviewedProof=structuredClone(proof);
      const reviewReadiness=windows?reviewWindowsPrivateHostReadiness:reviewPrivateHostReadiness;
      const before=await reviewReadiness(context.privatePin,reviewedOptions,reviewedProof);
      if(closeA) {
        // Before touching the live A Seed, verify/refuse the existing exact
        // privately reviewed B generation and content. Neither path creates
        // a B route or grants B admission.
        if(windows) await stageWindowsPrivateManagedDraft(context.privatePin,reviewedOptions);
        else await stagePrivateManagedDraft(context.privatePin,reviewedOptions);
      }
      // During an owned Seed stop or pause never report the old Ready invite
      // as a live transfer service.
      this.ready=null;
      seedStopAttempted=true;
      const stopped=await this.lifecycle.stopSeed(this.seedHandle);
      if (stopped?.stopped!==true || stopped?.owned!==true)
        throw new TeamForgePeerError("private_pause_seed_stop_failed","The owned A Seed has not confirmed exit.");
      seedStopped=true;
      this.seedHandle=null;
      cut=await this.lifecycle.prepareCoordinatorOfflinePause(coordinator,{...identity,ttlMilliseconds:30_000});
      const after=await reviewReadiness(context.privatePin,reviewedOptions,reviewedProof);
      if (after.roundId!==before.roundId || after.participants!==before.participants)
        throw new TeamForgePeerError("private_pause_checkpoint_mismatch","The exact saved candidate review changed.");
      observation={state:"private_offline_cut_observed",projectId:identity.projectId,
        previousDescriptorHash:identity.descriptorHash,candidateDescriptorHash:reviewedOptions.expectedDescriptorHash,
        candidateManifestHash:reviewedOptions.expectedManifestHash,roundId:after.roundId,
        participants:after.participants,checkpoints:cut.checkpoints,
        commitPermitted:false,editorResumePermitted:false};
      if(closeA){
        const retain=windows?persistWindowsPrivateOfflineTransition:persistPrivateOfflineTransition;
        const retained=await retain(context.privatePin,reviewedOptions,reviewedProof,cut.checkpoints);
        stopRequested=true;
        // After sending this request neither an error nor a lost reply proves
        // A is still live. Do not automatically cancel or restart its Seed.
        const stopped=await this.lifecycle.stopCoordinatorOfflinePause(coordinator,{...identity,
          token:cut.token,checkpoints:cut.checkpoints});
        if(stopped?.stopped!==true || stopped.owned!==true || stopped.graceful!==true || stopped.exitCode!==0)
          throw new TeamForgePeerError("private_pause_stop_unconfirmed","A's exact controlled shutdown is unconfirmed.");
        this.coordinatorHandle=null;
        this.healthContext=null;
        this.plans.clear();
        this.#requiresStop=true;
        const receipt=windows?await persistWindowsPrivateClosedA(context.privatePin,reviewedOptions,cut.checkpoints,stopped)
          :await persistPrivateClosedA(context.privatePin,reviewedOptions,cut.checkpoints);
        this.#transition=null;
        return Object.freeze({...retained,...receipt,state:"private_transition_a_closed",aStopped:true,
          operation,operationId,apiVersion:ORCHESTRATOR_API_VERSION,commitPermitted:false,editorResumePermitted:false});
      }
      if(recordOnly||(windows&&persist)) {
        const record=windows?persistWindowsPrivateOfflineTransition:persistPrivateOfflineTransition;
        const retained=await record(context.privatePin,reviewedOptions,reviewedProof,cut.checkpoints);
        observation={...observation,...retained,state:"private_offline_recorded",generationPrepared:false};
      }
      if(persist&&!windows) {
        await persistPrivateOfflineTransition(context.privatePin,reviewedOptions,reviewedProof,cut.checkpoints);
        const preparation=await preparePrivateOfflineGeneration(context.privatePin,reviewedOptions);
        observation={...observation,...preparation};
      }
    } catch(error) { problem=error; }
    if(stopRequested){
      this.ready=null;
      this.#requiresStop=true;
      this.#transition=null;
      return failureResult(operationId,operation,problem??new TeamForgePeerError("private_pause_stop_unconfirmed","A shutdown is unconfirmed."));
    }
    if (cut) {
      try {
        if (await this.lifecycle.cancelCoordinatorOfflinePause(coordinator,{...identity,token:cut.token})!==true)
          throw new TeamForgePeerError("private_pause_cancel_unconfirmed","The offline cut expired or cancellation could not be confirmed.");
      } catch(error) { problem=error; }
    }
    try {
      // Even an expired or unconfirmed cancellation must try to restore A's
      // Seed normally. The Coordinator continues to refuse while fenced.
      if (seedStopped) this.seedHandle=await context.restartSavedSeed();
      if (seedStopAttempted) {
        // Do not read the new source tree as an approved Seed; serve exact A
        // from the already approved managed chunks and verify its registration.
        this.ready=Object.freeze({...savedReady,seed:Object.freeze({...savedReady.seed,port:this.seedHandle.endpoint.port})});
        const health=await this.#healthReady(true);
        if (health.state!=="host_ready")
          throw new TeamForgePeerError("private_pause_seed_recovery_failed","The exact A Seed could not be verified after review.");
      }
    } catch(error) {
      this.ready=null;
      this.#requiresStop=true;
      problem=error;
    }
    // Large content staging must not consume the Coordinator pause TTL.
    // A has already resumed. The retained observation cannot authorize B.
    try {
      if(persist && !problem) {
        if(windows) {
          // The actual A fence has been cancelled and the old Seed verified.
          // Creating/re-reading B's protected empty database and transferring
          // exact signed content can take longer than the 30s fence lease;
          // neither operation authorizes the later activation of B.
          const reboundSeed=this.seedHandle;
          const preparation=await prepareWindowsPrivateOfflineGeneration(context.privatePin,reviewedOptions);
          const managed=await stageWindowsPrivateManagedDraft(context.privatePin,reviewedOptions);
          if(preparation.generationPrepared!==true||managed.managedContentPrepared!==true||managed.managedGenerationPrepared!==true||
             preparation.generationDescriptorHash!==reviewedOptions.expectedDescriptorHash||
             managed.managedDraftDescriptorHash!==reviewedOptions.expectedDescriptorHash||
             managed.managedDraftManifestHash!==reviewedOptions.expectedManifestHash)
            throw new TeamForgePeerError("private_managed_draft_conflict","The exact Windows successor draft is not prepared.");
          // A may have failed during the now-unfenced, potentially long B
          // staging. Do not report that A resumed from a stale observation.
          // Recheck the exact rebound owned Seed and Coordinator without
          // rearming, terminating, or authorizing a B transition.
          const finalHealth=await this.#healthReady(true);
          if(finalHealth.state!=="host_ready"||finalHealth.server?.owned!==true||
             finalHealth.baseline?.revision!==context.descriptor.baselineRevision||
             this.coordinatorHandle!==coordinator||this.seedHandle!==reboundSeed||!reboundSeed?.owned||this.healthContext!==context) {
            this.ready=null;this.#requiresStop=true;
            throw new TeamForgePeerError("private_prepared_a_unavailable","The exact A Host is no longer verified Ready after B preparation.");
          }
          observation={...observation,...preparation,...managed,managedDraftPrepared:true};
        }else observation={...observation,...await stagePrivateManagedDraft(context.privatePin,reviewedOptions)};
      }
    } catch(error){ problem=error; }
    finally { this.#transition=null; }
    if (problem) return failureResult(operationId,operation,problem);
    return Object.freeze({...observation,operation,operationId,apiVersion:ORCHESTRATOR_API_VERSION,
      aResumed:true});
  }

  // Stops every owned child, including failed-startup records the lifecycle
  // manager retained without a handle here. A handle is dropped only after its
  // stop is confirmed; one failure never prevents the remaining attempts.
  //
  // forceOwnedAfterTimeout is reserved for an explicit Stop: nothing is in a
  // publication transition then, so a child that ignores the authenticated
  // stop can be force stopped without abandoning a partial publish. The
  // failure cleanup after commitHost stays graceful so its retry keeps the
  // same evidence and deadline the caller already sees.
  async #stopOwnedChildren({ forceOwnedAfterTimeout = false } = {}) {
    const options = forceOwnedAfterTimeout ? OWNED_STOP_OPTIONS : undefined;
    const stopped = [];
    let incomplete = false;
    const record = (result) => {
      stopped.push(result);
      // owned:false means the manager no longer holds this record at all.
      if (!(result?.stopped === true || result?.owned === false)) incomplete = true;
    };
    const attempt = async (stop) => {
      try {
        const result = await stop();
        record(result);
        return result?.stopped === true || result?.owned === false;
      } catch {
        // Aggregated below; never let one child's failure skip the others.
      }
      incomplete = true;
      return false;
    };
    const rearm = this.rearmSeedHandle;
    if (this.seedHandle && await attempt(() => this.lifecycle.stopSeed(this.seedHandle, options))) {
      if (this.rearmSeedHandle?.handleId === this.seedHandle.handleId) this.rearmSeedHandle = null;
      this.seedHandle = null;
    }
    if (rearm && this.rearmSeedHandle === rearm && await attempt(() => this.lifecycle.stopSeed(rearm, options))) {
      this.rearmSeedHandle = null;
    }
    if (this.coordinatorHandle && !this.coordinatorHandle.owned) {
      this.coordinatorHandle = null;
    } else if (this.coordinatorHandle &&
        await attempt(() => this.lifecycle.stopCoordinator(this.coordinatorHandle, options))) {
      this.coordinatorHandle = null;
    }
    if (typeof this.lifecycle.stopAll === "function") {
      try {
        // A record the handle pass already released is gone from the manager;
        // only a child that stayed owned after its own attempt is retried here.
        for (const result of await this.lifecycle.stopAll(options)) record(result);
      } catch {
        incomplete = true;
      }
    }
    const records = this.lifecycle.records instanceof Map ? [...this.lifecycle.records.values()] : [];
    if (records.some((entry) => entry.owned)) incomplete = true;
    return { stopped, complete: !incomplete };
  }

  // Bridge shutdown only: this process is leaving, so no later Stop can reach
  // these records. Releasing our own IPC channel lets a still-owned child run
  // its parent-disconnect cleanup instead of staying alive attached to a dead
  // parent. This sends no signal, adopts no listener and drops no ownership;
  // only the children this manager forked are released.
  releaseUnconfirmedChildren() {
    const records = this.lifecycle.records instanceof Map
      ? [...this.lifecycle.records.values()]
      : [];
    let released = 0;
    for (const entry of records) {
      if (!entry?.owned || !entry.child) continue;
      try {
        if (entry.child.connected) {
          entry.child.disconnect();
          released += 1;
        }
        // The drained child pipes also hold the event loop open; releasing
        // them is what lets this process finish exiting.
        for (const stream of [entry.child.stdout, entry.child.stderr]) {
          try { stream?.destroy(); } catch { /* already closed */ }
        }
        entry.child.unref?.();
      } catch {
        // A child that already lost IPC has nothing left to release.
      }
    }
    return Object.freeze({ released });
  }

  // Read-only Host identity used by the Unity Editor after an Assembly Reload
  // dropped the bridge pipe. It reports the exact Ready snapshot this instance
  // published; it never re-plans, re-publishes or re-arms owned children.
  async snapshot() {
    const operationId = randomUUID();
    if (!this.ready || this.#transition==="observePrivateOfflineCut") {
      return failureResult(operationId, "snapshot", {
        code: "host_direct_peer_unavailable",
        message: "Host collaboration is not currently in a proven Ready state.",
      });
    }
    return Object.freeze({ ...this.ready, operationId, operation: "snapshot" });
  }

  async health() {
    if (this.#transition==="observePrivateOfflineCut")
      return failureResult(randomUUID(),"health",{code:"host_transition_busy",message:"Private Host review in progress."});
    return this.#healthReady();
  }

  async #healthReady(internalPrivateReview=false) {
    const operationId = randomUUID();
    const ready=this.ready, seed=this.seedHandle, coordinator=this.coordinatorHandle, context=this.healthContext;
    try {
      if (!ready || !seed || !coordinator || !context) {
        throw new TeamForgePeerError(
          "host_direct_peer_unavailable",
          "Host collaboration is not currently in a proven Ready state.",
        );
      }
      const seedStatus = await this.lifecycle.seedStatus(seed, { timeoutMilliseconds: 5_000 });
      if (!seedStatus?.identity || seedStatus.coordinatorConnected !== true) {
        throw new TeamForgePeerError(
          "host_direct_peer_unavailable",
          "Owned Direct Seed is not currently connected to the Coordinator.",
        );
      }
      const { seedAvailability } = seedStatus;
      const { requiredChunks, chunkStore } = context;
      if (seedAvailability !== undefined) {
        if (seedAvailability?.totalChunkCount !== requiredChunks.length ||
            seedAvailability.availableChunkCount !== requiredChunks.length) {
          rejectIncompleteSeed();
        }
      } else {
        // Older Seed processes only report connection state. Preserve their
        // existing presence and size check until they are restarted.
        for (const chunk of requiredChunks) {
          if (!(await chunkStore.has(chunk.hash, chunk.size))) {
            throw new TeamForgePeerError(
              "baseline_unavailable",
              "A required chunk of the approved Baseline is missing locally, so this Host cannot serve a complete Project.",
            );
          }
        }
      }
      await assertExactDirectPeerRegistered(
        context.settings,context.authToken,context.descriptor,context.expectedIdentity,seed,context.controlAddress,
      );
      if (this.ready!==ready || this.seedHandle!==seed || this.coordinatorHandle!==coordinator ||
          this.healthContext!==context || (!internalPrivateReview && this.#transition==="observePrivateOfflineCut"))
        throw new TeamForgePeerError("host_transition_busy","Host identity changed during the health check.");
      return Object.freeze({
        apiVersion: ORCHESTRATOR_API_VERSION,
        operationId,
        operation: "health",
        state: "host_ready",
        server: Object.freeze({ ready: true, owned: coordinator.owned }),
        seed: Object.freeze({
          ready: true,
          owned: true,
          port: seed.endpoint.port,
          reconnectAttempts: Number(seedStatus.reconnectAttempts ?? 0),
        }),
        baseline: Object.freeze({ revision: context.expectedIdentity.baselineRevision }),
      });
    } catch (error) {
      return failureResult(operationId, "health", error);
    }
  }

  async stop() {
    const operationId = randomUUID();
    const blocked = this.#transitionFailure(operationId, "stop", false);
    if (blocked) return blocked;
    this.#transition = "stop";
    this.plans.clear();
    this.#requiresStop = true;
    try {
      this.ready = null;
      this.healthContext = null;
      const { stopped, complete } = await this.#stopOwnedChildren({ forceOwnedAfterTimeout: true });
      if (!complete) {
        throw new TeamForgePeerError(
          "host_stop_incomplete",
          "An owned Host process did not confirm shutdown. Retry Stop before treating the Host as stopped.",
        );
      }
      this.#requiresStop = false;
      return Object.freeze({
        apiVersion: ORCHESTRATOR_API_VERSION,
        operationId,
        operation: "stop",
        state: "idle",
        stopped: Object.freeze(stopped),
        // Idle always means a verified exit. This only says how it was reached:
        // an owned child ignored the authenticated stop and the manager's
        // owned-only fallback ended it, which is worth showing and diagnosing.
        ...(stopped.some((entry) => entry?.forced === true) ? { forcedCleanup: true } : {}),
      });
    } catch (error) {
      return failureResult(operationId, "stop", error);
    } finally {
      this.#transition = null;
    }
  }
}
