import { timingSafeEqual } from "node:crypto";
import process from "node:process";
import path from "node:path";
import { realpath } from "node:fs/promises";
import { configFromEnv } from "./config.mjs";
import { DurableSessionStoreError, holdClosedDurableSessionCut, verifyEmptyDurableSessionGeneration } from "./durable-session-store.mjs";
import { createTeamForgeServer } from "./teamforge-server.mjs";
import {acquireOwnedGenerationWriterFences,verifyOwnedGenerationSelection} from "../../project-peer/src/owned-generation-writer-fence.mjs";

const CHANNEL = "teamforge-lifecycle-v1";
const instanceId = String(process.env.TEAMFORGE_LIFECYCLE_INSTANCE_ID ?? "");
const token = String(process.env.TEAMFORGE_LIFECYCLE_TOKEN ?? "");

function safeEqual(left, right) {
  const leftBytes = Buffer.from(String(left), "utf8");
  const rightBytes = Buffer.from(String(right), "utf8");
  return leftBytes.length === rightBytes.length && timingSafeEqual(leftBytes, rightBytes);
}

function send(type, payload = {}) {
  if (!process.send || !process.connected) return;
  process.send({ channel: CHANNEL, type, kind: "coordinator", instanceId, ...payload }, () => {});
}

if (!instanceId || token.length < 32 || typeof process.send !== "function") {
  throw new Error("Coordinator lifecycle child requires an authenticated IPC parent.");
}

const config = configFromEnv(process.env);
const ownedProjectId = process.env.TEAMFORGE_LIFECYCLE_OWNED_PROJECT_ID ?? "";
const ownedSessionId = process.env.TEAMFORGE_LIFECYCLE_OWNED_SESSION_ID ?? "";
const ownedProjectUuid=process.env.TEAMFORGE_LIFECYCLE_OWNED_PROJECT_UUID??"";
const resumeOwnedStore=process.env.TEAMFORGE_LIFECYCLE_RESUME_OWNED_STORE==="1";
const generationDescriptorHash = process.env.TEAMFORGE_LIFECYCLE_GENERATION_DESCRIPTOR_HASH ?? "";
const enablePrivateOfflinePause = process.env.TEAMFORGE_LIFECYCLE_PRIVATE_OFFLINE_PAUSE === "1" &&
  Boolean(ownedProjectId) && /^[a-f0-9]{64}$/u.test(generationDescriptorHash);
const successorText=process.env.TEAMFORGE_LIFECYCLE_PRIVATE_SUCCESSOR_CUT ?? "";
const windowsReviewBinding=successorText&&process.platform==="win32"
  ?(await import("../../project-peer/src/windows-private-checkpoint-slot.mjs")).windowsPrivateSuccessorReviewBinding:null;
let previousLease=null, generationFence=null, successorCut=null, successorRoot=null, commitPromise=null, commitAttempted=false;
const server = createTeamForgeServer({
  ...config, lifecycleInstanceId: instanceId, logger: console,
  ownedProjectId, ownedSessionId, generationDescriptorHash, enablePrivateOfflinePause, privateSuccessorCut:Boolean(successorText),
  resumeOwnedStore,
  ownedLegacyStore: process.env.TEAMFORGE_LIFECYCLE_OWNED_LEGACY === "1",
});
let endpoint = null;
let stoppingPromise = null;

async function stop(reason, requestId = "") {
  if (stoppingPromise) return stoppingPromise;
  stoppingPromise = (async () => {
    // A received explicit commit must finish while this child still owns A.
    await commitPromise?.catch(()=>{});
    try { await server.stop({ closeReason: "host_stopped" }); } finally { previousLease?.close(); previousLease=null; }
    // Release only after SQLite and the previous-generation lease stopped.
    // On a failed stop the OS owns fence release when the child exits.
    await generationFence?.close();generationFence=null;
    send("stopped", { reason, requestId, graceful: true });
    process.exitCode ??= 0;
    if (process.connected) process.disconnect();
  })().catch((error) => {
    send("failure", { requestId, code: error.code ?? "coordinator_stop_failed" });
    process.exitCode = 1;
    if (process.connected) process.disconnect();
  });
  return stoppingPromise;
}

