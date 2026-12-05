// Read-only M4->M5 stored-source audit *after* all participating Editors have
// acknowledged an in-memory pause. This is not a commit/rollback protocol:
// no receipt, lock or inspection result may authorize a future write.
// Reuse the same signed-source, GUID and content checks as the public read-only
// preview. Never open or trust a user-supplied file path.
import { isDeepStrictEqual } from "node:util";
import { descriptorIsCompatible, verifyProjectDescriptor } from "./project-coordinator.mjs";
import { captureProjectTransitionSessions, sameProjectTransitionSessions }
  from "./project-transition-preflight.mjs";
import { loadStoredPublication, metadataRootForProject, readPublishedBaseline }
  from "../../project-peer/src/stored-publication.mjs";
import { assertNoPendingHostRecovery, withPublishedPointerLock }
  from "../../project-peer/src/published-pointer-lock.mjs";
import { auditSignedCandidateContents }
  from "../../project-peer/src/signed-candidate-content-audit.mjs";
import { auditSignedAssetGuids }
  from "../../project-peer/src/signed-asset-guid-audit.mjs";
import { summarizeSignedManifestChanges, missingChangedAssetMetadata,
  previewRetainedM4SourceChanges } from "../../project-peer/src/baseline-transition-source-preview.mjs";

const refused = error => ({error,commitPermitted:false});

export async function inspectPausedSignedSources({
  projectId, pauseId, candidateDescriptor, quiescence, coordinator, authority,
  durable, components, managedRoot, stopping = () => false, signal, includeCheckpointPreflight = false,
} = {}) {
  const initial = quiescence?.onlineStatus(projectId,pauseId);
  if (!initial?.ready || !initial.ticket || stopping())
    return refused("project_transition_all_editors_required");
  const ticket = initial.ticket;
  const approved = durable?.approvedProjects.get(projectId);
  const record = coordinator?.projects.get(projectId);
  const old = record?.baseline;
  if (!approved || !old || old.descriptorHash !== approved.descriptorHash ||
      old.descriptorHash !== ticket.descriptorHash ||
      old.manifestHash !== ticket.manifestHash ||
      old.projectUuid !== ticket.projectUuid ||
      old.baselineRevision !== ticket.baselineRevision)
    return refused("project_transition_signed_baseline_required");
  if (!candidateDescriptor || !descriptorIsCompatible(candidateDescriptor) ||
      verifyProjectDescriptor(candidateDescriptor,projectId).error ||
      candidateDescriptor.ownerKeyId !== ticket.ownerKeyId ||
      candidateDescriptor.ownerPublicKey !== ticket.ownerPublicKey ||
      candidateDescriptor.projectUuid !== ticket.projectUuid ||
      candidateDescriptor.baselineRevision !== ticket.baselineRevision + 1 ||
      candidateDescriptor.descriptorHash === ticket.descriptorHash)
    return refused("project_transition_candidate_invalid");

  const before = captureProjectTransitionSessions({authority,durable,components,
    projectId,projectUuid:ticket.projectUuid,baseline:old});
  if (!before) return refused("project_transition_session_stale");

  try {
    signal?.throwIfAborted();
    const metadataRoot = metadataRootForProject(managedRoot,ticket.projectUuid);
    await assertNoPendingHostRecovery(metadataRoot);
    const [current,candidate] = await Promise.all([
      loadStoredPublication({managedRoot,projectId,projectUuid:ticket.projectUuid,
        manifestHash:ticket.manifestHash,descriptorHash:ticket.descriptorHash,
        requireApproved:true}),
      loadStoredPublication({managedRoot,projectId,projectUuid:ticket.projectUuid,
        manifestHash:candidateDescriptor.manifestHash,
        descriptorHash:candidateDescriptor.descriptorHash,requireApproved:false}),
    ]);
    if (current.descriptor.descriptorHash !== ticket.descriptorHash ||
        candidate.descriptor.descriptorHash !== candidateDescriptor.descriptorHash ||
        !isDeepStrictEqual(candidate.descriptor,candidateDescriptor))
      return refused("project_transition_source_mismatch");
    const delta = summarizeSignedManifestChanges(candidate.manifest,current.manifest);
    const [oldContent,newContent,metadataAudit] = await Promise.all([
      auditSignedCandidateContents(current,{signal}),
      auditSignedCandidateContents(candidate,{signal}),
      auditSignedAssetGuids(candidate,delta,{signal}),
    ]);
    signal?.throwIfAborted();
    const review = previewRetainedM4SourceChanges(current.manifest,candidate.manifest,
      delta,missingChangedAssetMetadata(candidate.manifest,delta),metadataAudit);

    // Keep long chunk reads outside the Host's lock. Recheck the approval
    // and recovery marker together with the paused Sessions while holding it.
    return await withPublishedPointerLock(metadataRoot,async()=>{
      await assertNoPendingHostRecovery(metadataRoot);
      const [pointer, rereadCandidate] = await Promise.all([
        readPublishedBaseline({managedRoot,projectUuid:ticket.projectUuid}),
        loadStoredPublication({managedRoot,projectId,projectUuid:ticket.projectUuid,
          manifestHash:candidateDescriptor.manifestHash,
          descriptorHash:candidateDescriptor.descriptorHash,requireApproved:false}),
      ]);
      signal?.throwIfAborted();
      const final = quiescence.onlineStatus(projectId,pauseId);
      const after = captureProjectTransitionSessions({authority,durable,components,
        projectId,projectUuid:ticket.projectUuid,baseline:old});
      if (!final?.ready || final.ticket !== ticket || stopping() ||
          !sameProjectTransitionSessions(before,after) ||
          coordinator.projects.get(projectId) !== record || record.baseline !== old ||
          durable.approvedProjects.get(projectId)?.descriptorHash !== ticket.descriptorHash ||
          !pointer || pointer.manifestHash !== ticket.manifestHash ||
          pointer.descriptorHash !== ticket.descriptorHash ||
          pointer.baselineRevision !== ticket.baselineRevision || pointer.ownerKeyId !== ticket.ownerKeyId ||
          rereadCandidate.descriptor.descriptorHash !== candidateDescriptor.descriptorHash ||
          !isDeepStrictEqual(rereadCandidate.manifest,candidate.manifest))
        return refused("project_transition_source_stale");

      const verified = oldContent.status === "verified" && newContent.status === "verified" &&
        metadataAudit.status === "verified" && review.blockerCount === 0;
      return Object.freeze({
        status:verified ? "verified_source_only" : "source_reconciliation_required",
        oldSignedContentStatus:oldContent.status,
        candidateSignedContentStatus:newContent.status,
        metadataAuditStatus:metadataAudit.status,
        candidateVerifiedFiles:newContent.verifiedFiles,
        candidateVerifiedBytes:newContent.verifiedBytes,
        candidateVerifiedChunks:newContent.verifiedChunks,
        blockerCount:review.blockerCount,
        blockersPreview:review.blockersPreview,
        ...(verified && includeCheckpointPreflight ? {
          checkpointPreflight:durable.inspectTransitionCheckpoints(projectId,ticket.descriptorHash),
        } : {}),
        commitPermitted:false,
      });
    });
  } catch (error) {
    return refused(error?.code === "host_transition_recovery_required" || error?.code === "published_pointer_busy"
      ? error.code : "project_transition_source_unavailable");
  }
}
