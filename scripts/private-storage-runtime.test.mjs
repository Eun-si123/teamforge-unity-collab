import assert from "node:assert/strict";
import { mkdtemp, mkdir, rm, writeFile, symlink, rename } from "node:fs/promises";
import path from "node:path";
import os from "node:os";
import { createHash } from "node:crypto";
import { resolveBundledWindowsPrivateStorage, openBundledWindowsPrivateStorage } from "../project-peer/src/windows-private-storage-bundle.mjs";
import test from "node:test";
import { inspectPrivateStoragePayload, verifyPrivateStoragePayload, PRIVATE_STORAGE_DIRECTORY } from "../project-peer/src/private-storage-runtime-layout.mjs";

const version = "10.0.11";
async function fixture(t) {
  const parent = await mkdtemp(path.join(os.tmpdir(), "teamforge-private-runtime-"));
  const root = path.join(parent,"Runtime~");
  t.after(()=>rm(parent,{recursive:true,force:true}));
  const dir = path.join(root, ...PRIVATE_STORAGE_DIRECTORY.split("/"));
  await mkdir(dir,{recursive:true});
  const put=(name,bytes)=>writeFile(path.join(dir,name),bytes);
  for (const name of ["TeamForge.PrivateStorage.exe","TeamForge.PrivateStorage.dll","TeamForge.Launcher.Core.dll",
    "hostfxr.dll","hostpolicy.dll","coreclr.dll","System.Private.CoreLib.dll"]) await put(name,"MZ-test bytes");
  const config={runtimeOptions:{tfm:"net10.0",includedFrameworks:[{name:"Microsoft.NETCore.App",version}]}};
  await put("TeamForge.PrivateStorage.runtimeconfig.json",JSON.stringify(config));
  await put("TeamForge.PrivateStorage.deps.json",JSON.stringify({runtimeTarget:{name:".NETCoreApp,Version=v10.0/win-x64"}}));
  await put("LICENSE.TXT","fixture license");
  const info=await inspectPrivateStoragePayload(root,version);
  const node={path:"platforms/win-x64/node.exe",size:42,sha256:"a".repeat(64)};
  const manifest={schemaVersion:1,backendContractVersion:1,
    platforms:[{id:"win-x64",os:"win32",architecture:"x64",executable:node.path,sha256:node.sha256,privateStorage:info.platform}],
    files:[...info.files,node]};
  return {root,dir,put,config,manifest,info};
}
test("exact self-contained private payload matches manifest inventory",async t=>{
  const f=await fixture(t);
  assert.deepEqual(await verifyPrivateStoragePayload(f.root,f.manifest,version),f.info);
});
test("reject extra DLL, changed bytes, missing file and metadata identity drift",async t=>{
  const f=await fixture(t);
  await f.put("extra.dll","MZ-other");
  await assert.rejects(verifyPrivateStoragePayload(f.root,f.manifest,version),/inventory differs/);
  await rm(path.join(f.dir,"extra.dll"));
  await f.put("coreclr.dll","MZ-different");
  await assert.rejects(verifyPrivateStoragePayload(f.root,f.manifest,version),/inventory differs/);
  await rm(path.join(f.dir,"hostfxr.dll"));
  await assert.rejects(verifyPrivateStoragePayload(f.root,f.manifest,version),/Incomplete/);
});
test("reject forged metadata, framework-dependent config and wrong runtime version",async t=>{
  const f=await fixture(t);
  const wrong=structuredClone(f.manifest); wrong.platforms[0].privateStorage.executable="elsewhere.exe";
  await assert.rejects(verifyPrivateStoragePayload(f.root,wrong,version),/identity differs/);
  f.config.runtimeOptions.framework={name:"Microsoft.NETCore.App",version};
  await f.put("TeamForge.PrivateStorage.runtimeconfig.json",JSON.stringify(f.config));
  await assert.rejects(inspectPrivateStoragePayload(f.root,version));
  delete f.config.runtimeOptions.framework;
  f.config.runtimeOptions.includedFrameworks[0].version="10.0.1";
  await f.put("TeamForge.PrivateStorage.runtimeconfig.json",JSON.stringify(f.config));
  await assert.rejects(inspectPrivateStoragePayload(f.root,version),/pinned self-contained/);
});
test("reject debug artifact and case-collision",async t=>{
  const f=await fixture(t);
  await f.put("TeamForge.PrivateStorage.pdb","not a release artifact");
  await assert.rejects(inspectPrivateStoragePayload(f.root,version),/Unexpected/);
  await rm(path.join(f.dir,"TeamForge.PrivateStorage.pdb"));
  if(process.platform!=="win32"){
    await f.put("CORECLR.dll","MZ-duplicate");
    await assert.rejects(inspectPrivateStoragePayload(f.root,version),/collision/);
  }
});
test("reject redirected ancestor and redirected file",async t=>{
  if(process.platform==="win32") return t.skip("requires symlink permission; CI native storage tests cover junctions");
  const f=await fixture(t);
  await rename(f.dir,f.dir+"-real");
  await symlink(f.dir+"-real",f.dir,"dir");
  await assert.rejects(inspectPrivateStoragePayload(f.root,version),/redirected/);
  await rm(f.dir);await rename(f.dir+"-real",f.dir);
  await rename(path.join(f.dir,"coreclr.dll"),path.join(f.dir,"coreclr-copy.dll"));
  await symlink("coreclr-copy.dll",path.join(f.dir,"coreclr.dll"));
  await assert.rejects(inspectPrivateStoragePayload(f.root,version),/redirected/);
});

test("runtime factory resolves only a manifest-pinned helper",async t=>{
  const f=await fixture(t);
  const pin=async ()=>{
    const bytes=Buffer.from(JSON.stringify(f.manifest));
    await writeFile(path.join(f.root,"runtime-manifest.json"),bytes);
    return createHash("sha256").update(bytes).digest("hex");
  };
  const hash=await pin();
  const result=await resolveBundledWindowsPrivateStorage(f.root,hash);
  assert.equal(result.executable,path.join(f.dir,"TeamForge.PrivateStorage.exe"));
  assert.equal(result.node,path.join(f.root,"platforms","win-x64","node.exe"));
  await assert.rejects(resolveBundledWindowsPrivateStorage(f.root,"0".repeat(64)),{code:"private_storage_runtime_unverified"});
  if(process.platform!=="win32") await assert.rejects(openBundledWindowsPrivateStorage({runtimeRoot:f.root,manifestSha256:hash,privateRoot:f.dir}),{code:"private_storage_runtime_unverified"});
  await f.put("unexpected.dll","MZ-unlisted");
  await assert.rejects(resolveBundledWindowsPrivateStorage(f.root,hash),{code:"private_storage_runtime_unverified"});
  await rm(path.join(f.dir,"unexpected.dll"));
  f.manifest.platforms[0].privateStorage.executable="platforms/win-x64/evil.exe";
  await assert.rejects(resolveBundledWindowsPrivateStorage(f.root,await pin()),{code:"private_storage_runtime_unverified"});
});
