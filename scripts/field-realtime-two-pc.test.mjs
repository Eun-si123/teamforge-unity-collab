import test from "node:test";
import assert from "node:assert/strict";
import { EventEmitter, once } from "node:events";
import { execFileSync, spawn } from "node:child_process";
import { mkdirSync, mkdtempSync, writeFileSync, rmSync } from "node:fs";
import { tmpdir, hostname } from "node:os";
import path from "node:path";
import { parseConfig, readNunitResult, validateGuestMachine, session, gatherRealtimeFieldEvidence, waitForFieldUnityProcess } from "./field-realtime-two-pc.mjs";
import { validateFieldFrame } from "./field-realtime-guest.mjs";

const head="a".repeat(40);
const config={
  TEAMFORGE_FIELD_GUEST_SSH:"field@guest-pc",
  TEAMFORGE_FIELD_HOST_IPV4:"192.168.1.5",
  TEAMFORGE_FIELD_GUEST_REALTIME_SCRIPT:"C:/TeamForge/scripts/field-realtime-guest.mjs",
  TEAMFORGE_FIELD_UNITY_EDITOR:"C:\\Program Files\\Unity\\Hub\\Editor\\6000.3.21f1\\Editor\\Unity.exe",
};
const ips={lan:[{family:"IPv4",address:"192.168.1.5",internal:false}]};
const frame={version:1,mode:"authority",head,hostName:"host-pc",
  token:"A".repeat(48),endpoint:"ws://192.168.1.5:5080/ws"};

test("Host lanes retain the starting commit and require unchanged tracked files", async t=>{
  for(const variant of ["clean","dirty-before","untracked-before","tracked-during","unity-output","commit-between","missing-checkout"]){
    await t.test(variant,async t=>{
      const repo=mkdtempSync(path.join(tmpdir(),"teamforge-field-source-"));
      t.after(()=>rmSync(repo,{recursive:true,force:true}));
      const git=(...args)=>execFileSync("git",["-C",repo,...args],{encoding:"utf8"}).trim();
      let original=null;
      if(variant!=="missing-checkout"){
        git("init","-q");
        git("config","user.name","TeamForge fixture");
        git("config","user.email","fixture@example.invalid");
        writeFileSync(path.join(repo,"source.txt"),"baseline");
        git("add","source.txt");
        git("commit","-qm","baseline");
        original=git("rev-parse","HEAD");
      }
      if(variant==="dirty-before")writeFileSync(path.join(repo,"source.txt"),"uncommitted");
      if(variant==="untracked-before")writeFileSync(path.join(repo,"unexpected.txt"),"uncommitted");
      const observed=[];
      const summary=await gatherRealtimeFieldEvidence(null,repo,{
        sourceRoot:repo,
        async run(_config,mode,_directory,sourceHead){
          observed.push({mode,sourceHead});
          if(variant==="tracked-during"&&mode==="contention")
            writeFileSync(path.join(repo,"source.txt"),"uncommitted");
          if(variant==="unity-output"&&mode==="authority"){
            const packages=path.join(repo,"unity-project","Packages");
            mkdirSync(packages,{recursive:true});
            writeFileSync(path.join(packages,"packages-lock.json"),"{}");
          }
          if(variant==="commit-between"&&mode==="authority"){
            writeFileSync(path.join(repo,"source.txt"),"changed");
            git("add","source.txt");
            git("commit","-qm","advanced");
            assert.notEqual(git("rev-parse","HEAD"),original);
          }
          return {mode,status:"passed"};
        },
      });
      assert.equal(summary.fieldGateComplete,false);
      assert.equal(summary.hostSourceCheck,"clean-at-start-tracked-at-lane-boundaries");
      if(["missing-checkout","dirty-before","untracked-before"].includes(variant)){
        assert.equal(summary.status,"failed");
        assert.equal(summary.error,variant==="missing-checkout"?"source_head_unavailable":"host_source_dirty");
        assert.equal(summary.sourceHead,null);
        assert.deepEqual(observed,[]);
        assert.deepEqual(summary.results,[]);
        return;
      }
      assert.equal(summary.sourceHead,original);
      const authority={mode:"authority",sourceHead:original};
      const contention={mode:"contention",sourceHead:original};
      if(variant==="clean"||variant==="unity-output"){
        assert.equal(summary.status,"passed");
        assert.equal(summary.error,null);
        assert.deepEqual(observed,[authority,contention]);
        assert.deepEqual(summary.results.map(r=>r.mode),["authority","contention"]);
      }else{
        assert.equal(summary.status,"failed");
        assert.equal(summary.error,variant==="commit-between"?"host_source_changed":"host_source_dirty");
        assert.deepEqual(observed,variant==="commit-between"?[authority]:[authority,contention]);
        assert.deepEqual(summary.results.map(r=>r.mode),variant==="commit-between"?[]:["authority"]);
      }
    });
  }
});

