// Explicit Guest-side participant provisioning. Private key remains in
// per-user Launcher state, never the shared Project or bridge output.
// Enrollment still requires independent Host approval of the public key.
import path from "node:path";
import {lstat,mkdir} from "node:fs/promises";
import {isDeepStrictEqual as equal} from "node:util";
import {inspectGuestDestination} from "./guest-destination.mjs";
import {inspectGuestStateRoot} from "./guest-state.mjs";
import {readGuestTrustPin,compareGuestTrustPin} from "./guest-trust.mjs";
import {ManagedProjectStore} from "./managed-project.mjs";
import {ChunkStore} from "./content-store.mjs";
import {generateIdentity,loadIdentity,saveIdentity} from "./identity.mjs";
import {assertNoRedirectedDirectorySegments} from "./filesystem-safety.mjs";
import {withProcessBoundLock} from "./process-bound-lock.mjs";
import {signPausedGuestChallenge} from "./paused-guest-challenge.mjs";
import {verifyGuestReconciliationChallenge,reviewGuestReconciliationReceipt,signGuestReconciliationReceipt} from "./guest-transition-proof.mjs";
import {rebindOfflineGuestTransition} from "./guest-transition-rebind.mjs";
import {fail} from "./errors.mjs";
import {sha256} from "./hash.mjs";

const uuid=v=>typeof v==="string"&&/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/u.test(v);
const hash=v=>typeof v==="string"&&/^[a-f0-9]{64}$/u.test(v);
const refuse=()=>fail("guest_participant_identity_unavailable","A verified local Project and matching Guest trust are required. Existing identity files are not replaced.");
async function withParticipantIdentity({managedRoot,stateRoot,projectUuid,baselineRevision,manifestHash,forbiddenRoots=[],
  projectId,descriptorHash,activePath,ownerKeyId,publisherKeyId}={},create,action){
  if(!uuid(projectUuid)||!Number.isSafeInteger(baselineRevision)||baselineRevision<1||!hash(manifestHash)) refuse();
  const inspect=async()=>{
    const destination=await inspectGuestDestination({destinationRoot:managedRoot,forbiddenRoots});
    if(!destination.projects.some(p=>p.projectUuid===projectUuid)) refuse();
    const state=await inspectGuestStateRoot({stateRoot,destinationRoot:destination.destination,forbiddenRoots});
    if(!state.managed) refuse();
    const metadata=path.join(destination.destination,projectUuid,"metadata");
    await assertNoRedirectedDirectorySegments(metadata);
    const store=new ManagedProjectStore({managedRoot:destination.destination,projectUuid,
      chunkStore:new ChunkStore(path.join(metadata,"chunks"))});
    const current=await store.validatedCurrent();
    if(!current||current.baselineRevision!==baselineRevision||current.manifestHash!==manifestHash||
      (!create&&(current.descriptor.projectId!==projectId||current.descriptorHash!==descriptorHash||
        current.descriptor.ownerKeyId!==ownerKeyId||current.descriptor.publisherKeyId!==publisherKeyId||
        path.relative(current.activePath,activePath)!==""))) refuse();
    const trust=await readGuestTrustPin(state.guestRoot,projectUuid);
    if(compareGuestTrustPin(trust,current.descriptor)!=="match") refuse();
    return {guestRoot:state.guestRoot,rootMarker:state.marker,descriptor:current.descriptor,trust:trust.pin};
  };
  const before=await inspect();
  const directory=path.join(before.guestRoot,"participants");
  await assertNoRedirectedDirectorySegments(directory);
  if(create) await mkdir(directory,{recursive:true,mode:0o700});
  await assertNoRedirectedDirectorySegments(directory);
  if(!create){const info=await lstat(directory);if(!info.isDirectory()||info.isSymbolicLink()) refuse();}
  const file=path.join(directory,projectUuid+"-"+before.descriptor.ownerKeyId+".json");
  return withProcessBoundLock(file+".lock",async()=>{
    if(!equal(await inspect(),before)) refuse();
    let present;
    try{present=await lstat(file);}
    catch(error){if(error.code!=="ENOENT") throw error;}
    if(!present){if(!create) refuse();await saveIdentity(file,generateIdentity("TeamForge Guest participant"));}
    const stat=await lstat(file);
    if(!stat.isFile()||stat.isSymbolicLink()||stat.nlink!==1||
       (process.platform!=="win32"&&(stat.mode&0o077)!==0)) refuse();
    const identity=await loadIdentity(file);
    if(identity.label!=="TeamForge Guest participant"||
       [before.descriptor.ownerKeyId,before.descriptor.publisherKeyId].includes(identity.keyId)||
       !equal(await inspect(),before)) refuse();
    return action(identity,before.descriptor);
  },{busyCode:"guest_participant_identity_busy",busyMessage:"Another local participant identity operation is active."});
}
export function prepareGuestParticipantIdentity(options){
  return withParticipantIdentity(options,true,(identity,descriptor)=>({schemaVersion:1,projectUuid:descriptor.projectUuid,ownerKeyId:descriptor.ownerKeyId,
      participantId:identity.keyId,keyId:identity.keyId,publicKey:identity.publicKey,
      hostApprovalRequired:true}));
}

