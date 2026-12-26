import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { createHash } from "node:crypto";
import test from "node:test";
import { WindowsPrivateStorageClient } from "../src/windows-private-storage-client.mjs";
import { assertSeparateWindowsCheckpointRoot, openWindowsHostCheckpointSlot, validateWindowsCheckpointSlotId, windowsPrivateSuccessorReviewBinding } from "../src/windows-private-checkpoint-slot.mjs";
import { createWindowsPrivateCheckpointStore } from "../src/windows-private-checkpoint-store.mjs";
import { verifyPrivateCheckpointContent } from "../src/private-checkpoint-content.mjs";

// A disposable real child verifies the transport on any OS. The real
// Windows helper executable gets an independent cross-runtime test in the
// Launcher Windows lane; this fixture is not native storage evidence.
const fixture = String.raw`
const mode=process.argv[1]; let pending=Buffer.alloc(0); let bytes=Buffer.from("B"), sealed=false, locked=false, chunks=new Map(), intents=new Map();
function frame(value){const body=Buffer.from(JSON.stringify(value));const header=Buffer.alloc(4);header.writeInt32LE(body.length);process.stdout.write(header);process.stdout.write(body);}
process.stdin.on("data", chunk=>{
 pending=Buffer.concat([pending,chunk]);
 while(pending.length>=4){
   const size=pending.readInt32LE(0); if(pending.length<size+4)return;
   const q=JSON.parse(pending.subarray(4,size+4)); pending=pending.subarray(size+4);
   if(mode==="hang")continue;
   if(mode==="oversize"){const h=Buffer.alloc(4);h.writeInt32LE(24*1024*1024+1);process.stdout.write(h);continue;}
   if(mode==="truncated"){const h=Buffer.alloc(4);h.writeInt32LE(100);process.stdout.write(h);process.exit(4);}
   if(mode==="wrong-id"){frame({v:1,id:q.id+1,ok:true,result:{state:"bound"}});continue;}
   if(q.op==="createDirectory"&&q.path==="refuse"){frame({v:1,id:q.id,ok:false,error:"private_storage_refused"});continue;}
   let result;
   switch(q.op){
    case "bind":result={state:"bound"};break;
    case "bindAppRoot":
    case "bindExistingAppRoot":
     if(Object.keys(q).length!==3)process.exit(6);
     result={state:"bound",root:mode==="bad-app-root"?"C:\\private\\..\\TeamForgePrivateCheckpoints":"C:\\Users\\fixture\\TeamForgePrivateCheckpoints",created:q.op==="bindAppRoot"||mode==="bad-inspect"};break;
    case "bindManagedGeneration":
     if(Object.keys(q).length!==6)process.exit(6);
     result={state:"bound",root:q.managedRoot+"\\.teamforge-coordinator\\generations\\"+(mode==="bad-generation-root"?"other":q.descriptorHash),created:q.create};break;
    case "inspectZeroWalGeneration":
     if(Object.keys(q).length!==6||typeof q.successor!=="boolean")process.exit(6);
     result={state:"observed",rootToken:"a".repeat(64),databaseToken:"b".repeat(64),databaseLength:4096,
       walToken:mode==="bad-zero-wal"?null:"c".repeat(64),shmToken:"d".repeat(64)};break;
    case "bindManagedRoute":
     if(Object.keys(q).length!==7)process.exit(6);
     result={state:q.mode==="absent"?"absent":"bound",root:q.managedRoot+"\\.teamforge-coordinator\\generation-routes\\"+q.projectUuid+"\\"+(mode==="bad-route-root"?"other":q.descriptorHash),created:q.mode==="create"||mode==="bad-route-inspect"};break;
    case "replaceReviewedPointer":
    case "replaceReviewedSource":
    case "validateReviewedPointer":
    case "validateReviewedSource":
     if(Object.keys(q).length!==(q.op.endsWith("Pointer")?7:6))process.exit(6);
     result={state:q.op.startsWith("validate")?"validated":"replaced",sha256:mode==="wrong-replacement-hash"?"0".repeat(64):require("node:crypto").createHash("sha256").update(Buffer.from(q.data,"base64")).digest("hex")};break;
    case "bindVerifiedRoot":
     if(q.volume!=="c0ffee00"||q.index!=="0000000000001234") {frame({v:1,id:q.id,ok:false,error:"private_storage_refused"});continue;}
     result={state:"bound"};break;
    case "inspectDirectory":
    case "ensureDirectory":
     result={state:"directory",volume:mode==="bad-identity"?12345678:"c0ffee00",index:"0000000000001234",created:q.op==="ensureDirectory"};break;
    case "acquirePrepareLease":
     if(Object.keys(q).length!==3)process.exit(6);
     if(locked){frame({v:1,id:q.id,ok:false,error:"private_storage_refused"});continue;}
     locked=true;result={state:"acquired"};break;
    case "readCheckpointRecord":
     result=intents.has(q.record)?{state:"read",data:intents.get(q.record)}:{state:"missing",data:mode==="bad-missing"?"QQ==":""};break;
    case "writePrepareIntent":intents.set("stage",q.data);result={state:"staged"};break;
    case "sealPrepareIntent":intents.set("intent",q.data);result={state:"sealed"};break;
    case "reserveGenerationScratch":
     if(intents.has(q.path)){frame({v:1,id:q.id,ok:false,error:"private_storage_refused"});continue;}
     intents.set(q.path,"");result={state:"reserved"};break;
    case "sealGeneration":
     if(!locked || (intents.has("generation") && (!q.recover || intents.get("generation")!==q.data))){
       frame({v:1,id:q.id,ok:false,error:"private_storage_refused"});continue;
     }
     result={state:intents.has("generation")?"alreadySealed":"sealed"};intents.set("generation",q.data);break;
    case "createDirectory":result={state:"created"};break;
    case "putChunk":{
      const exists=chunks.has(q.hash);chunks.set(q.hash,q.data);
      result={state:exists?"alreadyStored":"stored"};break;
    }
    case "readChunk":result={state:"read",data:mode==="bad-chunk"?Buffer.from("wrong").toString("base64"):chunks.get(q.hash)};break;
    case "writeStage":bytes=Buffer.from(q.data,"base64");result={state:"staged"};break;
    case "seal":result={state:sealed?"alreadySealed":"sealed"};sealed=true;break;
    case "read":result={state:"read",data:mode==="bad-base64"?"YQ":bytes.toString("base64")};break;
    default:process.exit(5);
   }
   frame({v:1,id:q.id,ok:true,result});
 }
});
`;
function child(t, mode, timeoutMilliseconds = 4000) {
  const process = spawn(globalThis.process.execPath, ["-e", fixture, mode], { stdio: ["pipe","pipe","ignore"] });
  const client = new WindowsPrivateStorageClient(process, {timeoutMilliseconds});
  t.after(async () => {
    await client.close().catch(() => {});
    if (process.exitCode === null && process.signalCode === null) {
      const exited = once(process,"exit"); process.kill(); await exited;
    }
  });
  return {client,process};
}
test("private storage pipe correlates real child frames, roundtrips bytes and refuses without losing the connection", async t => {
  const {client}=child(t,"normal");
  await assert.rejects(client.read("x",16),{ code:"private_storage_not_bound" });
  assert.equal(await client.bind("C:\\private"),"bound");
  assert.equal(await client.createDirectory("work"),"created");
  await assert.rejects(client.createDirectory("refuse"),{code:"private_storage_refused"});
  await assert.rejects(client.createDirectory("..\\escape"),{code:"private_storage_invalid_path"});
  const bytes=Buffer.from("exact-B");
  assert.equal(await client.writeStage("work\\.candidate-X.tmp",bytes),"staged");
  assert.deepEqual(await client.read("work\\.candidate-X.tmp",1024),bytes);
  assert.equal(await client.seal("work\\.candidate-X.tmp",bytes),"sealed");
  assert.equal(await client.seal("work\\.candidate-X.tmp",bytes,{recover:true}),"alreadySealed");
  await client.close();
});
for (const [mode,code] of [["wrong-id","private_storage_invalid_reply"],["oversize","private_storage_invalid_reply"],["truncated","private_storage_truncated_reply"],["hang","private_storage_timeout"]]) {
  test(`private storage pipe terminates on ${mode}`, async t => {
    const {client,process}=child(t,mode,mode==="hang"?150:4000);
    await assert.rejects(client.bind("C:\\private"),{code});
    await client.close();
    assert.ok(process.exitCode!==null||process.signalCode!==null);
  });
}
test("private storage pipe refuses noncanonical helper base64", async t => {
  const {client}=child(t,"bad-base64");
  await client.bind("C:\\private");
  await assert.rejects(client.read("x",16),{code:"private_storage_invalid_reply"});
  await assert.rejects(client.createDirectory("future"),{code:"private_storage_unavailable"});
});

