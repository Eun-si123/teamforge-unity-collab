// Internal owner-local successor publication/reconciliation. Candidate
// staging and historical receipt validation remain owned by the checkpoint
// module; public publication CAS remains owned by ProjectPeerEngine.
import { createHash } from "node:crypto";
import { lstat, mkdir, opendir, realpath } from "node:fs/promises";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { fail } from "./errors.mjs";
import { withOwnedGenerationWriterFences } from "./owned-generation-writer-fence.mjs";
import { withProcessBoundLock } from "./process-bound-lock.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { ManagedProjectStore } from "./managed-project.mjs";
import { ProjectPeerEngine } from "./project-peer.mjs";
import { loadStoredPublication, readPublishedBaseline } from "./stored-publication.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";
import { readClosedPrivateSuccessor, readWindowsPrivateSuccessorHeld, readWindowsPrivateCommittedSuccessor,
  verifyWindowsPrivateCommittedUnrouted, withWindowsPrivateCommittedRecovery, matchesPrivateBaselinePin as matches,
  inspectPrivatePathEntry as entryOrMissing } from "./host-private-checkpoint.mjs";
import { isOwnerStorageDirectory, isOwnerStorageFile, openPrivateStorageRead,
  syncPrivateStorageDirectory as syncDirectory } from "./private-storage-policy.mjs";
import { openBundledWindowsManagedRoute, openBundledWindowsManagedGeneration } from "./windows-private-storage-bundle.mjs";

// Invoked only by the owned *live* gated B child, while its previous A
// database lease is held and B is empty and unreachable over WebSocket.
// The approved pointer is the durable decision boundary. Source/route
// write failures leave B unadmitted; never roll the approved pointer back.
async function selectPrivateCommit({input,options,cut,managedRoot,authorize,committed=false}){
  const reject=()=>fail("private_successor_conflict","The exact fenced review changed or the successor route is occupied.");
  const windows=process.platform==="win32";
  const selected=windows?(committed&&!authorize?await readWindowsPrivateCommittedSuccessor(input,options)
    :await readWindowsPrivateSuccessorHeld(input,options,{cut,authorize,committed}))
    :await readClosedPrivateSuccessor(input,options,{committed});
  const {descriptor,manifest,launch,body}=selected;
  const canonicalRoot=await assertNoRedirectedDirectorySegments(launch.managedRoot);
  const checkedRoot=windows?await realpath(canonicalRoot):canonicalRoot;
  if(checkedRoot!==managedRoot ||
     descriptor.projectId!==cut.projectId || descriptor.descriptorHash!==cut.candidateDescriptorHash ||
     body.previousDescriptorHash!==cut.previousDescriptorHash || !isDeepStrictEqual(body.checkpoints,cut.checkpoints)||
     (windows&&selected.closedReceiptHash!==cut.closedReceiptHash))reject();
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
  const lock=path.join(new ProjectPeerEngine({managedRoot}).metadataRoot(descriptor.projectUuid),"published.lock");
  await assertNoRedirectedDirectorySegments(path.dirname(lock));
  const lockInfo=await entryOrMissing(lock);
  if(lockInfo&&(!lockInfo.isFile()||lockInfo.isSymbolicLink()||lockInfo.ino<=0n||lockInfo.size>4096n))reject();
  return withProcessBoundLock(lock,async()=>{
  // The engine's CAS has released its lock. Reacquire it before route
  // creation; an independent publication may have advanced meanwhile.
  if(!isDeepStrictEqual(await readPublishedBaseline({managedRoot,projectUuid:descriptor.projectUuid}),pointer))reject();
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
  },{busyCode:"private_successor_conflict",busyMessage:"The reviewed publication changed or is busy.",requireCrashReleasedMutex:true});
}

