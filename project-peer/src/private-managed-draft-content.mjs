// The ordinary managed cache may contain signed, unapproved data; it is not
// the owner-private checkpoint store. This writer never changes ACLs or
// claims private ownership of managed entries. Only an already verified
// candidate is supplied by the private checkpoint wrapper. Content-addressed
// writes are flushed and installed without replacement; approval, routing,
// generation installation and Editor activation remain separate operations.
import {randomUUID} from "node:crypto";
import {link,lstat,mkdir,open,realpath,unlink} from "node:fs/promises";
import path from "node:path";
import {isDeepStrictEqual} from "node:util";
import {ChunkStore} from "./content-store.mjs";
import {ManagedProjectStore} from "./managed-project.mjs";
import {assertNoRedirectedDirectorySegments,assertOrdinaryLocalPathSyntax} from "./filesystem-safety.mjs";
import {assertPrivateTransitionMetadata} from "./private-transition-metadata.mjs";
import {readPublicationMetadata,writePublicationMetadata} from "./publication-metadata.mjs";
import {verifyPrivateCheckpointContent} from "./private-checkpoint-content.mjs";
import {withProcessBoundLock} from "./process-bound-lock.mjs";
import {fail} from "./errors.mjs";

const reject=()=>fail("private_managed_draft_conflict","Managed candidate storage differs from the exact reviewed draft.");
const ordinaryFile=info=>info?.isFile()&&!info.isSymbolicLink()&&info.ino>0&&info.nlink===1;
const sameDirectory=(a,b)=>a.isDirectory()&&b.isDirectory()&&a.dev===b.dev&&a.ino===b.ino&&a.birthtimeNs===b.birthtimeNs;
async function missing(target){try{return await lstat(target,{bigint:true});}catch(error){if(error.code!=="ENOENT")throw error;return null;}}
async function directoryIdentity(folder){
  assertOrdinaryLocalPathSyntax(folder);
  await assertNoRedirectedDirectorySegments(folder);
  const stat=await lstat(folder,{bigint:true});
  if(!stat.isDirectory()||stat.isSymbolicLink()||stat.ino<=0n)reject();
  const actual=await realpath(folder);
  if(process.platform==="win32"?actual.toLowerCase()!==folder.toLowerCase():actual!==folder)reject();
  return stat;
}
function matches(value,pin){return value?.projectUuid===pin.projectUuid&&value.baselineRevision===pin.revision&&
  value.manifestHash===pin.manifestHash&&value.descriptorHash===pin.descriptorHash;}

