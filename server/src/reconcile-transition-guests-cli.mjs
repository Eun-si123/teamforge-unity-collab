#!/usr/bin/env node
// Explicit local offline operator workflow. Never a network endpoint or an
// automatic restart/repair path. The operator must stop all competing writers.
import path from "node:path";
import {lstat} from "node:fs/promises";
import {isDeepStrictEqual as equal} from "node:util";
import {addAbortSignal} from "node:stream";
import {openDurableSessionStore} from "./durable-session-store.mjs";
import {beginOfflineGuestReconciliation} from "./project-transition-guest-reconciliation.mjs";
import {metadataRootForProject} from "../../project-peer/src/stored-publication.mjs";
import {assertNoRedirectedDirectorySegments} from "../../project-peer/src/filesystem-safety.mjs";
import {loadIdentity} from "../../project-peer/src/identity.mjs";

const refuse=()=>{throw new Error("Offline reconciliation unavailable.");};
const exact=(v,keys)=>v&&typeof v==="object"&&!Array.isArray(v)&&equal(Object.keys(v).sort(),[...keys].sort());
const validPath=v=>typeof v==="string"&&path.isAbsolute(v)&&path.normalize(v)===v;
const uuid=v=>typeof v==="string"&&/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/u.test(v);
const fields=["projectId","projectUuid","transitionId","previousDescriptorHash","candidateDescriptorHash"];
// Same byte ceiling as the local Guest bridge; a complete receipt set is
// bounded by the existing signed roster protocol as well.
const MAX_INPUT_BYTES=1_048_576;
const write=value=>process.stdout.write(JSON.stringify(value)+"\n");

async function readConfirmation(signal){
  let bytes=0;
  const chunks=[];
  for await(const chunk of addAbortSignal(signal,process.stdin)){
    bytes+=chunk.length;
    if(bytes>MAX_INPUT_BYTES) refuse();
    chunks.push(chunk);
  }
  signal.throwIfAborted();
  if(!bytes) return null;
  return JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(Buffer.concat(chunks)));
}

