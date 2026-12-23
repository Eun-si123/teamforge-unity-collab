// Internal owner-local successor publication/reconciliation. Candidate
// staging and historical receipt validation remain owned by the checkpoint
// module; public publication CAS remains owned by ProjectPeerEngine.
import { createHash } from "node:crypto";
import { lstat, mkdir, opendir, realpath } from "node:fs/promises";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { fail } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { ProjectPeerEngine } from "./project-peer.mjs";
import { loadStoredPublication, readPublishedBaseline } from "./stored-publication.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";
import { readClosedPrivateSuccessor, readWindowsPrivateSuccessorHeld, matchesPrivateBaselinePin as matches,
  inspectPrivatePathEntry as entryOrMissing } from "./host-private-checkpoint.mjs";
import { isOwnerStorageDirectory, isOwnerStorageFile, openPrivateStorageRead,
  syncPrivateStorageDirectory as syncDirectory } from "./private-storage-policy.mjs";
import { openBundledWindowsManagedRoute } from "./windows-private-storage-bundle.mjs";

// Invoked only by the owned *live* gated B child, while its previous A
// database lease is held and B is empty and unreachable over WebSocket.
// The approved pointer is the durable decision boundary. Source/route
// write failures leave B unadmitted; never roll the approved pointer back.
async function selectPrivateCommit({input,options,cut,managedRoot,authorize,committed=false}){
  const reject=()=>fail("private_successor_conflict","The exact fenced review changed or the successor route is occupied.");
  const windows=process.platform==="win32";
  const selected=windows?await readWindowsPrivateSuccessorHeld(input,options,{cut,authorize,committed})
    :await readClosedPrivateSuccessor(input,options,{committed});
  const {descriptor,manifest,launch,body}=selected;
  const canonicalRoot=await assertNoRedirectedDirectorySegments(launch.managedRoot);
  const checkedRoot=windows?await realpath(canonicalRoot):canonicalRoot;
  if(checkedRoot!==managedRoot ||
     descriptor.projectId!==cut.projectId || descriptor.descriptorHash!==cut.candidateDescriptorHash ||
     body.previousDescriptorHash!==cut.previousDescriptorHash || !isDeepStrictEqual(body.checkpoints,cut.checkpoints))reject();
  const stored=await loadStoredPublication({managedRoot,projectId:descriptor.projectId,projectUuid:descriptor.projectUuid,
    manifestHash:descriptor.manifestHash,descriptorHash:descriptor.descriptorHash,requireApproved:committed});
  if(!isDeepStrictEqual(stored.descriptor,descriptor)||!isDeepStrictEqual(stored.manifest,manifest))reject();
  const current=await new ManagedProjectStore({managedRoot,projectUuid:descriptor.projectUuid,chunkStore:stored.store}).current();
  const next={projectUuid:descriptor.projectUuid,revision:descriptor.baselineRevision,
    descriptorHash:descriptor.descriptorHash,manifestHash:descriptor.manifestHash};
  if(current&&!matches(current,input)&&!(committed&&matches(current,next)))reject();
  for(const file of manifest.files){
    let size=0;const hash=createHash("sha256");
    for(const chunk of file.chunks){const bytes=await stored.store.read(chunk.hash,chunk.size);size+=bytes.length;hash.update(bytes);}
    if(size!==file.size||hash.digest("hex")!==file.fileHash)reject();
  }
  const coordinatorRoot=path.join(managedRoot,".teamforge-coordinator");
  const routes=path.join(coordinatorRoot,"generation-routes");
  const projectRoutes=path.join(routes,descriptor.projectUuid);
  const route=path.join(projectRoutes,descriptor.descriptorHash);
  // Native Windows route ACL and exact parent/leaf identity are not POSIX
  // mode bits. Native absence must succeed, including parent verification.
  if(windows){
    const routeInfo=await entryOrMissing(route);
    if(routeInfo&&(!committed||!matches(selected.source.descriptor,next)))reject();
    const checked=await openBundledWindowsManagedRoute({runtimeRoot:options.runtimeRoot,manifestSha256:options.manifestSha256,
      managedRoot,projectUuid:descriptor.projectUuid,descriptorHash:descriptor.descriptorHash,mode:routeInfo?"existing":"absent"});
    await checked.client.close();
    return {selected,stored,route,alreadyRouted:Boolean(routeInfo),next};
  }
  for(const dir of [coordinatorRoot,routes,projectRoutes]){
    const info=await lstat(await assertNoRedirectedDirectorySegments(dir));
    if(!isOwnerStorageDirectory(info))reject();
  }
  const routeInfo=await entryOrMissing(route);
  if(routeInfo&&(!committed||!isOwnerStorageDirectory(routeInfo)||
     !matches(selected.source.descriptor,next)))reject();
  return {selected,stored,route,alreadyRouted:Boolean(routeInfo),next};
}

