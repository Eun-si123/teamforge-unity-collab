import test from "node:test";
import assert from "node:assert/strict";
import { PassThrough } from "node:stream";
import { hostname, tmpdir } from "node:os";
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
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

test("Guest launcher rejects tracked, staged, and untracked source edits before peer startup",async(t)=>{
  for(const state of ["dirty","staged","untracked","unavailable"]){
    await t.test(state,async()=>{
      const result=await runGuestChild({state});
      assert.equal(result.code,1,result.stderr);
      assert.doesNotMatch(result.stdout,/TF_FIELD_MACHINE /u);
      const code=state==="unavailable"?"source_head_unavailable":"guest_source_dirty";
      assert.match(result.stdout,new RegExp('"code":"'+code+'"',"u"));
    });
  }
});

test("Guest launcher refuses to certify source changed during peer execution",async(t)=>{
  for(const state of ["same","dirty","changed"]){
    await t.test(state,async()=>{
      const result=await runGuestChild({stateAfterStartup:state});
      assert.match(result.stdout,/TF_FIELD_MACHINE /u);
      assert.equal(result.code,state==="same"?0:1,result.stderr);
      if(state==="same")assert.match(result.stdout,/TF_FIELD_FINAL .*"complete":true/u);
      else assert.match(result.stdout,new RegExp('"code":"guest_source_'+state+'"',"u"));
    });
  }
});

async function runGuestChild({invalidIdentity=false,lateDuplicate=false,state="clean",
  stateAfterStartup=""}={}){
  const root=mkdtempSync(path.join(tmpdir(),"tf-guest-source-"));
  const git=(...args)=>execFileSync("git",["-c","user.name=Fixture","-c","user.email=fixture@example.invalid",
    "-c","commit.gpgsign=false","-c","core.hooksPath=.git/no-fixture-hooks",...args],
    {cwd:root,encoding:"utf8",timeout:5000,windowsHide:true});
  try{
    mkdirSync(path.join(root,"scripts"));
    const guest=path.join(root,"scripts","field-realtime-guest.mjs");
    copyFileSync(fileURLToPath(new URL("./field-realtime-guest.mjs",import.meta.url)),guest);
    copyFileSync(fileURLToPath(new URL("./field-guest-source.mjs",import.meta.url)),
      path.join(root,"scripts","field-guest-source.mjs"));
    const sample=path.join(root,"sample.txt");
    writeFileSync(sample,"original");
    git("init","-q","--object-format=sha1"); git("add","."); git("commit","-qm","fixture");
    const head=git("rev-parse","HEAD").trim();
    if(state==="dirty"||state==="staged"){
      writeFileSync(sample,"changed");
      if(state==="staged")git("add","sample.txt");
    }else if(state==="untracked")writeFileSync(path.join(root,"untracked.txt"),"changed");
    else if(state==="unavailable")rmSync(path.join(root,".git"),{recursive:true,force:true});
    const payload={
      version:1,mode:"authority",head:invalidIdentity?"0".repeat(40):head,
      hostName:hostname()+"-other",token:"A".repeat(48),
      endpoint:"ws://127.0.0.1:5077/ws",
    };
    // The synthetic peer gives the adapter valid-format completion evidence.
    // No production transfer, SSH, or Unity Editor is used in this fixture.
    const script='import fs from "node:fs";import path from "node:path";'
      +'const {runFieldGuest}=await import('+JSON.stringify(pathToFileURL(guest).href)+');'
      +'const nativePlatform=process.platform;'
      +'Object.defineProperty(process,"platform",{value:"win32"});'
      +'const pending=runFieldGuest(process.stdin,process.stdout,()=>{'
        +'const fields={readyAt:new Date().toISOString(), observedAt:new Date().toISOString(),'
        +'userId:"fixture",sessionId:"fixture",sceneId:"fixture",objectId:"fixture",operationId:"fixture",serverRevision:1};'
        +'for(const name of ["peer-ready.json","peer-saw-unity.json","peer-target.json",'
        +'"peer-saw-unity-transform-before-takeover.json","peer-applied-transform.json",'
        +'"peer-saw-unity-transform-after-takeover.json"])'
        +'fs.writeFileSync(path.join(process.env.TEAMFORGE_CI_EVIDENCE_DIR,name),JSON.stringify({...fields,operationId:"fixture-"+name,'
        +'serverRevision:name.includes("after-takeover")?3:name==="peer-applied-transform.json"?2:1}));'
        +'return new Promise(()=>{});});'
      +'Object.defineProperty(process,"platform",{value:nativePlatform});'
      +'await pending;';
    const child=spawn(process.execPath,["--input-type=module","-e",script],{
      cwd:root,stdio:["pipe","pipe","pipe"],windowsHide:true,
    });
    let stdout="",stderr="",sentDuplicate=false,handledStartup=false;
    child.stdin.on("error",()=>{});
    child.stderr.on("data",chunk=>{stderr+=chunk.toString();});
    const code=await new Promise((resolve,reject)=>{
      const timer=setTimeout(()=>{
        child.kill("SIGKILL");
        reject(new Error("Guest did not exit: "+stderr));
      },15000);
      child.once("error",error=>{clearTimeout(timer);reject(error);});
      child.once("close",exitCode=>{clearTimeout(timer);resolve(exitCode);});
      child.stdout.on("data",chunk=>{
        stdout+=chunk.toString();
        if(handledStartup||!stdout.includes("TF_FIELD_MACHINE "))return;
        handledStartup=true;
        try{
          if(lateDuplicate){
            sentDuplicate=true;
            child.stdin.write('{"unexpected":true}\n');
          }else if(stateAfterStartup){
            if(stateAfterStartup!=="same")writeFileSync(sample,"changed during execution");
            if(stateAfterStartup==="changed"){git("add","sample.txt");git("commit","-qm","new source");}
            child.stdin.end();
          }
        }catch(error){child.kill();clearTimeout(timer);reject(error);}
      });
      child.stdin.write(JSON.stringify(payload)+"\n");
      // Keep SSH stdin open until the test observes the relevant startup state.
    });
    return {code,stdout,stderr,sentDuplicate};
  }finally{
    // Windows can briefly hold the fresh Git fixture after the child has closed.
    // Retry only removal of this owned test directory; a persistent error still fails.
    rmSync(root,{recursive:true,force:true,maxRetries:4,retryDelay:100});
  }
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
    "peer-authoritative-transform.json":{observedAt:new Date().toISOString(),operationId:"original-op",serverRevision:1},
    "peer-release.json":{observedAt:new Date().toISOString(),serverRevision:1},
    "peer-saw-unity-recovery-transform.json":{observedAt:new Date().toISOString(),operationId:"recovery-op",serverRevision:2},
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
  const event=(serverRevision)=>({observedAt:stamp,operationId:`test-op-${serverRevision}`,serverRevision});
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
      const transformNames=mode==="authority"?[first,applied,after]:[contention,recovery];
      for(const name of transformNames.slice(1)){
        save(name,{...ordered[name],operationId:` ${ordered[transformNames[0]].operationId} `});
        assert.throws(()=>summarizeEvidence(mode,dir),{code:"peer_evidence_operation_reused"});
        save(name,ordered[name]);
      }
      assert.equal(summarizeEvidence(mode,dir).complete,true);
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
