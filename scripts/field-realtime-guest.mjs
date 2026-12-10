#!/usr/bin/env node
// Physical-PC Guest adapter for existing, unmodified-in-purpose CI authority peers.
// A dedicated SSH login transports only startup configuration and filenames.
// Real collaboration messages travel directly over the Host LAN WebSocket.
import { randomUUID } from "node:crypto";
import fs from "node:fs";
import { isIP } from "node:net";
import { hostname, tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { cleanFieldGuestHead } from "./field-guest-source.mjs";

const repoRoot=path.resolve(path.dirname(fileURLToPath(import.meta.url)),"..");
const modes=Object.freeze({
  authority:"../server/scripts/ci-presence-peer.mjs",
  contention:"../server/scripts/ci-lock-contention-peer.mjs",
});
const required=Object.freeze({
  authority:["peer-ready.json","peer-saw-unity.json","peer-target.json",
    "peer-saw-unity-transform-before-takeover.json",
    "peer-applied-transform.json","peer-saw-unity-transform-after-takeover.json"],
  contention:["peer-ready.json","peer-target.json","peer-authoritative-transform.json",
    "peer-release.json","peer-saw-unity-recovery-transform.json"],
});
function fieldFailure(code){return Object.assign(new Error(code),{code});}
const sourceHead=()=>cleanFieldGuestHead(repoRoot);

export function validateFieldFrame(frame,localName=hostname(),head=sourceHead()){
  if(!frame||frame.version!==1||!Object.hasOwn(modes,frame.mode)||
    typeof frame.head!=="string"||frame.head!==head||
    typeof frame.hostName!=="string"||!frame.hostName.trim()||
    frame.hostName.trim().toLowerCase()===localName.trim().toLowerCase()||
    typeof frame.token!=="string"||frame.token.length<32||frame.token.length>512||
    !/^[A-Za-z0-9_-]+$/u.test(frame.token)){
    throw fieldFailure("field_peer_identity_mismatch");
  }
  let url;
  try{url=new URL(frame.endpoint);}catch{throw fieldFailure("invalid_realtime_endpoint");}
  if(url.protocol!=="ws:"||isIP(url.hostname)!==4||
    !url.port||url.pathname!=="/ws"||url.search||url.hash||url.username||url.password){
    throw fieldFailure("invalid_realtime_endpoint");
  }
  return frame;
}
const names=Object.values(required).flat();
export function summarizeEvidence(mode,dir){
  const all=fs.readdirSync(dir);
  if(!required[mode].every(name=>all.includes(name))) throw fieldFailure("peer_evidence_incomplete");
  if(all.includes("unexpected-unity-transform-during-peer-lock.json")){
    throw fieldFailure("unauthorized_unity_transform");
  }
  // A file existing with `{}` must never certify a physical field scenario.
  // Check only stable producer-owned fields, not incidental message metadata.
  const expectedKeys={
    "peer-ready.json":["readyAt","userId","sessionId"],
    "peer-saw-unity.json":["observedAt","userId"],
    "peer-target.json":["observedAt","sceneId","objectId"],
    "peer-saw-unity-transform-before-takeover.json":["observedAt","operationId","serverRevision"],
    "peer-applied-transform.json":["observedAt","operationId","serverRevision"],
    "peer-saw-unity-transform-after-takeover.json":["observedAt","operationId","serverRevision"],
    "peer-authoritative-transform.json":["observedAt","operationId","serverRevision"],
    "peer-release.json":["observedAt","serverRevision"],
    "peer-saw-unity-recovery-transform.json":["observedAt","operationId","serverRevision"],
  };
  const revisions={}, authorityReceipts={}, operationIds=[];
  for(const name of required[mode]){
    let data;
    try{data=JSON.parse(fs.readFileSync(path.join(dir,name),"utf8"));}
    catch{throw fieldFailure("peer_evidence_invalid");}
    if(!data || typeof data!=="object" || Array.isArray(data) ||
      !expectedKeys[name].every(key=>{
        const value=data[key];
        if(!Object.hasOwn(data,key))return false;
        if(key==="serverRevision")return Number.isSafeInteger(value) && value>=0;
        if(key==="readyAt" || key==="observedAt"){
          if(typeof value!=="string" || value.length!==24)return false;
          const instant=new Date(value);
          return Number.isFinite(instant.valueOf()) && instant.toISOString()===value;
        }
        return typeof value==="string" && value.trim().length>0;
      })){
      throw fieldFailure("peer_evidence_invalid");
    }
    if(Object.hasOwn(data,"serverRevision"))revisions[name]=data.serverRevision;
    if(expectedKeys[name].includes("operationId"))operationIds.push(data.operationId.trim());
    if(mode==="authority")authorityReceipts[name]=data;
  }
  if(mode==="authority"){
    const target=authorityReceipts["peer-target.json"];
    const unity=authorityReceipts["peer-saw-unity.json"];
    const transforms=["peer-saw-unity-transform-before-takeover.json",
      "peer-saw-unity-transform-after-takeover.json"];
    // Only the Unity observations carry all three producer fields. Do not
    // pretend the Peer-applied or contention schemas report this identity.
    if(!transforms.every(name=>{
      const receipt=authorityReceipts[name];
      return receipt.sceneId===target.sceneId&&receipt.objectId===target.objectId&&receipt.userId===unity.userId;
    }))throw fieldFailure("peer_evidence_target_mismatch");
  }
  // Receipts describe successive events from one authority session, not just
  // independently valid JSON files. Release records the latest observed
  // revision without necessarily advancing it; applied Transforms advance it.
  const ordered=mode==="authority"
    ? revisions["peer-saw-unity-transform-before-takeover.json"] < revisions["peer-applied-transform.json"]
      && revisions["peer-applied-transform.json"] < revisions["peer-saw-unity-transform-after-takeover.json"]
    : revisions["peer-authoritative-transform.json"] <= revisions["peer-release.json"]
      && revisions["peer-release.json"] < revisions["peer-saw-unity-recovery-transform.json"];
  if(!ordered)throw fieldFailure("peer_evidence_revision_order_invalid");
  // A replay in one authority session does not produce another revision.
  // Release is not a Transform and is deliberately excluded.
  if(new Set(operationIds).size!==operationIds.length)
    throw fieldFailure("peer_evidence_operation_reused");
  return {complete:true,mode,evidenceFiles:required[mode]};
}
// The SSH control frame is a single bounded JSON line. Keep watching the
// open SSH stream after resolving its first line: later chunks must not
// silently introduce a second control frame while the field peer runs.
export function readGuestFrame(input,{onUnexpectedData}={}){
  return new Promise((resolve,reject)=>{
    const chunks=[];
    let bytes=0,accepted=false,closed=false;
    function detach(){
      input.off("data",onData);
      input.off("end",onEnd);
      input.off("error",onError);
    }
    function fail(error){
      if(closed)return;
      closed=true;
      detach();
      input.destroy();
      if(accepted){
        // The promise already resolved. Its caller must explicitly abort the
        // field execution instead of silently accepting later SSH bytes.
        onUnexpectedData?.(error);
      }else reject(error);
    }
    function onData(raw){
      if(closed)return;
      const chunk=Buffer.isBuffer(raw)?raw:Buffer.from(raw);
      if(accepted)return fail(fieldFailure("multiple_guest_frames"));
      const newline=chunk.indexOf(10);
      const part=newline<0?chunk:chunk.subarray(0,newline);
      if(bytes+part.length>4096)return fail(fieldFailure("field_frame_too_large"));
      bytes+=part.length;
      chunks.push(part);
      if(newline<0)return;
      if(newline!==chunk.length-1)return fail(fieldFailure("multiple_guest_frames"));
      let frame;
      try{frame=JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(Buffer.concat(chunks,bytes)).replace(/\r$/u,""));}
      catch{return fail(fieldFailure("invalid_field_frame"));}
      accepted=true;
      resolve(frame);
    }
    function onEnd(){
      if(!accepted)return fail(fieldFailure("field_frame_missing"));
      closed=true;
      detach();
    }
    function onError(){fail(fieldFailure("field_frame_read_failed"));}
    input.on("data",onData);
    input.once("end",onEnd);
    input.once("error",onError);
  });
}
export async function runFieldGuest(input=process.stdin,output=process.stdout,
  startPeer=(mode)=>import(modes[mode])){
  if(process.platform!=="win32")throw fieldFailure("windows_guest_required");
  let started=false,dir="",mode="",head="",complete=false,inputEnded=false;
  function finish(){
    if(complete)return;
    complete=true;
    let result;
    try{
      if(started){
        if(sourceHead()!==head)throw fieldFailure("guest_source_changed");
        result=summarizeEvidence(mode,dir);
      }else result={complete:false,code:"guest_never_started"};
    }catch(e){result={complete:false,code:e?.code??"peer_evidence_invalid"};}
    output.write("TF_FIELD_FINAL "+JSON.stringify(result)+"\n");
    if(!result.complete)process.exitCode=1;
    if(dir) fs.rmSync(dir,{recursive:true,force:true});
    // Legacy CI peers intentionally hold a process alive; the SSH adapter owns teardown.
    process.exit(result.complete?0:1);
  }
  // EOF before a complete frame belongs to the parser, not the field-result reporter.
  input.on("end",()=>{inputEnded=true;if(started)finish();});
  try{
    const rawFrame=await readGuestFrame(input,{
      onUnexpectedData(error){
        if(complete)return;
        complete=true;
        output.write("TF_FIELD_FINAL "+JSON.stringify({complete:false,code:error.code})+"\n");
        if(dir)fs.rmSync(dir,{recursive:true,force:true});
        process.exit(1);
      },
    });
    head=sourceHead();
    const frame=validateFieldFrame(rawFrame,hostname(),head);
    mode=frame.mode;
    dir=fs.mkdtempSync(path.join(tmpdir(),"tf-field-realtime-"));
    process.env.TEAMFORGE_CI_WS_URL=frame.endpoint;
    process.env.TEAMFORGE_CI_AUTH_TOKEN=frame.token;
    process.env.TEAMFORGE_CI_FIELD_EVENTS="1";
    process.env.TEAMFORGE_CI_EVIDENCE_DIR=dir;
    // No shell arguments or logs contain the token.
    output.write("TF_FIELD_MACHINE "+JSON.stringify({name:hostname(),head,mode})+"\n");
    started=true;
    if(inputEnded)finish();
    await startPeer(mode);
  }catch(e){
    if(!complete){
      input.destroy();
      output.write("TF_FIELD_FINAL "+JSON.stringify({complete:false,code:e?.code??"guest_launch_failed"})+"\n");
      if(dir)fs.rmSync(dir,{recursive:true,force:true});
      process.exitCode=1;
    }
  }
}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url)){
  runFieldGuest().catch(e=>{console.log("TF_FIELD_FINAL "+JSON.stringify({complete:false,code:e?.code??"guest_failed"}));process.exitCode=1;});
}
