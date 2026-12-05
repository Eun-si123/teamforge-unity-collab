// Local operator path for interrupted forward transitions. This never creates
// a new migration plan, enrolls Guests, selects arbitrary drafts or resumes.
import path from "node:path";
import {lstat} from "node:fs/promises";
import {isDeepStrictEqual as equal} from "node:util";
import {addAbortSignal} from "node:stream";
import {openDurableSessionStore} from "./durable-session-store.mjs";
import {validateForwardFence} from "./project-transition-guest-evidence.mjs";
import {cancelOfflineUncommittedTransition,finishOfflineCandidateSelection} from "./project-transition-offline-execute.mjs";
import {finishOfflineCandidateRelease} from "./project-transition-guest-reconciliation.mjs";
import {metadataRootForProject,readPublishedBaseline} from "../../project-peer/src/stored-publication.mjs";
import {readStoredMetadataJson,STORED_PROJECT_MAX_BYTES} from "../../project-peer/src/stored-metadata-reader.mjs";
import {HOST_RECOVERY_FENCE_NAME} from "../../project-peer/src/published-pointer-lock.mjs";
import {assertNoRedirectedDirectorySegments,assertOrdinaryLocalPathSyntax} from "../../project-peer/src/filesystem-safety.mjs";
import {loadIdentity} from "../../project-peer/src/identity.mjs";
import {sha256} from "../../project-peer/src/hash.mjs";

const UUID=/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/u;
const HASH=/^[a-f0-9]{64}$/u;
const refuse=()=>{throw new Error("Forward transition recovery unavailable.");};
const fields=["projectId","projectUuid","transitionId","previousDescriptorHash","candidateDescriptorHash"];
const scope=x=>Object.fromEntries(fields.map(k=>[k,x[k]]));
const actionStates={"cancel-precommit":"precommit_fence","finish-pointer":"committed_pointer_pending","release-finalized":"finalized_fence_pending"};
const absolute=x=>typeof x==="string"&&path.isAbsolute(x)&&path.normalize(x)===x;
const write=x=>process.stdout.write(JSON.stringify(x)+"\n");

async function observe(store,managedRoot,projectUuid,allRows=store.loadAll(),allPending=store.listProjectTransitionJournals()){
  const rows=allRows.filter(r=>r.scope.projectUuid===projectUuid);
  const pending=allPending.filter(j=>j.projectUuid===projectUuid);
  if(!rows.length||pending.length>1) refuse();
  const metadata=metadataRootForProject(managedRoot,projectUuid);
  await assertNoRedirectedDirectorySegments(metadata);
  const marker=path.join(metadata,HOST_RECOVERY_FENCE_NAME);
  let fence;
  try {
    const st=await lstat(marker);
    if(!st.isFile()||st.isSymbolicLink()||st.nlink!==1) refuse();
    fence=await readStoredMetadataJson(marker,STORED_PROJECT_MAX_BYTES);
  } catch(e){if(e.code==="ENOENT")return {state:pending.some(j=>j.hostForwardFence)?"pending_without_forward_fence":"no_forward_fence",projectUuid,editorResumePermitted:false};throw e;}
  if(fence?.kind==="host_baseline_rollback")return {state:"rollback_fence_present",projectUuid,editorResumePermitted:false};
  if(fence?.kind!=="host_baseline_forward"||fence.projectUuid!==projectUuid||
    !UUID.test(fence.transitionId??"")||!HASH.test(fence.previousDescriptorHash??"")||!HASH.test(fence.candidateDescriptorHash??"")||
    rows.some(r=>r.scope.projectId!==fence.projectId)) refuse();
  const pointer=await readPublishedBaseline({managedRoot,projectUuid});
  const journal=pending[0]??null;
  const archive=store.readFinalizedProjectTransition(fence.transitionId);
  let state;
  if(journal){
    validateForwardFence(journal,fence);
    if(archive||journal.stage!=="sqlite_committed"||!equal(journal.hostForwardFence,fence)) refuse();
    if(equal(pointer,fence.before))state="committed_pointer_pending";
    else if(equal(pointer,fence.target))state="committed_pointer_selected";
    else refuse();
  }else if(archive){
    validateForwardFence(archive.journal,fence);
    if(archive.journal.stage!=="sqlite_committed"||!equal(archive.journal.hostForwardFence,fence)||!equal(pointer,fence.target))refuse();
    state="finalized_fence_pending";
  }else{
    if(!equal(pointer,fence.before)||rows.some(r=>r.checkpoint.project.descriptorHash!==fence.previousDescriptorHash))refuse();
    validateForwardFence({...scope(fence),previousManifestHash:fence.before.manifestHash,
      candidateManifestHash:fence.target.manifestHash,previousBaselineRevision:fence.before.baselineRevision,
      candidateBaselineRevision:fence.target.baselineRevision,guestRoster:{ownerKeyId:fence.before.ownerKeyId},
      sessions:rows.map(r=>({sessionId:r.scope.sessionId,previousEpoch:r.epoch,revision:r.revision,previousChecksum:r.checksum}))},fence);
    state="precommit_fence";
  }
  // Digest is a local observation, not an authorization. Engines perform
  // their own full signed-source/CAS/archived evidence validation at commit.
  const observationHash=sha256(JSON.stringify({fence,pointer,journal,archive,
    rows:rows.map(r=>[r.scope,r.epoch,r.revision,r.checksum])}));
  return {state,...scope(fence),observationHash,sessionCount:rows.length,
    previousBaselineRevision:fence.before.baselineRevision,candidateBaselineRevision:fence.target.baselineRevision,
    ownerKeyId:fence.before.ownerKeyId,editorResumePermitted:false};
}