test("app-root binding asks helper to select path; refuses noncanonical reply",async t=>{
  const ok=child(t,"normal").client;
  assert.deepEqual(await ok.bindAppRoot(),{root:"C:\\Users\\fixture\\TeamForgePrivateCheckpoints",created:true});
  assert.equal(await ok.createDirectory("work"),"created");
  await assert.rejects(ok.bindAppRoot(),{code:"private_storage_invalid_root"});
  const existing=child(t,"normal").client;
  assert.deepEqual(await existing.bindAppRoot({create:false}),{root:"C:\\Users\\fixture\\TeamForgePrivateCheckpoints",created:false});
  const malformed=child(t,"bad-inspect").client;
  await assert.rejects(malformed.bindAppRoot({create:false}),{code:"private_storage_invalid_reply"});
  const bad=child(t,"bad-app-root").client;
  await assert.rejects(bad.bindAppRoot(),{code:"private_storage_invalid_reply"});
  await assert.rejects(bad.createDirectory("work"),{code:"private_storage_not_bound"});
});

test("directory identity and verified bind are exact; malformed ID fails closed",async t=>{
  const {client}=child(t,"normal");
  const expected={volume:"c0ffee00",index:"0000000000001234"};
  await assert.rejects(client.bindVerifiedRoot("C:\\private",{volume:12345678,index:expected.index}),{code:"private_storage_invalid_identity"});
  await assert.rejects(client.bindVerifiedRoot("C:\\private",{...expected,index:"0000000000000001"}),{code:"private_storage_refused"});
  assert.equal(await client.bindVerifiedRoot("C:\\private",expected),"bound");
  assert.deepEqual(await client.inspectDirectory("slot"),{...expected,created:false});
  assert.deepEqual(await client.ensureDirectory("slot"),{...expected,created:true});
  const bad=child(t,"bad-identity").client;
  await bad.bind("C:\\private");
  await assert.rejects(bad.ensureDirectory("slot"),{code:"private_storage_invalid_reply"});
});

