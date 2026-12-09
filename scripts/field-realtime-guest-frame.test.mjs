import test from "node:test";
import assert from "node:assert/strict";
import { PassThrough } from "node:stream";
import { hostname } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { execFileSync, spawn } from "node:child_process";
import { readGuestFrame, validateFieldFrame } from "./field-realtime-guest.mjs";

test("field identity rejects local Host name even when padded with whitespace",()=>{
  const localName="HOST-PC";
  const head="a".repeat(40);
  const frame={version:1,mode:"authority",head,hostName:"  host-pc  ",
    token:"A".repeat(48),endpoint:"ws://127.0.0.1:5077/ws"};
  assert.throws(()=>validateFieldFrame(frame,localName,head),
    {code:"field_peer_identity_mismatch"});
  assert.equal(validateFieldFrame({...frame,hostName:"GUEST-PC"},localName,head).mode,"authority");
});

function frameFromChunks(chunks, end=false){
  const input=new PassThrough();
  const result=readGuestFrame(input);
  for(const chunk of chunks)input.write(chunk);
  if(end)input.end();
  return result;
}

test("guest control frame accepts a bounded JSON line across chunks and CRLF",async()=>{
  assert.deepEqual(await frameFromChunks(['{"mode":"auth','ority"}\r','\n']),{mode:"authority"});
  const exactly4096=JSON.stringify({padding:"x".repeat(4096-'{"padding":""}'.length)});
  assert.equal(Buffer.byteLength(exactly4096),4096);
  assert.equal((await frameFromChunks([exactly4096+'\n'])).padding.length,4082);
});

test("guest rejects oversized unterminated input before EOF or newline",async()=>{
  await assert.rejects(frameFromChunks([Buffer.alloc(4096,0x41),Buffer.alloc(1,0x42)]),{code:"field_frame_too_large"});
  await assert.rejects(frameFromChunks([Buffer.alloc(5000,0x41)]),{code:"field_frame_too_large"});
});

test("guest rejects malformed UTF-8 inside a syntactically valid JSON frame",async()=>{
  const prefix=Buffer.from('{"mode":"');
  const suffix=Buffer.from('"}\n');
  await assert.rejects(frameFromChunks([Buffer.concat([prefix,Buffer.from([0xc3,0x28]),suffix])]),
    {code:"invalid_field_frame"});
});

test("guest rejects malformed, missing and bundled control frames",async()=>{
  await assert.rejects(frameFromChunks(['{broken}\n']),{code:"invalid_field_frame"});
  await assert.rejects(frameFromChunks([],true),{code:"field_frame_missing"});
  await assert.rejects(frameFromChunks(['{}\n{}\n']),{code:"multiple_guest_frames"});
});

// A field Host keeps the SSH stdin pipe open while waiting for the Guest.
// Rejecting a bad frame must also close that pipe so the Guest process exits.
test("oversized frame exits while SSH stdin is still open",async()=>{
  const moduleUrl=new URL("./field-realtime-guest.mjs",import.meta.url).href;
  const script=`import {readGuestFrame} from ${JSON.stringify(moduleUrl)};`
    +`readGuestFrame(process.stdin).catch(e=>{console.log(e.code);process.exitCode=1;});`;
  const child=spawn(process.execPath,["--input-type=module","-e",script],
    {stdio:["pipe","pipe","pipe"]});
  let output="";
  child.stdout.on("data",chunk=>{output+=chunk.toString();});
  const exited=new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>{child.kill();reject(new Error("guest_stdin_not_closed"));},2500);
    child.once("error",error=>{clearTimeout(timer);reject(error);});
    child.once("close",code=>{clearTimeout(timer);resolve(code);});
  });
  child.stdin.write(Buffer.alloc(4097,0x41)); // Deliberately do not end stdin.
  assert.equal(await exited,1);
  assert.match(output,/field_frame_too_large/u);
});

// A second SSH frame may arrive after the first newline in a later chunk.
// The Guest must retain its single-frame guard even after resolving the first line.
test("guest rejects extra bytes arriving after a valid first frame",async()=>{
  const input=new PassThrough();
  const failures=[];
  const first=readGuestFrame(input,{
    onUnexpectedData(error){failures.push(error.code);},
  });
  input.write('{"mode":"authority"}\n');
  assert.deepEqual(await first,{mode:"authority"});
  assert.deepEqual(failures,[]);
  input.write('{"mode"');
  input.write(':"contention"}\n');
  assert.deepEqual(failures,["multiple_guest_frames"]);
  assert.equal(input.destroyed,true);
});