// The caller owns a native private candidate/generation and supplies a
// recheck of those exact bytes and the unchanged approved source. This layer
// only manages ordinary signed cache bytes under the existing publication
// and activation mutexes; no generic write/repair path is exposed to peers.
export async function stageExactManagedDraftContent({managedRoot,pin,descriptor,manifest,store,assertFresh,signal,afterContent,verifyOnly=false,requireCrashReleasedMutex=false}){
  if(typeof requireCrashReleasedMutex!=="boolean"||(requireCrashReleasedMutex&&!verifyOnly))reject();
  const chunks=assertPrivateTransitionMetadata(descriptor,manifest);
  if(descriptor.projectUuid!==pin.projectUuid||descriptor.baselineRevision!==pin.revision+1)reject();
  const metadata=path.join(managedRoot,descriptor.projectUuid,"metadata");
  const target=new ChunkStore(path.join(metadata,"chunks"));
  const managed=new ManagedProjectStore({managedRoot,projectUuid:descriptor.projectUuid,chunkStore:target});
  const folders=[managedRoot,managed.root,metadata,target.root,path.join(metadata,"manifests"),path.join(metadata,"descriptors")];
  const identities=await Promise.all(folders.map(directoryIdentity));
  const checkDirectories=async()=>{
    for(const [i,folder] of folders.entries())if(!sameDirectory(identities[i],await directoryIdentity(folder)))reject();
    signal?.throwIfAborted();
  };
  const lock=path.join(metadata,"published.lock");
  await checkDirectories();
  for(const filename of [lock,managed.activationLockPath]){
    const entry=await missing(filename);
    if(entry&&(!entry.isFile()||entry.isSymbolicLink()||entry.ino<=0n||entry.size>4096n))reject();
  }
  return withProcessBoundLock(lock,()=>withProcessBoundLock(managed.activationLockPath,async()=>{
    await checkDirectories();
    const active=await managed.current();
    if(active&&!matches(active,pin))reject();
    const recheck=async()=>{
      await checkDirectories();await assertFresh();
      if(!isDeepStrictEqual(active,await managed.current()))reject();
    };
    const bucketPins=new Map();
    async function checkBucket(bucket){
      await checkDirectories();
      const now=await directoryIdentity(bucket), prior=bucketPins.get(bucket);
      if(prior&&!sameDirectory(prior,now))reject();
      bucketPins.set(bucket,now);
    }
    const readChunk=async(hash,size)=>{
      const bucket=path.dirname(target.pathForHash(hash));
      await checkBucket(bucket);
      const bytes=await target.read(hash,size,{entryPolicy:ordinaryFile});
      await checkBucket(bucket);
      return bytes;
    };
    await recheck();
    for(const {hash,size} of chunks){
      const destination=target.pathForHash(hash), bucket=path.dirname(destination);
      await checkDirectories();await assertNoRedirectedDirectorySegments(bucket);
      if(!await missing(bucket)){
        if(verifyOnly)reject();
        await mkdir(bucket,{mode:0o700}).catch(error=>{if(error.code!=="EEXIST")throw error;});
      }
      await checkBucket(bucket);
      if(!await missing(destination)){
        if(verifyOnly)reject();
        const bytes=await store.read(hash,size);
        const temporary=path.join(bucket,`.draft-${randomUUID()}.tmp`);
        await checkBucket(bucket);
        const handle=await open(temporary,"wx",0o600);
        let primary;
        try{
          try{await handle.writeFile(bytes);await handle.sync();}finally{await handle.close();}
          await checkBucket(bucket);
          await link(temporary,destination).catch(error=>{if(error.code!=="EEXIST")throw error;});
        }catch(error){primary=error;throw error;}
        finally{
          // If the parent changed, leave the temporary file rather than
          // unlink a same-named path under a replacement parent.
          try{await checkBucket(bucket);await unlink(temporary);}
          catch(error){if(!primary)throw error;}
        }
      }
      // Never repair or replace a corrupt managed chunk: fail and retain it.
      await readChunk(hash,size);
    }
    await verifyPrivateCheckpointContent(manifest,{read:readChunk},signal);
    await recheck();
    for(const [folder,hash,value] of [["manifests",manifest.manifestHash,manifest],["descriptors",descriptor.descriptorHash,descriptor]]){
      const filename=path.join(metadata,folder,hash+".json");
      await recheck();
      const existing=await missing(filename);
      if(existing&&(!existing.isFile()||existing.isSymbolicLink()||existing.ino<=0n||existing.nlink!==1n))reject();
      if(!verifyOnly)await writePublicationMetadata(filename,value,{isManifest:folder==="manifests"}); // no repair callback
      else if(!existing)reject();
      const exact=await readPublicationMetadata(filename,16*1024*1024);
      if(exact.malformed||!isDeepStrictEqual(exact.value,value)||exact.information.ino<=0n||exact.information.nlink!==1n)reject();
    }
    await recheck();
    if(afterContent){
      await afterContent(recheck);
      await recheck();
    }
    return {managedContentPrepared:true,managedDraftDescriptorHash:descriptor.descriptorHash,
      managedDraftManifestHash:manifest.manifestHash,managedGenerationPrepared:Boolean(afterContent),
      shared:false,commitPermitted:false,editorResumePermitted:false};
  },{busyCode:"activation_busy",busyMessage:"Another Project activation is already in progress.",requireCrashReleasedMutex}),
  {busyCode:"published_pointer_busy",busyMessage:"Another approved Baseline pointer update is in progress.",requireCrashReleasedMutex});
}
