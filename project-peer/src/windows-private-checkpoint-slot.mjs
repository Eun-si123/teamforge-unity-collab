// Windows-specific internal slot discovery for the future M5 Host workflow.
// It binds the native owner-private directory identity; it does not stage
// chunks, approve/publish a Baseline, or enable the Windows checkpoint gate.
import path from "node:path";
import { createHash } from "node:crypto";
import { realpath } from "node:fs/promises";
import { fail } from "./errors.mjs";
import { SHA256_PATTERN, UUID_PATTERN } from "./constants.mjs";
import { loadLaunchSettings } from "./launch-settings.mjs";
import { assertNoRedirectedDirectorySegments } from "./filesystem-safety.mjs";
import { openBundledWindowsPrivateStorage, openBundledWindowsPrivateStorageForAppRoot } from "./windows-private-storage-bundle.mjs";

function unsafe() { fail("invalid_checkpoint_directory","Checkpoint storage overlaps active Host files or has an unverified path."); }
const win=path.win32;
function ordinary(value) {
  if(typeof value!=="string" || !/^[a-z]:\\/iu.test(value) ||
    win.normalize(value)!==value || /[\u0000]/u.test(value)) unsafe();
  return value.toLowerCase();
}
function contains(parent,child) {
  const relative=win.relative(parent,child);
  return relative==="" || (!win.isAbsolute(relative) && relative!==".." && !relative.startsWith("..\\"));
}
// Only call with separately checked, canonical ordinary Windows paths.
export function assertSeparateWindowsCheckpointRoot(root, source, managed, launchFile) {
  const checkedRoot=ordinary(root);
  for(const checked of [ordinary(source),ordinary(managed)]) {
    if(contains(checkedRoot,checked)||contains(checked,checkedRoot)) unsafe();
  }
  if(contains(checkedRoot,ordinary(launchFile))) unsafe();
}

async function canonicalDirectory(directory) {
  try {
    await assertNoRedirectedDirectorySegments(directory);
    const actual=await realpath(directory);
    if(ordinary(actual)!==ordinary(directory)) unsafe();
    return actual;
  } catch { unsafe(); }
}

export function validateWindowsCheckpointSlotId(slotId) {
  if(slotId!==undefined && (typeof slotId!=="string" || !UUID_PATTERN.test(slotId) || slotId!==slotId.toLowerCase()))
    fail("invalid_host_checkpoint_request","A canonical private candidate slot UUID is required.");
  return slotId;
}

// Bind the blocked Windows child to the exact verified attempt and packaged
// backend pin. Only the digest crosses the lifecycle environment boundary.
// The live commit must independently reverify all signed records and storage.
export function windowsPrivateSuccessorReviewBinding(input,options) {
  const {projectUuid,revision,manifestHash,descriptorHash,launchSettingsPath,launchSettingsDigest}=input??{};
  const {runtimeRoot,manifestSha256,slotId,expectedManifestHash,expectedDescriptorHash}=options??{};
  if(typeof projectUuid!=="string"||!UUID_PATTERN.test(projectUuid)||projectUuid!==projectUuid.toLowerCase()||
     !Number.isSafeInteger(revision)||revision<1||revision===Number.MAX_SAFE_INTEGER||
     ![manifestHash,descriptorHash,launchSettingsDigest,manifestSha256,expectedManifestHash,expectedDescriptorHash].every(v=>typeof v==="string"&&SHA256_PATTERN.test(v)))
    fail("invalid_host_checkpoint_request","Exact Windows successor review identity is required.");
  validateWindowsCheckpointSlotId(slotId);
  ordinary(launchSettingsPath);ordinary(runtimeRoot);
  return createHash("sha256").update(JSON.stringify(["windows-private-successor-v1",projectUuid,revision,
    manifestHash,descriptorHash,launchSettingsPath,launchSettingsDigest,runtimeRoot,manifestSha256,
    slotId??null,expectedManifestHash,expectedDescriptorHash])).digest("hex");
}

