// Local Launcher action for an explicitly selected retained revision.
// No invite, network operation, trust change or activation is performed.
import path from "node:path";
import { lstat, readdir, realpath } from "node:fs/promises";
import { SHA256_PATTERN, SIGNED_PUBLICATION_METADATA_LIMIT_BYTES, UUID_PATTERN } from "./constants.mjs";
import { validateDescriptor } from "./descriptor.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";
import { GUEST_MANAGED_ROOT_MARKER, inspectGuestDestination } from "./guest-destination.mjs";
import { GUEST_STATE_MARKER, inspectGuestStateRoot } from "./guest-state.mjs";
import { readGuestTrustPin } from "./guest-trust.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";
import { assertNoRedirectedDirectorySegments, assertOrdinaryLocalPathSyntax, isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { recoverDetachedSavedWork, validateRetainedRecoveryRevision } from "./detached-saved-work-recovery.mjs";
import { createDetachedSavedCopy } from "./detached-saved-project-copy.mjs";

import { ChunkStore } from "./content-store.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { withProcessBoundLock } from "./process-bound-lock.mjs";
import { readPublicationMetadata } from "./publication-metadata.mjs";

function validatePaths(frame, keys) {
  for (const key of keys) {
    const value = frame[key];
    if (typeof value !== "string" || !path.isAbsolute(value) || value.length > 4096 ||
        /[\u0000-\u001f\u007f]/u.test(value))
      fail("invalid_recovery_selection", "Select valid local project and recovery folders.");
    assertOrdinaryLocalPathSyntax(value);
  }
}

async function inspectRecoveryRoots(frame, forbiddenRoots, signal) {
  validatePaths(frame, ["managedRoot", "stateRoot"]);
  throwIfDownloadCancelled(signal);
  const state = await inspectGuestStateRoot({ stateRoot: frame.stateRoot, forbiddenRoots, destinationRoot: frame.managedRoot });
  const destination = await inspectGuestDestination({ destinationRoot: frame.managedRoot,
    forbiddenRoots: [...forbiddenRoots, state.launcherRoot] });
  return { state, destination };
}

async function openManagedProject(managedRoot, projectUuid) {
  const metadata = path.join(managedRoot, projectUuid, "metadata");
  for (const directory of [metadata, ...["manifests", "descriptors", "chunks"].map(name => path.join(metadata, name))])
    await assertNoRedirectedDirectorySegments(directory);
  return new ManagedProjectStore({ managedRoot, projectUuid, chunkStore: new ChunkStore(path.join(metadata, "chunks")) });
}

// The stored pin keeps the first Publisher; an approved replacement is recorded
// only by the verified Active revision. Follow it when the pinned Publisher
// signed an older revision of this Project, so an unrelated pin still refuses.
async function currentRecoveryTrust(managed, current, pin, signal) {
  const { projectId, projectUuid, ownerKeyId, publisherKeyId } = current.descriptor;
  if (pin.ownerKeyId !== ownerKeyId || pin.publisherKeyId === publisherKeyId) return pin;
  const directory = path.join(managed.metadataRoot, "descriptors");
  for (const name of await readdir(directory)) {
    throwIfDownloadCancelled(signal);
    if (!/^[0-9a-f]{64}\.json$/u.test(name)) continue;
    try {
      const { value } = await readPublicationMetadata(path.join(directory, name), SIGNED_PUBLICATION_METADATA_LIMIT_BYTES);
      if (value?.publisherKeyId !== pin.publisherKeyId || value.baselineRevision >= current.baselineRevision) continue;
      validateDescriptor(value, { expectedProjectId: projectId, expectedProjectUuid: projectUuid, trustedOwnerKeyId: ownerKeyId });
      return { ...pin, publisherKeyId };
    } catch { /* A damaged descriptor proves nothing; another may still match. */ }
  }
  return pin;
}

// A saved location is a hint, not an invite. Accept only the exact current
// Active beneath an owned destination and the independently owned Guest trust.
export async function inspectLocalActive(frame, forbiddenRoots, signal) {
  return (await inspectLocalSelection(frame, forbiddenRoots, signal)).result;
}

// Never return signed manifests, store handles or managed roots through the
// public inspection response. Detached copy shares the same private verifier.
async function inspectLocalSelection(frame, forbiddenRoots, signal) {
  validatePaths(frame, ["activePath"]);
  const selected = path.resolve(frame.activePath);
  await assertNoRedirectedDirectorySegments(selected);
  const { state, destination } = await inspectRecoveryRoots(frame, forbiddenRoots, signal);
  if (!state.managed || !destination.managed)
    fail("local_open_unavailable", "No previously approved local Project is available.");
  const parts = path.relative(destination.destination, await realpath(selected)).split(path.sep);
  const [uuid, directory] = parts;
  const project = destination.projects.find(entry => entry.projectUuid === uuid);
  if (parts.length !== 3 || directory !== "active" || !project)
    fail("local_open_unavailable", "The selected folder is not a received Project.");
  const pin = await readGuestTrustPin(state.guestRoot, uuid);
  if (pin.state !== "valid") fail("local_open_unavailable", "The Guest trust record is unavailable.");
  const managed = await openManagedProject(destination.destination, uuid);
  const current = await managed.validatedCurrent();
  if (!current || current.descriptor.projectId !== project.projectId || pin.pin.ownerKeyId !== current.descriptor.ownerKeyId ||
      (await currentRecoveryTrust(managed, current, pin.pin, signal)).publisherKeyId !== current.descriptor.publisherKeyId)
    fail("local_open_unavailable", "The selected Project is not approved.");
  throwIfDownloadCancelled(signal);
  const prepare = frame.type === "prepare_local_launch";
  async function finish(result, manifest) {
    // A short preflight can let the existing lock owner reclaim a recognized
    // stale Node v2 record. It is not a launch grant; final C# must acquire
    // the same activation lock itself. Never call this on final inspection.
    if (prepare) await withProcessBoundLock(managed.activationLockPath, () => {},
      { busyCode: "activation_busy", busyMessage: "Another Project activation is already in progress." });
    throwIfDownloadCancelled(signal);
    return { result, manifest, managed, state, destination };
  }
  if (path.relative(current.activePath, selected) === "") {
    return finish({ activePath: current.activePath, projectUuid: uuid, activeRevision: current.baselineRevision,
      activeUnityVersion: current.unityVersion, activeManifestHash: current.manifestHash, descriptorHash: current.descriptorHash, isCurrent: true }, current.manifest);
  }
  // The ordinary remembered action stays current-only. The explicitly
  // selected offline revision action may instead verify the retained signed
  // identity with the existing recovery trust and provenance rules.
  if (frame.type !== "inspect_local_revision" && !(prepare && frame.allowRetained === true))
    fail("local_open_unavailable", "The selected folder is not the current approved Project.");
  const { descriptor } = await readUnityProjectDescriptor(selected, { expectedProjectUuid: uuid, required: true });
  const { oldPath, previous } = await validateRetainedRecoveryRevision({ managed, current,
    previousRevision: descriptor.baselineRevision, previousManifestHash: descriptor.manifestHash,
    previousDescriptorHash: descriptor.descriptorHash });
  if (path.relative(oldPath, selected) !== "")
    fail("local_open_unavailable", "The selected retained revision does not match its signed identity.");
  throwIfDownloadCancelled(signal);
  return finish({ activePath: oldPath, projectUuid: uuid, activeRevision: previous.descriptor.baselineRevision,
    activeUnityVersion: previous.descriptor.unityVersion, activeManifestHash: previous.descriptor.manifestHash,
    descriptorHash: previous.descriptor.descriptorHash, isCurrent: false }, previous.manifest);
}

// Return only verified historical identities. Broken revisions do not conceal
// healthy siblings. Bound the wire response rather than silently truncate it;
// the direct folder selection remains available for any omitted entry.
export async function listGuestSavedWork(frame, forbiddenRoots, signal) {
  const { state, destination } = await inspectRecoveryRoots(frame, forbiddenRoots, signal);
  const result = { state: "recovery_revision_list", revisions: [], unavailable: 0, omitted: 0 };
  if (!state.managed || !destination.managed) return result;
  let bytes = 0;
  for (const project of destination.projects) {
    throwIfDownloadCancelled(signal);
    let managed, current;
    try {
      managed = await openManagedProject(destination.destination, project.projectUuid);
      current = await managed.validatedCurrent();
      if (!current) continue;
      const trust = await readGuestTrustPin(state.guestRoot, project.projectUuid);
      if (trust.state !== "valid" || trust.pin.ownerKeyId !== current.descriptor.ownerKeyId ||
          current.descriptor.projectId !== project.projectId ||
          (await currentRecoveryTrust(managed, current, trust.pin, signal)).publisherKeyId !== current.descriptor.publisherKeyId) {
        result.unavailable++;
        continue;
      }
      await assertNoRedirectedDirectorySegments(managed.activeRoot);
    } catch {
      throwIfDownloadCancelled(signal);
      result.unavailable++;
      continue;
    }
    let entries;
    try { entries = await readdir(managed.activeRoot, { withFileTypes: true }); }
    catch { result.unavailable++; continue; }
    entries.sort((a, b) => (Number(b.name.split("-")[0]) || 0) - (Number(a.name.split("-")[0]) || 0) ||
      a.name.localeCompare(b.name));
    for (const entry of entries) {
      throwIfDownloadCancelled(signal);
      if (!/^[1-9][0-9]*-[0-9a-f]{12}$/u.test(entry.name)) continue;
      const revision = Number(entry.name.split("-")[0]);
      if (!Number.isSafeInteger(revision) || revision >= current.baselineRevision) continue;
      try {
        if (!entry.isDirectory() || entry.isSymbolicLink()) throw new Error("redirected revision");
        const previousPath = path.join(managed.activeRoot, entry.name);
        validatePaths({ previousPath }, ["previousPath"]);
        await assertNoRedirectedDirectorySegments(path.join(previousPath, "ProjectSettings"));
        const { descriptor } = await readUnityProjectDescriptor(previousPath, { expectedProjectUuid: project.projectUuid, required: true });
        if (descriptor.baselineRevision !== revision || entry.name !== `${revision}-${descriptor.manifestHash.slice(0,12)}`)
          throw new Error("revision mismatch");
        await validateRetainedRecoveryRevision({ managed, current, previousRevision: revision,
          previousManifestHash: descriptor.manifestHash, previousDescriptorHash: descriptor.descriptorHash });
        const row = { projectId: project.projectId, projectUuid: project.projectUuid, previousPath,
          previousRevision: revision, previousDescriptorHash: descriptor.descriptorHash,
          currentRevision: current.baselineRevision, currentDescriptorHash: current.descriptorHash };
        const cost = Buffer.byteLength(JSON.stringify(row), "utf8") + 1;
        if (bytes + cost > 900_000) result.omitted++;
        else { result.revisions.push(row); bytes += cost; }
      } catch {
        throwIfDownloadCancelled(signal);
        result.unavailable++;
      }
    }
  }
  throwIfDownloadCancelled(signal);
  return result;
}

// Both detached workflows accept only a separate explicitly selected parent.
async function resolveDetachedOutputParent(selectedParent, state, destination, forbiddenRoots) {
  const outputParent = path.resolve(selectedParent);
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
  return output;
}

// This is a snapshot of the exact selected signed revision's *local saved
// files*, not a merge onto current, activation, publication or startup retry.
export async function copyGuestSavedProject(frame, forbiddenRoots, signal, onCommitStart) {
  validatePaths(frame, ["activePath", "outputParent"]);
  const selectedFrame = { ...frame, type: "inspect_local_revision" };
  const verify = () => inspectLocalSelection(selectedFrame, forbiddenRoots, signal);
  const selected = await verify();
  const output = await resolveDetachedOutputParent(frame.outputParent, selected.state, selected.destination, forbiddenRoots);
  return createDetachedSavedCopy({ selected, outputParent: output, verify, signal, onCommitStart });
}

export async function recoverGuestSavedWork(frame, forbiddenRoots, signal, onCommitStart) {
  validatePaths(frame, ["previousProjectPath", "outputParent"]);
  if (frame.type === "recover_listed_work" && (!SHA256_PATTERN.test(frame.expectedCurrentDescriptorHash ?? "") ||
      !SHA256_PATTERN.test(frame.expectedPreviousDescriptorHash ?? "")))
    fail("invalid_recovery_selection", "The selected revision identity is invalid.");
  const { state, destination } = await inspectRecoveryRoots(frame, forbiddenRoots, signal);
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
  if (frame.type === "recover_listed_work" && descriptor.descriptorHash !== frame.expectedPreviousDescriptorHash)
    fail("invalid_recovery_selection", "The retained revision changed since selection. Refresh the revision list.");
  const trust = await readGuestTrustPin(state.guestRoot, projectUuid);
  if (trust.state !== "valid") fail("recovery_trust_unavailable", "The existing Guest trust record is unavailable.");
  const output = await resolveDetachedOutputParent(frame.outputParent, state, destination, forbiddenRoots);
  throwIfDownloadCancelled(signal);
  const managed = await openManagedProject(destination.destination, projectUuid);
  const current = await managed.validatedCurrent();
  return recoverDetachedSavedWork({
    managedRoot: destination.destination, projectUuid,
    previousRevision: descriptor.baselineRevision, previousManifestHash: descriptor.manifestHash,
    previousDescriptorHash: descriptor.descriptorHash, outputParent: output, signal, onCommitStart,
    expectedTrust: current ? await currentRecoveryTrust(managed, current, trust.pin, signal) : trust.pin,
    ...(frame.type === "recover_listed_work" ? { expectedCurrentDescriptorHash: frame.expectedCurrentDescriptorHash } : {}),
  });
}

// Recovery errors must not echo local file names or paths to diagnostics.
export function recoveryActionError(error) {
  const code = typeof error?.code === "string" && /^[a-zA-Z0-9_]{1,80}$/u.test(error.code)
    ? error.code : "saved_work_recovery_failed";
  const messages = {
    local_open_unavailable: "The selected folder is not an approved local Project revision.",
    activation_busy: "Another Project activation is already in progress. Wait and try opening Unity again.",
    invalid_recovery_selection: "Select an older retained TeamForge revision with a newer received revision.",
    invalid_recovery_destination: "Choose a separate existing folder outside TeamForge and other Unity projects.",
    recovery_source_changed: "The retained saved work changed or could not be verified. Finish saving, then create a fresh draft.",
    recovery_current_changed: "The current revision changed since selection. Refresh the revision list.",
    saved_copy_source_changed: "The selected saved files or their signed revision changed during copying. Save your work and try again.",
    saved_copy_commit_unavailable: "This storage could not safely finish the saved copy. No copy was confirmed. Choose another folder or drive; keep the original.",
    saved_copy_output_changed: "The selected destination changed during copying. Check the output folder; the original project was not changed.",
    recovery_trust_unavailable: "The current received revision does not match stored Guest trust. Receive and approve it again.",
    download_cancelled: "Recovery cancelled. The original projects remain unchanged.",
    guest_operation_busy: "Another receive or recovery is already running.",
    ENOSPC: "Not enough free space to create the recovery draft.",
    local_package_missing_from_manifest: "A referenced local Package is not included in the project files that TeamForge can copy. Keep the original. Use a Package folder inside the project outside excluded or generated folders, update the dependency reference, then retry.",
    local_package_archive_unsupported: "This version cannot copy a referenced compressed local Package. Keep the original. Use its unpacked Package folder inside the project and update the dependency reference, then retry.",
    recovery_cleanup_failed: "Recovery failed and incomplete temporary files could not be removed.",
  };
  return { code, userMessage: Object.hasOwn(messages, code) ? messages[code] : "TeamForge could not safely create the recovery draft.",
    recoveryAction: "The original projects remain unchanged. Review the selection and try again.",
    technicalDetail: code, diagnostics: {} };
}