// Reconciliation is also a cooperating owned writer, even when SQLite
// only performs journal housekeeping. Hold both descriptor fences until
// the old/new SQLite leases and route finalization have completed.
async function withReconciliationFences(managedRoot,cut,work){
  try{
    return await withOwnedGenerationWriterFences(managedRoot,
      [cut.previousDescriptorHash,cut.candidateDescriptorHash],work);
  }catch(error){
    if(["durable_generation_fence_busy","durable_generation_fence_unverified"].includes(error?.code))
      fail("private_successor_conflict","The reviewed Session generations are busy or their exclusion could not be verified.");
    throw error;
  }
}

// Forward-only reconciliation after the approved pointer already selected B.
// Called only after an explicit reviewed recovery; never publishes from A.
// If the exact B route already exists and source is B, report no-op without
// opening an active/nonempty database. For partial decisions, hold both
// databases and only reconcile the byte-identical empty successor.
export async function reconcilePrivateCommittedSuccessor(input,options){
  if(process.platform==="win32")return reconcileWindowsPrivateCommittedSuccessor(input,options);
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
  return withReconciliationFences(managedRoot,cut,async recheckFence=>{
  const fenced=await select();
  if(fenced.alreadyRouted||fenced.route!==first.route||
    !isDeepStrictEqual(fenced.selected.record,initial.record)||fenced.selected.source.digest!==first.selected.source.digest)
    fail("private_successor_conflict","The committed recovery selection changed while acquiring the Session fences.");
  const generations=path.join(managedRoot,".teamforge-coordinator","generations");
  const previousDb=path.join(generations,cut.previousDescriptorHash,"durable-sessions.sqlite");
  const successorDir=path.join(generations,descriptor.descriptorHash),successorDb=path.join(successorDir,"durable-sessions.sqlite");
  const sourceDir=path.join(initial.directory,"generation"),sourceDb=path.join(sourceDir,"durable-sessions.sqlite");
  const reject=()=>fail("private_successor_conflict","An exact empty committed successor and old cut are required for recovery.");
  const {inspectPrivateZeroWalGeneration,recoverPrivateZeroWalGeneration,holdClosedDurableSessionCut,verifyEmptyDurableSessionGeneration,holdClosedEmptyDurableSessionGeneration}=await import("../../server/src/durable-session-store.mjs");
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
  let oldGuard,newGuard;
  try{
    // Hold the established publication/activation order during immutable
    // pair verification and SQLite-managed cleanup. Release these metadata
    // locks before the engine's own CAS takes them again; keep both writer
    // fences and SQLite leases throughout.
    const engine=new ProjectPeerEngine({managedRoot});
    const managed=new ManagedProjectStore({managedRoot,projectUuid:descriptor.projectUuid,chunkStore:fenced.stored.store});
    const metadata=engine.metadataRoot(descriptor.projectUuid);
    const lockOptions={busyCode:"private_successor_conflict",busyMessage:"The reviewed publication is busy.",requireCrashReleasedMutex:true};
    for(const lock of [path.join(metadata,"published.lock"),managed.activationLockPath]){
      await assertNoRedirectedDirectorySegments(path.dirname(lock));
      const info=await entryOrMissing(lock);
      if(info&&(!isOwnerStorageFile(info,{forbiddenMode:0,requireSingleLink:false})||info.size>4096n))reject();
    }
    await withProcessBoundLock(path.join(metadata,"published.lock"),()=>withProcessBoundLock(managed.activationLockPath,async()=>{
      const fresh=await select();
      if(fresh.alreadyRouted||fresh.route!==fenced.route||
        !isDeepStrictEqual(fresh.selected.record,initial.record)||fresh.selected.source.digest!==fenced.selected.source.digest)reject();
      await recheckFence();
      for await(const entry of await opendir(await assertNoRedirectedDirectorySegments(successorDir))){
        if(!entry.isFile()||!["durable-sessions.sqlite","durable-sessions.sqlite-wal","durable-sessions.sqlite-shm"].includes(entry.name))reject();
      }
      // Prove both first. A nonempty/ambiguous B WAL must not cause an
      // otherwise valid A's zero-byte WAL to be removed on a failed review.
      inspectPrivateZeroWalGeneration(previousDb,cut.previousDescriptorHash,{expectedCut:cut.checkpoints});
      inspectPrivateZeroWalGeneration(successorDb,descriptor.descriptorHash,{expectedBytes:bytes});
      await recheckFence();
      recoverPrivateZeroWalGeneration(previousDb,cut.previousDescriptorHash,{expectedCut:cut.checkpoints});
      oldGuard=holdClosedDurableSessionCut(previousDb,cut.previousDescriptorHash,cut.checkpoints);
      await recheckFence();
      recoverPrivateZeroWalGeneration(successorDb,descriptor.descriptorHash,{expectedBytes:bytes});
      newGuard=holdClosedEmptyDurableSessionGeneration(successorDb,descriptor.descriptorHash);
    },lockOptions),lockOptions);
    const fresh=await select();
    if(fresh.alreadyRouted||fresh.route!==first.route||
       !isDeepStrictEqual(fresh.selected.record,initial.record))reject();
    const source=fresh.selected.source;
    const pointer=await engine.reconcilePrivateSuccessorPublication({publication:fresh.stored,
      descriptorSource:{projectRoot:launch.sourceProjectRoot,explicitPath:source.destination,expectedDigest:source.digest},
      authorize:async()=>{
        await recheckFence();
        const latest=await select();
        if(latest.alreadyRouted||!isDeepStrictEqual(latest.selected.record,initial.record)||latest.selected.source.digest!==source.digest)reject();
      }});
    return await finalizePrivateSuccessorRoute({first:fresh,pointer,managedRoot,authorize:recheckFence});
  }finally{
    try{newGuard?.close();}finally{oldGuard?.close();}
  }
  });
}


