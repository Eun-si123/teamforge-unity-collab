import assert from "node:assert/strict";
import {randomUUID} from "node:crypto";
import {mkdir,readFile,writeFile,stat,symlink,rename,realpath} from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import {ChunkStore} from "../src/content-store.mjs";
import {buildManifest} from "../src/manifest.mjs";
import {createDescriptor} from "../src/descriptor.mjs";
import {ProjectPeerEngine} from "../src/project-peer.mjs";
import {stageExactManagedDraftContent} from "../src/private-managed-draft-content.mjs";
import {withProcessBoundLock} from "../src/process-bound-lock.mjs";
import {temporaryRoot,cleanup,createUnityProject} from "./helpers.mjs";

async function fixture(t){
  const root=await realpath(await temporaryRoot("teamforge-managed-draft-"));
  t.after(()=>cleanup(root));
  const source=path.join(root,"source"), managedRoot=path.join(root,"managed"), projectUuid=randomUUID(), projectId="fixture";
  await createUnityProject(source,{assetFiles:{"Assets/Change.txt":"A", "Assets/Stable.txt":"stable"}});
  const engine=new ProjectPeerEngine({managedRoot});
  const a=await engine.preparePublication({projectRoot:source,projectId,projectUuid,baselineRevision:1});
  const pointer=engine.publishedPointerPath(projectUuid),metadata=engine.metadataRoot(projectUuid),target=new ChunkStore(path.join(metadata,"chunks"));
  const pin={projectUuid,revision:1,manifestHash:a.manifest.manifestHash,descriptorHash:a.descriptor.descriptorHash};
  const initial=Buffer.from(JSON.stringify({schemaVersion:1,projectUuid,baselineRevision:1,manifestHash:pin.manifestHash,
    descriptorHash:pin.descriptorHash,ownerKeyId:a.descriptor.ownerKeyId,approvedAtUnixMs:123}));
  await writeFile(pointer,initial);
  await writeFile(path.join(source,"Assets","Change.txt"),"B distinct bytes");
  const store=new ChunkStore(path.join(root,"verified-candidate"));
  const {manifest}=await buildManifest({projectRoot:source,projectUuid,baselineRevision:2,store});
  const descriptor=createDescriptor({projectId,projectUuid,baselineRevision:2,manifestHash:manifest.manifestHash,
    unityVersion:"6000.3.21f1",ownerIdentity:a.ownerIdentity});
  const options={managedRoot,pin,descriptor,manifest,store,assertFresh:async()=>assert.deepEqual(await readFile(pointer),initial)};
  const changed=manifest.files.find(file=>file.path==="Assets/Change.txt").chunks[0];
  const destination=target.pathForHash(changed.hash);
  const approval=()=>engine.loadPublication({projectId,projectUuid,manifestHash:descriptor.manifestHash,descriptorHash:descriptor.descriptorHash,requireApproved:true});
  return {root,source,managedRoot,projectUuid,engine,metadata,options,pointer,initial,changed,destination,approval,target};
}

test("stage only exact signed content, repeat without replacing A or creating approval/generation",async t=>{
  const f=await fixture(t), {descriptor,manifest}=f.options;
  const result=await stageExactManagedDraftContent(f.options);
  assert.deepEqual(result,{managedContentPrepared:true,managedDraftDescriptorHash:descriptor.descriptorHash,
    managedDraftManifestHash:manifest.manifestHash,managedGenerationPrepared:false,shared:false,commitPermitted:false,editorResumePermitted:false});
  assert.equal((await readFile(f.destination)).toString(),"B distinct bytes");
  const before=await stat(f.destination,{bigint:true});
  assert.deepEqual(await stageExactManagedDraftContent(f.options),result);
  assert.equal((await stat(f.destination,{bigint:true})).ino,before.ino);
  assert.deepEqual(await readFile(f.pointer),f.initial);
  await assert.rejects(f.approval(),{code:"baseline_not_approved"});
  await assert.rejects(stat(path.join(f.managedRoot,".teamforge-coordinator")),{code:"ENOENT"});
  const staged=await f.engine.loadPublication({projectId:"fixture",projectUuid:f.projectUuid,manifestHash:manifest.manifestHash,descriptorHash:descriptor.descriptorHash,requireApproved:false});
  assert.deepEqual(staged.manifest,manifest);assert.deepEqual(staged.descriptor,descriptor);
});

test("managed draft refuses occupied corrupt bytes, conflicting metadata and live lock without replacement",async t=>{
  const f=await fixture(t), {manifest}=f.options;
  await mkdir(path.dirname(f.destination),{recursive:true});await writeFile(f.destination,"retained corrupt bytes");
  await assert.rejects(stageExactManagedDraftContent(f.options),{code:"invalid_stored_chunk"});
  assert.equal(await readFile(f.destination,"utf8"),"retained corrupt bytes");
  await rename(f.destination,f.destination+".retained");
  const badMetadata=path.join(f.metadata,"manifests",manifest.manifestHash+".json");
  await writeFile(badMetadata,"retained malformed metadata");
  await assert.rejects(stageExactManagedDraftContent(f.options),{code:"metadata_hash_collision"});
  assert.equal(await readFile(badMetadata,"utf8"),"retained malformed metadata");
  await withProcessBoundLock(path.join(f.metadata,"published.lock"),async()=>{
    await assert.rejects(stageExactManagedDraftContent(f.options),{code:"published_pointer_busy"});
  },{busyCode:"test",busyMessage:"test"});
  await assert.rejects(f.approval(),{code:"baseline_not_approved"});
  assert.deepEqual(await readFile(f.pointer),f.initial);
});