// Exercise the real Guest launcher path. On Linux, only the Node platform
// gate is simulated; GitHub CI also runs this test on actual Windows Node.
test("Guest launcher fails closed for invalid identity with SSH stdin kept open",async()=>{
  const result=await runGuestChild({invalidIdentity:true});
  assert.equal(result.code,1,result.stderr);
  assert.match(result.stdout,/TF_FIELD_FINAL .*"code":"field_peer_identity_mismatch"/u);
});

test("Guest launcher rejects a second SSH chunk after starting the field peer",async()=>{
  const result=await runGuestChild({lateDuplicate:true});
  assert.equal(result.sentDuplicate,true,"a valid first frame must start the Guest: "+JSON.stringify(result));
  assert.equal(result.code,1,result.stderr);
  assert.match(result.stdout,/TF_FIELD_FINAL .*"code":"multiple_guest_frames"/u);
});

async function runGuestChild({invalidIdentity=false,lateDuplicate=false}={}){
  const repoRoot=path.resolve(path.dirname(fileURLToPath(import.meta.url)),"..");
  const head=execFileSync("git",["rev-parse","HEAD"],{
    cwd:repoRoot,encoding:"utf8",timeout:5000,
  }).trim();
  const payload={
    version:1,mode:"authority",head:invalidIdentity?"0".repeat(40):head,
    hostName:hostname()+"-other",token:"A".repeat(48),
    endpoint:"ws://127.0.0.1:5077/ws",
  };
  const moduleUrl=new URL("./field-realtime-guest.mjs",import.meta.url).href;
  const script=
    'const {runFieldGuest}=await import('+JSON.stringify(moduleUrl)+');'
    +'const nativePlatform=process.platform;'
    +'Object.defineProperty(process,"platform",{value:"win32"});'
    +'const pending=runFieldGuest(process.stdin,process.stdout,()=>new Promise(()=>{}));'
    +'Object.defineProperty(process,"platform",{value:nativePlatform});'
    +'await pending;';
  const child=spawn(process.execPath,["--input-type=module","-e",script],{
    cwd:repoRoot,stdio:["pipe","pipe","pipe"],windowsHide:true,
  });
  let stdout="",stderr="",sentDuplicate=false;
  child.stdout.on("data",chunk=>{
    stdout+=chunk.toString();
    if(lateDuplicate && !sentDuplicate && stdout.includes("TF_FIELD_MACHINE ")){
      sentDuplicate=true;
      child.stdin.write('{"unexpected":true}\n');
    }
  });
  child.stderr.on("data",chunk=>{stderr+=chunk.toString();});
  child.stdin.on("error",()=>{}); // An expected Guest exit may close SSH stdin.
  const code=await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>{
      child.kill("SIGKILL");
      reject(new Error("Guest should terminate even while SSH stdin remains open"));
    },15000);
    child.once("error",error=>{clearTimeout(timer);reject(error);});
    child.once("close",exitCode=>{clearTimeout(timer);resolve(exitCode);});
    child.stdin.write(JSON.stringify(payload)+"\n");
    // Do not end the host's SSH stdin, as in a real long-lived field session.
  });
  return {code,stdout,stderr,sentDuplicate};
}

test("field evidence rejects placeholder JSON instead of certifying physical success",async()=>{
  const {summarizeEvidence}=await import("./field-realtime-guest.mjs");
  const {mkdtempSync,writeFileSync,rmSync}=await import("node:fs");
  const {tmpdir}=await import("node:os");
  const dir=mkdtempSync(path.join(tmpdir(),"tf-evidence-negative-"));
  const names=["peer-ready.json","peer-saw-unity.json","peer-target.json",
    "peer-saw-unity-transform-before-takeover.json","peer-applied-transform.json",
    "peer-saw-unity-transform-after-takeover.json"];
  try{
    for(const name of names)writeFileSync(path.join(dir,name),"{}\n");
    assert.throws(()=>summarizeEvidence("authority",dir),{code:"peer_evidence_invalid"});
    writeFileSync(path.join(dir,names[0]),"not-json\n");
    assert.throws(()=>summarizeEvidence("authority",dir),{code:"peer_evidence_invalid"});
  }finally{rmSync(dir,{recursive:true,force:true});}
});