test("Unity timeout requests stop but waits for its own Editor to close",async t=>{
  t.mock.timers.enable({apis:["setTimeout"]});
  const child=new EventEmitter();
  let killed=0,settled=false;
  child.kill=()=>{killed++;return true;};
  const pending=waitForFieldUnityProcess(child,{runTimeoutMs:10,stopTimeoutMs:20});
  pending.catch(()=>{settled=true;});
  child.emit("spawn");
  t.mock.timers.tick(10);
  await Promise.resolve();
  assert.equal(killed,1);
  assert.equal(settled,false,"a kill request is not a confirmed stop");
  child.emit("close",0);
  await assert.rejects(pending,{code:"unity_timeout"});
  assert.equal(settled,true);
});

test("Unity cleanup without close is bounded and reported as unconfirmed",async t=>{
  t.mock.timers.enable({apis:["setTimeout"]});
  for(const kill of [()=>true,()=>false,()=>{throw Error("cannot send stop");}]){
    const child=new EventEmitter();
    let unref=0;
    child.kill=kill;
    child.unref=()=>{unref++;};
    const pending=waitForFieldUnityProcess(child,{runTimeoutMs:10,stopTimeoutMs:20});
    child.emit("spawn");
    t.mock.timers.tick(10);
    child.emit("error",Object.assign(Error("could not stop"),{code:"EPERM"}));
    t.mock.timers.tick(20);
    await assert.rejects(pending,{code:"unity_stop_unconfirmed"});
    assert.equal(unref,1);
  }
});

test("Unity wait keeps ordinary success and spawn or exit failure distinct",async()=>{
  for(const [action,code] of [
    [child=>{child.emit("spawn");child.emit("close",0);},null],
    [child=>{child.emit("spawn");child.emit("close",1);},"unity_process_failed"],
    [child=>child.emit("close",0),"unity_process_failed"],
    [child=>child.emit("error",{code:"ENOENT"}),"ENOENT"],
  ]){
    const child=new EventEmitter();
    child.kill=()=>assert.fail("no termination on completed launch");
    const pending=waitForFieldUnityProcess(child);
    action(child);
    if(code)await assert.rejects(pending,{code});else await pending;
  }
});

test("a real timed-out child is closed before the field wait returns",async()=>{
  const child=spawn(process.execPath,["-e","setInterval(()=>{},1000)"],{stdio:"ignore",windowsHide:true});
  let closed=false;
  child.once("close",()=>{closed=true;});
  try{
    await assert.rejects(waitForFieldUnityProcess(child,{runTimeoutMs:200,stopTimeoutMs:3000}),{code:"unity_timeout"});
    assert.equal(closed,true);
  }finally{if(!closed)child.kill();}
});

