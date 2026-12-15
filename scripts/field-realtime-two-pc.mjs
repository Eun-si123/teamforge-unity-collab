#!/usr/bin/env node
// Physical Windows Host Unity EditMode vs remote real-LAN Node authority peer.
// This is stronger than a loopback CI test, but NOT two Unity Editors or packaged Launcher proof.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { randomBytes, randomUUID } from "node:crypto";
import fs from "node:fs";
import { isIP } from "node:net";
import { hostname, networkInterfaces } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { inspectFieldSourceHead } from "./field-guest-source.mjs";

const repoRoot=path.resolve(path.dirname(fileURLToPath(import.meta.url)),"..");
const scenarios=Object.freeze({
  authority:{
    test:"EunSung.TeamForge.Tests.TeamForgeRealServerE2ETests.RealServer_RealObjectLockHandoffAndTransformAuthorityRoundTrip",
    required:["peer-ready.json","peer-saw-unity.json","peer-target.json",
      "peer-saw-unity-transform-before-takeover.json","peer-applied-transform.json",
      "peer-saw-unity-transform-after-takeover.json"],
  },
  contention:{
    test:"EunSung.TeamForge.Tests.TeamForgeLockContentionE2ETests.RemoteLock_BlocksTransformAndHierarchyThrash_ThenRecoversCleanly",
    required:["peer-ready.json","peer-target.json","peer-authoritative-transform.json",
      "peer-release.json","peer-saw-unity-recovery-transform.json"],
  },
});
function fail(code){throw Object.assign(new Error(code),{code});}
export function parseConfig(env=process.env,ips=networkInterfaces()){
  const ssh=env.TEAMFORGE_FIELD_GUEST_SSH??"",ipv4=env.TEAMFORGE_FIELD_HOST_IPV4??"",
    script=env.TEAMFORGE_FIELD_GUEST_REALTIME_SCRIPT??"",
    unity=env.TEAMFORGE_FIELD_UNITY_EDITOR??"";
  if(!ssh||!ipv4||!script||!unity)fail("field_environment_missing");
  if(!/^[A-Za-z0-9._-]+@[A-Za-z0-9._-]+$/u.test(ssh))fail("invalid_ssh_target");
  if(!/^[A-Za-z]:\/[A-Za-z0-9_./-]+\.mjs$/u.test(script)||script.includes(".."))
    fail("invalid_guest_script");
  if(isIP(ipv4)!==4||ipv4.startsWith("127.")||ipv4==="0.0.0.0")fail("invalid_host_ipv4");
  if(!Object.values(ips).flat().filter(Boolean).some(x=>
    x.family==="IPv4"&&!x.internal&&x.address===ipv4))fail("host_ipv4_not_local");
  if(!path.win32.isAbsolute(unity)||path.win32.basename(unity).toLowerCase()!=="unity.exe")fail("invalid_unity_editor");
  return {ssh,ipv4,script,unity};
}
// A passing Unity test can write ordinary editor messages as NUnit output
// CDATA. Remove only complete literal output blocks, never search log text
// for test-run or test-case elements.
function discardNunitOutput(xml){
  const open="<output><![CDATA[", cdata="<![CDATA[", close="</output>";
  let cursor=0, start;
  const chunks=[];
  while((start=xml.indexOf(open,cursor))!==-1){
    chunks.push(xml.slice(cursor,start),"<output/>");
    let marker=start+"<output>".length;
    do{
      const end=xml.indexOf("]]>",marker+cdata.length);
      if(end===-1)fail("unity_test_result_invalid");
      marker=end+3;
    }while(xml.startsWith(cdata,marker));
    if(!xml.startsWith(close,marker))fail("unity_test_result_invalid");
    cursor=marker+close.length;
  }
  chunks.push(xml.slice(cursor));
  return chunks.join("");
}
export function readNunitResult(xml,expectedTest){
  if(typeof xml!=="string"||/<!DOCTYPE|<!ENTITY/iu.test(xml))fail("unity_test_result_invalid");
  const visible=discardNunitOutput(xml);
  // Other literal sections and comments are not NUnit assertion evidence.
  if(visible.includes("<!--")||visible.includes("-->")||visible.includes("<![CDATA[")||
    visible.includes("]]>")||visible.includes("--!>"))fail("unity_test_result_invalid");
  const match=visible.match(/<test-run\b([^>]*)>/u);
  if(!match)fail("unity_test_result_missing");
  const attrs=Object.fromEntries([...match[1].matchAll(/([a-zA-Z]+)="([^"]*)"/gu)].map(v=>[v[1],v[2]]));
  for(const name of ["result","total","passed","failed","skipped","inconclusive"])
    if(!(name in attrs))fail("unity_test_result_invalid");
  const count=Object.fromEntries(["total","passed","failed","skipped","inconclusive"].map(k=>[k,Number(attrs[k])]));
  if(Object.values(count).some(v=>!Number.isSafeInteger(v)||v<0))fail("unity_test_result_invalid");
  if(count.total!==1||count.passed!==1||count.failed!==0||count.skipped!==0||
    count.inconclusive!==0||attrs.result!=="Passed")fail("unity_field_assertions_failed");
  // A green NUnit summary is insufficient if Unity ran a different test.
  const cases=[...visible.matchAll(/<test-case\b([^>]*)>/gu)];
  if(!expectedTest||cases.length!==1)fail("unity_field_assertions_failed");
  const testAttrs=Object.fromEntries([...cases[0][1].matchAll(/([a-zA-Z]+)="([^"]*)"/gu)].map(v=>[v[1],v[2]]));
  if(testAttrs.fullname!==expectedTest||testAttrs.result!=="Passed")fail("unity_field_assertions_failed");
  return {result:"Passed",...count};
}
export function validateGuestMachine(machine,frame,mode){
  if(!machine||typeof machine!=="object"||Array.isArray(machine)||
    typeof machine.name!=="string"||!machine.name.trim()||
    machine.name!==machine.name.trim()||machine.name.length>255||
    machine.name.toLowerCase()===frame.hostName.toLowerCase()||
    machine.head!==frame.head||machine.mode!==mode)
    fail("guest_machine_identity_mismatch");
  return machine;
}
export function session(config,mode,frame,startupTimeoutMs=30000,
  {finishTimeoutMs=12000,stopTimeoutMs=3000,spawnGuest=spawn}={}){
  const child=spawnGuest("ssh",["-T","-o","BatchMode=yes","-o","StrictHostKeyChecking=yes",
    "-o","ConnectTimeout=15",config.ssh,"node",config.script],{
    shell:false,windowsHide:true,stdio:["pipe","pipe","pipe"],
  });
  let pending="",outputBytes=0,done=false,ready=false,machine=null;
  let finishStarted=false,finishExpired=false,finishTimer,stopTimer;
  let final; // undefined until a FINAL frame is received, including one containing JSON null.
  const events=new Set();
  let readyResolve,readyReject,exitResolve,exitReject;
  const readyPromise=new Promise((r,j)=>{readyResolve=r;readyReject=j;});
  const exitPromise=new Promise((r,j)=>{exitResolve=r;exitReject=j;});
  // Handle rejection synchronously even when startup fails before caller awaits close.
  exitPromise.catch(()=>{});
  const startup=setTimeout(()=>{
    child.kill();
    failAll(failObject("guest_ready_timeout"));
  },startupTimeoutMs);
  const clearWaits=()=>{
    clearTimeout(startup);
    clearTimeout(finishTimer);
    clearTimeout(stopTimer);
  };
  const failAll=e=>{
    clearWaits();
    if(!done){done=true;readyReject(e);exitReject(e);}
  };
  child.on("error",e=>{if(!finishExpired)failAll(failObject(e?.code??"ssh_spawn_failed"));});
  child.stdin.on("error",()=>{});
  child.stderr.resume(); // never write remote stderr to public evidence
  child.stdout.setEncoding("utf8");
  child.stdout.on("data",chunk=>{
    if(done||finishExpired)return;
    outputBytes+=Buffer.byteLength(chunk,"utf8");
    if(outputBytes>131072){child.kill();failAll(failObject("guest_output_limit"));return;}
    pending+=chunk;
    let index;
    while((index=pending.indexOf("\n"))!==-1){
      const line=pending.slice(0,index).trim();pending=pending.slice(index+1);
      if(line.startsWith("TF_FIELD_MACHINE ")){
        if(machine){child.kill();failAll(failObject("duplicate_guest_machine"));return;}
        try{
          machine=validateGuestMachine(JSON.parse(line.slice(17)),frame,mode);
        }catch{child.kill();failAll(failObject("guest_machine_identity_mismatch"));return;}
      }else if(line.startsWith("TF_FIELD_EVENT ")){
        if(final!==undefined){child.kill();failAll(failObject("guest_event_after_final"));return;}
        const name=line.slice(15);
        if(/^[a-z0-9-]+\.json$/u.test(name))events.add(name);
        if(machine&&events.has("peer-ready.json")&&!ready){
          ready=true;clearTimeout(startup);readyResolve();
        }
      }else if(line.startsWith("TF_FIELD_FINAL ")){
        if(final!==undefined){child.kill();failAll(failObject("duplicate_guest_final"));return;}
        try{final=JSON.parse(line.slice(15));}catch{final={complete:false,code:"invalid_guest_final"};}
        // If the Guest could not verify its source, no ready frame will
        // arrive. Relay only known source diagnostics from this startup path.
        if(!ready&&final?.complete===false&&
          ["source_head_unavailable","guest_source_dirty","guest_source_changed"].includes(final.code)){
          child.kill();failAll(failObject(final.code));return;
        }
      }
    }
  });
  child.on("close",code=>{
    clearWaits();
    if(done)return;
    if(finishExpired){failAll(failObject("guest_finish_timeout"));return;}
    done=true;
    if(!ready)readyReject(failObject("guest_exited_before_ready"));
    if(code!==0||final?.complete!==true)return exitReject(failObject(final?.code??"guest_peer_failed"));
    const unexpected="unexpected-unity-transform-during-peer-lock.json";
    const files=final.evidenceFiles;
    if(!machine||machine.head!==frame.head||final.mode!==mode||!Array.isArray(files)||
      !scenarios[mode].required.every(k=>events.has(k)&&files.includes(k))||
      events.has(unexpected)||files.includes(unexpected)){
      exitReject(failObject("guest_evidence_incomplete"));return;
    }
    exitResolve({name:machine.name,events:[...events].sort()});
  });
  child.stdin.write(JSON.stringify(frame)+"\n");
  return {ready:readyPromise,finish:()=>{
    if(finishStarted||done)return exitPromise;
    finishStarted=true;
    if(!child.stdin.destroyed)child.stdin.end();
    finishTimer=setTimeout(()=>{
      finishExpired=true;
      // If finish was called during startup, it now owns the outcome.
      clearTimeout(startup);
      stopTimer=setTimeout(()=>{
        failAll(failObject("guest_stop_unconfirmed"));
        // Stop waiting only on the owned SSH process and its local pipes.
        child.stdin.destroy(); child.stdout.destroy(); child.stderr.destroy();
        child.unref();
      },stopTimeoutMs);
      try{child.kill();}catch{/* Close can still arrive; otherwise report unconfirmed. */}
    },finishTimeoutMs);
    return exitPromise;
  },kill:()=>{if(!finishExpired)child.kill();},child};
}
function failObject(code){return Object.assign(new Error(code),{code});}
// Sending a termination signal does not confirm the Editor has exited.
export function waitForFieldUnityProcess(child,{runTimeoutMs=420000,stopTimeoutMs=12000}={}){
  return new Promise((resolve,reject)=>{
    let spawned=false,timedOut=false,settled=false,stopTimer;
    const finish=error=>{
      if(settled)return;
      settled=true;
      clearTimeout(runTimer);
      clearTimeout(stopTimer);
      if(error)reject(failObject(error));else resolve();
    };
    const runTimer=setTimeout(()=>{
      timedOut=true;
      stopTimer=setTimeout(()=>{
        // stdio is ignored; don't keep the runner alive for an Editor whose
        // exit the OS has not confirmed. Retrying still needs an owner check.
        child.unref();
        finish("unity_stop_unconfirmed");
      },stopTimeoutMs);
      try{child.kill();}catch{/* Wait for close or explicitly report that exit is unconfirmed. */}
    },runTimeoutMs);
    child.once("spawn",()=>{spawned=true;});
    child.on("error",error=>{
      if(!timedOut)finish(error?.code??"unity_spawn_failed");
    });
    child.once("close",code=>finish(timedOut?"unity_timeout":
      !spawned||code!==0?"unity_process_failed":null));
  });
}
async function runUnity(editor,mode,httpPort,token,dir){
  if(!fs.existsSync(editor))fail("unity_editor_missing");
  const scene=scenarios[mode],testResults=path.join(dir,"unity-"+mode+".xml"),
    logFile=path.join(dir,"unity-"+mode+".log");
  for(const file of [testResults,logFile])fs.rmSync(file,{force:true});
  const args=["-batchmode","-nographics","-projectPath",path.join(repoRoot,"unity-project"),
    "-runTests","-testPlatform","EditMode","-testFilter",scene.test,
    "-testResults",testResults,"-logFile",logFile,"-teamforgeFieldE2E"];
  const child=spawn(editor,args,{shell:false,windowsHide:true,
    env:{...process.env,
      TEAMFORGE_FIELD_SERVER_HTTP:"http://127.0.0.1:"+httpPort,
      TEAMFORGE_FIELD_AUTH_TOKEN:token},
    stdio:"ignore"});
  await waitForFieldUnityProcess(child);
  if(!fs.existsSync(testResults))fail("unity_result_file_missing");
  return readNunitResult(fs.readFileSync(testResults,"utf8"),scene.test);
}
async function runOne(config,mode,dir,id){
  const token=randomBytes(32).toString("base64url");
  const {createTeamForgeServer}=await import("../server/src/teamforge-server.mjs");
  const coordinator=createTeamForgeServer({host:"0.0.0.0",port:0,authToken:token});
  let guest;
  try{
    const bind=await coordinator.start();
    const frame={version:1,mode,head:id,hostName:hostname(),token,
      endpoint:"ws://"+config.ipv4+":"+bind.port+"/ws"};
    guest=session(config,mode,frame);
    await guest.ready;
    const unity=await runUnity(config.unity,mode,bind.port,token,dir);
    const evidence=await guest.finish();
    return {mode,status:"passed",unity,evidenceFiles:evidence.events,
      physicalGuestName:evidence.name,coordinatorPort:bind.port};
  }finally{
    if(guest){
      try{await guest.finish();}catch{guest.kill();}
    }
    await coordinator.stop();
  }
}
export async function gatherRealtimeFieldEvidence(config,dir,{sourceRoot=repoRoot,run=runOne}={}){
  const results=[],started=new Date().toISOString();
  let sourceHead=null,status="passed",error=null;
  try{
    sourceHead=inspectFieldSourceHead(sourceRoot,"host");
    const requirePinnedHead=()=>{
      // Unity can generate untracked package locks and settings under its
      // project. The manual idle-checkout requirement still applies.
      if(inspectFieldSourceHead(sourceRoot,"host",{allowUntracked:true})!==sourceHead)
        fail("host_source_changed");
    };
    for(const mode of Object.keys(scenarios)){
      requirePinnedHead();
      // Keep the pin in the Guest handshake and refuse to record a passing
      // lane unless HEAD and tracked files still match after child cleanup.
      const result=await run(config,mode,dir,sourceHead);
      requirePinnedHead();
      results.push(result);
    }
  }catch(e){status="failed";error=e?.code??"field_realtime_failed";}
  return {schemaVersion:1,scenario:"field-realtime-two-pc",
    sourceHead,status,startedAtUtc:started,endedAtUtc:new Date().toISOString(),
    hostSourceCheck:"clean-at-start-tracked-at-lane-boundaries",
    scope:"Host Windows Unity EditMode vs physical remote Node peer over authenticated LAN",
    fieldGateComplete:false,physicalGuestUnityEditor:false,packagedLauncher:false,
    results,error};
}
async function main(){
  if(process.platform!=="win32")fail("windows_host_required");
  const config=parseConfig(),root=path.join(repoRoot,"test-results","field-realtime");
  fs.mkdirSync(root,{recursive:true});
  const dir=path.join(root,new Date().toISOString().replace(/[-:.]/gu,"")+"-"+randomUUID());
  fs.mkdirSync(dir,{recursive:true});
  const summary=await gatherRealtimeFieldEvidence(config,dir);
  const {status,error}=summary;
  if(status!=="passed")process.exitCode=1;
  fs.writeFileSync(path.join(dir,"summary.json"),JSON.stringify(summary,null,2)+"\n");
  console.log("Two-PC Unity-vs-Node realtime E2E: "+status.toUpperCase());
  if(error)console.log("Stable failure: "+error);
  console.log("Local evidence: "+path.relative(repoRoot,dir));
}
if(process.argv[1]&&path.resolve(process.argv[1])===fileURLToPath(import.meta.url)){
  main().catch(e=>{console.error("Field harness startup failed: "+(e?.code??"startup_failed"));process.exitCode=1;});
}