// Evidence must retain the producer's field types; placeholders with the right keys
// cannot certify a real two-PC run.
test("field evidence rejects wrong revision and timestamp types",async()=>{
  const {summarizeEvidence}=await import("./field-realtime-guest.mjs");
  const {mkdtempSync,writeFileSync,rmSync}=await import("node:fs");
  const {tmpdir}=await import("node:os");
  const dir=mkdtempSync(path.join(tmpdir(),"tf-evidence-types-"));
  const values={
    "peer-ready.json":{readyAt:new Date().toISOString(),userId:"peer",sessionId:"session"},
    "peer-target.json":{observedAt:new Date().toISOString(),sceneId:"scene",objectId:"object"},
    "peer-authoritative-transform.json":{observedAt:new Date().toISOString(),operationId:"op",serverRevision:1},
    "peer-release.json":{observedAt:new Date().toISOString(),serverRevision:1},
    "peer-saw-unity-recovery-transform.json":{observedAt:new Date().toISOString(),operationId:"op",serverRevision:2},
  };
  const save=()=>{for(const [name,value] of Object.entries(values))writeFileSync(path.join(dir,name),JSON.stringify(value));};
  try{
    save();assert.equal(summarizeEvidence("contention",dir).complete,true);
    for(const invalid of ["1",-1,1.5,Number.MAX_SAFE_INTEGER+1]){
      values["peer-release.json"].serverRevision=invalid;save();
      assert.throws(()=>summarizeEvidence("contention",dir),{code:"peer_evidence_invalid"});
    }
    values["peer-release.json"].serverRevision=1;
    for(const invalid of [1,"not-a-date","","2026-02-30T12:00:00.000Z","2026-11-26T24:00:00.000Z"]){
      values["peer-ready.json"].readyAt=invalid;save();
      assert.throws(()=>summarizeEvidence("contention",dir),{code:"peer_evidence_invalid"});
    }
  }finally{rmSync(dir,{recursive:true,force:true});}
});

test("field evidence checks authority and contention revision order across receipts",async()=>{
  const {summarizeEvidence}=await import("./field-realtime-guest.mjs");
  const {mkdtempSync,writeFileSync,rmSync}=await import("node:fs");
  const {tmpdir}=await import("node:os");
  const first="peer-saw-unity-transform-before-takeover.json";
  const applied="peer-applied-transform.json";
  const after="peer-saw-unity-transform-after-takeover.json";
  const contention="peer-authoritative-transform.json";
  const release="peer-release.json";
  const recovery="peer-saw-unity-recovery-transform.json";
  const stamp="2026-12-09T03:00:00.000Z";
  const event=(serverRevision)=>({observedAt:stamp,operationId:"test-op",serverRevision});
  const unity=(rev)=>({...event(rev),userId:"editor",sceneId:"scene",objectId:"object"});
  for(const [mode, ordered, inconsistent] of [
    ["authority", {[first]:unity(1),[applied]:event(3),[after]:unity(6)}, [[applied,1],[applied,7],[after,3]]],
    ["contention", {[contention]:event(2),[release]:event(2),[recovery]:event(3)}, [[release,1],[release,3],[recovery,1]]],
  ]){
    const dir=mkdtempSync(path.join(tmpdir(),"tf-evidence-order-"));
    const save=(name,value)=>writeFileSync(path.join(dir,name),JSON.stringify(value));
    try{
      save("peer-ready.json",{readyAt:stamp,userId:"peer",sessionId:"session"});
      save("peer-target.json",{observedAt:stamp,sceneId:"scene",objectId:"object"});
      if(mode==="authority")save("peer-saw-unity.json",{observedAt:stamp,userId:"editor"});
      for(const [name,value] of Object.entries(ordered))save(name,value);
      assert.equal(summarizeEvidence(mode,dir).complete,true);
      for(const [name,revision] of inconsistent){
        save(name,{...ordered[name],serverRevision:revision});
        assert.throws(()=>summarizeEvidence(mode,dir),{code:"peer_evidence_revision_order_invalid"});
        save(name,ordered[name]);
      }
      if(mode==="authority"){
        for(const name of [first,after]){
          for(const [key,value] of [["sceneId","other-scene"],["objectId","other-object"],["userId","other-editor"]]){
            save(name,{...ordered[name],[key]:value});
            assert.throws(()=>summarizeEvidence(mode,dir),{code:"peer_evidence_target_mismatch"});
            save(name,ordered[name]);
          }
        }
      }
    }finally{rmSync(dir,{recursive:true,force:true});}
  }
});
