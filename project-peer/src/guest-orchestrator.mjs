import { EventEmitter } from "node:events";
import { createHash, randomUUID } from "node:crypto";
import { chmod, link, lstat, mkdir, readFile, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { parseGuestInvite } from "./bootstrap-invite.mjs";
import { validateMatchingCopySource } from "./matching-copy-preview.mjs";
import { ChunkStore } from "./content-store.mjs";
import { CoordinatorClient } from "./coordinator-client.mjs";
import { TeamForgePeerError, fail } from "./errors.mjs";
import {
  GUEST_MANAGED_ROOT_MARKER,
  inspectGuestDestination,
  prepareGuestDestination,
} from "./guest-destination.mjs";
import { inspectGuestStateRoot, prepareGuestStateRoot } from "./guest-state.mjs";
import { DOWNLOAD_STATES } from "./constants.mjs";
import {
  compareGuestTrustPin,
  readGuestTrustPin,
  writeGuestTrustPin,
} from "./guest-trust.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { reviewGuestSavedWork } from "./guest-saved-work-review.mjs";
import { ProjectPeerEngine } from "./project-peer.mjs";
import { assessWindowsUnityActivePath } from "./cli-policy.mjs";

const MAXIMUM_AUTHENTICATION_TOKEN_LENGTH = 8_192;
const MAXIMUM_GUEST_HANDOFF_BYTES = 65_536;
const MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS = 12;
const MAXIMUM_PROJECT_UPDATE_PREVIEW_PATH_LENGTH = 512;
// These characters cause the Launcher's DisplayPath to show only "Path hidden".
// Skip them when choosing examples, not when counting signed changes.
const HIDDEN_PROJECT_UPDATE_PREVIEW_CHARACTERS = /[\p{Cc}\u061c\u200e\u200f\u2028-\u202e\u2066-\u206f]/u;
const GUEST_HANDOFF_NAME = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\.json$/u;
const SHA256 = /^[0-9a-f]{64}$/u;

const FRIENDLY_ERRORS = Object.freeze({
  matching_copy_path_unavailable: [
    "The selected copy must use a separate local Project folder.",
    "Select a different copy or retry without reusing local files.",
  ],
  matching_copy_identity_mismatch: [
    "The selected copy is not the exact signed Project revision.",
    "Choose a copy of the signed revision or retry without reusing local files.",
  ],
  matching_copy_scan_limit: [
    "The selected copy exceeded the pilot's verification budget.",
    "Retry without reusing local files.",
  ],

  active_teamforge_package_invalid: [
    "The received revision has damaged TeamForge package metadata.",
    "Ask the Host to repair the TeamForge package and publish a new revision.",
  ],
  access_code_incorrect: [
    "Access code is incorrect.",
    "Enter the access code again and retry.",
  ],
  active_descriptor_mismatch: [
    "The received Project no longer matches its approved Baseline.",
    "Receive the Project again or ask the Host for a new invite.",
  ],
  active_metadata_invalid: [
    "The received Project metadata is damaged.",
    "Receive the Project again into a new TeamForge Projects folder.",
  ],
  active_metadata_mismatch: [
    "The received Project metadata does not match its approved Baseline.",
    "Receive the Project again or ask the Host for help.",
  ],
  active_project_reparse_point: [
    "The Project folder contains an unsafe redirected path.",
    "Choose a normal local folder and receive the Project again.",
  ],
  active_teamforge_package_incompatible: [
    "This Project needs a different TeamForge version.",
    "Update TeamForge or ask the Host to send a compatible Project.",
  ],
  active_teamforge_package_missing: [
    "The received Project does not contain TeamForge.",
    "Ask the Host to publish the Project with the TeamForge Package included.",
  ],
  baseline_unavailable: [
    "The Host Project is not ready to receive yet.",
    "Keep the Host online and try again.",
  ],
  coordinator_closed: [
    "Host cannot be reached.",
    "Check the network and ask the Host to keep collaboration running.",
  ],
  coordinator_error: [
    "Host cannot be reached.",
    "Check the network and try again.",
  ],
  coordinator_timeout: [
    "Host cannot be reached.",
    "Check the network and try again.",
  ],
  destination_contains_unmanaged_content: [
    "TeamForge will not overwrite the selected folder.",
    "Choose an empty folder or your existing TeamForge Projects folder.",
  ],
  destination_is_project_directory: [
    "Select the TeamForge Projects folder, not the individual Project folder.",
    "Choose the parent TeamForge Projects folder and try again.",
  ],
  destination_overlaps_runtime: [
    "The Project cannot be stored inside the TeamForge application folder.",
    "Choose Documents/TeamForge Projects or another normal folder.",
  ],
  project_destination_name_too_long: [
    "A Project path is too long for the destination filesystem.",
    "Try a shorter Projects folder path. If a file or folder name is too long for the drive, ask the Host to shorten it in Unity and publish again.",
  ],
  metadata_too_large: [
    "Project sharing metadata is too large.",
    "Ask the Host to check the published revision. If the file list is too large, review which files need to be shared.",
  ],
  direct_transfer_unavailable: [
    "Required project revision could not be downloaded.",
    "Keep the Host online and try again; completed verified data will be reused.",
  ],
  download_cancelled: [
    "Receiving was cancelled.",
    "Start again to reuse completed verified data.",
  ],
  guest_cancelled: [
    "Receiving was cancelled.",
    "Start again to reuse completed verified data.",
  ],
  guest_handoff_write_failed: [
    "The verified Project was kept, but TeamForge could not prepare it to open.",
    "Check that the Launcher state folder is writable and has free space. Retry with the same invite to reuse the verified Project.",
  ],
  guest_handoff_cleanup_failed: [
    "TeamForge stopped before opening the received Project.",
    "Close TeamForge and ask for help before trying to open the Project.",
  ],
  guest_handoff_integrity_failed: [
    "The completed Project handoff changed or disappeared before TeamForge could finish.",
    "Keep the verified Project; do not open the changed handoff. Inspect the Launcher state or receive again.",
  ],
  guest_state_conflict: [
    "TeamForge Launcher state is not safe to reuse.",
    "Close TeamForge and ask for help before changing its application data.",
  ],
  guest_state_root_overlap: [
    "TeamForge application state must be separate from the Project and application files.",
    "Restore the default TeamForge Launcher configuration.",
  ],
  guest_trust_project_conflict: [
    "Stored trust belongs to a different TeamForge Project.",
    "Stop and choose the correct Project folder; do not ignore this warning.",
  ],
  guest_trust_persist_failed: [
    "Approved Publisher trust could not be saved.",
    "Repair Launcher state storage and retry; this attempt did not select a new Active Project.",
  ],
  invalid_authentication_token: [
    "The optional Server access code is not valid.",
    "Enter the access code again or leave it empty when the Host does not require one.",
  ],
  invalid_bootstrap_invite: [
    "Invite is invalid or damaged.",
    "Copy a new invite from the Host.",
  ],
  invalid_guest_destination: [
    "The selected Project folder is not valid.",
    "Choose a normal local folder.",
  ],
  invalid_invite: [
    "Invite is invalid or damaged.",
    "Copy a new invite from the Host.",
  ],
  invalid_project_metadata: [
    "This TeamForge Project's local identity record is damaged or incompatible.",
    "Restore that Project's verified backup or select a separate Projects folder.",
  ],
  invalid_guest_state_marker: [
    "TeamForge Launcher state is damaged.",
    "Close TeamForge and ask for help before changing its application data.",
  ],
  invalid_guest_state_root: [
    "TeamForge Launcher state location is invalid.",
    "Restore the default TeamForge Launcher configuration.",
  ],
  invalid_join_code: [
    "Invite is invalid or damaged.",
    "Copy a new invite from the Host.",
  ],
  invite_conflict: [
    "This project belongs to a different collaboration.",
    "Paste the correct invite for this existing TeamForge Projects folder.",
  ],
  path_length_risk: [
    "Project path is too long or unsafe.",
    "Choose a shorter project location, such as C:\\TF.",
  ],
  project_transfer_not_negotiated: [
    "This Server cannot provide the Host Project safely.",
    "Ask the Host to update or restart TeamForge, then try again.",
  ],
  project_update_declined: [
    "Project update declined. Your existing Project was kept.",
    "Open the existing Project or receive again when ready to review the update.",
  ],
  guest_saved_work_changed: [
    "Saved work changed. Your existing Project was kept.",
    "Receive again to review the current saved work with the incoming revision.",
  ],
  project_update_stale: [
    "The Project revision changed during the review.",
    "Receive again to review the latest approved revision.",
  ],
  publisher_not_trusted: [
    "The Project Publisher was not trusted.",
    "Review the fingerprint with the Host before approving it.",
  ],
  unsafe_guest_destination: [
    "Project path is too long or unsafe.",
    "Choose a shorter safe folder on a normal local drive.",
  ],
  teamforge_version_mismatch: [
    "TeamForge version mismatch.",
    "Use a Launcher that matches the invite version, then paste the invite again.",
  ],
  unsafe_guest_state_root: [
    "TeamForge Launcher state location is unsafe.",
    "Restore the default TeamForge Launcher configuration.",
  ],
  untrusted_owner: [
    "The Server Project identity conflicts with the signed Host invite.",
    "Stop and ask the Host for a new invite; do not ignore this warning.",
  ],
});

const DIAGNOSTIC_STRING_FIELDS = Object.freeze([
  "operation", "role", "projectIdentity", "managedRoot", "endpoint", "activePath",
  "unityVersion", "processOwnershipState", "coordinatorSeedHealthIdentity", "transferState",
  "stagingPath", "runtimeVerificationStage", "inviteProductVersion", "runtimeProductVersion",
]);

function diagnosticSnapshot(value, secrets) {
  const source = value && typeof value === "object" ? value : {};
  const result = {};
  for (const field of DIAGNOSTIC_STRING_FIELDS) {
    if (typeof source[field] === "string" && source[field].length > 0) {
      result[field] = scrub(source[field], secrets);
    }
  }
  for (const field of ["baselineRevision", "activeRevision"]) {
    if (Number.isSafeInteger(source[field]) && source[field] >= 0) result[field] = source[field];
  }
  for (const field of ["previousVerifiedActiveAvailable", "pathLengthHighRisk"]) {
    if (typeof source[field] === "boolean") result[field] = source[field];
  }
  return Object.freeze(result);
}

function scrub(value, secrets) {
  let result = String(value ?? "");
  for (const secret of secrets) {
    if (typeof secret === "string" && secret.length > 0) result = result.split(secret).join("[redacted]");
  }
  return result.replace(/[\r\n\u0000]/gu, " ").slice(0, 2_048);
}

function isMetadataLimitFailure(failure) {
  return failure?.operation === "baseline_metadata" && failure.errorKind === "peer_http_error" &&
    failure.httpStatus === 413 && failure.serverErrorCode === "metadata_too_large" &&
    failure.retryable === false;
}

// A live registry retry can replace the initial round's failure list. Keep a
// Guest-only veto on the final error without changing its transfer semantics.
const mixedMetadataDiscoveryErrors = new WeakSet();

export function guestErrorInfo(error, { secrets = [], diagnostics = {} } = {}) {
  const failures = error?.details?.failures;
  const metadataLimit = error?.code === "direct_transfer_unavailable" &&
    !mixedMetadataDiscoveryErrors.has(error) && Array.isArray(failures) &&
    failures.length > 0 && failures.every(isMetadataLimitFailure);
  const rawCode = metadataLimit ? "metadata_too_large" :
    typeof error?.code === "string" && /^[a-z0-9_]{1,80}$/u.test(error.code)
      ? error.code
      : "guest_bootstrap_failed";
  const friendly = FRIENDLY_ERRORS[rawCode] ?? [
    "TeamForge could not finish receiving this Project.",
    "Try again, or open Advanced details when asking for help.",
  ];
  return {
    code: rawCode,
    userMessage: friendly[0],
    recoveryAction: friendly[1],
    technicalDetail: scrub(`${rawCode}: ${error?.message ?? "Unknown Guest bootstrap failure."}`, secrets),
    diagnostics: diagnosticSnapshot({
      ...diagnostics,
      stagingPath: error?.details?.stagingPath ?? diagnostics.stagingPath,
      inviteProductVersion: error?.details?.inviteProductVersion ?? diagnostics.inviteProductVersion,
      runtimeProductVersion: error?.details?.runtimeProductVersion ?? diagnostics.runtimeProductVersion,
    }, secrets),
  };
}

function validateAuthenticationToken(value) {
  if (value === undefined || value === null || value === "") return "";
  if (typeof value !== "string" || value.length > MAXIMUM_AUTHENTICATION_TOKEN_LENGTH ||
      /[\u0000\r\n]/u.test(value)) {
    fail("invalid_authentication_token", "Optional Server access code is invalid.");
  }
  return value;
}

function exactSnapshotIdentity(snapshot, invite) {
  if (!snapshot || snapshot.projectId !== invite.projectId || snapshot.projectUuid !== invite.projectUuid ||
      snapshot.baseline?.projectUuid !== invite.projectUuid ||
      snapshot.baseline?.ownerKeyId !== invite.ownerKeyId) {
    fail("untrusted_owner", "Coordinator snapshot conflicts with the signed Project invite.");
  }
}

// An immutable, verified Active revision is the committed Publisher-trust
// decision. Its current.json pointer and signed descriptor switch together;
// the older separate trust pin is a bootstrap credential for first receive.
// Never allow the separate pin to run ahead of the Active pointer during M5.
function trustFromVerifiedActive(stored, current, projectUuid) {
  if (!current || stored?.state === "invalid") return stored;
  const descriptor = current.descriptor;
  if (descriptor?.projectUuid !== projectUuid ||
      (stored?.state === "valid" && stored.pin.ownerKeyId !== descriptor.ownerKeyId)) {
    fail("untrusted_owner", "Verified Active Project and stored Publisher trust belong to different Owners.");
  }
  return {
    state: "valid",
    pin: {
      projectUuid,
      ownerKeyId: descriptor.ownerKeyId,
      publisherKeyId: descriptor.publisherKeyId,
      approvedAtUnixMs: current.activatedAtUnixMs,
    },
  };
}

function trustSummaryFromResult({ projectInvite, descriptor, manifest, sourcePeers = [] }) {
  if (descriptor.projectId !== projectInvite.projectId || descriptor.projectUuid !== projectInvite.projectUuid ||
      descriptor.ownerKeyId !== projectInvite.ownerKeyId || descriptor.manifestHash !== manifest.manifestHash ||
      descriptor.baselineRevision !== manifest.baselineRevision) {
    fail("untrusted_owner", "Signed Baseline identity conflicts with the signed Project invite.");
  }
  return {
    projectId: descriptor.projectId,
    projectUuid: descriptor.projectUuid,
    baselineRevision: descriptor.baselineRevision,
    manifestHash: descriptor.manifestHash,
    ownerKeyId: descriptor.ownerKeyId,
    publisherKeyId: descriptor.publisherKeyId,
    publisherFingerprint: descriptor.publisherKeyId,
    containsScripts: manifest.files.some((file) => file.script),
    containsPackages: manifest.files.some((file) => file.kind === "package"),
    totalFiles: manifest.totalFiles,
    totalBytes: manifest.totalBytes,
    sourcePeers,
  };
}

async function writeGuestHandoff(guestStateRoot, value) {
  const handoffRoot = path.join(guestStateRoot, "handoff");
  const destination = path.join(handoffRoot, `${randomUUID()}.json`);
  const serialized = `${JSON.stringify(value, null, 2)}\n`;
  const digest = createHash("sha256").update(serialized, "utf8").digest("hex");
  await mkdir(handoffRoot, { recursive: true });
  const temporary = `${destination}.${randomUUID()}.tmp`;
  await writeFile(temporary, serialized, { flag: "wx", mode: 0o600 });
  await chmod(temporary, 0o600).catch(() => {});
  try {
    await link(temporary, destination);
  } catch (error) {
    throw error;
  } finally {
    await rm(temporary, { force: true });
  }
  return { handoffPath: destination, handoffSha256: digest };
}

async function assertManagedRootIsNotProjectDirectory({
  destinationRoot,
  expectedProject,
  forbiddenRoots,
}) {
  const { projectUuid } = expectedProject;
  if (typeof destinationRoot !== "string" || !path.isAbsolute(destinationRoot) ||
      path.basename(path.resolve(destinationRoot)).toLowerCase() !== projectUuid.toLowerCase()) {
    return;
  }
  const resolved = path.resolve(destinationRoot);
  const parent = path.dirname(resolved);
  if (parent === resolved) return;

  const parentMarker = await lstat(path.join(parent, GUEST_MANAGED_ROOT_MARKER)).catch((error) => {
    if (error.code === "ENOENT") return null;
    throw error;
  });
  if (!parentMarker) return;

  const parentInspection = await inspectGuestDestination({
    destinationRoot: parent,
    forbiddenRoots,
    expectedProject,
  });
  if (parentInspection.managed) {
    fail(
      "destination_is_project_directory",
      "The selected destination is an individual TeamForge Project directory. Select its parent TeamForge Projects folder.",
    );
  }
}

async function inspectGuestHandoff(guestStateRoot, handoff, { missingAllowed = false,
  errorCode = "guest_handoff_cleanup_failed" } = {}) {
  const handoffRoot = path.resolve(guestStateRoot, "handoff");
  const destination = typeof handoff?.handoffPath === "string"
    ? path.resolve(handoff.handoffPath)
    : "";
  if (!destination || path.dirname(destination) !== handoffRoot ||
      !GUEST_HANDOFF_NAME.test(path.basename(destination)) ||
      !SHA256.test(handoff?.handoffSha256 ?? "")) {
    fail(errorCode, "Guest handoff path or digest is invalid.");
  }
  const information = await lstat(destination).catch((error) => {
    if (error.code === "ENOENT") return null;
    throw error;
  });
  if (!information) {
    if (missingAllowed) return "";
    fail(errorCode, "Completed Guest handoff is missing.");
  }
  if (!information.isFile() || information.isSymbolicLink() ||
      information.size <= 0 || information.size > MAXIMUM_GUEST_HANDOFF_BYTES) {
    fail(errorCode, "Guest handoff is not a bounded regular file.");
  }
  const bytes = await readFile(destination);
  const digest = createHash("sha256").update(bytes).digest("hex");
  if (digest !== handoff.handoffSha256) {
    fail(errorCode, "Guest handoff changed before final use.");
  }
  return destination;
}

async function removeInterruptedGuestHandoff(guestStateRoot, handoff) {
  const destination = await inspectGuestHandoff(guestStateRoot, handoff, { missingAllowed: true });
  if (!destination) return;
  await rm(destination);
  const remaining = await lstat(destination).catch((error) => {
    if (error.code === "ENOENT") return null;
    throw error;
  });
  if (remaining) {
    fail("guest_handoff_cleanup_failed", "Interrupted Guest handoff could not be removed.");
  }
}

export class TeamForgeGuestOrchestrator extends EventEmitter {
  constructor({
    forbiddenRoots = [],
    engineFactory = (managedRoot) => new ProjectPeerEngine({ managedRoot }),
    coordinatorFactory = (options) => new CoordinatorClient(options),
    managedStoreFactory = (options) => new ManagedProjectStore(options),
    handoffWriter = writeGuestHandoff,
    syncOptions = {},
  } = {}) {
    super();
    this.forbiddenRoots = forbiddenRoots.map((entry) => path.resolve(entry));
    this.engineFactory = engineFactory;
    this.coordinatorFactory = coordinatorFactory;
    this.managedStoreFactory = managedStoreFactory;
    this.handoffWriter = handoffWriter;
    this.syncOptions = { ...syncOptions };
    this.active = null;
    this.currentRunHistory = [];
    this.lastDiagnosticState = Object.freeze({ role: "Guest", operation: "idle" });
  }

  #event(active, event) {
    // Async transfer callbacks can arrive after cancellation/completion or
    // after a later receive starts. Cancelled runs must not revive diagnostics.
    if (this.active !== active || active.cancelled) return;
    const emitted = Object.freeze({ operationId: active.operationId, ...event });
    this.currentRunHistory.push(emitted);
    if (this.currentRunHistory.length > 32) this.currentRunHistory.splice(0, this.currentRunHistory.length - 32);
    this.lastDiagnosticState = Object.freeze({
      ...this.lastDiagnosticState,
      operation: event.state ?? event.operation ?? event.event ?? active.state ?? "guest_receive",
      transferState: event.state ?? active.state ?? "",
    });
    this.emit("guestEvent", emitted);
  }

  diagnostics() {
    return Object.freeze({ ...this.lastDiagnosticState, historyCount: this.currentRunHistory.length });
  }

  async inspect({ invite, managedRoot, stateRoot }) {
    // An inspection may overlap a receive; preserve the receive's diagnostics.
    // Also detect a run that started and finished while inspection awaited I/O.
    const previousDiagnostics = this.lastDiagnosticState;
    const previousActive = this.active;
    const parsed = parseGuestInvite(invite);
    await assertManagedRootIsNotProjectDirectory({
      destinationRoot: managedRoot,
      expectedProject: parsed.projectInvite,
      forbiddenRoots: this.forbiddenRoots,
    });
    const destination = await inspectGuestDestination({
      destinationRoot: managedRoot,
      forbiddenRoots: this.forbiddenRoots,
      expectedProject: parsed.projectInvite,
    });
    const existingProject = destination.projects.find((item) =>
      item.projectUuid === parsed.projectInvite.projectUuid);
    const state = await inspectGuestStateRoot({
      stateRoot,
      forbiddenRoots: this.forbiddenRoots,
      destinationRoot: destination.destination,
    });
    const storedTrust = existingProject && state.managed
      ? await readGuestTrustPin(state.guestRoot, parsed.projectInvite.projectUuid)
      : { state: "missing", pin: null };
    let current = null;
    if (existingProject) {
      const metadataRoot = path.join(destination.destination, parsed.projectInvite.projectUuid, "metadata");
      const managed = this.managedStoreFactory({
        managedRoot: destination.destination,
        projectUuid: parsed.projectInvite.projectUuid,
        chunkStore: new ChunkStore(path.join(metadataRoot, "chunks")),
      });
      current = await managed.validatedCurrent();
    }
    const trust = trustFromVerifiedActive(storedTrust, current, parsed.projectInvite.projectUuid);
    const pathAssessment = assessWindowsUnityActivePath({
      managedRoot: destination.destination,
      projectUuid: parsed.projectInvite.projectUuid,
      baselineRevision: Math.max(1, Number(current?.baselineRevision ?? 0) + 1),
      manifestHash: "0".repeat(64),
    });
    const projectIdentity = parsed.projectInvite.projectUuid.length <= 13
      ? parsed.projectInvite.projectUuid
      : `${parsed.projectInvite.projectUuid.slice(0, 8)}…${parsed.projectInvite.projectUuid.slice(-4)}`;
    if (!previousActive && !this.active && this.lastDiagnosticState === previousDiagnostics) {
      this.lastDiagnosticState = Object.freeze({
        role: "Guest",
        operation: "invite_inspection",
        projectIdentity,
        managedRoot: destination.destination,
        endpoint: parsed.projectInvite.serverAddress,
        baselineRevision: current?.baselineRevision ?? 0,
        activeRevision: current?.baselineRevision ?? 0,
        activePath: current?.activePath ?? "",
        unityVersion: current?.unityVersion ?? "",
        processOwnershipState: "not_applicable_guest",
        coordinatorSeedHealthIdentity: "not_connected",
        transferState: "inspected",
        stagingPath: "",
        previousVerifiedActiveAvailable: Boolean(current),
        pathLengthHighRisk: pathAssessment.highRisk,
      });
    }
    return {
      projectId: parsed.projectInvite.projectId,
      projectUuid: parsed.projectInvite.projectUuid,
      ownerFingerprint: parsed.projectInvite.ownerKeyId,
      serverHost: new URL(parsed.projectInvite.serverAddress).host,
      includesRealtimeSession: Boolean(parsed.sessionJoin),
      destination: destination.destination,
      destinationState: destination.state,
      stateRootState: state.state,
      existingProject: Boolean(existingProject),
      trustState: trust.state,
      trustedPublisherFingerprint: trust.state === "valid" ? trust.pin.publisherKeyId : "",
      projectIdentity,
      managedRoot: destination.destination,
      endpoint: parsed.projectInvite.serverAddress,
      baselineRevision: current?.baselineRevision ?? 0,
      activeRevision: current?.baselineRevision ?? 0,
      activePath: current?.activePath ?? "",
      activeUnityVersion: current?.unityVersion ?? "",
      activeManifestHash: current?.manifestHash ?? "",
      previousVerifiedActiveAvailable: Boolean(current),
      pathLengthHighRisk: pathAssessment.highRisk,
      estimatedGeneratedPathLength: pathAssessment.estimatedGeneratedPathLength,
    };
  }

  async start({
    invite, managedRoot, stateRoot, authenticationToken = "", reviewProjectUpdate = false,
    selectedMatchingCopy = undefined,
  }) {
    if (this.active) fail("guest_operation_busy", "Another Guest receive operation is already running.");
    const parsed = parseGuestInvite(invite);
    const token = validateAuthenticationToken(authenticationToken);
    const active = {
      operationId: randomUUID(),
      parsed,
      token,
      cancelled: false,
      pauseRequested: false,
      committing: false,
      pauseGate: null,
      controller: null,
      coordinator: null,
      trustPending: null,
      projectUpdatePending: null,
      reviewProjectUpdate,
      initialDiagnosticsPublished: false,
      state: "starting",
    };
    this.active = active;
    const projectIdentity = parsed.projectInvite.projectUuid.length <= 13
      ? parsed.projectInvite.projectUuid
      : `${parsed.projectInvite.projectUuid.slice(0, 8)}…${parsed.projectInvite.projectUuid.slice(-4)}`;
    this.currentRunHistory = [];
    this.lastDiagnosticState = Object.freeze({
      role: "Guest",
      operation: "starting",
      projectIdentity,
      managedRoot,
      endpoint: parsed.projectInvite.serverAddress,
      processOwnershipState: "not_applicable_guest",
      coordinatorSeedHealthIdentity: "not_connected",
      transferState: "starting",
      previousVerifiedActiveAvailable: false,
    });
    try {
      if (selectedMatchingCopy !== undefined) {
        active.selectedMatchingCopy = await validateMatchingCopySource(
          selectedMatchingCopy, managedRoot, stateRoot, ...this.forbiddenRoots,
        );
        if (active.cancelled) fail("guest_cancelled", "Guest receive was cancelled.");
      }
      await assertManagedRootIsNotProjectDirectory({
        destinationRoot: managedRoot,
        expectedProject: parsed.projectInvite,
        forbiddenRoots: this.forbiddenRoots,
      });
      const inspectedDestination = await inspectGuestDestination({
        destinationRoot: managedRoot,
        forbiddenRoots: this.forbiddenRoots,
        expectedProject: parsed.projectInvite,
      });
      const destination = await prepareGuestDestination({
        destinationRoot: inspectedDestination.destination,
        forbiddenRoots: this.forbiddenRoots,
        expectedProject: parsed.projectInvite,
      });
      active.managedRoot = destination.destination;
      const state = await prepareGuestStateRoot({
        stateRoot,
        forbiddenRoots: this.forbiddenRoots,
        destinationRoot: active.managedRoot,
      });
      active.guestStateRoot = state.guestRoot;
      active.engine = this.engineFactory(active.managedRoot);
      const metadataRoot = path.join(active.managedRoot, parsed.projectInvite.projectUuid, "metadata");
      const managed = this.managedStoreFactory({
        managedRoot: active.managedRoot,
        projectUuid: parsed.projectInvite.projectUuid,
        chunkStore: new ChunkStore(path.join(metadataRoot, "chunks")),
      });
      const priorCurrent = await managed.validatedCurrent();
      // Cancellation may be accepted while the local metadata read is pending.
      // Do not start a new persistent invite import or publish stale diagnostics.
      if (active.cancelled) {
        throw new TeamForgePeerError("guest_cancelled", "Guest receive was cancelled.");
      }
      // A pause accepted while local metadata is being read must defer the
      // persistent Invite import until resume, just like a paused transfer.
      if (active.pauseRequested) await this.#awaitResume(active);
      this.lastDiagnosticState = Object.freeze({
        ...this.lastDiagnosticState,
        managedRoot: active.managedRoot,
        baselineRevision: priorCurrent?.baselineRevision ?? 0,
        activeRevision: priorCurrent?.baselineRevision ?? 0,
        activePath: priorCurrent?.activePath ?? "",
        unityVersion: priorCurrent?.unityVersion ?? "",
        previousVerifiedActiveAvailable: Boolean(priorCurrent),
      });
      active.initialDiagnosticsPublished = true;
      this.#event(active, { event: "state", state: "ImportingInvite" });
      // Event listeners run synchronously and may accept pause/cancel here.
      // Do not begin a persistent import after that interruption.
      while (active.pauseRequested && !active.cancelled) await this.#awaitResume(active);
      if (active.cancelled) {
        throw new TeamForgePeerError("guest_cancelled", "Guest receive was cancelled.");
      }

      // The signed Project Invite is deliberately pinned before any Coordinator snapshot is trusted.
      const imported = await active.engine.importInviteValue({ invite: parsed.projectInvite });
      active.project = imported.project;
      while (true) {
        if (active.cancelled) {
          throw new TeamForgePeerError("guest_cancelled", "Guest receive was cancelled.");
        }
        if (active.pauseRequested) await this.#awaitResume(active);
        active.controller = new AbortController();
        active.committing = false;
        try {
          const result = await this.#attempt(active);
          // The attempt still owns async Seed shutdown after it has prepared
          // the verified Active result and handoff. Honor interruptions accepted
          // during that cleanup before publishing a successful receive.
          try {
            this.#assertContinuing(active);
            // Cancel is refused from the final activation boundary until
            // Complete. Before announcing success, verify that the handoff
            // written during finalization is still exactly the owned file.
            if (result.handoffPath) {
              await inspectGuestHandoff(active.guestStateRoot, result, {
                errorCode: "guest_handoff_integrity_failed",
              });
            }
          } catch (error) {
            if (error?.code === "guest_handoff_integrity_failed") throw error;
            if (result.handoffPath) {
              try {
                await removeInterruptedGuestHandoff(active.guestStateRoot, result);
              } catch {
                throw new TeamForgePeerError(
                  "guest_handoff_cleanup_failed",
                  "Interrupted Guest handoff could not be removed safely.",
                );
              }
            }
            throw error;
          }
          active.state = "complete";
          this.#event(active, { event: "state", state: "Complete" });
          return result;
        } catch (error) {
          if (error?.code === "guest_handoff_cleanup_failed") throw error;
          if (active.cancelled) {
            throw new TeamForgePeerError("guest_cancelled", "Guest receive was cancelled.");
          }
          if (!active.pauseRequested) throw error;
          await this.#awaitResume(active);
        }
      }
    } catch (error) {
      // The control acknowledgement is not terminal. Early cancellation
      // must leave unpublished local metadata alone; after the initial
      // snapshot, only the active receive's terminal result updates it.
      if (this.active === active && active.initialDiagnosticsPublished && active.cancelled &&
          error?.code === "guest_cancelled") {
        this.lastDiagnosticState = Object.freeze({
          ...this.lastDiagnosticState,
          operation: "guest_receive",
          transferState: "Cancelled",
        });
      }
      throw error;
    } finally {
      active.coordinator?.close?.();
      if (this.active === active) this.active = null;
    }
  }

  async #attempt(active) {
    this.#assertContinuing(active);
    const { projectInvite, sessionJoin, envelope } = active.parsed;
    const metadataRoot = active.engine.metadataRoot(projectInvite.projectUuid);
    const storedTrust = await readGuestTrustPin(active.guestStateRoot, projectInvite.projectUuid);
    const currentManaged = this.managedStoreFactory({
      managedRoot: active.managedRoot,
      projectUuid: projectInvite.projectUuid,
      chunkStore: new ChunkStore(path.join(metadataRoot, "chunks")),
    });
    const verifiedActiveBeforeReceive = await currentManaged.validatedCurrent();
    const trustRecord = trustFromVerifiedActive(storedTrust, verifiedActiveBeforeReceive, projectInvite.projectUuid);
    // Pause/cancel can be accepted while the local trust pin is being read.
    // Do not open a Coordinator connection for an interrupted attempt.
    this.#assertContinuing(active);
    // Trust approval callbacks can outlive an interrupted transfer attempt.
    // A resumed attempt shares the run ID but must not inherit old challenges.
    const attemptSignal = active.controller.signal;
    const assertAttemptContinuing = () => {
      this.#assertContinuing(active);
      if (attemptSignal.aborted) {
        throw new TeamForgePeerError("download_cancelled", "Guest receive was paused.");
      }
    };
    let reviewedPublisher;
    const ensureTrust = async (summary, { deferPersistence = false } = {}) => {
      assertAttemptContinuing();
      if (summary.projectId !== projectInvite.projectId || summary.projectUuid !== projectInvite.projectUuid ||
          summary.ownerKeyId !== projectInvite.ownerKeyId) {
        fail("untrusted_owner", "Publisher trust challenge conflicts with the signed Project invite.");
      }
      const comparison = compareGuestTrustPin(trustRecord, summary);
      if (comparison === "match") return true;
      const approved = (reviewedPublisher && reviewedPublisher.manifestHash === summary.manifestHash &&
        reviewedPublisher.publisherKeyId === summary.publisherKeyId) ||
        await this.#requestTrust(active, summary, comparison, trustRecord.pin);
      assertAttemptContinuing();
      if (approved && deferPersistence) {
        // Keep trust for this exact update and attempt until activation is ready.
        // Declining the Project update keeps the previous persisted Publisher pin.
        reviewedPublisher = { manifestHash: summary.manifestHash, publisherKeyId: summary.publisherKeyId };
      } else if (approved && verifiedActiveBeforeReceive &&
                 (summary.manifestHash !== verifiedActiveBeforeReceive.manifestHash ||
                  summary.publisherKeyId !== verifiedActiveBeforeReceive.descriptor.publisherKeyId)) {
        // M5: the verified Active pointer and signed descriptor are the durable
        // approved Publisher decision. Never write a replacement trust pin
        // before that exact pointer is committed. A staging/review failure
        // must not give a declined Publisher authority over the old Active.
        reviewedPublisher = { manifestHash: summary.manifestHash, publisherKeyId: summary.publisherKeyId };
      } else if (approved) {
        // First receive has no prior Active pointer to preserve. Its bootstrap
        // Publisher pin is still written before the first Active promotion.
        try {
          await writeGuestTrustPin(active.guestStateRoot, {
            projectUuid: summary.projectUuid,
            ownerKeyId: summary.ownerKeyId,
            publisherKeyId: summary.publisherKeyId,
          });
        } catch {
          fail("guest_trust_persist_failed", "Approved Guest trust could not be saved safely.");
        }
        assertAttemptContinuing();
      }
      return approved;
    };

    active.state = "connecting";
    this.lastDiagnosticState = Object.freeze({
      ...this.lastDiagnosticState,
      operation: "coordinator_connect",
      transferState: "connecting",
    });
    this.#event(active, { event: "state", state: "Connecting" });
    // A synchronous listener can pause/cancel the receive on this event.
    // Check again before constructing a Coordinator client.
    this.#assertContinuing(active);
    const coordinator = this.coordinatorFactory({
      serverAddress: projectInvite.serverAddress,
      realtimePath: projectInvite.realtimePath,
      authenticationToken: active.token,
      userId: `guest-${randomUUID()}`,
      userName: "Guest",
      projectId: projectInvite.projectId,
      sessionId: projectInvite.sessionId,
    });
    active.coordinator = coordinator;
    let partialServer = null;
    let observedOtherMetadataFailure = false;
    try {
      const snapshot = await coordinator.connect();
      this.#assertContinuing(active);
      exactSnapshotIdentity(snapshot, projectInvite);
      this.lastDiagnosticState = Object.freeze({
        ...this.lastDiagnosticState,
        coordinatorSeedHealthIdentity: "protocol_v1_project_identity_verified",
        baselineRevision: snapshot.baseline?.baselineRevision ?? this.lastDiagnosticState.baselineRevision ?? 0,
      });
      active.state = "receiving";
      this.#event(active, { event: "state", state: "Receiving" });
      // A synchronous event listener may accept pause/cancel. Do not start
      // Project transfer work after that interruption.
      this.#assertContinuing(active);
      // Each retry owns its original AbortSignal; late callbacks from an aborted
      // attempt must not update a resumed receive with the same operationId.
      const transferSignal = active.controller.signal;
      let recheckSavedWork;
      const verifyReviewedSavedWork = async () => {
        if (!recheckSavedWork) return;
        assertAttemptContinuing();
        try { await recheckSavedWork(attemptSignal); }
        catch {
          assertAttemptContinuing();
          fail("guest_saved_work_changed", "Saved work changed after this update was reviewed. Review it again.");
        }
        assertAttemptContinuing();
      };
      const synced = await active.engine.syncFromSnapshot({
        ...this.syncOptions,
        projectId: projectInvite.projectId,
        snapshot,
        sessionId: projectInvite.sessionId,
        coordinator,
        signal: active.controller.signal,
        ...(active.selectedMatchingCopy ? { selectedMatchingCopy: active.selectedMatchingCopy } : {}),
        requireLaunchableProject: true,
        trustApproval: ensureTrust,
        verifyReviewedSavedWork: active.reviewProjectUpdate ? verifyReviewedSavedWork : undefined,
        reviewProjectUpdate: active.reviewProjectUpdate ? async ({ current, descriptor, manifest }) => {
          const summary = trustSummaryFromResult({ projectInvite, descriptor, manifest });
          if (!(await ensureTrust(summary, { deferPersistence: true }))) {
            fail("publisher_not_trusted", "Publisher fingerprint approval was declined.");
          }
          assertAttemptContinuing();
          const diff = active.engine.summarizePublicationChanges(manifest, current.manifest);
          const savedWork = await reviewGuestSavedWork(current, manifest, attemptSignal, check => { recheckSavedWork = check; });
          assertAttemptContinuing();
          const approved = await this.#requestProjectUpdate(active, current, descriptor, diff, savedWork);
          assertAttemptContinuing();
          if (approved) {
            await verifyReviewedSavedWork();
            active.state = "receiving";
            this.#event(active, { event: "state", state: "Receiving" });
            assertAttemptContinuing();
          }
          return approved;
        } : undefined,
        onProgress: (progress) => {
          if (transferSignal.aborted) return;
          // Swarm can report a different Seed/chunk without advancing a
          // visible counter. Only skip an adjacent identical display frame;
          // intervening status, review, pause, diagnostics or file-progress
          // events must preserve the next update even at the old counters.
          const last = this.currentRunHistory.at(-1);
          if (progress.state === DOWNLOAD_STATES.Downloading && last?.event === "progress" &&
              last.state === progress.state && last.operationId === active.operationId &&
              last.completedBytes === progress.completedBytes && last.remainingBytes === progress.remainingBytes &&
              last.totalBytes === progress.totalBytes && last.completedChunks === progress.completedChunks &&
              last.totalChunks === progress.totalChunks && last.resumedChunks === progress.resumedChunks) return;
          this.#event(active, {
            event: "progress",
            state: progress.state,
            completedBytes: progress.completedBytes,
            remainingBytes: progress.remainingBytes,
            totalBytes: progress.totalBytes,
            completedChunks: progress.completedChunks,
            totalChunks: progress.totalChunks,
            resumedChunks: progress.resumedChunks,
          });
        },
        onActivationProgress: ({ state, completedFiles, totalFiles, stagingSpace }) => {
          if (transferSignal.aborted) return;
          this.#event(active, { event: "progress", state, completedFiles, totalFiles,
            ...(stagingSpace ? { stagingSpace } : {}) });
        },
        onActivationCommitStart: () => {
          // Shared exactly with ManagedProjectStore's final pre-rename gate.
          // Afterwards a cancel/pause must not report success despite an
          // irreversible Active pointer commit already being underway.
          active.committing = true;
        },
        onDiagnostic: (diagnostic) => {
          if (transferSignal.aborted) return;
          if (diagnostic.operation === "baseline_metadata" && !isMetadataLimitFailure(diagnostic)) {
            observedOtherMetadataFailure = true;
          }
          this.#event(active, {
            event: "diagnostic",
            code: diagnostic.errorKind ?? "transfer_diagnostic",
            operation: diagnostic.operation ?? "transfer",
            retryInMilliseconds: diagnostic.retryInMilliseconds ?? 0,
          });
        },
      });
      partialServer = synced.partialServer;
      this.#assertContinuing(active);
      if (synced.activation?.state !== "Complete") {
        throw new TeamForgePeerError("publisher_not_trusted", "Publisher fingerprint approval was declined.");
      }
      const managed = this.managedStoreFactory({
        managedRoot: active.managedRoot,
        projectUuid: projectInvite.projectUuid,
        chunkStore: new ChunkStore(path.join(metadataRoot, "chunks")),
      });
      const current = await managed.validatedCurrent();
      if (!current || current.manifestHash !== synced.descriptor.manifestHash ||
          current.descriptorHash !== synced.descriptor.descriptorHash) {
        fail("active_metadata_mismatch", "Verified Active Project does not match the received Baseline.");
      }
      for (const code of synced.activation.warnings ?? []) {
        this.#event(active, { event: "diagnostic", code, operation: "activation" });
      }
      if (synced.activation.alreadyActive && compareGuestTrustPin(trustRecord, synced.descriptor) !== "match") {
        const summary = trustSummaryFromResult({
          projectInvite,
          descriptor: synced.descriptor,
          manifest: synced.manifest,
          sourcePeers: synced.download?.peers?.filter((peer) => peer.successes > 0).map((peer) => peer.id) ?? [],
        });
        if (!(await ensureTrust(summary))) {
          throw new TeamForgePeerError("publisher_not_trusted", "Publisher fingerprint approval was declined.");
        }
      }
      let handoff = { handoffPath: "", handoffSha256: "" };
      if (envelope && sessionJoin) {
        this.#assertContinuing(active);
        try {
          handoff = await this.handoffWriter(active.guestStateRoot, {
            schemaVersion: 1,
            projectUuid: current.projectUuid,
            baselineRevision: current.baselineRevision,
            manifestHash: current.manifestHash,
            descriptorHash: current.descriptorHash,
            ownerKeyId: synced.descriptor.ownerKeyId,
            publisherKeyId: synced.descriptor.publisherKeyId,
            activeProjectPath: current.activePath,
            sessionJoinCode: envelope.sessionJoinCode,
            createdAtUnixMs: Date.now(),
          });
        } catch {
          this.#assertContinuing(active);
          this.lastDiagnosticState = Object.freeze({
            ...this.lastDiagnosticState,
            operation: "guest_handoff",
            transferState: "Failed",
            baselineRevision: current.baselineRevision,
            activeRevision: current.baselineRevision,
            activePath: current.activePath,
            unityVersion: current.unityVersion,
          });
          fail("guest_handoff_write_failed", "The verified Active Project could not be handed off to the Launcher.");
        }
        try {
          this.#assertContinuing(active);
        } catch (error) {
          try {
            await removeInterruptedGuestHandoff(active.guestStateRoot, handoff);
          } catch {
            throw new TeamForgePeerError(
              "guest_handoff_cleanup_failed",
              "Interrupted Guest handoff could not be removed safely.",
            );
          }
          throw error;
        }
      }
      this.#assertContinuing(active);
      this.lastDiagnosticState = Object.freeze({
        ...this.lastDiagnosticState,
        operation: "finalizing",
        transferState: "finalizing",
        baselineRevision: current.baselineRevision,
        activeRevision: current.baselineRevision,
        activePath: current.activePath,
        unityVersion: current.unityVersion,
        previousVerifiedActiveAvailable: true,
      });
      return {
        activePath: current.activePath,
        unityVersion: current.unityVersion,
        projectIdentity: this.lastDiagnosticState.projectIdentity,
        baselineRevision: current.baselineRevision,
        handoffPath: handoff.handoffPath,
        handoffSha256: handoff.handoffSha256,
      };
    } catch (error) {
      if (observedOtherMetadataFailure && error?.code === "direct_transfer_unavailable") {
        mixedMetadataDiscoveryErrors.add(error);
      }
      throw error;
    } finally {
      active.coordinator = null;
      coordinator.close?.();
      await partialServer?.stop?.().catch(() => {});
    }
  }

  #assertContinuing(active) {
    if (active.cancelled) {
      throw new TeamForgePeerError("guest_cancelled", "Guest receive was cancelled.");
    }
    if (active.pauseRequested) {
      throw new TeamForgePeerError("download_cancelled", "Guest receive was paused.");
    }
  }

  async #awaitResume(active) {
    active.state = "paused";
    this.#event(active, { event: "paused", state: "Paused" });
    await active.pauseGate.promise;
    if (active.cancelled) {
      throw new TeamForgePeerError("guest_cancelled", "Guest receive was cancelled.");
    }
    active.pauseRequested = false;
    active.pauseGate = null;
    active.state = "resuming";
    this.#event(active, { event: "resumed", state: "Resuming" });
  }

  #requestTrust(active, summary, reason, previousPin) {
    if (active.trustPending) fail("trust_challenge_busy", "A Publisher trust decision is already pending.");
    const challengeId = randomUUID();
    active.state = "awaiting_trust";
    const promise = new Promise((resolve, reject) => {
      active.trustPending = { challengeId, resolve, reject, settled: false };
    });
    this.#event(active, {
      event: "trust",
      challengeId,
      reason,
      projectId: summary.projectId,
      projectUuid: summary.projectUuid,
      baselineRevision: summary.baselineRevision,
      ownerFingerprint: summary.ownerKeyId,
      publisherFingerprint: summary.publisherKeyId,
      previousOwnerFingerprint: reason === "mismatch" ? previousPin?.ownerKeyId ?? "" : "",
      previousPublisherFingerprint: reason === "mismatch" ? previousPin?.publisherKeyId ?? "" : "",
      containsScripts: Boolean(summary.containsScripts),
      containsPackages: Boolean(summary.containsPackages),
      totalFiles: summary.totalFiles,
      totalBytes: summary.totalBytes,
    });
    return promise.finally(() => {
      if (active.trustPending?.challengeId === challengeId) active.trustPending = null;
    });
  }

  trust({ challengeId, approved }) {
    const active = this.active;
    const pending = active?.trustPending;
    // Rejection settles asynchronously. Do not acknowledge a trust decision
    // after pause/cancel has already invalidated this challenge.
    if (!active || active.cancelled || active.pauseRequested ||
        !pending || pending.settled || pending.challengeId !== challengeId || typeof approved !== "boolean") {
      fail("invalid_trust_decision", "Trust decision does not match the active Publisher challenge.");
    }
    // A challenge is single-use even when two bridge frames arrive before the
    // promise cleanup microtask clears trustPending.
    pending.settled = true;
    pending.resolve(approved);
    return { accepted: true, approved };
  }

  #requestProjectUpdate(active, current, descriptor, diff, savedWork) {
    const challengeId = randomUUID();
    const groups = [
      ["added", diff.added], ["modified", diff.changed], ["removed", diff.deleted],
    ].flatMap(([kind, paths]) => {
      // A bulk import can fill all rows before the first Scene or Prefab.
      // Reserve one visible example of each per kind, not their .meta sidecars.
      const eligible = [];
      const featured = new Map();
      for (const filePath of paths) {
        if (filePath.length > MAXIMUM_PROJECT_UPDATE_PREVIEW_PATH_LENGTH) continue;
        const type = /\.(unity|prefab)$/i.exec(filePath)?.[1].toLowerCase();
        const reserve = type && !featured.has(type);
        if (eligible.length >= MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS && !reserve) continue;
        if (HIDDEN_PROJECT_UPDATE_PREVIEW_CHARACTERS.test(filePath)) continue;
        if (reserve) featured.set(type, filePath);
        if (eligible.length < MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS) eligible.push(filePath);
        if (eligible.length === MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS && featured.size === 2) break;
      }
      if (!eligible.length) return [];
      const choices = [...new Set([...featured.values(), ...eligible])];
      return [{ kind, choices, reserved: Math.max(1, featured.size) }];
    });
    // Three kinds reserve at most six rows. Keep the signed manifest order
    // within each kind after choosing the examples.
    let remaining = MAXIMUM_PROJECT_UPDATE_PREVIEW_PATHS - groups.reduce((sum, group) => sum + group.reserved, 0);
    const changes = groups.flatMap(({ kind, choices, reserved }) => {
      const examples = choices.slice(0, reserved + remaining).sort();
      remaining -= examples.length - reserved;
      return examples.map((filePath) => ({ kind, path: filePath }));
    });
    const promise = new Promise((resolve, reject) => {
      active.projectUpdatePending = { challengeId, resolve, reject, settled: false };
    });
    active.state = "awaiting_project_update_review";
    this.#event(active, {
      event: "project_update_review",
      challengeId,
      currentRevision: current.baselineRevision,
      proposedRevision: descriptor.baselineRevision,
      currentManifestHash: current.manifestHash,
      proposedManifestHash: descriptor.manifestHash,
      addedCount: diff.addedCount,
      modifiedCount: diff.changedCount,
      removedCount: diff.deletedCount,
      changes,
      savedWork,
    });
    return promise.finally(() => {
      if (active.projectUpdatePending?.challengeId === challengeId) active.projectUpdatePending = null;
    });
  }

  reviewProjectUpdate({ challengeId, approved }) {
    const active = this.active;
    const pending = active?.projectUpdatePending;
    if (!active || active.cancelled || active.pauseRequested ||
        !pending || pending.settled || pending.challengeId !== challengeId || typeof approved !== "boolean") {
      fail("invalid_project_update_decision", "Project update decision does not match the active review.");
    }
    pending.settled = true;
    pending.resolve(approved);
    return { accepted: true, approved };
  }

  pause() {
    const active = this.active;
    if (!active || active.cancelled || active.pauseRequested || active.state === "complete" || active.committing) {
      fail("guest_not_receiving", "There is no cancellable Guest receive operation to pause.");
    }
    active.pauseRequested = true;
    active.state = "pausing";
    active.pauseGate = {};
    active.pauseGate.promise = new Promise((resolve) => { active.pauseGate.resolve = resolve; });
    const error = new TeamForgePeerError("download_cancelled", "Guest receive was paused.");
    active.trustPending?.reject(error);
    active.projectUpdatePending?.reject(error);
    active.controller?.abort();
    try { active.coordinator?.close?.(); } catch {}
    return { accepted: true, state: "Pausing" };
  }

  resume() {
    const active = this.active;
    if (!active || active.cancelled || !active.pauseRequested || !active.pauseGate ||
        active.pauseGate.resumed) {
      fail("guest_not_paused", "There is no paused Guest receive operation to resume.");
    }
    // Resume is single-use even before the paused awaiter clears its gate.
    active.pauseGate.resumed = true;
    active.pauseGate.resolve();
    return { accepted: true, state: "Resuming" };
  }

  cancel() {
    const active = this.active;
    // Complete is terminal even while its synchronous event is being delivered.
    // Do not acknowledge cancellation of a receive already reported successful.
    if (!active || active.state === "complete") return { accepted: true, state: "Idle" };
    if (active.committing) return { accepted: false, state: "Committing" };
    active.cancelled = true;
    active.state = "cancelling";
    const error = new TeamForgePeerError("guest_cancelled", "Guest receive was cancelled.");
    active.trustPending?.reject(error);
    active.projectUpdatePending?.reject(error);
    active.controller?.abort();
    active.pauseGate?.resolve?.();
    try { active.coordinator?.close?.(); } catch {}
    return { accepted: true, state: "Cancelling" };
  }
}
