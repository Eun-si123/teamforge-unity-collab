// Cooperative process-lifetime exclusion for owned descriptor generations.
// The existing process-bound mutex is the authority, not file age. This is
// not an ACL check or SQLite lock, and does not authorize any route/approval.
import {lstat,realpath} from "node:fs/promises";
import path from "node:path";
import {assertNoRedirectedDirectorySegments} from "./filesystem-safety.mjs";
import {withProcessBoundLock} from "./process-bound-lock.mjs";
import {fail} from "./errors.mjs";
import {UUID_PATTERN} from "./constants.mjs";
import {loadStoredPublication,readPublishedBaseline} from "./stored-publication.mjs";

const failFence=()=>fail("durable_generation_fence_unverified","The owned Session generation fence is unavailable.");
const options={busyCode:"durable_generation_fence_busy",
  busyMessage:"Another process owns the Session generation or its exclusion cannot be verified.",
  requireCrashReleasedMutex:true};

export async function withOwnedGenerationWriterFences(managedRoot,descriptorHashes,work){
  if(typeof work!=="function" || typeof managedRoot!=="string" || !path.isAbsolute(managedRoot) ||
     !Array.isArray(descriptorHashes)||descriptorHashes.length<1||descriptorHashes.length>2||
     new Set(descriptorHashes).size!==descriptorHashes.length||
     descriptorHashes.some(hash=>typeof hash!=="string"||!/^[a-f0-9]{64}$/u.test(hash)))failFence();
  const namespace=path.join(managedRoot,".teamforge-coordinator","generations");
  const canonical=await assertNoRedirectedDirectorySegments(namespace);
  const pathMatches=(a,b)=>process.platform==="win32"?a.toLowerCase()===b.toLowerCase():a===b;
  if(!pathMatches(await realpath(canonical),canonical))failFence();
  const before=await lstat(canonical,{bigint:true});
  if(!before.isDirectory()||before.isSymbolicLink()||before.ino<=0n)failFence();
  const checkNamespace=async()=>{
    await assertNoRedirectedDirectorySegments(canonical);
    const after=await lstat(canonical,{bigint:true});
    if(!after.isDirectory()||after.isSymbolicLink()||after.ino!==before.ino||
       after.dev!==before.dev||after.birthtimeNs!==before.birthtimeNs||
       !pathMatches(await realpath(canonical),canonical))failFence();
  };
  const hashes=[...descriptorHashes].sort();
  async function next(index){
    await checkNamespace();
    if(index===hashes.length)return work(checkNamespace);
    // Never place a marker in the SQLite generation directory where
    // native read-only validation must reject unrecognized entries.
    const lock=path.join(canonical,".writer-"+hashes[index]+".lock");
    const existing=await lstat(lock,{bigint:true}).catch(error=>{
      if(error.code!=="ENOENT")throw error;return null;
    });
    if(existing&&(!existing.isFile()||existing.isSymbolicLink()||existing.ino<=0n||
      existing.nlink!==1n||existing.size>4096n))failFence();
    return withProcessBoundLock(lock,()=>next(index+1),options);
  }
  return next(0);
}

// Lifecycle children need the fence until their SQLite connection is
// closed, not only until start() resolves.
export async function acquireOwnedGenerationWriterFences(managedRoot,descriptorHashes){
  let acquired,refused,release;
  const ready=new Promise((resolve,reject)=>{acquired=resolve;refused=reject;});
  const keep=new Promise(resolve=>{release=resolve;});
  const held=withOwnedGenerationWriterFences(managedRoot,descriptorHashes,async recheck=>{
    acquired(recheck);
    await keep;
  });
  // A failed acquisition must reject ready, and a later cleanup failure is
  // still returned to the owner when close() awaits held.
  held.catch(refused);
  const recheck=await ready;
  return Object.freeze({recheck,close(){release();return held;}});
}

// Recheck an existing owned generation selection in its child before any
// writable SQLite open. First publication has no approved successor yet,
// while an explicitly reviewed blocked B requires the previous A decision.
export async function verifyOwnedGenerationSelection({managedRoot,projectId,projectUuid,descriptorHash,database,existingOnly,previousDescriptorHash,expectedPublishedDescriptorHash=""}){
  if(typeof projectUuid!=="string"||!UUID_PATTERN.test(projectUuid)||projectUuid!==projectUuid.toLowerCase()||
     typeof projectId!=="string"||!projectId.trim()||
     !/^[a-f0-9]{64}$/u.test(descriptorHash??"")||
     typeof expectedPublishedDescriptorHash!=="string"||
     (expectedPublishedDescriptorHash!==""&&(existingOnly||!/^[a-f0-9]{64}$/u.test(expectedPublishedDescriptorHash)))||
     (previousDescriptorHash!==undefined&&(!existingOnly||previousDescriptorHash===descriptorHash||
       !/^[a-f0-9]{64}$/u.test(previousDescriptorHash))))failFence();
  const root=path.join(managedRoot,".teamforge-coordinator");
  const expected=path.join(root,"generations",descriptorHash,"durable-sessions.sqlite");
  if(expected!==database)failFence();
  const routes=path.join(root,"generation-routes",projectUuid);
  const directory=async(target)=>{
    await assertNoRedirectedDirectorySegments(target);
    const entry=await lstat(target,{bigint:true});
    if(!entry.isDirectory()||entry.isSymbolicLink()||entry.ino<=0n)failFence();
  };
  const checkRoute=async(hash,absent=false)=>{
    await directory(routes);
    const target=path.join(routes,hash);
    if(absent){
      try{await lstat(target);}catch(error){if(error.code==="ENOENT")return;throw error;}
      failFence();
    }
    await directory(target);
  };
  await directory(path.dirname(expected));
  if(previousDescriptorHash!==undefined){
    await checkRoute(previousDescriptorHash);
    await checkRoute(descriptorHash,true);
  }else await checkRoute(descriptorHash);
  const approved=existingOnly?(previousDescriptorHash??descriptorHash):expectedPublishedDescriptorHash;
  const pointer=await readPublishedBaseline({managedRoot,projectUuid});
  if((pointer?.descriptorHash??"")!==approved)failFence();
  if(approved){
    if(!existingOnly&&approved===descriptorHash)failFence();
    const loaded=await loadStoredPublication({managedRoot,projectId,projectUuid,
      manifestHash:pointer.manifestHash,descriptorHash:approved,requireApproved:true});
    if(loaded.descriptor.descriptorHash!==approved||loaded.descriptor.ownerKeyId!==pointer.ownerKeyId||
      loaded.descriptor.baselineRevision!==pointer.baselineRevision)failFence();
    const after=await readPublishedBaseline({managedRoot,projectUuid});
    if(after?.descriptorHash!==approved||after.manifestHash!==pointer.manifestHash||
      after.ownerKeyId!==pointer.ownerKeyId||after.baselineRevision!==pointer.baselineRevision)failFence();
  }else if(await readPublishedBaseline({managedRoot,projectUuid}))failFence();
  if(previousDescriptorHash!==undefined){await checkRoute(previousDescriptorHash);await checkRoute(descriptorHash,true);}
  else await checkRoute(descriptorHash);
}