process.on("message", (message) => {
  if (!message || message.channel !== CHANNEL || message.instanceId !== instanceId ||
      !safeEqual(message.token, token)) {
    return;
  }
  if (message.type === "status") {
    send("status", { requestId: message.requestId ?? "", endpoint, stopping: Boolean(stoppingPromise) });
  } else if(message.type==="private_successor_commit"){
    const requestId=message.requestId;
    if(typeof requestId!=="string"||!/^[a-f0-9-]{36}$/u.test(requestId))return;
    if(!successorCut||!previousLease||!endpoint||stoppingPromise||commitAttempted ||
       message.projectId!==ownedProjectId||message.descriptorHash!==generationDescriptorHash||
       message.confirmation!=="COMMIT_REVIEWED_B"){
      send("failure",{requestId,code:"private_successor_unavailable"});return;
    }
    if(process.platform==="win32"){
      try{
        if(successorCut.reviewBinding!==windowsReviewBinding(message.pin,message.options)||
           !previousLease||stoppingPromise||commitAttempted)throw new Error("Windows review mismatch");
      }catch{send("failure",{requestId,code:"private_successor_unavailable"});return;}
    }
    commitAttempted=true;
    commitPromise=(async()=>{
      const {commitPrivateSuccessorPublication}=await import("../../project-peer/src/private-successor-publication.mjs");
      const result=await commitPrivateSuccessorPublication({input:message.pin,options:message.options,
        cut:successorCut,managedRoot:successorRoot,authorize:()=>{
          if(!previousLease)throw Object.assign(new Error("Previous generation lease unavailable"),{code:"private_successor_unavailable"});
        }});
      send("private_successor_committed",{requestId,result});
    })().catch(error=>{
      const code=typeof error?.code==="string"&&/^(?:private_[a-z_]+|host_checkpoint_stale|checkpoint_source_differs|published_pointer_[a-z_]+)$/u.test(error.code)
        ?error.code:"private_successor_commit_unconfirmed";
      send("failure",{requestId,code});
    });
  } else if (message.type === "private_pause_prepare" || message.type === "private_pause_cancel" || message.type === "private_pause_stop") {
    const requestId = message.requestId;
    if (typeof requestId !== "string" || !/^[a-f0-9-]{36}$/u.test(requestId)) return;
    if (successorText || !enablePrivateOfflinePause || !endpoint || stoppingPromise ||
        message.projectId !== ownedProjectId || message.descriptorHash !== generationDescriptorHash) {
      send("failure", {requestId, code:"private_pause_unavailable"});
      return;
    }
    try {
      if (message.type === "private_pause_prepare") {
        if (typeof message.pauseToken!=="string") {
          send("failure",{requestId,code:"invalid_private_pause"});
          return;
        }
        const pause = server.preparePrivateOfflinePause({projectId:ownedProjectId,
          descriptorHash:generationDescriptorHash, ttlMilliseconds:message.ttlMilliseconds,pauseToken:message.pauseToken});
        send("private_pause_prepared",{requestId,pause});
      } else if(message.type==="private_pause_stop") {
        // This can throw synchronously before starting shutdown. After it
        // returns, the global shutting-down gate is already installed.
        const closing=server.stopPrivateOfflinePause({projectId:ownedProjectId,
          descriptorHash:generationDescriptorHash,token:message.pauseToken,checkpoints:message.checkpoints});
        stoppingPromise=(async()=>{
          await closing;
          await generationFence?.close();generationFence=null;
          send("private_pause_stopped",{requestId,graceful:true,pauseToken:message.pauseToken});
          process.exitCode=0;
          if(process.connected)process.disconnect();
        })().catch(()=>{
          send("failure",{requestId,code:"private_pause_stop_unconfirmed"});
          process.exitCode=1;
          if(process.connected)process.disconnect();
        });
      } else {
        const cancelled = server.cancelPrivateOfflinePause({projectId:ownedProjectId,token:message.pauseToken});
        send("private_pause_cancelled",{requestId,cancelled});
      }
    } catch(error) {
      // Never serialize arbitrary storage exceptions or secrets into IPC.
      const code = typeof error?.code === "string" && /^(?:private_pause_[a-z_]+|invalid_private_pause)$/u.test(error.code)
        ? error.code : "private_pause_checkpoint_mismatch";
      send("failure",{requestId,code});
    }
  } else if (message.type === "stop") {
    void stop("ipc", message.requestId ?? "");
  }
});
process.once("disconnect", () => void stop("parent_disconnect"));
process.once("SIGINT", () => void stop("SIGINT"));
process.once("SIGTERM", () => void stop("SIGTERM"));

