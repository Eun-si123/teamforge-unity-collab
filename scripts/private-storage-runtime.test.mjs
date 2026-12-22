import assert from "node:assert/strict";
import { mkdtemp, mkdir, rm, writeFile, symlink, rename } from "node:fs/promises";
import path from "node:path";
import os from "node:os";
import test from "node:test";
import { inspectPrivateStoragePayload, verifyPrivateStoragePayload, PRIVATE_STORAGE_DIRECTORY } from "./private-storage-runtime.mjs";

const version = "10.0.11";
async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), "teamforge-private-runtime-"));
  t.after(()=>rm(root,{recursive:true,force:true}));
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
  const manifest={platforms:[{id:"win-x64",privateStorage:info.platform}],files:info.files};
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