// Windows forward-only repair. A routed B is still a read-only no-op.
// Otherwise the authenticated native pair preflight/cleanup obtains the
// pair fences first and then calls this clean-lease path under them.
async function reconcileWindowsPrivateCommittedSuccessor(input,options,heldFence=null){
  const recover=()=>withWindowsPrivateCommittedRecovery(input,options,
    fence=>reconcileWindowsPrivateCommittedSuccessor(input,options,fence));
  let initial;
  try{initial=await readWindowsPrivateCommittedSuccessor(input,options);}
  catch(error){
    if(heldFence||error?.code!=="private_closed_a_conflict")throw error;
    return recover();
  }
  const {descriptor,launch,cut}=initial;
  const managedRoot=await realpath(await assertNoRedirectedDirectorySegments(launch.managedRoot));
  const windowsRuntime={runtimeRoot:options.runtimeRoot,manifestSha256:options.manifestSha256};
  const reject=()=>fail("private_successor_conflict","The exact clean committed Windows successor is required for recovery.");
  const select=authorize=>selectPrivateCommit({input,options,cut,managedRoot,committed:true,authorize});
  const first=await select();
  const generations=path.join(managedRoot,".teamforge-coordinator","generations");
  const previousDb=path.join(generations,cut.previousDescriptorHash,"durable-sessions.sqlite");
  const successorDir=path.join(generations,descriptor.descriptorHash),successorDb=path.join(successorDir,"durable-sessions.sqlite");
  const inspectDatabase=async file=>{
    await assertNoRedirectedDirectorySegments(path.dirname(file));
    const info=await lstat(file,{bigint:true});
    if(!info.isFile()||info.isSymbolicLink()||info.nlink!==1n||info.ino<=0n||info.size<=0n)reject();
    return info;
  };
  const inspectNativeRoot=async()=>{
    const native=await openBundledWindowsManagedGeneration({...windowsRuntime,managedRoot,descriptorHash:descriptor.descriptorHash,create:false});
    try{if(native.created||native.root.toLowerCase()!==successorDir.toLowerCase())reject();}
    finally{await native.client.close();}
    return inspectDatabase(successorDb);
  };
  if(first.alreadyRouted){
    if(heldFence)reject(); // route appeared during unrouted recovery
    // The native route and generation root are checked, but do not open
    // or read the potentially active database merely to report a no-op.
    await inspectNativeRoot();
    const latest=await select();
    if(!latest.alreadyRouted||latest.route!==first.route||!isDeepStrictEqual(latest.selected.record,initial.record)||
       latest.selected.source.digest!==first.selected.source.digest)reject();
    return {published:true,descriptorHash:descriptor.descriptorHash,manifestHash:descriptor.manifestHash,
      revision:descriptor.baselineRevision,alreadyReconciled:true,editorResumePermitted:false};
  }
  const finishClean=async recheckFence=>{
  const fenced=await select();
  if(fenced.alreadyRouted||fenced.route!==first.route||
    !isDeepStrictEqual(fenced.selected.record,initial.record)||fenced.selected.source.digest!==first.selected.source.digest)reject();
  await recheckFence();
  const {holdClosedDurableSessionCut,holdClosedEmptyDurableSessionGeneration}=await import("../../server/src/durable-session-store.mjs");
  // Verify the private signed generation against the existing native
  // protected managed generation before taking any writable SQLite handle.
  const same=(a,b)=>a.dev===b.dev&&a.ino===b.ino&&a.birthtimeNs===b.birthtimeNs&&a.size===b.size&&a.mtimeNs===b.mtimeNs;
  const newInfo=await inspectNativeRoot();
  await verifyWindowsPrivateCommittedUnrouted(input,options);
  if(!same(newInfo,await inspectNativeRoot()))reject();
  const oldInfo=await inspectDatabase(previousDb);
  const refuseSidecars=async file=>{
    for(const suffix of ["-wal","-shm","-journal"])if(await entryOrMissing(file+suffix))reject();
  };
  await refuseSidecars(previousDb);
  await refuseSidecars(successorDb);
  const oldGuard=holdClosedDurableSessionCut(previousDb,cut.previousDescriptorHash,cut.checkpoints);
  let newGuard;
  try{
    // The exact empty existing DB may now be held by SQLite. Check file
    // identities again after opening; do not read DB bytes via a second
    // SQLite connection while the kernel writer leases are active.
    await refuseSidecars(successorDb);
    newGuard=holdClosedEmptyDurableSessionGeneration(successorDb,descriptor.descriptorHash);
    const authorize=async()=>{
      await recheckFence();
      if(!newGuard||!same(oldInfo,await inspectDatabase(previousDb))||
         !same(newInfo,await inspectNativeRoot()))reject();
    };
    await authorize();
    const fresh=await select(authorize);
    if(fresh.alreadyRouted||fresh.route!==first.route||!isDeepStrictEqual(fresh.selected.record,initial.record))reject();
    const source=fresh.selected.source;
    const engine=new ProjectPeerEngine({managedRoot});
    const pointer=await engine.reconcilePrivateSuccessorPublication({publication:fresh.stored,windowsRuntime,
      descriptorSource:{projectRoot:launch.sourceProjectRoot,explicitPath:source.destination,expectedDigest:source.digest},
      authorize:async()=>{
        const latest=await select(authorize);
        if(latest.alreadyRouted||!isDeepStrictEqual(latest.selected.record,initial.record)||latest.selected.source.digest!==source.digest)reject();
        await authorize();
      }});
    return await finalizePrivateSuccessorRoute({first:fresh,pointer,managedRoot,authorize,windowsRuntime});
  }finally{
    try{newGuard?.close();}finally{oldGuard.close();}
  }
  };
  if(heldFence){
    if(heldFence.managedRoot!==managedRoot||heldFence.previousDescriptorHash!==cut.previousDescriptorHash||
      heldFence.descriptorHash!==descriptor.descriptorHash||heldFence.closedReceiptHash!==cut.closedReceiptHash)reject();
    return finishClean(heldFence.recheckFence);
  }
  // A clean existing pair does not need the interrupted native observation
  // sequence. The clean path rechecks sidecars once fenced; any ambiguity
  // appearing in between is refused, not converted into cleanup.
  for(const db of [previousDb,successorDb])for(const suffix of ["-wal","-shm","-journal"])
    if(await entryOrMissing(db+suffix))return recover();
  return withReconciliationFences(managedRoot,cut,finishClean);
}