export async function commitPrivateSuccessorPublication({input,options,cut,managedRoot,authorize}){
  const reject=()=>fail("private_successor_conflict","The exact fenced review changed or the successor route is occupied.");
  if(typeof authorize!=="function")reject();
  const select=()=>selectPrivateCommit({input,options,cut,managedRoot,authorize});
  const first=await select();
  const {descriptor,launch,source}=first.selected;
  const engine=new ProjectPeerEngine({managedRoot});
  const windowsRuntime=process.platform==="win32"?{runtimeRoot:options.runtimeRoot,manifestSha256:options.manifestSha256}:undefined;
  const pointer=await engine.approvePrivateSuccessorPublication({publication:first.stored,previous:first.selected.published,windowsRuntime,
    descriptorSource:{projectRoot:launch.sourceProjectRoot,explicitPath:source.destination,expectedDigest:source.digest},
    authorize:async()=>{
      await authorize();
      const fresh=await select();
      if(fresh.route!==first.route||!isDeepStrictEqual(fresh.selected.record,first.selected.record)||
         fresh.selected.source.digest!==source.digest||!isDeepStrictEqual(fresh.selected.descriptor,descriptor))reject();
      await authorize();
    }});
  return finalizePrivateSuccessorRoute({first,pointer,managedRoot,authorize,windowsRuntime});
}

async function finalizePrivateSuccessorRoute({first,pointer,managedRoot,authorize,windowsRuntime}){
  const {descriptor,launch}=first.selected;
  const reject=()=>fail("private_successor_conflict","The approved successor source or route could not be verified.");
  if(!matches(pointer,first.next))reject();
  const actual=await readUnityProjectDescriptor(launch.sourceProjectRoot,{explicitPath:launch.projectDescriptorPath,
    expectedProjectUuid:descriptor.projectUuid,required:true});
  if(!matches(actual.descriptor,first.next))reject();
  await authorize();
  await assertNoRedirectedDirectorySegments(path.dirname(first.route));
  if(process.platform==="win32"){
    if(!windowsRuntime)reject();
    const route=await openBundledWindowsManagedRoute({...windowsRuntime,managedRoot,projectUuid:descriptor.projectUuid,
      descriptorHash:descriptor.descriptorHash,mode:first.alreadyRouted?"existing":"create"});
    try{if(!first.alreadyRouted&&!route.created)reject();}
    finally{await route.client.close();}
    // The native operation validates the exact protected leaf. The explicit
    // B pointer is still the decision; we do not claim parent fsync or
    // power-loss namespace guarantees on Windows.
    await authorize();
  }else{
    if(!first.alreadyRouted)await mkdir(first.route,{mode:0o700});
    await syncDirectory(first.route);
    await syncDirectory(path.dirname(first.route));
    const route=await lstat(first.route);
    if(!isOwnerStorageDirectory(route))reject();
  }
  const approved=await readPublishedBaseline({managedRoot,projectUuid:descriptor.projectUuid});
  if(!isDeepStrictEqual(approved,pointer))reject();
  return {published:true,descriptorHash:descriptor.descriptorHash,manifestHash:descriptor.manifestHash,
    revision:descriptor.baselineRevision,admissionBlocked:true,editorResumePermitted:false};
}