test("Windows checkpoint root exclusion is case-insensitive and component-aware",async()=>{
  const fixtureProfile = ["C:", "Users", "fixture"].join("\\");
  const root=fixtureProfile + String.raw`\AppData\Local\TeamForgePrivateCheckpoints`;
  const source=String.raw`C:\Projects\Game`;
  const managed=String.raw`D:\Cache`;
  const launch=String.raw`C:\Projects\launch.json`;
  assert.doesNotThrow(()=>assertSeparateWindowsCheckpointRoot(root,source,managed,launch));
  assert.doesNotThrow(()=>assertSeparateWindowsCheckpointRoot(root,root+"-other",managed,launch));
  const unsafe={code:"invalid_checkpoint_directory"};
  assert.throws(()=>assertSeparateWindowsCheckpointRoot(root,root.toUpperCase(),managed,launch),unsafe);
  assert.throws(()=>assertSeparateWindowsCheckpointRoot(root,root+"\\Project",managed,launch),unsafe);
  assert.throws(()=>assertSeparateWindowsCheckpointRoot(root,source,fixtureProfile,launch),unsafe);
  assert.throws(()=>assertSeparateWindowsCheckpointRoot(root,source,managed,root+"\\launch.json"),unsafe);
  assert.throws(()=>assertSeparateWindowsCheckpointRoot(root+"\\..\\other",source,managed,launch),unsafe);
  if(process.platform!=="win32") await assert.rejects(openWindowsHostCheckpointSlot({}),{code:"checkpoint_platform_unverified"});
});

test("private chunk pipe checks hash, size, exact bytes and idempotent stored state",async t=>{
  const {client}=child(t,"normal");
  const bytes=Buffer.from("exact private chunk");
  const hash=createHash("sha256").update(bytes).digest("hex");
  await client.bind("C:\\private");
  await assert.rejects(client.putChunk("0".repeat(64),bytes),{code:"private_storage_invalid_data"});
  await assert.rejects(client.readChunk(hash,0),{code:"private_storage_invalid_data"});
  assert.equal(await client.putChunk(hash,bytes),"stored");
  assert.equal(await client.putChunk(hash,bytes),"alreadyStored");
  assert.deepEqual(await client.readChunk(hash,bytes.length),bytes);
  const tampered=child(t,"bad-chunk").client;
  await tampered.bind("C:\\private");
  await tampered.putChunk(hash,bytes);
  await assert.rejects(tampered.readChunk(hash,bytes.length),{code:"private_storage_invalid_reply"});
  await assert.rejects(tampered.putChunk(hash,bytes),{code:"private_storage_unavailable"});
});