// Signing never provisions a new key. All context comes from the verified
// local Launcher handoff and current Editor pause, not challenge payload.
export function signGuestParticipantProof({local,context,challenge,forbiddenRoots=[]}={}){
  if(!local||!context||!path.isAbsolute(local.activePath??"")||
    local.projectUuid!==context.projectUuid||local.descriptorHash!==context.descriptorHash||
    local.projectId!==context.projectId) refuse();
  return withParticipantIdentity({...local,forbiddenRoots},false,identity=>
    signPausedGuestChallenge({challenge,context:{...context,participantId:identity.keyId},identity}));
}

// Offline receipt operation. Local roots and the current signed Active are
// resolved independently of the challenge; only an existing key may sign.
async function withLocalReconciliationParticipant({managedRoot,stateRoot,challenge,requireSelected,forbiddenRoots=[],signal},action){
  challenge=structuredClone(challenge);
  const projectUuid=challenge?.body?.projectUuid;
  if(!uuid(projectUuid)) refuse();
  signal?.throwIfAborted();
  const destination=await inspectGuestDestination({destinationRoot:managedRoot,forbiddenRoots});
  const state=await inspectGuestStateRoot({stateRoot,destinationRoot:destination.destination,forbiddenRoots});
  if(!state.managed||!destination.projects.some(p=>p.projectUuid===projectUuid)) refuse();
  const trust=await readGuestTrustPin(state.guestRoot,projectUuid);
  if(trust.state!=="valid") refuse();
  const body=verifyGuestReconciliationChallenge(challenge,{trustedOwnerKeyId:trust.pin.ownerKeyId});
  if(body.publisherKeyId!==trust.pin.publisherKeyId) refuse();
  const metadata=path.join(destination.destination,projectUuid,"metadata");
  await assertNoRedirectedDirectorySegments(metadata);
  const store=new ManagedProjectStore({managedRoot:destination.destination,projectUuid,
    chunkStore:new ChunkStore(path.join(metadata,"chunks"))});
  const current=await store.validatedCurrent();
  if(!current||current.descriptor.projectId!==body.projectId||
    ![body.previousDescriptorHash,body.candidateDescriptorHash].includes(current.descriptorHash)||
    (requireSelected&&(current.descriptorHash!==body.targetDescriptorHash||current.baselineRevision!==body.targetBaselineRevision))||
    compareGuestTrustPin(trust,current.descriptor)!=="match") refuse();
  const local={managedRoot:destination.destination,stateRoot:state.launcherRoot,projectUuid,
    projectId:body.projectId,baselineRevision:current.baselineRevision,manifestHash:current.manifestHash,
    descriptorHash:current.descriptorHash,activePath:current.activePath,
    ownerKeyId:current.descriptor.ownerKeyId,publisherKeyId:current.descriptor.publisherKeyId,forbiddenRoots};
  const request={managedRoot:local.managedRoot,stateRoot:local.stateRoot,projectId:body.projectId,projectUuid,
    transitionId:body.transitionId,previousDescriptorHash:body.previousDescriptorHash,candidateDescriptorHash:body.candidateDescriptorHash};
  return withParticipantIdentity(local,false,identity=>{
    const verify=()=>{
      signal?.throwIfAborted();
      const fresh=verifyGuestReconciliationChallenge(challenge,{trustedOwnerKeyId:trust.pin.ownerKeyId});
      if(!fresh.participants.some(p=>p.participantId===identity.keyId&&p.keyId===identity.keyId&&p.publicKey===identity.publicKey)) refuse();
      return fresh;
    };
    verify();
    return action({challenge,body,request,identity,verify,signal,forbiddenRoots});
  });
}

export async function reviewOrSignLocalGuestReceipt({review,sign=false,...options}={}){
  review=structuredClone(review);
  if(typeof sign!=="boolean"||(sign&&(!review||typeof review!=="object"||Array.isArray(review)))) refuse();
  return withLocalReconciliationParticipant({...options,requireSelected:true},({challenge,request,identity,signal,forbiddenRoots})=>{
    const input={challenge,request,participantId:identity.keyId,identity,signal,forbiddenRoots};
    return sign?signGuestReconciliationReceipt({...input,review}):reviewGuestReconciliationReceipt(input);
  });
}

// Trusted offline operator only: the signed round cannot prove that the Host
// has not revoked it. The local operator must confirm the current decision
// with the stopped Host independently. No automatic recovery or resume.
export async function selectLocalGuestRecoveryVersion({approve,...options}={}){
  if(typeof approve!=="function") refuse();
  return withLocalReconciliationParticipant({...options,requireSelected:false},async({challenge,body,request,identity,verify,signal,forbiddenRoots})=>{
    const targetSide=body.sqliteStage==="sqlite_rolled_back"?"previous":"candidate";
    return rebindOfflineGuestTransition({request,targetSide,signal,forbiddenRoots,
      validateDecision:verify,bindObservation:true,
      approve:async summary=>{
        verify();
        if(summary.targetDescriptorHash!==body.targetDescriptorHash||summary.targetRevision!==body.targetBaselineRevision) refuse();
        const review=Object.freeze({...summary,roundId:body.roundId,participantId:identity.keyId,
          expiresAtUnixMs:body.expiresAtUnixMs,challengeHash:sha256(JSON.stringify(challenge)),requiresCurrentHostDecisionAttestation:true,
          requiresAllWritersStoppedAttestation:true});
        const accepted=await approve(review);
        verify();
        return accepted===true;
      }});
  });
}