test("realtime harness rejects missing values, shell injection and invalid networks",()=>{
  assert.throws(()=>parseConfig({},ips),{code:"field_environment_missing"});
  assert.deepEqual(parseConfig(config,ips),{
    ssh:config.TEAMFORGE_FIELD_GUEST_SSH,ipv4:"192.168.1.5",
    script:config.TEAMFORGE_FIELD_GUEST_REALTIME_SCRIPT,
    unity:config.TEAMFORGE_FIELD_UNITY_EDITOR,
  });
  assert.throws(()=>parseConfig({...config,TEAMFORGE_FIELD_GUEST_SSH:"user@pc && whoami"},ips),{code:"invalid_ssh_target"});
  assert.throws(()=>parseConfig({...config,TEAMFORGE_FIELD_GUEST_REALTIME_SCRIPT:"C:/../hack.mjs"},ips),{code:"invalid_guest_script"});
  assert.throws(()=>parseConfig({...config,TEAMFORGE_FIELD_HOST_IPV4:"192.168.1."},ips),{code:"invalid_host_ipv4"});
  assert.throws(()=>parseConfig({...config,TEAMFORGE_FIELD_HOST_IPV4:"192.168.1.99"},ips),{code:"host_ipv4_not_local"});
  assert.throws(()=>parseConfig({...config,TEAMFORGE_FIELD_UNITY_EDITOR:"C:\\temp\\cmd.exe"},ips),{code:"invalid_unity_editor"});
});

test("Host rejects missing or malformed physical Guest machine identity",()=>{
  const expected={head,hostName:"host-pc"};
  const valid={name:"guest-pc",head,mode:"authority"};
  assert.equal(validateGuestMachine(valid,expected,"authority").name,"guest-pc");
  for(const name of [undefined,null,"","  ","host-pc","HOST-PC"," guest-pc ",42,"a".repeat(256)]){
    assert.throws(()=>validateGuestMachine({...valid,name},expected,"authority"),
      {code:"guest_machine_identity_mismatch"});
  }
  for(const value of [null,[],"guest-pc",{...valid,head:"b".repeat(40)},
    {...valid,mode:"contention"}]){
    assert.throws(()=>validateGuestMachine(value,expected,"authority"),
      {code:"guest_machine_identity_mismatch"});
  }
});

test("guest rejects fake peer identity, bad endpoints and unsupported scenarios",()=>{
  assert.equal(validateFieldFrame(frame,"guest-pc",head).mode,"authority");
  assert.throws(()=>validateFieldFrame({...frame,head:"b".repeat(40)},"guest-pc",head),{code:"field_peer_identity_mismatch"});
  assert.throws(()=>validateFieldFrame({...frame,hostName:"guest-pc"},"guest-pc",head),{code:"field_peer_identity_mismatch"});
  assert.throws(()=>validateFieldFrame({...frame,mode:"dangerous"},"guest-pc",head),{code:"field_peer_identity_mismatch"});
  assert.throws(()=>validateFieldFrame({...frame,token:"short"},"guest-pc",head),{code:"field_peer_identity_mismatch"});
  assert.throws(()=>validateFieldFrame({...frame,endpoint:"ws://127.0.0.1:5080/ws?token=x"},"guest-pc",head),{code:"invalid_realtime_endpoint"});
  assert.throws(()=>validateFieldFrame({...frame,endpoint:"wss://example.org/ws"},"guest-pc",head),{code:"invalid_realtime_endpoint"});
  assert.throws(()=>validateFieldFrame({...frame,endpoint:"ws://192.168.1.5:5080/other"},"guest-pc",head),{code:"invalid_realtime_endpoint"});
});