test("Windows manifest store accepts only bounded writes and verifies reconstructed files",async t=>{
  const client=child(t,"normal").client;
  await client.bind("C:\\private");
  const data=Buffer.from("asset");const hash=createHash("sha256").update(data).digest("hex");
  const emptyHash=createHash("sha256").update("").digest("hex");
  const store=createWindowsPrivateCheckpointStore(client,{writeBudgetBytes:data.length});
  const readOnly=createWindowsPrivateCheckpointStore(client);
  await assert.rejects(readOnly.put(data,hash),{code:"checkpoint_storage_read_only"});
  await assert.rejects(store.put(data,emptyHash),{code:"checkpoint_content_changed"});
  assert.equal(await store.put(data,hash),hash);
  await assert.rejects(store.put(data,hash),{code:"checkpoint_storage_budget"});
  const manifest={files:[{size:data.length,fileHash:hash,chunks:[{hash,size:data.length}]},
    {size:0,fileHash:emptyHash,chunks:[]}]};
  await verifyPrivateCheckpointContent(manifest,readOnly);
  await assert.rejects(verifyPrivateCheckpointContent({...manifest,files:[{...manifest.files[0],fileHash:emptyHash}]},readOnly),
    {code:"checkpoint_content_changed"});
  const abort=new AbortController();abort.abort();
  await assert.rejects(verifyPrivateCheckpointContent(manifest,readOnly,abort.signal),{name:"AbortError"});
});


test("private prepare lease request is fixed to the bound helper and cannot be acquired twice",async t=>{
  const {client}=child(t,"normal");
  await assert.rejects(client.acquirePrepareLease(),{code:"private_storage_not_bound"});
  await client.bind("C:\\private");
  assert.equal(await client.acquirePrepareLease(),"acquired");
  await assert.rejects(client.acquirePrepareLease(),{code:"private_storage_refused"});
  assert.equal(await client.read("candidate.json",16).then(x=>x.toString()),"B");
  await client.close();
});

test("private optional record reply distinguishes exact absence from malformed state",async t=>{
  const {client}=child(t,"normal");
  await client.bind("C:\\private");
  assert.equal(await client.readCheckpointRecord("candidate",1024),null);
  const bytes=Buffer.from("signed intent"),stage=".prepare-intent-00000000-0000-0000-0000-000000000001.tmp";
  assert.equal(await client.writePrepareIntent(stage,bytes),"staged");
  assert.equal(await client.sealPrepareIntent(stage,bytes),"sealed");
  assert.deepEqual(await client.readCheckpointRecord("intent",1024),bytes);
  await assert.rejects(client.readCheckpointRecord("unknown",1024),{code:"private_storage_invalid_data"});
  const malformed=child(t,"bad-missing").client;
  await malformed.bind("C:\\private");
  await assert.rejects(malformed.readCheckpointRecord("candidate",1024),{code:"private_storage_invalid_reply"});
});

test("private generation seal is a fixed record with explicit retry and a lease",async t=>{
  const {client}=child(t,"normal");
  await client.bind("C:\\private");
  const bytes=Buffer.from("closed SQLite fixture bytes"), stage=".candidate-00000000-0000-0000-0000-000000000001.tmp";
  assert.equal(await client.readCheckpointRecord("generation",1024),null);
  await assert.rejects(client.sealGeneration(stage,bytes),{code:"private_storage_refused"});
  await client.acquirePrepareLease();
  await assert.rejects(client.sealGeneration("elsewhere\\.candidate-00000000-0000-0000-0000-000000000001.tmp",bytes),{code:"private_storage_invalid_data"});
  await client.writeStage(stage,bytes);
  assert.equal(await client.sealGeneration(stage,bytes),"sealed");
  assert.deepEqual(await client.readCheckpointRecord("generation",1024),bytes);
  assert.equal(await client.sealGeneration(stage,bytes,{recover:true}),"alreadySealed");
  await assert.rejects(client.sealGeneration(stage,Buffer.from("other"),{recover:true}),{code:"private_storage_refused"});
  assert.equal(await client.readCheckpointRecord("candidate",1024),null);
  assert.deepEqual(await client.readCheckpointRecord("generation",1024),bytes);
});

