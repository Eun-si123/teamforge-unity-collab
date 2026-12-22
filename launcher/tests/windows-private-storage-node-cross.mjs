import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { readFile, stat, rm, rmdir, writeFile, mkdir } from "node:fs/promises";
import { randomUUID, createHash } from "node:crypto";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { WindowsPrivateStorageClient } from "./windows-private-storage-client.mjs";

const [executable, root, mode, manifestPin] = process.argv.slice(2);
if (process.platform !== "win32" || !path.isAbsolute(executable || "") || !path.isAbsolute(root || ""))
  throw new Error("This Windows product-helper test requires the explicit disposable fixture and executable.");
const contract = JSON.parse(await readFile(new URL("./release-contract.json", import.meta.url), "utf8"));
assert.equal(process.versions.node, contract.node.version);
const env = { ...process.env };
if (mode === "--published") {
  const directory = path.dirname(executable);
  const config = JSON.parse(await readFile(path.join(directory, "TeamForge.PrivateStorage.runtimeconfig.json"), "utf8"));
  assert.equal(config.runtimeOptions.framework, undefined);
  assert.equal(config.runtimeOptions.frameworks, undefined);
  assert.ok(config.runtimeOptions.includedFrameworks.some((entry) => entry.name === "Microsoft.NETCore.App"));
  for (const filename of ["hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "System.Private.CoreLib.dll"])
    assert.ok((await stat(path.join(directory, filename))).size > 0);
  // The published helper must not resolve any installed .NET runtime.
  for (const name of Object.keys(env)) if (/^(PATH|DOTNET_ROOT.*)$/iu.test(name)) delete env[name];
  env.DOTNET_ROOT = env.DOTNET_ROOT_X64 = path.join(root, "nonexistent-dotnet");
  env.PATH = path.join(root, "nonexistent-path");
} else if(mode !== "--bundle") assert.equal(mode, undefined);
let client,appFactory,bundleFactory,bundleArguments,slotFactory;
if(mode === "--bundle") {
  assert.match(manifestPin,/^[a-f0-9]{64}$/u);
  const runtimeRoot=executable;
  // This exact source file was already canonical/hash-verified by the
  // packaged Runtime validator. Exercise the real launch factory.
  const {openBundledWindowsPrivateStorage,openBundledWindowsPrivateStorageForAppRoot}=await import(pathToFileURL(path.join(runtimeRoot,
    "backend","project-peer","src","windows-private-storage-bundle.mjs")).href);
  const args={runtimeRoot,manifestSha256:manifestPin,privateRoot:root};
  appFactory=openBundledWindowsPrivateStorageForAppRoot;
  ({openWindowsHostCheckpointSlot:slotFactory}=await import(pathToFileURL(path.join(runtimeRoot,
    "backend","project-peer","src","windows-private-checkpoint-slot.mjs")).href));
  bundleFactory=openBundledWindowsPrivateStorage;
  bundleArguments={runtimeRoot,manifestSha256:manifestPin};
  await assert.rejects(openBundledWindowsPrivateStorage({...args,manifestSha256:"0".repeat(64)}),
    {code:"private_storage_runtime_unverified"});
  const extra=path.join(runtimeRoot,"platforms","win-x64","private-storage","unlisted-test.dll");
  await writeFile(extra,"MZ-fixture",{flag:"wx"});
  try {await assert.rejects(openBundledWindowsPrivateStorage(args),{code:"private_storage_runtime_unverified"});}
  finally {await rm(extra);}
  process.env.DOTNET_ROOT = path.join(root,"nonexistent-dotnet");
  process.env.PATH = path.join(root,"nonexistent-path");
  client=await openBundledWindowsPrivateStorage(args);
} else {
  const child = spawn(executable, [], { stdio: ["pipe", "pipe", "ignore"], windowsHide: true, shell: false, env });
  client = new WindowsPrivateStorageClient(child);
}
try {
  const stage = "node-slot\\.candidate-" + randomUUID() + ".tmp";
  const bytes = Buffer.from("Windows native helper Node bridge signed candidate");
  if (mode !== "--bundle") assert.equal(await client.bind(root), "bound");
  assert.equal(await client.createDirectory("node-slot"), "created");
  assert.equal(await client.writeStage(stage, bytes), "staged");
  assert.deepEqual(await client.read(stage, 1024), bytes);
  assert.equal(await client.seal(stage, bytes), "sealed");
  assert.equal(await client.seal(stage, bytes, { recover: true }), "alreadySealed");
  assert.deepEqual(await client.read("node-slot\\candidate.json", 1024), bytes);
  await assert.rejects(client.createDirectory("..\\escape"), { code: "private_storage_invalid_path" });
  await assert.rejects(client.createDirectory("node-slot"), { code: "private_storage_refused" });
  console.log("PASS actual Windows Node to native private storage helper, exact stage/seal/recover"+(mode === "--published" ? " (self-contained runtime)" : mode === "--bundle" ? " (manifest-pinned production factory)" : ""));
} finally { await client.close(); }

// Hosted Windows bundle fixture only. No caller-supplied app-root path;
// use a fresh random child and never remove a pre-existing root.
if(mode==="--bundle") {
  const first=await appFactory(bundleArguments);
  const slot="fixture-"+randomUUID();
  const childPath=path.join(first.root,slot);
  let createdSlot=false, second, slotClient, productSlot;
  const projectUuid=randomUUID(); let createdProductSlot=false;
  try {
    assert.equal(path.basename(first.root),"TeamForgePrivateCheckpoints");
    await assert.rejects(first.client.inspectDirectory(slot),{code:"private_storage_refused"});
    const created=await first.client.ensureDirectory(slot); createdSlot=created.created;
    assert.equal(createdSlot,true);
    const identity=await first.client.inspectDirectory(slot);
    assert.deepEqual(identity,{volume:created.volume,index:created.index,created:false});
    assert.deepEqual(await first.client.ensureDirectory(slot),identity);
    const wrongIndex=identity.index==="0000000000000001"?"0000000000000002":"0000000000000001";
    await assert.rejects(bundleFactory({...bundleArguments,privateRoot:childPath,expectedRoot:{...identity,index:wrongIndex}}),
      {code:"private_storage_refused"});
    slotClient=await bundleFactory({...bundleArguments,privateRoot:childPath,expectedRoot:identity});
    const stage=".candidate-"+randomUUID()+".tmp";
    const exact=Buffer.from("app root durable test record");
    assert.equal(await slotClient.writeStage(stage,exact),"staged");
    assert.equal(await slotClient.seal(stage,exact),"sealed");
    await slotClient.close();
    await first.client.close();
    second=await appFactory({...bundleArguments,create:false});
    assert.equal(second.root,first.root);assert.equal(second.created,false);
    assert.deepEqual(await second.client.inspectDirectory(slot),identity);
    assert.deepEqual(await second.client.read(slot+"\\candidate.json",1024),exact);
    console.log("PASS actual packaged helper created/reopened fixed owner-private app root and exact identity-bound slot record");
    // Actual Host slot resolution uses a pinned settings file, not a
    // caller-selected slot. A read-only preview cannot create it.
    const launchPath=path.join(root,"launch-slot-fixture.json");
    await mkdir(path.join(root,"Source")); await mkdir(path.join(root,"Managed"));
    const settings=Buffer.from(JSON.stringify({schemaVersion:1,serverAddress:"http://127.0.0.1:1",
      realtimePath:"ws",projectId:"fixture",sessionId:"fixture",projectUuid,sourceProjectRelativePath:"Source",
      projectDescriptorRelativePath:"Source/ProjectSettings/TeamForgeProject.json",managedProjectsRelativePath:"Managed",
      realtimeProtocolVersion:1,transferProtocolVersion:1,manifestSchemaVersion:1,
      authenticationTokenEnvironmentVariable:"PRIVATE_TEST_CODE",ownerKeyEnvironmentVariable:"PRIVATE_TEST_KEY",allowCurrentProjectAsSeedSource:true}));
    await writeFile(launchPath,settings);
    const input={projectUuid,launchSettingsPath:launchPath,launchSettingsDigest:createHash("sha256").update(settings).digest("hex")};
    await assert.rejects(slotFactory({...input,launchSettingsDigest:"0".repeat(64)},{...bundleArguments,create:true}),{code:"host_checkpoint_stale"});
    await assert.rejects(slotFactory(input,bundleArguments),{code:"private_storage_refused"});
    await assert.rejects(second.client.inspectDirectory(projectUuid),{code:"private_storage_refused"});
    // A disposable existing subdirectory of the protected app root cannot
    // be used as a Host source or cache, even with a correct settings pin.
    const overlapUuid=randomUUID(), overlapPath=path.join(childPath,"overlap.json");
    await mkdir(path.join(childPath,"Source"));await mkdir(path.join(childPath,"Managed"));
    const overlap=Buffer.from(JSON.stringify({...JSON.parse(settings),projectUuid:overlapUuid}));
    await writeFile(overlapPath,overlap);
    await assert.rejects(slotFactory({projectUuid:overlapUuid,launchSettingsPath:overlapPath,
      launchSettingsDigest:createHash("sha256").update(overlap).digest("hex")},{...bundleArguments,create:true}),{code:"invalid_checkpoint_directory"});
    await assert.rejects(second.client.inspectDirectory(overlapUuid),{code:"private_storage_refused"});
    productSlot=await slotFactory(input,{...bundleArguments,create:true}); createdProductSlot=productSlot.created;
    assert.equal(productSlot.created,true);assert.equal(path.basename(productSlot.root),projectUuid);
    const productIdentity=productSlot.identity;
    const productStage=".candidate-"+randomUUID()+".tmp";
    assert.equal(await productSlot.client.writeStage(productStage,exact),"staged");
    assert.equal(await productSlot.client.seal(productStage,exact),"sealed");
    const chunk=Buffer.from("private Host asset chunk");
    const hash=createHash("sha256").update(chunk).digest("hex");
    assert.equal(await productSlot.client.putChunk(hash,chunk),"stored");
    assert.equal(await productSlot.client.putChunk(hash,chunk),"alreadyStored");
    assert.deepEqual(await productSlot.client.readChunk(hash,chunk.length),chunk);
    await assert.rejects(productSlot.client.readChunk(hash,chunk.length-1),{code:"private_storage_refused"});
    const maximum=Buffer.alloc(4*1024*1024);
    for(let i=0;i<maximum.length;i++)maximum[i]=i%251;
    const maximumHash=createHash("sha256").update(maximum).digest("hex");
    assert.equal(await productSlot.client.putChunk(maximumHash,maximum),"stored");
    assert.deepEqual(await productSlot.client.readChunk(maximumHash,maximum.length),maximum);
    await assert.rejects(productSlot.client.putChunk(hash,Buffer.alloc(maximum.length+1)),{code:"private_storage_invalid_data"});
    await productSlot.client.close();productSlot=null;
    productSlot=await slotFactory(input,bundleArguments);
    assert.equal(productSlot.created,false);assert.deepEqual(productSlot.identity,productIdentity);
    assert.deepEqual(await productSlot.client.read("candidate.json",1024),exact);
    assert.deepEqual(await productSlot.client.readChunk(hash,chunk.length),chunk);
    assert.equal(await productSlot.client.putChunk(hash,chunk),"alreadyStored");
    assert.deepEqual(await productSlot.client.readChunk(maximumHash,maximum.length),maximum);
    await productSlot.client.close();productSlot=null;
    console.log("PASS real packaged Host UUID slot: stale and read-only missing refusal, create, seal, inspect and exact recovery");
  } finally {
    if(productSlot)await productSlot.client.close().catch(()=>{});
    if(slotClient)await slotClient.close().catch(()=>{});
    await first.client.close().catch(()=>{});
    if(second) await second.client.close();
    if(createdSlot) await rm(childPath,{recursive:true});
    if(createdProductSlot) await rm(path.join(first.root,projectUuid),{recursive:true});
    if(first.created) await rmdir(first.root);
  }
}
