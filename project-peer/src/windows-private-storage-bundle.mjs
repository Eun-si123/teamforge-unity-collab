// Internal Windows packaged-runtime path. The caller must supply the Runtime
// root and manifest SHA-256 obtained from the trusted product runtime pin.
// This does not accept a helper executable, environment override or PATH.
import { createHash } from "node:crypto";
import { spawn } from "node:child_process";
import { lstat, readFile, realpath } from "node:fs/promises";
import path from "node:path";
import { verifyPrivateStoragePayload, PRIVATE_STORAGE_EXECUTABLE } from "./private-storage-runtime-layout.mjs";
import { WindowsPrivateStorageClient } from "./windows-private-storage-client.mjs";

const SHA256 = /^[a-f0-9]{64}$/u;
const MAX_MANIFEST = 2 * 1024 * 1024;
const NODE_PATH = "platforms/win-x64/node.exe";
const samePath = (a,b) => process.platform === "win32" ? a.toLowerCase() === b.toLowerCase() : a === b;
function unavailable() { return Object.assign(new Error("Packaged Windows private storage could not be verified."),{code:"private_storage_runtime_unverified"}); }

export async function resolveBundledWindowsPrivateStorage(runtimeRoot, manifestSha256) {
  try {
    if (typeof runtimeRoot !== "string" || !path.isAbsolute(runtimeRoot) ||
        typeof manifestSha256 !== "string" || !SHA256.test(manifestSha256)) throw unavailable();
    const root = path.resolve(runtimeRoot);
    if (!["Runtime~","Runtime"].includes(path.basename(root))) throw unavailable();
    const dir = await lstat(root);
    if (!dir.isDirectory() || dir.isSymbolicLink() || !samePath(root,await realpath(root))) throw unavailable();
    const manifestPath = path.join(root,"runtime-manifest.json");
    const before = await lstat(manifestPath);
    if (!before.isFile() || before.isSymbolicLink() || before.size < 1 || before.size > MAX_MANIFEST) throw unavailable();
    const bytes = await readFile(manifestPath);
    const after = await lstat(manifestPath);
    if (!after.isFile() || after.isSymbolicLink() || bytes.length !== before.size || after.size !== before.size ||
        after.ino !== before.ino || after.dev !== before.dev || after.mtimeMs !== before.mtimeMs ||
        after.ctimeMs !== before.ctimeMs || createHash("sha256").update(bytes).digest("hex") !== manifestSha256) throw unavailable();
    const manifest = JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(bytes));
    if (manifest.schemaVersion !== 1 || manifest.backendContractVersion !== 1 ||
        !Array.isArray(manifest.platforms) || !Array.isArray(manifest.files) || manifest.files.length < 1 ||
        manifest.files.length > 10000) throw unavailable();
    const platforms = manifest.platforms.filter(item=>item.id==="win-x64");
    if (platforms.length !== 1) throw unavailable();
    const platform = platforms[0];
    if (platform.os !== "win32" || platform.architecture !== "x64" || platform.executable !== NODE_PATH ||
        !SHA256.test(platform.sha256 ?? "")) throw unavailable();
    const nodeRecords = manifest.files.filter(item=>item.path===NODE_PATH);
    if (nodeRecords.length !== 1 || nodeRecords[0].sha256 !== platform.sha256 ||
        !Number.isSafeInteger(nodeRecords[0].size) || nodeRecords[0].size <= 0) throw unavailable();
    await verifyPrivateStoragePayload(root,manifest,platform.privateStorage?.dotnetRuntimeVersion);
    return Object.freeze({root,node:path.join(root,...NODE_PATH.split("/")),
      executable:path.join(root,...PRIVATE_STORAGE_EXECUTABLE.split("/"))});
  } catch (error) {
    // Never expose user paths or manifest contents through a bridge reply.
    if(error?.code==="private_storage_runtime_unverified") throw error;
    throw unavailable();
  }
}