test("Windows SQLite scratch reservation uses one exact short name and cannot replace it",async t=>{
  const {client}=child(t,"normal");
  const scratch=".g-"+"0".repeat(32)+"\\g.db";
  await assert.rejects(client.reserveGenerationScratch(scratch),{code:"private_storage_not_bound"});
  await client.bind("C:\\private");
  for(const bad of ["g.db",scratch+".bak","other\\"+scratch,scratch.replace("g.db","other.db"),scratch.toUpperCase()])
    await assert.rejects(client.reserveGenerationScratch(bad),{code:"private_storage_invalid_path"});
  assert.equal(await client.reserveGenerationScratch(scratch),"reserved");
  await assert.rejects(client.reserveGenerationScratch(scratch),{code:"private_storage_refused"});
});

test("managed generation binding accepts only descriptor-addressed managed root replies",async t=>{
  const {client}=child(t,"normal");
  const root="C:\\managed",hash="a".repeat(64);
  for(const bad of ["..",hash.toUpperCase(),hash+"x"])await assert.rejects(client.bindManagedGeneration(root,bad),{code:"private_storage_invalid_root"});
  await assert.rejects(client.bindManagedGeneration(root+"\\..",hash),{code:"private_storage_invalid_root"});
  assert.deepEqual(await client.bindManagedGeneration(root,hash,{create:true}),{root:root+"\\.teamforge-coordinator\\generations\\"+hash,created:true});
  const bytes=Buffer.from("exact B");await client.acquirePrepareLease();
  await client.writeStage(".g.tmp",bytes);
  assert.equal(await client.sealManagedGeneration(bytes),"sealed");
  assert.deepEqual(await client.readCheckpointRecord("generation",1024),bytes);
  const wrong=child(t,"bad-generation-root").client;
  await assert.rejects(wrong.bindManagedGeneration(root,hash),{code:"private_storage_invalid_reply"});
});

test("zero-WAL native observation is fixed, one-shot and rejects impossible replies",async t=>{
  const {client}=child(t,"normal");
  const root="C:\\managed",hash="a".repeat(64);
  await assert.rejects(client.inspectZeroWalGeneration(root,"../",{successor:true}),{code:"private_storage_invalid_root"});
  assert.deepEqual(await client.inspectZeroWalGeneration(root,hash,{successor:false}),
    {rootToken:"a".repeat(64),databaseToken:"b".repeat(64),databaseLength:4096,walToken:"c".repeat(64),shmToken:"d".repeat(64)});
  await assert.rejects(client.inspectZeroWalGeneration(root,hash,{successor:true}),{code:"private_storage_invalid_root"});
  const malformed=child(t,"bad-zero-wal").client;
  await assert.rejects(malformed.inspectZeroWalGeneration(root,hash,{successor:true}),{code:"private_storage_invalid_reply"});
});

test("managed route binding is fixed to the canonical project and descriptor",async t=>{
  const {client}=child(t,"normal"),root="C:\\managed",hash="a".repeat(64),uuid="7ae50b10-04d9-4a87-a35a-bce362fdbc48";
  for(const bad of ["..",uuid.toUpperCase(),uuid+"\\x"])await assert.rejects(client.bindManagedRoute(root,bad,hash),{code:"private_storage_invalid_root"});
  await assert.rejects(client.bindManagedRoute(root,uuid,".."),{code:"private_storage_invalid_root"});
  await assert.rejects(client.bindManagedRoute(root,uuid,hash,{mode:"unknown"}),{code:"private_storage_invalid_root"});
  await assert.rejects(client.bindManagedRoute(root+"\\..",uuid,hash),{code:"private_storage_invalid_root"});
  const expected=root+"\\.teamforge-coordinator\\generation-routes\\"+uuid+"\\"+hash;
  assert.deepEqual(await client.bindManagedRoute(root,uuid,hash,{mode:"create"}),{root:expected,created:true});
  const absent=child(t,"normal").client;
  assert.deepEqual(await absent.bindManagedRoute(root,uuid,hash,{mode:"absent"}),{root:expected,created:false});
  for(const mode of ["bad-route-root","bad-route-inspect"]){
    const wrong=child(t,mode).client;
    await assert.rejects(wrong.bindManagedRoute(root,uuid,hash),{code:"private_storage_invalid_reply"});
  }
});

