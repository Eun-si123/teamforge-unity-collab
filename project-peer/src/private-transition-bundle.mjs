// Linux-only development candidate stage; never approves or starts activation.
import { lstat } from "node:fs/promises";
import path from "node:path";
import { DOWNLOAD_STATES } from "./constants.mjs";
import { fail } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { requireLinuxPrivateStorage } from "./private-storage-policy.mjs";
import { privateGuestContext, auditStage } from "./private-guest-candidate.mjs";
export { inspectPrivateGuestCandidate, inspectWindowsPrivateGuestCandidate } from "./private-guest-candidate.mjs";
export { assertPrivateTransitionMetadata } from "./private-transition-metadata.mjs";

export async function stagePrivateGuestCandidate(request) {
  requireLinuxPrivateStorage("Private candidate staging is verified only on Linux.");
  if (typeof request.bundleRoot !== "string") fail("invalid_checkpoint_record", "A candidate transport bundle is required.");
  const context = await privateGuestContext(request);
  const { descriptor, manifest, before, verify, signal } = context;
  // Do not let the ordinary recovery path adopt an orphan Active B: this
  // operation is only for a new inactive copy, not an activation retry.
  const candidateActive = path.join(before.managed.activeRoot, `${descriptor.baselineRevision}-${manifest.manifestHash.slice(0,12)}`);
  if (await lstat(candidateActive).then(() => true, error => {
    if (error.code === "ENOENT") return false;
    throw error;
  })) fail("checkpoint_guest_conflict", "Candidate already has an Active path; use the exact recovery flow.");
  const staged = await before.managed.activate({ descriptor, manifest, expectedCurrent: before.current,
    requireLaunchableProject: true, signal, trustApproval: async () => {
      await verify();
      return false;
    } });
  if (staged.state !== DOWNLOAD_STATES.AwaitingTrust || staged.approved !== false)
    fail("checkpoint_guest_conflict", "Candidate was not retained inactive.");
  const stagedProject = path.join(staged.stagingPath,"project");
  await assertNoRedirectedDirectorySegments(stagedProject);
  if (!(await lstat(stagedProject)).isDirectory())
    fail("checkpoint_guest_conflict", "No independent staged Project was materialized.");
  const audited = await auditStage(context,path.basename(staged.stagingPath));
  return { state: "private_candidate_staged", editorResumePermitted: false, shared: false, stageId:audited.stageId,
    revision: descriptor.baselineRevision, manifestHash: descriptor.manifestHash, descriptorHash: descriptor.descriptorHash,
    stagingPath: staged.stagingPath };
}