test("Unity result requires the exact selected test to pass, not merely one unrelated test",()=>{
  const selected="EunSung.TeamForge.Tests.TeamForgeRealServerE2ETests.RealServer_RealObjectLockHandoffAndTransformAuthorityRoundTrip";
  const ok='<test-run result="Passed" total="1" passed="1" failed="0" skipped="0" inconclusive="0">'
    +'<test-suite><test-case fullname="'+selected+'" result="Passed" /></test-suite></test-run>';
  assert.equal(readNunitResult(ok,selected).passed,1);
  // Unity emits this real output shape even for a successful single test.
  const output = "<output><![CDATA[Ordinary Unity editor log.]]></output>";
  assert.equal(readNunitResult(ok.replace("</test-suite>",output+"</test-suite>"),selected).passed,1);
  const split = "<output><![CDATA[line with ]]]]><![CDATA[> character]]></output>";
  assert.equal(readNunitResult(ok.replace("</test-suite>",split+"</test-suite>"),selected).passed,1);
  assert.throws(()=>readNunitResult(ok.replace("</test-suite>",
    "<output><![CDATA[unfinished output</output></test-suite>"),selected),{code:"unity_test_result_invalid"});
  assert.throws(()=>readNunitResult(ok.replace("</test-suite>",
    "<output><![CDATA[closed section]]>missing output close</test-suite>"),selected),{code:"unity_test_result_invalid"});
  const noCase=ok.replace(/<test-case[^>]*\/>/u,"");
  const structuredOutput="<output><![CDATA[<message>Test was not run</message>]]></output>";
  assert.throws(()=>readNunitResult(noCase.replace("</test-suite>",structuredOutput+"</test-suite>"),selected),
    {code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok,selected+"Other"),{code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok.replace('fullname="'+selected+'"','fullname="Other.Test"'),selected),{code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok.replace('result="Passed" />','result="Skipped" />'),selected),{code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok.replace(/<test-case[^>]*\/>/u,""),selected),{code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok.replace("</test-suite>",'<test-case fullname="'+selected+'" result="Passed" /></test-suite>'),selected),{code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok.replace('total="1" passed="1"','total="0" passed="0"'),selected),{code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok.replace('skipped="0"','skipped="1"'),selected),{code:"unity_field_assertions_failed"});
  assert.throws(()=>readNunitResult(ok.replace('passed="1"','passed="0"'),selected),{code:"unity_field_assertions_failed"});
  const forged='<test-run result="Passed" total="1" passed="1" failed="0" skipped="0" inconclusive="0">'
    +'<!-- <test-case fullname="'+selected+'" result="Passed" /> -->'
    +'</test-run>';
  assert.throws(()=>readNunitResult(forged,selected),{code:"unity_test_result_invalid"});
  assert.throws(()=>readNunitResult(forged.replace('<!-- ','<![CDATA[').replace(' -->',']]>'),selected),
    {code:"unity_test_result_invalid"});
  assert.throws(()=>readNunitResult(ok+"<!-- invalid",selected),{code:"unity_test_result_invalid"});
  assert.throws(()=>readNunitResult(ok+"--!>",selected),{code:"unity_test_result_invalid"});
  assert.throws(()=>readNunitResult('<!DOCTYPE test-run>'+ok,selected),{code:"unity_test_result_invalid"});
  assert.throws(()=>readNunitResult('<test-results></test-results>',selected),{code:"unity_test_result_missing"});
});

