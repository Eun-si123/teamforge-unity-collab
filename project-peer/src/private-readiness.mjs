// Guest-side audit and signing of the shared, owner-defined readiness proof.
import { validateIdentity, signText } from "./identity.mjs";
import { inspectPrivateGuestCandidate } from "./private-transition-bundle.mjs";
import { invalid, bodyOf, fresh, verifyRound, receiptBody } from "./private-readiness-proof.mjs";
export { createPrivateReadinessRound, verifyPrivateReadinessSet } from "./private-readiness-proof.mjs";

// No caller-supplied success report: audit the actual staged filesystem.
// Trust used to verify the Owner is returned only by the exact local audit.
export async function signPrivateReadiness({challenge,request,participantId,identity}) {
  challenge=structuredClone(challenge);
  request={...request,forbiddenRoots:[...(request.forbiddenRoots ?? [])]};
  identity={...validateIdentity(identity)};
  const body=bodyOf(challenge.body);
  fresh(body,Date.now());
  const participant=body.participants.find(p => p.participantId === participantId);
  if (!participant || participant.keyId !== identity.keyId || participant.publicKey !== identity.publicKey ||
      participant.stageId !== request.stageId ||
      !["projectId","projectUuid","previousDescriptorHash","candidateDescriptorHash","candidateManifestHash"].every(k => request[k] === body[k])) invalid();
  const observed=await inspectPrivateGuestCandidate(request);
  verifyRound(challenge,observed.ownerKeyId);
  if (observed.publisherKeyId !== body.publisherKeyId || observed.revision !== body.revision ||
      observed.descriptorHash !== body.candidateDescriptorHash || observed.manifestHash !== body.candidateManifestHash ||
      observed.stageId !== participant.stageId || !observed.savedCandidateMatches) invalid();
  request.signal?.throwIfAborted();
  fresh(body,Date.now());
  const receipt=receiptBody(body,participant);
  return {...receipt,signature:signText(identity,JSON.stringify(receipt))};
}