// Forward-only reconciliation after the approved pointer already selected B.
// Called only after an explicit reviewed recovery; never publishes from A.
// If the exact B route already exists and source is B, report no-op without
// opening an active/nonempty database. For partial decisions, hold both
// databases and only reconcile the byte-identical empty successor.
export async function reconcilePrivateCommittedSuccessor(input,options){
  if(process.platform==="win32")fail("private_successor_unavailable","Windows forward-only reconciliation has not been verified.");
  const initial=await readClosedPrivateSuccessor(input,options,{committed:true});
  const {descriptor,body,launch}=initial;
  const managedRoot=await assertNoRedirectedDirectorySegments(launch.managedRoot);
  const cut={projectId:descriptor.projectId,candidateDescriptorHash:descriptor.descriptorHash,
    previousDescriptorHash:body.previousDescriptorHash,checkpoints:body.checkpoints};
  const select=()=>selectPrivateCommit({input,options,cut,managedRoot,committed:true});
  const first=await select();
  if(first.alreadyRouted){
    const generation=path.join(managedRoot,".teamforge-coordinator","generations",descriptor.descriptorHash,"durable-sessions.sqlite");
    await assertNoRedirectedDirectorySegments(path.dirname(generation));
    const file=await lstat(generation);
    if(!file.isFile()||file.isSymbolicLink()||file.nlink!==1||file.size===0)
      fail("private_successor_conflict","The committed successor database is unavailable.");
    return {published:true,descriptorHash:descriptor.descriptorHash,manifestHash:descriptor.manifestHash,
      revision:descriptor.baselineRevision,alreadyReconciled:true,editorResumePermitted:false};
  }
  const generations=path.join(managedRoot,".teamforge-coordinator","generations");
  const previousDb=path.join(generations,cut.previousDescriptorHash,"durable-sessions.sqlite");
  const successorDir=path.join(generations,descriptor.descriptorHash),successorDb=path.join(successorDir,"durable-sessions.sqlite");
  const sourceDir=path.join(initial.directory,"generation"),sourceDb=path.join(sourceDir,"durable-sessions.sqlite");
  const reject=()=>fail("private_successor_conflict","An exact empty committed successor and old cut are required for recovery.");
  const {recoverPrivateZeroWalGeneration,holdClosedDurableSessionCut,verifyEmptyDurableSessionGeneration,openDurableSessionStore}=await import("../../server/src/durable-session-store.mjs");
  await assertNoRedirectedDirectorySegments(sourceDir);
  const sourceInfo=await lstat(sourceDb);
  if(!isOwnerStorageFile(sourceInfo)||sourceInfo.size<=0||sourceInfo.size>16*1024*1024)reject();
  verifyEmptyDurableSessionGeneration(sourceDb,descriptor.descriptorHash);
  const file=await openPrivateStorageRead(sourceDb);
  let bytes;
  try{
    const opened=await file.stat();if(!isOwnerStorageFile(opened)||opened.ino!==sourceInfo.ino||opened.dev!==sourceInfo.dev||opened.size!==sourceInfo.size||opened.mtimeMs!==sourceInfo.mtimeMs)reject();
    bytes=Buffer.alloc(sourceInfo.size+1);
    let offset=0;
    while(offset<bytes.length){const n=(await file.read(bytes,offset,bytes.length-offset,offset)).bytesRead;if(!n)break;offset+=n;}
    const after=await file.stat();if(!isOwnerStorageFile(after)||offset!==sourceInfo.size||after.mtimeMs!==opened.mtimeMs||after.size!==opened.size)reject();
    bytes=bytes.subarray(0,offset);
  }finally{await file.close();}
  recoverPrivateZeroWalGeneration(previousDb,cut.previousDescriptorHash,{expectedCut:cut.checkpoints});
  const oldGuard=holdClosedDurableSessionCut(previousDb,cut.previousDescriptorHash,cut.checkpoints);
  let newGuard;
  try{
    for await(const entry of await opendir(await assertNoRedirectedDirectorySegments(successorDir))){
      if(!entry.isFile()||!["durable-sessions.sqlite","durable-sessions.sqlite-wal","durable-sessions.sqlite-shm"].includes(entry.name))reject();
    }
    recoverPrivateZeroWalGeneration(successorDb,descriptor.descriptorHash,{expectedBytes:bytes});
    newGuard=openDurableSessionStore({filePath:successorDb,generationDescriptorHash:descriptor.descriptorHash,
      existingOnly:true,requireEmptyGeneration:true});
    const fresh=await select();
    if(fresh.alreadyRouted||fresh.route!==first.route||
       !isDeepStrictEqual(fresh.selected.record,initial.record))reject();
    const engine=new ProjectPeerEngine({managedRoot});
    const source=fresh.selected.source;
    const pointer=await engine.reconcilePrivateSuccessorPublication({publication:fresh.stored,
      descriptorSource:{projectRoot:launch.sourceProjectRoot,explicitPath:source.destination,expectedDigest:source.digest},
      authorize:async()=>{
        const latest=await select();
        if(latest.alreadyRouted||!isDeepStrictEqual(latest.selected.record,initial.record)||latest.selected.source.digest!==source.digest)reject();
      }});
    return await finalizePrivateSuccessorRoute({first:fresh,pointer,managedRoot,authorize:()=>{}});
  }finally{
    try{newGuard?.close();}finally{oldGuard.close();}
  }
}