try {
  let cut;
  if(successorText){
    cut=JSON.parse(successorText);
    const invalid=()=>{throw Object.assign(new Error("Invalid private successor"),{code:"private_successor_invalid"});};
    if(!["linux","win32"].includes(process.platform) || !ownedProjectId || !enablePrivateOfflinePause ||
       process.env.TEAMFORGE_LIFECYCLE_RESUME_OWNED_STORE!=="1" ||
       !/^[a-f0-9]{64}$/u.test(cut.previousDescriptorHash??"") || cut.previousDescriptorHash===generationDescriptorHash ||
       cut.candidateDescriptorHash!==generationDescriptorHash || cut.projectId!==ownedProjectId ||
       !Array.isArray(cut.checkpoints) || cut.checkpoints.some(row=>row?.scope?.projectId!==ownedProjectId||row?.scope?.projectUuid!==ownedProjectUuid) ||
       (process.platform==="win32"&&(!/^[a-f0-9]{64}$/u.test(cut.reviewBinding??"")||!/^[a-f0-9]{64}$/u.test(cut.closedReceiptHash??"")))) invalid();
    successorRoot=await realpath(config.componentProjectManagedRoot);
    const root=path.join(successorRoot,".teamforge-coordinator","generations");
    if(stoppingPromise) throw new Error("Private successor startup cancelled.");
    const candidate=path.join(root,generationDescriptorHash,"durable-sessions.sqlite");
    if(config.durableSessionDatabasePath!==candidate)invalid();
    successorCut=cut;
  }
  if(ownedProjectId&&["linux","win32"].includes(process.platform)){
    const managedRoot=await realpath(config.componentProjectManagedRoot);
    // A normal successor publication must also exclude its reviewed
    // predecessor before opening or changing the selected generation.
    const predecessor=cut?.previousDescriptorHash||
      (resumeOwnedStore?"":process.env.TEAMFORGE_LIFECYCLE_EXPECTED_PUBLISHED_DESCRIPTOR_HASH??"");
    const hashes=predecessor?[predecessor,generationDescriptorHash]:[generationDescriptorHash];
    const fence=await acquireOwnedGenerationWriterFences(managedRoot,hashes);
    if(stoppingPromise){await fence.close();throw new Error("Owned generation startup cancelled.");}
    generationFence=fence;
    await verifyOwnedGenerationSelection({managedRoot,projectId:ownedProjectId,projectUuid:ownedProjectUuid,
      descriptorHash:generationDescriptorHash,database:config.durableSessionDatabasePath,existingOnly:resumeOwnedStore,
      expectedPublishedDescriptorHash:process.env.TEAMFORGE_LIFECYCLE_EXPECTED_PUBLISHED_DESCRIPTOR_HASH??"",
      ...(cut?{previousDescriptorHash:cut.previousDescriptorHash}:{})});
    await fence.recheck();
    if(stoppingPromise)throw new Error("Owned generation startup cancelled.");
  }
  if(cut){
    const root=path.join(successorRoot,".teamforge-coordinator","generations");
    previousLease=holdClosedDurableSessionCut(path.join(root,cut.previousDescriptorHash,"durable-sessions.sqlite"),cut.previousDescriptorHash,cut.checkpoints);
    verifyEmptyDurableSessionGeneration(path.join(root,generationDescriptorHash,"durable-sessions.sqlite"),generationDescriptorHash);
  }
  endpoint = await server.start();
  if (!stoppingPromise) send("ready", { endpoint });
} catch (error) {
  // An authenticated stop/disconnect during startup owns the final IPC and
  // exit status. Its expected startup cancellation is not a separate failure.
  previousLease?.close(); previousLease=null;
  if (!stoppingPromise) {
    const sqlite = error instanceof DurableSessionStoreError && error.code === "STORAGE_ERROR"
      && error.cause?.code === "ERR_SQLITE_ERROR" ? error.cause.errcode : undefined;
    const busy = error?.code==="durable_generation_fence_busy" || Number.isInteger(sqlite) && ((sqlite & 255) === 5 || (sqlite & 255) === 6);
    const unverified=error?.code==="durable_generation_fence_unverified";
    if ((busy||unverified) && process.connected) {
      // Wait for the bounded, static reason to reach the parent before closing IPC.
      await new Promise(resolve => process.send({
        channel: CHANNEL, type: "failure", kind: "coordinator", instanceId,
        code:busy?"durable_store_busy":"durable_generation_fence_unverified",
      }, () => resolve()));
    } else {
      send("failure", { code: error.code ?? "coordinator_start_failed" });
    }
    process.exitCode = 1;
    if (process.connected) process.disconnect();
  }
}