test("Host preserves Guest revision order outcomes through the local SSH adapter",{
  skip:process.platform==="win32"?"POSIX fake SSH transport":false,
},async()=>{
  const sourceHead=execFileSync("git",["rev-parse","HEAD"],{encoding:"utf8"}).trim();
  const moduleUrl=new URL("./field-realtime-guest.mjs",import.meta.url).href;
  const stamp="2026-12-09T03:00:00.000Z";
  const event=serverRevision=>({observedAt:stamp,operationId:`dry-fixture-${serverRevision}`,serverRevision});
  const unity=serverRevision=>({...event(serverRevision),userId:"unity",sceneId:"scene",objectId:"object"});
  const records={
   authority:{"peer-ready.json":{readyAt:stamp,userId:"peer",sessionId:"session"},
   "peer-target.json":{observedAt:stamp,sceneId:"scene",objectId:"object"},
   "peer-saw-unity.json":{observedAt:stamp,userId:"unity"},
   "peer-saw-unity-transform-before-takeover.json":unity(1),
   "peer-applied-transform.json":event(3),
   "peer-saw-unity-transform-after-takeover.json":unity(6)},
   contention:{"peer-ready.json":{readyAt:stamp,userId:"peer",sessionId:"session"},
   "peer-target.json":{observedAt:stamp,sceneId:"scene",objectId:"object"},
   "peer-authoritative-transform.json":event(2),
   "peer-release.json":{observedAt:stamp,serverRevision:2},
   "peer-saw-unity-recovery-transform.json":event(4)}
  };
  const root=mkdtempSync(path.join(tmpdir(),"tf-field-stitched-"));
  const inherited = Object.fromEntries(["PATH", "TF_NODE_BIN", "TF_GUEST_SCRIPT"]
    .map(key => [key, process.env[key]]));
  try{
   const guestFile=path.join(root,"actual-adapter.mjs");
   writeFileSync(path.join(root,"ssh"),'#!/bin/sh\nexec "$TF_NODE_BIN" "$TF_GUEST_SCRIPT"\n',{mode:0o700});
   process.env.PATH = [root, inherited.PATH].filter(Boolean).join(path.delimiter);
   process.env.TF_NODE_BIN=process.execPath;
   process.env.TF_GUEST_SCRIPT=guestFile;
   for(const mode of ["authority","contention"]){
    const finalName=Object.keys(records[mode]).at(-1);
    for(const invalid of ["", "peer_evidence_revision_order_invalid", "peer_evidence_operation_reused",
      ...(mode==="authority"?["peer_evidence_target_mismatch"]:[])]){
     const fixture=structuredClone(records[mode]);
     if(invalid==="peer_evidence_revision_order_invalid")fixture[finalName].serverRevision=1;
     if(invalid==="peer_evidence_operation_reused")
       fixture[finalName].operationId=Object.values(fixture).find(value=>value.operationId).operationId;
     if(invalid==="peer_evidence_target_mismatch")fixture[finalName].objectId="other-object";
     writeFileSync(guestFile,
      'import fs from "node:fs";import path from "node:path";'
      +'import {runFieldGuest} from '+JSON.stringify(moduleUrl)+';'
      +'const native=process.platform;Object.defineProperty(process,"platform",{value:"win32"});'
      +'const promise=runFieldGuest(process.stdin,process.stdout,async ()=>{'
      +'for(const [name,data] of Object.entries('+JSON.stringify(fixture)+')){'
      +'fs.writeFileSync(path.join(process.env.TEAMFORGE_CI_EVIDENCE_DIR,name),JSON.stringify(data));'
      +'console.log("TF_FIELD_EVENT "+name);}'
      +'});Object.defineProperty(process,"platform",{value:native});await promise;');
     const s=session({ssh:"fixture@localhost",script:"fixture"},mode,{
      version:1,mode,head:sourceHead,hostName:hostname()+"-synthetic-host",
      token:"A".repeat(48),endpoint:"ws://127.0.0.1:5077/ws"
     },5000);
     try{
      await s.ready;
      if(invalid){
       await assert.rejects(s.finish(),{code:invalid});
       assert.equal(s.child.exitCode,1);
      }else{
       assert.deepEqual((await s.finish()).events,Object.keys(fixture).sort());
       assert.equal(s.child.exitCode,0);
      }
     } finally {
      if (s.child.exitCode === null && s.child.signalCode === null) {
       const closed = once(s.child, "close");
       s.kill();
       await closed;
      }
     }
    }
   }
  }finally{
   for (const [key, value] of Object.entries(inherited)) {
    if (value === undefined) delete process.env[key];
    else process.env[key] = value;
   }
   rmSync(root,{recursive:true,force:true});
  }
});