export function openWindowsHostCheckpointSlot(input,{runtimeRoot,manifestSha256,create=false,slotId}={}) {
  return openWindowsHostPrivateSlot(input,{runtimeRoot,manifestSha256,create,slotId,group:"attempts"});
}

// Export IDs occupy a distinct fixed namespace. There is no caller-chosen
// path or fallback to the source candidate directory.
export function openWindowsHostBundleSlot(input,{runtimeRoot,manifestSha256,create=false,bundleId}={}) {
  if(bundleId===undefined) fail("invalid_host_checkpoint_request","An explicit bundle UUID is required.");
  validateWindowsCheckpointSlotId(bundleId);
  return openWindowsHostPrivateSlot(input,{runtimeRoot,manifestSha256,create,slotId:bundleId,group:"exports"});
}

async function openWindowsHostPrivateSlot(input,{runtimeRoot,manifestSha256,create,slotId,group}) {
  if(process.platform!=="win32") fail("checkpoint_platform_unverified","Windows private storage requires the packaged Windows runtime.");
  const {projectUuid,launchSettingsPath,launchSettingsDigest}=input??{};
  if(typeof projectUuid!=="string" || !UUID_PATTERN.test(projectUuid) || projectUuid!==projectUuid.toLowerCase() ||
      typeof launchSettingsDigest!=="string" || !SHA256_PATTERN.test(launchSettingsDigest) ||
      typeof launchSettingsPath!=="string" || !path.isAbsolute(launchSettingsPath) || typeof create!=="boolean")
    fail("invalid_host_checkpoint_request","Canonical Project UUID and pinned Host settings are required.");
  async function pinned() {
    const launch=await loadLaunchSettings(launchSettingsPath,{requireSeedSource:true});
    if(launch.digest!==launchSettingsDigest || launch.settings.projectUuid!==projectUuid)
      fail("host_checkpoint_stale","The pinned Host launch changed.");
    const [source,managed,base]=await Promise.all([
      canonicalDirectory(launch.sourceProjectRoot),canonicalDirectory(launch.managedRoot),canonicalDirectory(launch.base)
    ]);
    return {source,managed,launchFile:path.join(base,path.basename(launch.filePath))};
  }
  validateWindowsCheckpointSlotId(slotId);
  const before=await pinned();
  const args={runtimeRoot,manifestSha256};
  const app=await openBundledWindowsPrivateStorageForAppRoot({...args,create});
  let client,projectClient;
  try {
    const root=await canonicalDirectory(app.root);
    assertSeparateWindowsCheckpointRoot(root,before.source,before.managed,before.launchFile);
    let identity=create?await app.client.ensureDirectory(projectUuid):await app.client.inspectDirectory(projectUuid);
    const projectRoot=path.join(root,projectUuid);
    let slot=projectRoot;
    // The native helper checks this exact identity on bind and every
    // subsequent operation. Never allow a path-only fallback.
    projectClient=await openBundledWindowsPrivateStorage({...args,privateRoot:projectRoot,expectedRoot:identity});
    if(slotId===undefined) {
      client=projectClient;projectClient=undefined;
    } else {
      const directory=create?"ensureDirectory":"inspectDirectory";
      await projectClient[directory](group);
      identity=await projectClient[directory](group+"\\"+slotId);
      slot=path.join(projectRoot,group,slotId);
      client=await openBundledWindowsPrivateStorage({...args,privateRoot:slot,expectedRoot:identity});
      await projectClient.close();projectClient=undefined;
    }
    const after=await pinned();
    assertSeparateWindowsCheckpointRoot(root,after.source,after.managed,after.launchFile);
    if(Object.keys(before).some(key=>ordinary(before[key])!==ordinary(after[key])))
      fail("host_checkpoint_stale","The pinned Host launch changed.");
    await app.client.close();
    return Object.freeze({client,root:slot,identity:Object.freeze({volume:identity.volume,index:identity.index}),created:identity.created});
  } catch(error) {
    await client?.close().catch(()=>{});
    await projectClient?.close().catch(()=>{});
    await app.client.close().catch(()=>{});
    throw error;
  }
}