export async function runOfflineGuestReconciliation(args=process.argv.slice(2)){
  const [filePath,managedRoot,transitionId,attestation,...extra]=args;
  if(extra.length||!validPath(filePath)||!validPath(managedRoot)||!uuid(transitionId)||
    attestation!=="--all-writers-stopped"){
    process.stderr.write("Usage: node server/scripts/reconcile-transition-guests.mjs <existing-absolute-db> <absolute-managed-root> <transition-id> --all-writers-stopped\n");
    process.exitCode=2;return;
  }
  let store,round,timer;
  const controller=new AbortController();
  const stop=()=>controller.abort();
  process.once("SIGINT",stop);
  process.once("SIGTERM",stop);
  try{
    // Existing v3 database and captured roster only. Preflight read-only
    // before taking the normal exclusive durable authority lock.
    const before=await lstat(filePath,{bigint:true});
    if(!before.isFile()||before.isSymbolicLink()||before.nlink!==1n) refuse();
    const readOnly=openDurableSessionStore({filePath,readOnly:true});
    let journal;
    try{journal=readOnly.listProjectTransitionJournals().find(j=>j.transitionId===transitionId);}
    finally{readOnly.close();}
    if(!journal?.guestRoster||!journal.guestRoster.participants.length) refuse();
    const request=Object.fromEntries(fields.map(k=>[k,journal[k]]));
    const metadata=metadataRootForProject(managedRoot,journal.projectUuid);
    const privateRoot=path.join(metadata,"private");
    await assertNoRedirectedDirectorySegments(privateRoot);
    const keyPath=path.join(privateRoot,"owner-key.json");
    const keyStat=await lstat(keyPath);
    if(!keyStat.isFile()||keyStat.isSymbolicLink()||keyStat.nlink!==1||
      (process.platform!=="win32"&&(keyStat.mode&0o077)!==0)) refuse();
    const ownerIdentity=await loadIdentity(keyPath);
    if(ownerIdentity.keyId!==journal.guestRoster.ownerKeyId) refuse();
    const after=await lstat(filePath,{bigint:true});
    if(!after.isFile()||after.isSymbolicLink()||after.nlink!==1n||
      after.dev!==before.dev||after.ino!==before.ino) refuse();
    controller.signal.throwIfAborted();
    store=openDurableSessionStore({filePath});
    if(!equal(store.listProjectTransitionJournals().find(j=>j.transitionId===transitionId),journal)) refuse();
    round=await beginOfflineGuestReconciliation({store,managedRoot,request,ownerIdentity,signal:controller.signal});
    const challenge=round.challenge;
    // The round remains in this process and expires; never reconstruct an
    // old in-memory authorization after a restart.
    timer=setTimeout(stop,Math.max(0,challenge.body.expiresAtUnixMs-Date.now()));
    write({status:"offline_guest_round_issued",challenge,editorResumePermitted:false});
    process.stderr.write("Share only the public challenge with the enrolled Guests. Keep all writers stopped. Review the target and complete roster. Submit one JSON confirmation with schemaVersion:1, roundId, receipts, completeRosterAttested:true, allWritersStoppedAttested:true, then EOF. EOF without input declines. No Editor resume is authorized.\n");
    const confirmation=await readConfirmation(controller.signal);
    if(confirmation===null){
      write({status:"offline_finalization_declined",editorResumePermitted:false});return;
    }
    if(!exact(confirmation,["schemaVersion","roundId","receipts","completeRosterAttested","allWritersStoppedAttested"])||
      confirmation.schemaVersion!==1||confirmation.roundId!==challenge.body.roundId||
      confirmation.completeRosterAttested!==true||confirmation.allWritersStoppedAttested!==true||
      !Array.isArray(confirmation.receipts)) refuse();
    const observed=await round.inspectReceipts(confirmation.receipts,{signal:controller.signal});
    if(observed.status!=="all_enrolled_guests_reported"){
      write({status:"guest_receipts_pending",confirmedCount:observed.confirmedCount,
        expectedCount:observed.expectedCount,editorResumePermitted:false});
      process.exitCode=1;return;
    }
    const approve=async summary=>summary.transitionId===transitionId&&
      summary.targetDescriptorHash===challenge.body.targetDescriptorHash&&
      summary.targetBaselineRevision===challenge.body.targetBaselineRevision&&
      equal(summary.participantIds,challenge.body.participants.map(p=>p.participantId))&&
      summary.requiresCompleteRosterAttestation===true&&summary.requiresAllWritersStoppedAttestation===true&&
      summary.editorResumePermitted===false;
    const options={approve,signal:controller.signal};
    const result=challenge.body.sqliteStage==="sqlite_rolled_back"
      ?await round.finalizeRollback(confirmation.receipts,options)
      :await round.finalizeCandidate(confirmation.receipts,options);
    if(result.status!=="offline_transition_finalized") refuse();
    write({status:result.status,transitionId,targetDescriptorHash:challenge.body.targetDescriptorHash,
      editorResumePermitted:false});
  }catch{
    // A failure may occur AFTER SQLite commits, e.g. marker release failure.
    // Never claim no changes or try a blind rollback; inspect the archive and
    // recovery marker before retrying. Never print private material or paths.
    process.stderr.write("Offline reconciliation did not complete or could not be confirmed. Keep writers stopped and inspect the durable journal/archive and Host recovery marker before retrying.\n");
    process.exitCode=1;
  }finally{
    clearTimeout(timer);round?.revoke();
    try{store?.close();}catch{process.exitCode=1;}
    process.removeListener("SIGINT",stop);process.removeListener("SIGTERM",stop);
  }
}
if(import.meta.main) await runOfflineGuestReconciliation();