test("managed draft refuses a redirected bucket and stale source",async t=>{
  const f=await fixture(t), bucket=path.dirname(f.destination), elsewhere=path.join(f.root,"elsewhere");
  await mkdir(elsewhere);await symlink(elsewhere,bucket,process.platform==="win32"?"junction":"dir");
  await assert.rejects(stageExactManagedDraftContent(f.options),{code:"unsafe_filesystem_path"});
  await assert.rejects(stat(path.join(elsewhere,path.basename(f.destination))),{code:"ENOENT"});
  await rename(bucket,bucket+".retained");
  await assert.rejects(stageExactManagedDraftContent({...f.options,assertFresh:async()=>{throw Object.assign(new Error("source changed"),{code:"host_checkpoint_stale"});}}),{code:"host_checkpoint_stale"});
  await assert.rejects(stat(f.destination),{code:"ENOENT"});
  assert.deepEqual(await readFile(f.pointer),f.initial);
});


test("managed content cannot replace an existing different active pointer",async t=>{
  const f=await fixture(t);
  const currentPath=path.join(f.metadata,"current.json"), activeRelativePath="active/existing";
  await mkdir(path.join(f.managedRoot,f.projectUuid,activeRelativePath),{recursive:true});
  const current=Buffer.from(JSON.stringify({projectUuid:f.projectUuid,baselineRevision:3,
    manifestHash:"e".repeat(64),descriptorHash:"f".repeat(64),activeRelativePath}));
  await writeFile(currentPath,current);
  await assert.rejects(stageExactManagedDraftContent(f.options),{code:"private_managed_draft_conflict"});
  assert.deepEqual(await readFile(currentPath),current);
  await assert.rejects(stat(f.destination),{code:"ENOENT"});
  assert.deepEqual(await readFile(f.pointer),f.initial);
});


test("separate generation installer executes while publication and activation locks are still held",async t=>{
  const f=await fixture(t);let entered=false;
  const result=await stageExactManagedDraftContent({...f.options,afterContent:async recheck=>{
    entered=true;await recheck();
    await assert.rejects(withProcessBoundLock(path.join(f.metadata,"published.lock"),()=>assert.fail("publication lock was not held"),{busyCode:"busy",busyMessage:"busy"}),{code:"busy"});
    await assert.rejects(withProcessBoundLock(path.join(f.metadata,"activation.lock"),()=>assert.fail("activation lock was not held"),{busyCode:"busy",busyMessage:"busy"}),{code:"busy"});
    await assert.rejects(f.approval(),{code:"baseline_not_approved"});
  }});
  assert.equal(entered,true);assert.equal(result.managedGenerationPrepared,true);
  assert.deepEqual(await readFile(f.pointer),f.initial);
});

test("strict verification keeps crash-released metadata locks through the recovery callback",async t=>{
  if(!["linux","win32"].includes(process.platform))return t.skip("No crash-released process mutex");
  const f=await fixture(t);
  await assert.rejects(stageExactManagedDraftContent({...f.options,requireCrashReleasedMutex:true}),{code:"private_managed_draft_conflict"});
  await stageExactManagedDraftContent(f.options);
  let entered=false;
  await stageExactManagedDraftContent({...f.options,verifyOnly:true,requireCrashReleasedMutex:true,afterContent:async recheck=>{
    entered=true;await recheck();
    for(const filename of ["published.lock","activation.lock"]){
      await assert.rejects(withProcessBoundLock(path.join(f.metadata,filename),()=>assert.fail("recovery lock absent"),
        {busyCode:"busy",busyMessage:"busy",requireCrashReleasedMutex:true}),{code:"busy"});
    }
  }});
  assert.equal(entered,true);
  assert.deepEqual(await readFile(f.pointer),f.initial);
});

test("verify-only managed draft refuses absent staged bytes without restoring them",async t=>{
  const f=await fixture(t), {descriptor,manifest}=f.options;
  const options={...f.options,verifyOnly:true};
  await assert.rejects(stageExactManagedDraftContent(options),{code:"private_managed_draft_conflict"});
  await assert.rejects(stat(f.destination),{code:"ENOENT"});
  const staged=await stageExactManagedDraftContent(f.options);
  const before=await stat(f.destination,{bigint:true});
  assert.deepEqual(await stageExactManagedDraftContent(options),staged);
  assert.equal((await stat(f.destination,{bigint:true})).ino,before.ino);
  const candidateMeta=path.join(f.metadata,"descriptors",descriptor.descriptorHash+".json");
  await rename(candidateMeta,candidateMeta+".retained");
  await assert.rejects(stageExactManagedDraftContent(options),{code:"private_managed_draft_conflict"});
  await assert.rejects(stat(candidateMeta),{code:"ENOENT"});
  await rename(candidateMeta+".retained",candidateMeta);
  await rename(f.destination,f.destination+".retained");
  await assert.rejects(stageExactManagedDraftContent(options),{code:"private_managed_draft_conflict"});
  await assert.rejects(stat(f.destination),{code:"ENOENT"});
  assert.equal(await readFile(f.destination+".retained","utf8"),"B distinct bytes");
  assert.deepEqual(await readFile(f.pointer),f.initial);
  await assert.rejects(f.approval(),{code:"baseline_not_approved"});
});