// This factory is the real private helper process owner. Only a bundled
// Windows x64 Node runtime may start it, and bind must succeed before
// returning. No global env, arbitrary executable or shell selection.
async function launchBundledWindowsPrivateStorage({runtimeRoot, manifestSha256}, bind) {
  if(process.platform!=="win32" || process.arch!=="x64") throw unavailable();
  const verified = await resolveBundledWindowsPrivateStorage(runtimeRoot,manifestSha256);
  if(!samePath(path.resolve(process.execPath),verified.node)) throw unavailable();
  const env = {};
  for(const name of ["SystemRoot","WINDIR","TEMP","TMP"]) {
    const value = process.env[name];
    if(typeof value==="string" && value.length) env[name]=value;
  }
  // The product's verified package is trust-scoped; path-based spawn does
  // not claim protection against a malicious same-user package replacement.
  let child,client;
  try {
    child = spawn(verified.executable,[],{cwd:path.dirname(verified.executable),env,
      shell:false,windowsHide:true,stdio:["pipe","pipe","ignore"]});
    client = new WindowsPrivateStorageClient(child);
    return await bind(client);
  } catch(error) {
    if(client) await client.close().catch(()=>{});
    else if(child && child.exitCode===null && child.signalCode===null) child.kill();
    if(typeof error?.code==="string" && /^private_storage_[a-z_]+$/u.test(error.code))
      throw Object.assign(new Error(error.code),{code:error.code});
    throw unavailable();
  }
}

export function openBundledWindowsPrivateStorage({runtimeRoot, manifestSha256, privateRoot, expectedRoot}) {
  return launchBundledWindowsPrivateStorage({runtimeRoot,manifestSha256},async client=>{
    const state=expectedRoot===undefined?await client.bind(privateRoot):await client.bindVerifiedRoot(privateRoot,expectedRoot);
    if(state!=="bound") throw unavailable();
    return client;
  });
}

export function openBundledWindowsPrivateStorageForAppRoot({runtimeRoot,manifestSha256,create=true}) {
  if(typeof create!=="boolean") throw unavailable();
  return launchBundledWindowsPrivateStorage({runtimeRoot,manifestSha256},async client=>{
    const appRoot=await client.bindAppRoot({create});
    return Object.freeze({client,...appRoot});
  });
}

// Separate owner-local native generation binding; no public bridge routing.
export function openBundledWindowsManagedGeneration({runtimeRoot,manifestSha256,managedRoot,descriptorHash,create=false}) {
  return launchBundledWindowsPrivateStorage({runtimeRoot,manifestSha256},async client=>{
    const generation=await client.bindManagedGeneration(managedRoot,descriptorHash,{create});
    return Object.freeze({client,...generation});
  });
}

// Read-only, one-shot fixed generation eligibility. A caller must still
// prove the signed A cut, exact B bytes, current decision and exclusions.
export function inspectBundledWindowsZeroWalGeneration({runtimeRoot,manifestSha256,managedRoot,descriptorHash,successor}){
  return launchBundledWindowsPrivateStorage({runtimeRoot,manifestSha256},async client=>{
    try{return await client.inspectZeroWalGeneration(managedRoot,descriptorHash,{successor});}
    finally{await client.close();}
  });
}

// Separate fixed route marker operation. No caller-specified relative path
// and no ordinary Host bridge is exposed by this packaged factory.
export function openBundledWindowsManagedRoute({runtimeRoot,manifestSha256,managedRoot,projectUuid,descriptorHash,mode="existing"}) {
  return launchBundledWindowsPrivateStorage({runtimeRoot,manifestSha256},async client=>{
    const route=await client.bindManagedRoute(managedRoot,projectUuid,descriptorHash,{mode});
    return Object.freeze({client,...route});
  });
}

// The caller must hold the ordinary publication/descriptor CAS mutex and
// validate exact previous and candidate metadata. No public bridge mapping.
export function replaceBundledWindowsReviewedPointer({runtimeRoot,manifestSha256,managedRoot,projectUuid,oldSha256,data,validateOnly=false}){
  return launchBundledWindowsPrivateStorage({runtimeRoot,manifestSha256},async client=>{
    try{return await client.replaceReviewedPointer(managedRoot,projectUuid,oldSha256,data,{validateOnly});}
    finally{await client.close();}
  });
}

export function replaceBundledWindowsReviewedSource({runtimeRoot,manifestSha256,sourceRoot,oldSha256,data,validateOnly=false}){
  return launchBundledWindowsPrivateStorage({runtimeRoot,manifestSha256},async client=>{
    try{return await client.replaceReviewedSource(sourceRoot,oldSha256,data,{validateOnly});}
    finally{await client.close();}
  });
}