// Include marker-only failures in the ordinary Host inspection. These
// observations are deliberately separate from signed journal/source reports.
export async function inspectForwardRecoveryFences({store,managedRoot}){
  const rows=store.loadAll(),pending=store.listProjectTransitionJournals();
  const results=[];
  for(const projectUuid of new Set(rows.map(r=>r.scope.projectUuid))){
    try{
      const report=await observe(store,managedRoot,projectUuid,rows,pending);
      if(!["no_forward_fence","committed_pointer_selected"].includes(report.state))
        results.push(report);
    }catch{
      results.push({state:"forward_fence_unavailable",projectUuid,editorResumePermitted:false});
    }
  }
  return results;
}

async function confirm(review,signal){
  write({status:"offline_forward_recovery_review",review});
  process.stderr.write("Review the exact observed transition. Keep all writers stopped and confirm the complete roster with the Host. Submit JSON containing this exact review, allWritersStoppedAttested:true and completeRosterAttested:true, then EOF. Empty input declines. No Editor resume is authorized.\n");
  const chunks=[];let size=0;
  for await(const chunk of addAbortSignal(signal,process.stdin)){
    size+=chunk.length;if(size>1_048_576)refuse();chunks.push(chunk);
  }
  signal.throwIfAborted();
  if(!size)return false;
  const input=JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(Buffer.concat(chunks)));
  if(!equal(input,{review,allWritersStoppedAttested:true,completeRosterAttested:true}))refuse();
  return true;
}

export async function runForwardTransitionRecovery(args=process.argv.slice(2)){
  const [filePath,managedRoot,projectUuid,action,transitionId,attest,...extra]=args;
  const inspect=args.length===3;
  if(!absolute(filePath)||!absolute(managedRoot)||!UUID.test(projectUuid??"")||
    (!inspect&&(extra.length||!Object.hasOwn(actionStates,action)||!UUID.test(transitionId??"")||attest!=="--all-writers-stopped"))){
    process.stderr.write("Usage: forward recovery <existing-db> <managed-root> <project-uuid> [cancel-precommit|finish-pointer|release-finalized <transition-id> --all-writers-stopped]\n");
    process.exitCode=2;return;
  }
  let store;
  const controller=new AbortController(),stop=()=>controller.abort();
  process.once("SIGINT",stop);process.once("SIGTERM",stop);
  try{
    assertOrdinaryLocalPathSyntax(managedRoot);
    await assertNoRedirectedDirectorySegments(path.dirname(filePath));
    const initial=await lstat(filePath,{bigint:true});
    if(!initial.isFile()||initial.isSymbolicLink()||initial.nlink!==1n)refuse();
    store=openDurableSessionStore({filePath,readOnly:true});
    const before=await observe(store,managedRoot,projectUuid);
    store.close();store=null;
    if(inspect){write({status:"offline_forward_recovery_inspection",...before});return;}
    if(before.state!==actionStates[action]||before.transitionId!==transitionId)refuse();
    let ownerIdentity;
    if(action!=="release-finalized"){
      const directory=path.join(metadataRootForProject(managedRoot,projectUuid),"private");
      await assertNoRedirectedDirectorySegments(directory);
      const key=path.join(directory,"owner-key.json"),st=await lstat(key);
      if(!st.isFile()||st.isSymbolicLink()||st.nlink!==1||(process.platform!=="win32"&&(st.mode&0o077)!==0))refuse();
      ownerIdentity=await loadIdentity(key);
      if(ownerIdentity.keyId!==before.ownerKeyId)refuse();
    }
    const after=await lstat(filePath,{bigint:true});
    if(!after.isFile()||after.isSymbolicLink()||after.nlink!==1n||after.dev!==initial.dev||after.ino!==initial.ino)refuse();
    controller.signal.throwIfAborted();
    store=openDurableSessionStore({filePath});
    if(!equal(await observe(store,managedRoot,projectUuid),before))refuse();
    const review={...before,action};
    const approved=await confirm(review,controller.signal);
    if(!approved){write({status:"offline_transition_declined",editorResumePermitted:false});return;}
    if(!equal(await observe(store,managedRoot,projectUuid),before))refuse();
    const request=scope(before);
    const approve=async summary=>fields.every(k=>summary[k]===request[k])&&
      summary.requiresStoppedWritersAndCompleteRosterAttestation===true&&summary.editorResumePermitted===false;
    const opts={store,managedRoot,request,ownerIdentity,publisherIdentity:ownerIdentity,approve,signal:controller.signal};
    // Owner-as-Publisher only in this entrypoint. Delegated publisher keys
    // fail the engine's exact key proof; never guess or create a private key.
    const result=action==="cancel-precommit"?await cancelOfflineUncommittedTransition(opts):
      action==="finish-pointer"?await finishOfflineCandidateSelection(opts):await finishOfflineCandidateRelease(opts);
    if(!["offline_uncommitted_transition_cancelled","offline_host_sqlite_candidate_selected","offline_candidate_fence_released"].includes(result.status))refuse();
    write(result);
  }catch{
    process.stderr.write("Forward recovery could not complete or be confirmed. Keep writers stopped and inspect the exact marker, journal and archive before retrying.\n");
    process.exitCode=1;
  }finally{
    try{store?.close();}catch{process.exitCode=1;}
    process.removeListener("SIGINT",stop);process.removeListener("SIGTERM",stop);
  }
}
if(import.meta.main)await runForwardTransitionRecovery();
