// Local Launcher action for an explicitly selected retained revision.
// No invite, network operation, trust change or activation is performed.
import path from "node:path";
import { lstat, realpath } from "node:fs/promises";
import { UUID_PATTERN } from "./constants.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";
import { GUEST_MANAGED_ROOT_MARKER, inspectGuestDestination } from "./guest-destination.mjs";
import { GUEST_STATE_MARKER, inspectGuestStateRoot } from "./guest-state.mjs";
import { readGuestTrustPin } from "./guest-trust.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";
import { assertNoRedirectedDirectorySegments, assertOrdinaryLocalPathSyntax, isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { recoverDetachedSavedWork } from "./detached-saved-work-recovery.mjs";

export function validateRecoveryAction(frame) {
  for (const key of ["managedRoot", "stateRoot", "previousProjectPath", "outputParent"]) {
    const value = frame[key];
    if (typeof value !== "string" || !path.isAbsolute(value) || value.length > 4096 ||
        /[\u0000-\u001f\u007f]/u.test(value))
      fail("invalid_recovery_selection", "Select valid local project and recovery folders.");
    assertOrdinaryLocalPathSyntax(value);
  }
}

export async function recoverGuestSavedWork(frame, forbiddenRoots, signal) {
  validateRecoveryAction(frame);
  throwIfDownloadCancelled(signal);
  const state = await inspectGuestStateRoot({ stateRoot: frame.stateRoot, forbiddenRoots, destinationRoot: frame.managedRoot });
  const destination = await inspectGuestDestination({ destinationRoot: frame.managedRoot,
    forbiddenRoots: [...forbiddenRoots, state.launcherRoot] });
  if (!state.managed || !destination.managed)
    fail("invalid_recovery_selection", "Choose a previously received TeamForge Project.");
  const selected = path.resolve(frame.previousProjectPath);
  await assertNoRedirectedDirectorySegments(selected);
  const canonical = await realpath(selected);
  const parts = path.relative(destination.destination, canonical).split(path.sep);
  const [projectUuid, activeDirectory, name] = parts;
  if (parts.length !== 3 || !UUID_PATTERN.test(projectUuid) || projectUuid !== projectUuid.toLowerCase() ||
      activeDirectory !== "active" || !/^[1-9][0-9]*-[0-9a-f]{12}$/u.test(name) ||
      !destination.projects.some(project => project.projectUuid === projectUuid))
    fail("invalid_recovery_selection", "Select the retained revision folder, not an arbitrary Unity Project.");
  await assertNoRedirectedDirectorySegments(path.join(canonical, "ProjectSettings"));
  const { descriptor } = await readUnityProjectDescriptor(canonical, { expectedProjectUuid: projectUuid, required: true });
  if (name !== `${descriptor.baselineRevision}-${descriptor.manifestHash.slice(0, 12)}`)
    fail("invalid_recovery_selection", "The selected folder does not match its signed revision identity.");
  const trust = await readGuestTrustPin(state.guestRoot, projectUuid);
  if (trust.state !== "valid") fail("recovery_trust_unavailable", "The existing Guest trust record is unavailable.");
  const outputParent = path.resolve(frame.outputParent);
  await assertNoRedirectedDirectorySegments(outputParent);
  const output = await realpath(outputParent);
  for (const root of [...forbiddenRoots, state.launcherRoot, destination.destination]) {
    const protectedRoot = await realpath(root);
    if (isPathInsideOrEqual(protectedRoot, output))
      fail("invalid_recovery_destination", "Select a separate recovery folder outside TeamForge runtime, state and Projects.");
  }
  // Do not create an importable nested project in another Unity Project.
  for (let directory = output; ; directory = path.dirname(directory)) {
    for (const marker of ["ProjectSettings/ProjectVersion.txt", GUEST_MANAGED_ROOT_MARKER, GUEST_STATE_MARKER]) {
      try {
        await lstat(path.join(directory, marker));
        fail("invalid_recovery_destination", "The recovery folder must not be inside a Unity Project or managed TeamForge storage.");
      } catch (error) {
        if (error.code !== "ENOENT" && error.code !== "ENOTDIR") throw error;
      }
    }
    if (path.dirname(directory) === directory) break;
  }
  throwIfDownloadCancelled(signal);
  return recoverDetachedSavedWork({
    managedRoot: destination.destination, projectUuid,
    previousRevision: descriptor.baselineRevision, previousManifestHash: descriptor.manifestHash,
    previousDescriptorHash: descriptor.descriptorHash, outputParent: output, signal,
    expectedTrust: trust.pin,
  });
}

// Recovery errors must not echo local file names or paths to diagnostics.
export function recoveryActionError(error) {
  const code = typeof error?.code === "string" && /^[a-zA-Z0-9_]{1,80}$/u.test(error.code)
    ? error.code : "saved_work_recovery_failed";
  const messages = {
    invalid_recovery_selection: "Select an older retained TeamForge revision with a newer received revision.",
    invalid_recovery_destination: "Choose a separate existing folder outside TeamForge and other Unity projects.",
    recovery_trust_unavailable: "The current received revision does not match stored Guest trust. Receive and approve it again.",
    download_cancelled: "Recovery cancelled. The original projects remain unchanged.",
    guest_operation_busy: "Another receive or recovery is already running.",
    ENOSPC: "Not enough free space to create the recovery draft.",
    recovery_cleanup_failed: "Recovery failed and incomplete temporary files could not be removed.",
  };
  return { code, userMessage: Object.hasOwn(messages, code) ? messages[code] : "TeamForge could not safely create the recovery draft.",
    recoveryAction: "The original projects remain unchanged. Review the selection and try again.",
    technicalDetail: code, diagnostics: {} };
}
