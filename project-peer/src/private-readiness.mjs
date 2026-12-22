// Development-only evidence for a single owner-reviewed inactive candidate.
// The Owner explicitly supplies the participant roster and public keys. These
// are not inferred from a realtime userId or a peer's self-asserted report.
// A complete receipt set is NOT a durable cut or authorization to activate.
import { randomUUID } from "node:crypto";
import { isDeepStrictEqual as equal } from "node:util";
import { SHA256_PATTERN, UUID_PATTERN } from "./constants.mjs";
import { fail } from "./errors.mjs";
import { hasExactOwnKeys as exact } from "./exact-keys.mjs";
import { sha256 } from "./hash.mjs";
import { keyIdFromPublicKey, signText, validateIdentity, verifyText } from "./identity.mjs";
import { inspectPrivateGuestCandidate } from "./private-transition-bundle.mjs";

const invalid = () => fail("private_readiness_invalid", "The reviewed inactive candidate or participant receipt is invalid or stale.");
const hash = v => typeof v === "string" && SHA256_PATTERN.test(v);
const uuid = v => typeof v === "string" && UUID_PATTERN.test(v) && v === v.toLowerCase();
const id = v => typeof v === "string" && v.length > 0 && v.length <= 128 && v === v.trim() &&
  v.isWellFormed() && !Array.from(v).some(c => c.charCodeAt(0) < 32 || c.charCodeAt(0) === 127);
const time = v => Number.isSafeInteger(v) && v > 0;
const publicKey = v => typeof v === "string" && v.length === 60;
const signature = v => typeof v === "string" && v.length === 88 &&
  Buffer.from(v,"base64").toString("base64") === v && Buffer.from(v,"base64").length === 64;
const fields = ["projectId","projectUuid","previousDescriptorHash","candidateDescriptorHash","candidateManifestHash",
  "revision","ownerKeyId","publisherKeyId"];
const roundFields = ["kind","roundId","issuedAt","expiresAt",...fields,"participants"];
const receiptFields = ["kind","roundHash","participantId","keyId","stageId","savedCandidateMatches"];

function roster(rows, ownerKeyId, publisherKeyId) {
  if (!Array.isArray(rows) || rows.length < 1 || rows.length > 128) invalid();
  const ids = new Set(), keys = new Set(), stages = new Set();
  return rows.map(p => {
    if (!exact(p,["participantId","keyId","publicKey","stageId"]) || !id(p.participantId) ||
        !hash(p.keyId) || !publicKey(p.publicKey) || keyIdFromPublicKey(p.publicKey) !== p.keyId ||
        !uuid(p.stageId) || ids.has(p.participantId) || keys.has(p.keyId) || stages.has(p.stageId) ||
        p.keyId === ownerKeyId || p.keyId === publisherKeyId) invalid();
    ids.add(p.participantId); keys.add(p.keyId); stages.add(p.stageId);
    return {participantId:p.participantId,keyId:p.keyId,publicKey:p.publicKey,stageId:p.stageId};
  }).sort((a,b) => a.participantId < b.participantId ? -1 : a.participantId > b.participantId ? 1 : 0);
}

function bodyOf(v) {
  if (!exact(v,roundFields) || v.kind !== "teamforge-private-readiness-v1" || !uuid(v.roundId) ||
      !id(v.projectId) || !uuid(v.projectUuid) || !time(v.revision) || v.revision < 2 ||
      !["previousDescriptorHash","candidateDescriptorHash","candidateManifestHash","ownerKeyId","publisherKeyId"].every(k => hash(v[k])) ||
      v.previousDescriptorHash === v.candidateDescriptorHash || !time(v.issuedAt) || !time(v.expiresAt) ||
      v.expiresAt <= v.issuedAt || v.expiresAt - v.issuedAt > 300_000) invalid();
  const participants = roster(v.participants,v.ownerKeyId,v.publisherKeyId);
  if (!equal(participants,v.participants)) invalid();
  return {kind:v.kind,roundId:v.roundId,issuedAt:v.issuedAt,expiresAt:v.expiresAt,
    ...Object.fromEntries(fields.map(k => [k,v[k]])),participants};
}
const bodyText = body => JSON.stringify(bodyOf(body));
function fresh(body,now) {
  if (!time(now) || now < body.issuedAt || now >= body.expiresAt) invalid();
}

export function createPrivateReadinessRound({context,participants,ownerIdentity,lifetimeMs=300_000}) {
  validateIdentity(ownerIdentity);
  if (!exact(context,fields) || ownerIdentity.keyId !== context.ownerKeyId || !time(lifetimeMs) || lifetimeMs > 300_000) invalid();
  const issuedAt=Date.now();
  const body=bodyOf({kind:"teamforge-private-readiness-v1",roundId:randomUUID(),issuedAt,expiresAt:issuedAt+lifetimeMs,
    ...context,participants:roster(participants,context.ownerKeyId,context.publisherKeyId)});
  return {body,ownerPublicKey:ownerIdentity.publicKey,signature:signText(ownerIdentity,bodyText(body))};
}

function verifyRound(challenge, ownerKeyId, now=Date.now()) {
  if (!exact(challenge,["body","ownerPublicKey","signature"]) || !hash(ownerKeyId) ||
      !publicKey(challenge.ownerPublicKey) || keyIdFromPublicKey(challenge.ownerPublicKey) !== ownerKeyId ||
      !signature(challenge.signature)) invalid();
  const body=bodyOf(challenge.body);
  fresh(body,now);
  if (body.ownerKeyId !== ownerKeyId || !verifyText(challenge.ownerPublicKey,bodyText(body),challenge.signature)) invalid();
  return body;
}

function receiptBody(round,participant) {
  return {kind:"teamforge-private-readiness-receipt-v1",roundHash:sha256(bodyText(round)),
    participantId:participant.participantId,keyId:participant.keyId,stageId:participant.stageId,savedCandidateMatches:true};
}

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

export function verifyPrivateReadinessSet({challenge,expectedContext,expectedRoster,expectedRoundId,receipts,now=Date.now()}) {
  if (!exact(expectedContext,fields)) invalid();
  const body=verifyRound(challenge,expectedContext.ownerKeyId,now);
  if (!uuid(expectedRoundId) || body.roundId !== expectedRoundId || !fields.every(k=>body[k]===expectedContext[k]) ||
      !equal(body.participants,roster(expectedRoster,body.ownerKeyId,body.publisherKeyId)) ||
      !Array.isArray(receipts) || receipts.length !== body.participants.length) invalid();
  const seen=new Set();
  for (const receipt of receipts) {
    if (!exact(receipt,[...receiptFields,"signature"]) || !signature(receipt.signature) || seen.has(receipt.participantId)) invalid();
    const participant=body.participants.find(p=>p.participantId===receipt.participantId);
    if (!participant) invalid();
    const expected=receiptBody(body,participant);
    const {signature:proof,...actual}=receipt;
    if (!equal(expected,actual) || !verifyText(participant.publicKey,JSON.stringify(expected),proof)) invalid();
    seen.add(participant.participantId);
  }
  return {state:"private_readiness_receipts_match",roundId:body.roundId,participants:seen.size,
    commitPermitted:false,editorResumePermitted:false};
}