test("one-shot reviewed ordinary replacement validates fixed identity, digest and exact acknowledgement",async t=>{
  const pointer=child(t,"normal").client;
  const root="C:\\managed",uuid="7ae50b10-04d9-4a87-a35a-bce362fdbc48",old="a".repeat(64),data=Buffer.from("exact B");
  const expected=createHash("sha256").update(data).digest("hex");
  await assert.rejects(pointer.replaceReviewedPointer(root,"..",old,data),{code:"private_storage_invalid_root"});
  await assert.rejects(pointer.replaceReviewedPointer(root+"\\..",uuid,old,data),{code:"private_storage_invalid_root"});
  await assert.rejects(pointer.replaceReviewedPointer(root,uuid,"bad",data),{code:"private_storage_invalid_root"});
  await assert.rejects(pointer.replaceReviewedPointer(root,uuid,old,Buffer.alloc(65537)),{code:"private_storage_invalid_data"});
  assert.equal(await pointer.replaceReviewedPointer(root,uuid,old,data),expected);
  await assert.rejects(pointer.replaceReviewedPointer(root,uuid,old,data),{code:"private_storage_invalid_root"});
  const source=child(t,"normal").client;
  assert.equal(await source.replaceReviewedSource(root,old,data),expected);
  const pointerCheck=child(t,"normal").client;
  assert.equal(await pointerCheck.replaceReviewedPointer(root,uuid,old,data,{validateOnly:true}),expected);
  await assert.rejects(pointerCheck.replaceReviewedPointer(root,uuid,old,data),{code:"private_storage_invalid_root"});
  const sourceCheck=child(t,"normal").client;
  await assert.rejects(sourceCheck.replaceReviewedSource(root,old,data,{validateOnly:"yes"}),{code:"private_storage_invalid_data"});
  assert.equal(await sourceCheck.replaceReviewedSource(root,old,data,{validateOnly:true}),expected);
  const wrong=child(t,"wrong-replacement-hash").client;
  await assert.rejects(wrong.replaceReviewedSource(root,old,data),{code:"private_storage_invalid_reply"});
});

test("Windows successor review binding covers exact source, candidate, slot and runtime",()=>{
  const pin={projectUuid:"7ae50b10-04d9-4a87-a35a-bce362fdbc48",revision:2,manifestHash:"a".repeat(64),
    descriptorHash:"b".repeat(64),launchSettingsPath:"C:\\fixture\\launch.json",launchSettingsDigest:"c".repeat(64)};
  const options={runtimeRoot:"C:\\fixture\\Runtime",manifestSha256:"d".repeat(64),slotId:"5ae50b10-04d9-4a87-a35a-bce362fdbc48",
    expectedManifestHash:"e".repeat(64),expectedDescriptorHash:"f".repeat(64)};
  const expected=windowsPrivateSuccessorReviewBinding(pin,options);
  assert.match(expected,/^[a-f0-9]{64}$/u);
  assert.equal(windowsPrivateSuccessorReviewBinding({...pin,ignored:true},{...options,ignored:true}),expected);
  for(const [object,key,value] of [[pin,"revision",3],[pin,"launchSettingsDigest","1".repeat(64)],
    [pin,"launchSettingsPath","C:\\fixture\\other.json"],[options,"manifestSha256","2".repeat(64)],
    [options,"slotId",undefined],[options,"expectedManifestHash","3".repeat(64)],[options,"expectedDescriptorHash","4".repeat(64)]])
    assert.notEqual(object===pin?windowsPrivateSuccessorReviewBinding({...pin,[key]:value},options)
      :windowsPrivateSuccessorReviewBinding(pin,{...options,[key]:value}),expected);
  assert.throws(()=>windowsPrivateSuccessorReviewBinding(pin,{...options,runtimeRoot:"relative"}));
});
test("Windows private attempt slot accepts only an explicit canonical UUID",()=>{
  assert.equal(validateWindowsCheckpointSlotId(undefined),undefined);
  const good="7ae50b10-04d9-4a87-a35a-bce362fdbc48";
  assert.equal(validateWindowsCheckpointSlotId(good),good);
  for(const bad of [good.toUpperCase(),"..",good+"\\x","attempts/"+good,null])
    assert.throws(()=>validateWindowsCheckpointSlotId(bad),{code:"invalid_host_checkpoint_request"});
});
