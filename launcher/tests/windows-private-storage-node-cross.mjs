import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { once } from "node:events";
import { createServer } from "node:net";
import { readFile, stat, rm, rmdir, writeFile, mkdir, rename, readdir, unlink } from "node:fs/promises";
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
let client,appFactory,bundleFactory,bundleArguments,slotFactory,buildManifest,validateManifest,generateIdentity,createDescriptor,validateDescriptor,makeStore,verifyContent;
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
  const importPeer=name=>import(pathToFileURL(path.join(runtimeRoot,"backend","project-peer","src",name)).href);
  ({buildManifest,validateManifest}=await importPeer("manifest.mjs"));
  ({generateIdentity}=await importPeer("identity.mjs"));
  ({createDescriptor,validateDescriptor}=await importPeer("descriptor.mjs"));
  ({createWindowsPrivateCheckpointStore:makeStore}=await importPeer("windows-private-checkpoint-store.mjs"));
  ({verifyPrivateCheckpointContent:verifyContent}=await importPeer("private-checkpoint-content.mjs"));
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

// Actual independent helper processes: an exclusive native lease is
// kernel-owned, not inferred from PID, a timestamp, or a stale marker.
if(mode!=="--bundle") {
  const children=[];
  function newUnbound() {
    const child=spawn(executable,[],{stdio:["pipe","pipe","ignore"],windowsHide:true,shell:false,env});
    const client=new WindowsPrivateStorageClient(child);
    children.push({child,client});return {child,client};
  }
  async function newBound(directory) {
    const bound=newUnbound();await bound.client.bind(directory);return bound;
  }
  try {
    const admin=await newBound(root);
    for(const name of ["lease-one","lease-two","lease-unsafe","lease-parent-exit"]) await admin.client.createDirectory(name);
    const first=await newBound(path.join(root,"lease-one"));
    const rival=await newBound(path.join(root,"lease-one"));
    const separate=await newBound(path.join(root,"lease-two"));
    assert.equal(await first.client.acquirePrepareLease(),"acquired");
    await assert.rejects(first.client.acquirePrepareLease(),{code:"private_storage_refused"});
    await assert.rejects(rival.client.acquirePrepareLease(),{code:"private_storage_refused"});
    assert.equal(await separate.client.acquirePrepareLease(),"acquired");
    // A clean close must release the handle.
    await first.client.close();
    assert.equal(await rival.client.acquirePrepareLease(),"acquired");
    const retry=await newBound(path.join(root,"lease-one"));
    await assert.rejects(retry.client.acquirePrepareLease(),{code:"private_storage_refused"});
    assert.equal(await rival.client.readCheckpointRecord("candidate",1024),null);
    assert.equal(await rival.client.readCheckpointRecord("intent",1024),null);
    const intentBytes=Buffer.from("fixed private preparation intent");
    const intentStage=".prepare-intent-"+randomUUID()+".tmp";
    await assert.rejects(retry.client.writePrepareIntent(intentStage,intentBytes),{code:"private_storage_refused"});
    assert.equal(await rival.client.writePrepareIntent(intentStage,intentBytes),"staged");
    assert.equal(await rival.client.sealPrepareIntent(intentStage,intentBytes),"sealed");
    // Kill the actual native helper after committing an immutable intent;
    // the marker remains, but the OS releases the lock without trusting a PID.

    const exited=once(rival.child,"exit");
    rival.child.kill("SIGKILL");
    await exited;
    assert.ok(rival.child.exitCode!==0 || rival.child.signalCode!==null);
    assert.equal(await retry.client.acquirePrepareLease(),"acquired");
    assert.equal(await retry.client.readCheckpointRecord("candidate",1024),null);
    assert.deepEqual(await retry.client.readCheckpointRecord("intent",1024),intentBytes);
    assert.equal(await retry.client.sealPrepareIntent(intentStage,intentBytes,{recover:true}),"alreadySealed");
    console.log("PASS actual Windows killed helper preserves exact preparation intent without committing candidate");
    assert.equal(await retry.client.readCheckpointRecord("candidate",1024),null);

    // Validate the new fixed native generation name and exclusive lease with
    // actual independent Windows helper processes. Schema is tested below
    // through the packaged Node generation path.
    await admin.client.createDirectory("lease-generation");
    const genRoot=path.join(root,"lease-generation");
    const gen=await newBound(genRoot);
    const genRival=await newBound(genRoot);
    const scratchName=".g-"+randomUUID().replaceAll("-","");
    const scratchRelative=scratchName+"\\g.db";
    await gen.client.createDirectory(scratchName);
    await assert.rejects(gen.client.reserveGenerationScratch("candidate.json"),{code:"private_storage_invalid_path"});
    assert.equal(await gen.client.reserveGenerationScratch(scratchRelative),"reserved");
    await assert.rejects(genRival.client.reserveGenerationScratch(scratchRelative),{code:"private_storage_refused"});
    assert.equal((await stat(path.join(genRoot,scratchRelative))).size,0);
    const genBytes=Buffer.from("closed generation fixture");
    const genStage=".candidate-"+randomUUID()+".tmp";
    assert.equal(await gen.client.readCheckpointRecord("generation",1024),null);
    await gen.client.writeStage(genStage,genBytes);
    await assert.rejects(gen.client.sealGeneration(genStage,genBytes),{code:"private_storage_refused"});
    await gen.client.acquirePrepareLease();
    await assert.rejects(genRival.client.acquirePrepareLease(),{code:"private_storage_refused"});
    assert.equal(await gen.client.sealGeneration(genStage,genBytes),"sealed");
    const genExited=once(gen.child,"exit");gen.child.kill("SIGKILL");await genExited;
    await genRival.client.acquirePrepareLease();
    assert.deepEqual(await genRival.client.readCheckpointRecord("generation",1024),genBytes);
    assert.equal(await genRival.client.sealGeneration(genStage,genBytes,{recover:true}),"alreadySealed");
    await assert.rejects(genRival.client.sealGeneration(genStage,Buffer.from("wrong"),{recover:true}),{code:"private_storage_refused"});
    assert.equal(await genRival.client.readCheckpointRecord("candidate",1024),null);
    assert.deepEqual(await genRival.client.readCheckpointRecord("generation",1024),genBytes);
    console.log("PASS actual Windows fixed generation seal and helper restart; candidate unchanged");

    // A managed generation binds a strictly narrower protected leaf under
    // an existing trusted parent. A killed helper can leave the exact stage
    // for the next native owner without granting arbitrary slot operations.
    await admin.client.createDirectory("managed-fixture");
    await admin.client.createDirectory("managed-fixture\\.teamforge-coordinator");
    await admin.client.createDirectory("managed-fixture\\.teamforge-coordinator\\generations");
    const managedFixture=path.join(root,"managed-fixture"), hash="a".repeat(64);
    const expectedStage=".g.tmp";
    const longStageLength=path.join(managedFixture,".teamforge-coordinator","generations",hash,".candidate-aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.tmp").length;
    const shortStageLength=path.join(managedFixture,".teamforge-coordinator","generations",hash,expectedStage).length;
    console.log(`WINDOWS_NATIVE_MANAGED_STAGE_PATH_LENGTHS: prior ${longStageLength}; short ${shortStageLength}`);
    const managedFirst=newUnbound();
    assert.equal((await managedFirst.client.bindManagedGeneration(managedFixture,hash,{create:true})).created,true);
    await assert.rejects(managedFirst.client.writeStage(expectedStage,genBytes),{code:"private_storage_refused"});
    await managedFirst.client.acquirePrepareLease();
    await assert.rejects(managedFirst.client.writeStage(genStage,genBytes),{code:"private_storage_refused"});
    await assert.rejects(managedFirst.client.createDirectory("foreign"),{code:"private_storage_refused"});
    await managedFirst.client.writeStage(expectedStage,genBytes);
    const managedExit=once(managedFirst.child,"exit");managedFirst.child.kill("SIGKILL");await managedExit;
    const managedRetry=newUnbound();
    assert.equal((await managedRetry.client.bindManagedGeneration(managedFixture,hash,{create:true})).created,false);
    await managedRetry.client.acquirePrepareLease();
    assert.deepEqual(await managedRetry.client.read(expectedStage,1024),genBytes);
    assert.equal(await managedRetry.client.sealManagedGeneration(genBytes),"sealed");
    await managedRetry.client.close();
    const managedRead=newUnbound();
    assert.equal((await managedRead.client.bindManagedGeneration(managedFixture,hash)).created,false);
    assert.deepEqual(await managedRead.client.readCheckpointRecord("generation",1024),genBytes);
    await assert.rejects(managedRead.client.acquirePrepareLease(),{code:"private_storage_refused"});
    await assert.rejects(managedRead.client.readCheckpointRecord("candidate",1024),{code:"private_storage_refused"});
    await managedRead.client.close();
    const absent=newUnbound();
    await assert.rejects(absent.client.bindManagedGeneration(managedFixture,"b".repeat(64)),{code:"private_storage_refused"});
    await assert.rejects(stat(path.join(managedFixture,".teamforge-coordinator","generations","b".repeat(64))),{code:"ENOENT"});
    console.log("PASS managed protected generation exact stage survives killed helper; read-only binding refuses writes");

    // Fixed empty route marker must not create parents, adopt an arbitrary
    // directory or grant any file operation, even with create enabled.
    await admin.client.createDirectory("managed-fixture\\.teamforge-coordinator\\generation-routes");
    const routeProject="7ae50b10-04d9-4a87-a35a-bce362fdbc48", routeHash="c".repeat(64);
    const routeParent=path.join(managedFixture,".teamforge-coordinator","generation-routes",routeProject);
    const routePath=path.join(routeParent,routeHash);
    console.log("WINDOWS_NATIVE_MANAGED_ROUTE_PATH_LENGTH: "+routePath.length);
    const parentMissing=newUnbound();
    await assert.rejects(parentMissing.client.bindManagedRoute(managedFixture,routeProject,routeHash,{mode:"create"}),{code:"private_storage_refused"});
    await assert.rejects(parentMissing.client.bindManagedRoute(managedFixture,routeProject,routeHash,{mode:"absent"}),{code:"private_storage_refused"});
    await parentMissing.client.close();
    await assert.rejects(stat(routeParent),{code:"ENOENT"});
    await admin.client.createDirectory("managed-fixture\\.teamforge-coordinator\\generation-routes\\"+routeProject);
    const routeAbsent=newUnbound();
    await assert.rejects(routeAbsent.client.bindManagedRoute(managedFixture,routeProject,routeHash),{code:"private_storage_refused"});
    await routeAbsent.client.close();
    await assert.rejects(stat(routePath),{code:"ENOENT"});
    const checkedAbsent=newUnbound();
    assert.deepEqual(await checkedAbsent.client.bindManagedRoute(managedFixture,routeProject,routeHash,{mode:"absent"}),{root:routePath,created:false});
    await checkedAbsent.client.close();
    await assert.rejects(stat(routePath),{code:"ENOENT"});
    const route=newUnbound();
    assert.deepEqual(await route.client.bindManagedRoute(managedFixture,routeProject,routeHash,{mode:"create"}),{root:routePath,created:true});
    await assert.rejects(route.client.createDirectory("foreign"),{code:"private_storage_refused"});
    await assert.rejects(route.client.acquirePrepareLease(),{code:"private_storage_refused"});
    await route.client.close();
    const occupied=newUnbound();
    await assert.rejects(occupied.client.bindManagedRoute(managedFixture,routeProject,routeHash,{mode:"absent"}),{code:"private_storage_refused"});
    await occupied.client.close();
    const routeRead=newUnbound();
    assert.deepEqual(await routeRead.client.bindManagedRoute(managedFixture,routeProject,routeHash),{root:routePath,created:false});
    await routeRead.client.close();
    const foreign=path.join(routePath,"unexpected");
    await writeFile(foreign,"fixture retained");
    const nonempty=newUnbound();
    await assert.rejects(nonempty.client.bindManagedRoute(managedFixture,routeProject,routeHash),{code:"private_storage_refused"});
    await assert.rejects(nonempty.client.bindManagedRoute(managedFixture,routeProject,routeHash,{mode:"create"}),{code:"private_storage_refused"});
    await nonempty.client.close();
    assert.equal(await readFile(foreign,"utf8"),"fixture retained");
    console.log("WINDOWS_NATIVE_MANAGED_ROUTE: fixed protected empty leaf, read-only absent refusal, nonempty retained, no descendant operations");

    // Real one-shot JSON record replacement through the packaged stdio
    // protocol, using ordinary inherited files under disposable parents.
    const reviewedRoot=path.join(root,"reviewed-fixture");
    await admin.client.createDirectory("reviewed-fixture");
    await admin.client.createDirectory("reviewed-fixture\\"+routeProject);
    await admin.client.createDirectory("reviewed-fixture\\"+routeProject+"\\metadata");
    await admin.client.createDirectory("reviewed-fixture\\ProjectSettings");
    const original=Buffer.from('{"A":1}'), nextRecord=Buffer.from('{"B":2}');
    const originalDigest=createHash("sha256").update(original).digest("hex");
    const nextDigest=createHash("sha256").update(nextRecord).digest("hex");
    for(const [kind,target] of [["pointer",path.join(reviewedRoot,routeProject,"metadata","published.json")],
        ["source",path.join(reviewedRoot,"ProjectSettings","TeamForgeProject.json")]]){
      await writeFile(target,original,{flag:"wx"});
      const call=(owner,digest,validateOnly=false)=>kind==="pointer"
        ?owner.replaceReviewedPointer(reviewedRoot,routeProject,digest,nextRecord,{validateOnly})
        :owner.replaceReviewedSource(reviewedRoot,digest,nextRecord,{validateOnly});
      const check=newUnbound();
      assert.equal(await call(check.client,originalDigest,true),nextDigest);
      await assert.rejects(call(check.client,originalDigest),{code:"private_storage_invalid_root"});
      await check.client.close();
      assert.deepEqual(await readFile(target),original);
      assert.deepEqual((await readdir(path.dirname(target))).filter(name=>name.startsWith(".m5-")),[]);
      const staleCheck=newUnbound();
      await assert.rejects(call(staleCheck.client,nextDigest,true),{code:"private_storage_refused"});
      await staleCheck.client.close();
      assert.deepEqual(await readFile(target),original);
      assert.deepEqual((await readdir(path.dirname(target))).filter(name=>name.startsWith(".m5-")),[]);

      const stale=newUnbound();
      await assert.rejects(call(stale.client,nextDigest),{code:"private_storage_refused"});
      await assert.rejects(call(stale.client,originalDigest),{code:"private_storage_invalid_root"});
      await stale.client.close();
      assert.deepEqual(await readFile(target),original);
      const exact=newUnbound();
      assert.equal(await call(exact.client,originalDigest),nextDigest);
      await assert.rejects(exact.client.acquirePrepareLease(),{code:"private_storage_refused"});
      await exact.client.close();
      assert.deepEqual(await readFile(target),nextRecord);
    }
    console.log("WINDOWS_NATIVE_REVIEWED_PROTOCOL: nonmutating pointer/source eligibility and exact replacements, stale digest refusal, one-shot child");

    const unsafe=path.join(root,"lease-unsafe");
    const marker=path.join(unsafe,".prepare.windows.lock");
    await writeFile(marker,"unrecognized marker",{flag:"wx"});
    const bad=await newBound(unsafe);
    await assert.rejects(bad.client.acquirePrepareLease(),{code:"private_storage_refused"});
    assert.equal(await readFile(marker,"utf8"),"unrecognized marker");
    // Kill the owning Node process, not its native child. Closing inherited
    // stdio must cause the orphaned helper to exit and release its lease.
    const ownerRoot=path.join(root,"lease-parent-exit");
    const ownerScript=`
      const [exe,dir,url]=process.argv.slice(1);
      const {spawn}=await import("node:child_process");
      const {WindowsPrivateStorageClient}=await import(url);
      const child=spawn(exe,[],{stdio:["pipe","pipe","ignore"],windowsHide:true,shell:false});
      const client=new WindowsPrivateStorageClient(child);
      await client.bind(dir);await client.acquirePrepareLease();
      process.stdout.write("LEASE_READY\\n");
      await new Promise(()=>{});
    `;
    const parentOwner=spawn(process.execPath,["--input-type=module","-e",ownerScript,executable,ownerRoot,
      new URL("./windows-private-storage-client.mjs",import.meta.url).href],{stdio:["ignore","pipe","ignore"],windowsHide:true,shell:false,env});
    try {
      await new Promise((resolve,reject)=>{
        let buffer="";
        const timer=setTimeout(()=>reject(Error("Owner helper did not become ready.")),10000);
        parentOwner.stdout.on("data",chunk=>{
          buffer+=chunk.toString();
          if(buffer.includes("LEASE_READY\n")) {clearTimeout(timer);resolve();}
        });
        parentOwner.once("exit",()=>{clearTimeout(timer);reject(Error("Owner exited before readiness."));});
      });
      const remaining=await newBound(ownerRoot);
      await assert.rejects(remaining.client.acquirePrepareLease(),{code:"private_storage_refused"});
      const ownerExited=once(parentOwner,"exit");parentOwner.kill("SIGKILL");await ownerExited;
      let acquired=false;
      for(let i=0;i<30&&!acquired;i++){
        try {assert.equal(await remaining.client.acquirePrepareLease(),"acquired");acquired=true;}
        catch(error){assert.equal(error.code,"private_storage_refused");await new Promise(resolve=>setTimeout(resolve,100));}
      }
      assert.equal(acquired,true,"Native helper retained its lease after parent death.");
      console.log("PASS actual Windows Node parent death releases native helper prepare lease");
    } finally {
      if(parentOwner.exitCode===null&&parentOwner.signalCode===null){const exited=once(parentOwner,"exit");parentOwner.kill("SIGKILL");await exited;}
    }
    console.log("PASS real Windows prepare lease contention, clean close, killed helper recovery, independent slots and unsafe marker refusal");
  } finally {
    for(const entry of children.reverse()) await entry.client.close().catch(()=>{});
  }
}

// Hosted Windows bundle fixture only. No caller-supplied app-root path;
// use a fresh random child and never remove a pre-existing root.
if(mode==="--bundle") {
  console.log("WINDOWS_NATIVE_BEGIN_BUNDLE");
  const first=await appFactory(bundleArguments);
  const slot="fixture-"+randomUUID();
  const childPath=path.join(first.root,slot);
  let createdSlot=false, second, slotClient, productSlot;
  const projectUuid=randomUUID(); let createdProductSlot=false;
  const prepareUuid=randomUUID(); let createdPrepareSlot=false, prepareSlot, liveHost, editingSocket;
  const previousRuntimeKind=process.env.TEAMFORGE_RUNTIME_KIND;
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
    const source=path.join(root,"Source");
    for(const folder of ["Assets","Packages","ProjectSettings"])await mkdir(path.join(source,folder));
    const asset=Buffer.alloc(1024*1024+23);
    for(let i=0;i<asset.length;i++)asset[i]=(i*13)%251;
    await writeFile(path.join(source,"Assets","Asset.bin"),asset);
    await writeFile(path.join(source,"Assets","Duplicate.bin"),asset);
    await writeFile(path.join(source,"Assets","Empty.txt"),"");
    await writeFile(path.join(source,"Packages","manifest.json"),'{"dependencies":{}}');
    await writeFile(path.join(source,"Packages","packages-lock.json"),'{"dependencies":{}}');
    await writeFile(path.join(source,"ProjectSettings","ProjectVersion.txt"),"m_EditorVersion: 6000.3.21f1\n");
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
    assert.equal(await productSlot.client.acquirePrepareLease(),"acquired");
    const contender=await slotFactory(input,bundleArguments);
    try { await assert.rejects(contender.client.acquirePrepareLease(),{code:"private_storage_refused"}); }
    finally { await contender.client.close(); }

    const productStage=".candidate-"+randomUUID()+".tmp";
    const store=makeStore(productSlot.client,{writeBudgetBytes:4*1024*1024});
    const built=await buildManifest({projectRoot:source,projectUuid,baselineRevision:2,store,
      chunkSize:1024*1024,checkPublicationBudget:true,retainSourceCheck:true});
    const owner=generateIdentity("disposable fixture owner");
    const descriptor=createDescriptor({projectId:"fixture",projectUuid,baselineRevision:2,manifestHash:built.manifestHash,
      unityVersion:"6000.3.21f1",ownerIdentity:owner});
    validateDescriptor(descriptor,{expectedProjectId:"fixture",expectedProjectUuid:projectUuid,trustedOwnerKeyId:owner.keyId,
      expectedManifestHash:built.manifestHash});
    validateManifest(built.manifest,{expectedProjectUuid:projectUuid,expectedManifestHash:built.manifestHash});
    await verifyContent(built.manifest,store);
    await built.assertSourceUnchanged();
    const signedCandidate=Buffer.from(JSON.stringify({schemaVersion:1,descriptor,manifest:built.manifest}));
    assert.ok(built.manifest.files.some(file=>file.path==="Assets/Asset.bin"&&file.chunks.length===2));
    assert.ok(built.manifest.files.some(file=>file.path==="Assets/Empty.txt"&&file.chunks.length===0));
    assert.equal(await productSlot.client.writeStage(productStage,signedCandidate),"staged");
    assert.equal(await productSlot.client.seal(productStage,signedCandidate),"sealed");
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
    assert.equal(await productSlot.client.acquirePrepareLease(),"acquired");

    const recoveredBytes=await productSlot.client.read("candidate.json",4*1024*1024);
    assert.deepEqual(recoveredBytes,signedCandidate);
    const recovered=JSON.parse(recoveredBytes);
    validateDescriptor(recovered.descriptor,{expectedProjectId:"fixture",expectedProjectUuid:projectUuid,
      trustedOwnerKeyId:owner.keyId,expectedManifestHash:built.manifestHash});
    validateManifest(recovered.manifest,{expectedProjectUuid:projectUuid,expectedManifestHash:built.manifestHash});
    const recoveredStore=makeStore(productSlot.client);
    await verifyContent(recovered.manifest,recoveredStore);
    await assert.rejects(recoveredStore.put(chunk,hash),{code:"checkpoint_storage_read_only"});
    assert.deepEqual(await productSlot.client.readChunk(hash,chunk.length),chunk);
    assert.equal(await productSlot.client.putChunk(hash,chunk),"alreadyStored");
    assert.deepEqual(await productSlot.client.readChunk(maximumHash,maximum.length),maximum);
    await productSlot.client.close();productSlot=null;
    console.log("PASS real packaged Host UUID slot: stale and read-only missing refusal, create, seal, inspect and exact recovery");
    console.log("PASS real packaged Windows Host UUID slot prepare lease and close/reopen");
    console.log("PASS real Windows Unity-shaped signed candidate: asset chunks, empty file, exact reopened descriptor and manifest content");
    // Begin from a real owned Coordinator and Seed publication of A.
    // Do not manufacture the published pointer or source descriptor for A.
    const runtimeImport=name=>import(pathToFileURL(path.join(executable,"backend","project-peer","src",name)).href);
    const {prepareWindowsPrivateHostCheckpoint:prepare,reviewWindowsPrivateHostCheckpoint:review,createWindowsPrivateHostReadinessRound:createRound,reviewWindowsPrivateHostReadiness:reviewRound,exportWindowsPrivateHostCheckpoint:exportBundle}=await runtimeImport("host-private-checkpoint.mjs");
    const {ProjectPeerEngine}=await runtimeImport("project-peer.mjs");
    const {TeamForgeHostOrchestrator}=await runtimeImport("host-orchestrator.mjs");
    const {CoordinatorClient}=await runtimeImport("coordinator-client.mjs");
    const work=path.join(root,"Workflow");
    const workSource=path.join(work,"Source"),workManaged=path.join(work,"Managed"),workLaunch=path.join(work,"launch.json");
    for(const folder of ["Assets","Packages","ProjectSettings"])await mkdir(path.join(workSource,folder),{recursive:true});
    await mkdir(workManaged);
    const changed=path.join(workSource,"Assets","Change.txt");
    await writeFile(changed,"approved A file");
    const scene="saved A scene\n",sceneGuid="0123456789abcdef0123456789abcdef";
    await writeFile(path.join(workSource,"Assets","Scene.unity"),scene);
    await writeFile(path.join(workSource,"Assets","Scene.unity.meta"),"fileFormatVersion: 2\nguid: "+sceneGuid+"\nDefaultImporter:\n  externalObjects: {}\n");
    await writeFile(path.join(workSource,"Packages","manifest.json"),'{"dependencies":{"com.eunsung.teamforge":"0.5.1"}}');
    await writeFile(path.join(workSource,"Packages","packages-lock.json"),'{"dependencies":{}}');
    await writeFile(path.join(workSource,"ProjectSettings","ProjectVersion.txt"),"m_EditorVersion: 6000.3.21f1\n");
    const engine=new ProjectPeerEngine({managedRoot:workManaged});
    const sourceDescriptorPath=path.join(workSource,"ProjectSettings","TeamForgeProject.json");
    const approvedPath=engine.publishedPointerPath(prepareUuid);
    await writeFile(sourceDescriptorPath,JSON.stringify({schemaVersion:1,projectUuid:prepareUuid,baselineRevision:0,
      manifestHash:"",descriptorHash:"",unityVersion:"6000.3.21f1",teamForgePackageVersion:"0.5.1",
      realtimeProtocolVersion:1,transferProtocolVersion:1,manifestSchemaVersion:1}));
    async function unusedPort() {
      const listener=createServer();
      listener.listen(0,"127.0.0.1");
      await once(listener,"listening");
      const port=listener.address().port;
      await new Promise((resolve,reject)=>listener.close(error=>error?reject(error):resolve()));
      return port;
    }
    const serverPort=await unusedPort(),seedPort=await unusedPort();
    const serverAddress="http://127.0.0.1:"+serverPort;
    const actualLaunch=Buffer.from(JSON.stringify({...JSON.parse(settings),projectUuid:prepareUuid,
      serverAddress,coordinatorListenHost:"127.0.0.1"}));
    await writeFile(workLaunch,actualLaunch);
    const joinCode="TF1."+Buffer.from(JSON.stringify({format:"teamforge-join-v1",serverAddress,realtimePath:"ws",
      projectId:"fixture",sessionId:"fixture",projectUuid:prepareUuid,productVersion:"0.5.1",
      hostDisplayName:"Native storage fixture",createdUtc:new Date().toISOString(),sceneBaseline:{
        scenePath:"Assets/Scene.unity",sceneGuid,sha256:createHash("sha256").update(scene).digest("hex")}})).toString("base64url");
    process.env.TEAMFORGE_RUNTIME_KIND="bundled_package";
    liveHost=new TeamForgeHostOrchestrator({workspaceRoot:path.join(executable,"backend"),enablePrivateOfflinePause:true});
    const plan=await liveHost.planHost({launchSettingsPath:workLaunch});
    assert.equal(plan.state,"awaiting_publish_confirmation",JSON.stringify(plan.failure));
    const a=await liveHost.commitHost({planId:plan.planId,reviewFingerprint:plan.reviewFingerprint,
      confirmation:"PUBLISH",requireRealtimeBootstrap:true,realtimeJoinCode:joinCode,preferredSeedPort:seedPort});
    assert.equal(a.state,"host_ready",JSON.stringify(a.failure));
    assert.deepEqual([a.server.owned,a.seed.owned,a.baseline.revision],[true,true,1]);
    const initial=await engine.loadPublication({projectId:"fixture",projectUuid:prepareUuid,
      manifestHash:a.baseline.manifestHash,descriptorHash:a.baseline.descriptorHash,requireApproved:true});
    const actualInput={...a.baseline,launchSettingsPath:workLaunch};
    const aDescriptor=await readFile(sourceDescriptorPath),aPointer=await readFile(approvedPath);
    const originalCoordinator=liveHost.coordinatorHandle;
    let originalSeed=liveHost.seedHandle;
    const assertLiveA=async()=>{
      assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
      assert.deepEqual(await readFile(approvedPath),aPointer);
      assert.equal(liveHost.coordinatorHandle,originalCoordinator);
      assert.equal(liveHost.seedHandle,originalSeed);
      const healthy=await liveHost.health();
      assert.equal(healthy.state,"host_ready",JSON.stringify(healthy.failure));
      assert.equal(healthy.baseline.revision,a.baseline.revision);
      const observer=new CoordinatorClient({serverAddress,projectId:"fixture",sessionId:"fixture",
        userId:"windows-private-review-observer",userName:"Review observer",authenticationToken:""});
      try { assert.equal((await observer.connect()).baseline.descriptorHash,a.baseline.descriptorHash); }
      finally { observer.close(); }
    };
    await assertLiveA();
    console.log("PASS real packaged Windows Host published A through owned Coordinator and Seed");
    // Act as the normal realtime Editor, with the approved Scene identity.
    // A durable acknowledged edit gives the subsequent cut a real revision.
    const {WebSocket}=await import(pathToFileURL(path.join(executable,"backend","project-peer","node_modules","ws","wrapper.mjs")).href);
    const userId="host-editor";
    let requestSequence=0,frames=[];
    async function connectEditor(editorUserId=userId) {
      frames=[];
      const socket=new WebSocket(serverAddress.replace("http:","ws:")+"/ws");
      editingSocket=socket;
      socket.on("message",raw=>frames.push(JSON.parse(raw.toString("utf8"))));
      await once(socket,"open",{signal:AbortSignal.timeout(10000)});
      return request("hello",{projectId:"fixture",sessionId:"fixture",userId:editorUserId,userName:editorUserId,userColor:"#AABBCC",
        supportsPresence:true,supportsTransformSync:true,supportsHierarchySync:true,supportsProjectTransfer:true,
        supportsDurableSessionRecovery:true,supportsComponentPropertySync:true,supportsComponentStructureSync:true,
        supportsPrimitiveTemplateSync:true});
    }
    async function matchingFrame(predicate) {
      const signal=AbortSignal.timeout(10000);
      while(true){const found=frames.find(predicate);if(found)return found;await once(editingSocket,"message",{signal});}
    }
    async function request(type,fields) {
      const requestId="windows-observe-"+(++requestSequence);
      editingSocket.send(JSON.stringify({type,protocolVersion:1,requestId,...fields}));
      return matchingFrame(frame=>frame.requestId===requestId);
    }
    async function disconnectEditor() {
      const closed=once(editingSocket,"close",{signal:AbortSignal.timeout(10000)});
      editingSocket.close();await closed;editingSocket=null;
    }
    const editorAck=await connectEditor();
    assert.equal(editorAck.type,"hello_ack");
    const objectId="GlobalObjectId_V1-2-"+sceneGuid+"-10-0";
    const target={userId,sceneId:sceneGuid,authorityEpoch:editorAck.authorityEpoch,objectId};
    const position={x:7,y:8,z:9},rotation={x:0,y:0,z:0,w:1},scale={x:1,y:1,z:1};
    const seeded=await request("hierarchy_seed",{userId,sceneId:sceneGuid,authorityEpoch:editorAck.authorityEpoch,baseRevision:0,
      objects:[{objectId,name:"Unsent saved-file movement",parentObjectId:"",siblingIndex:0,
        localPosition:{x:0,y:0,z:0},localRotation:rotation,localScale:scale}]});
    assert.equal(seeded.type,"hierarchy_seed_accepted");
    assert.equal((await request("lock_request",target)).type,"lock_granted");
    const edit=await request("transform_update",{...target,operationId:"actual-owned-a-edit",baseRevision:seeded.serverRevision,
      localPosition:position,localRotation:rotation,localScale:scale});
    assert.equal(edit.type,"transform_applied");
    prepareSlot=await slotFactory(actualInput,{...bundleArguments,create:true});
    createdPrepareSlot=prepareSlot.created;assert.equal(createdPrepareSlot,true);
    await prepareSlot.client.close();prepareSlot=null;
    const options={...bundleArguments,maxChunkBytes:4*1024*1024};
    await writeFile(changed,"saved B for actual workflow");
    let reviewedInput=actualInput;
    // The first packaged fixture also tests the exact reviewed-file pin.
    // Do not repeat the extra proof inside the independent close/kill runs.
    if(process.env.TEAMFORGE_TEST_CLOSED_A!=="1") {
      const {previewHostCheckpoint}=await runtimeImport("host-checkpoint-preview.mjs");
      const reviewed=await previewHostCheckpoint(actualInput);
      assert.match(reviewed.reviewedManifestHash,/^[0-9a-f]{64}$/u);
      assert.equal(reviewed.review.changed,1);
      reviewedInput={...actualInput,reviewedManifestHash:reviewed.reviewedManifestHash};
      // Same name, byte length and review counts, different content.
      await writeFile(changed,"saved C for actual workflow");
      const alternate=await previewHostCheckpoint(actualInput);
      assert.deepEqual(alternate.review,reviewed.review);
      assert.notEqual(alternate.reviewedManifestHash,reviewed.reviewedManifestHash);
      await assert.rejects(prepare(reviewedInput,options),{code:"checkpoint_review_changed"});
      prepareSlot=await slotFactory(actualInput,bundleArguments);
      assert.equal(await prepareSlot.client.readCheckpointRecord("intent",4*1024*1024),null);
      assert.equal(await prepareSlot.client.readCheckpointRecord("candidate",4*1024*1024),null);
      await prepareSlot.client.close();prepareSlot=null;
      await assertLiveA();
      await writeFile(changed,"saved B for actual workflow");
      assert.equal((await previewHostCheckpoint(actualInput)).reviewedManifestHash,reviewed.reviewedManifestHash);
    }
    // Interrupted preparation leaves only a pinned intent; a different retry
    // must be refused instead of silently creating a different B.
    await assert.rejects(prepare(reviewedInput,{...options,maxChunkBytes:1}),{code:"checkpoint_storage_budget"});
    prepareSlot=await slotFactory(actualInput,bundleArguments);
    const intended=await prepareSlot.client.readCheckpointRecord("intent",4*1024*1024);
    assert.ok(intended?.length);assert.equal(await prepareSlot.client.readCheckpointRecord("candidate",4*1024*1024),null);
    await prepareSlot.client.close();prepareSlot=null;
    await writeFile(changed,"a different saved B");
    await assert.rejects(prepare(actualInput,options),{code:"checkpoint_slot_occupied"});
    await writeFile(changed,"saved B for actual workflow");
    const prepared=await prepare(reviewedInput,options);
    assert.deepEqual([prepared.state,prepared.shared,prepared.revision],["prepared_locally",false,2]);
    if(reviewedInput!==actualInput) {
      assert.equal(prepared.manifestHash,reviewedInput.reviewedManifestHash);
      console.log("WINDOWS_NATIVE_REVIEW_PIN: same-count changed source refused without intent, exact reviewed successor privately prepared");
    }
    const reviewOptions={...bundleArguments,expectedManifestHash:prepared.manifestHash,expectedDescriptorHash:prepared.descriptorHash};
    const reviewedB=await review(actualInput,reviewOptions);
    assert.deepEqual(reviewedB.fileDelta,{added:0,changed:1,deleted:0});
    assert.deepEqual([reviewedB.state,reviewedB.shared,reviewedB.commitPermitted,reviewedB.editorResumePermitted],
      ["private_review_ready",false,false,false]);
    await assert.rejects(review(actualInput,{...reviewOptions,slotId:randomUUID()}),{code:"private_storage_refused"});
    const recoveredWorkflow=await prepare(actualInput,options);
    assert.deepEqual(recoveredWorkflow,{...prepared,state:"recovered_locally"});
    prepareSlot=await slotFactory(actualInput,bundleArguments);
    assert.deepEqual(await prepareSlot.client.readCheckpointRecord("candidate",4*1024*1024),intended);
    assert.deepEqual(await prepareSlot.client.readCheckpointRecord("intent",4*1024*1024),intended);
    await prepareSlot.client.close();prepareSlot=null;
    assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
    assert.deepEqual(await readFile(approvedPath),aPointer);
    assert.equal(await readFile(changed,"utf8"),"saved B for actual workflow");
    await assertLiveA();
    console.log("PASS real packaged Windows Host preparation exact signed B intent, interrupted budget retry, stale source refusal and A preservation");
    // An explicit separate attempt allows a newer saved candidate without
    // deleting or overwriting B; project-wide prepare lease still excludes
    // concurrent preparation before the other attempt can be created.
    const nextSlotId=randomUUID();
    await assert.rejects(slotFactory(actualInput,{...bundleArguments,slotId:nextSlotId}),{code:"private_storage_refused"});
    prepareSlot=await slotFactory(actualInput,bundleArguments);
    assert.equal(await prepareSlot.client.acquirePrepareLease(),"acquired");
    await writeFile(changed,"explicit different C attempt");
    await assert.rejects(prepare(actualInput,{...options,slotId:nextSlotId}),{code:"private_storage_refused"});
    await assert.rejects(slotFactory(actualInput,{...bundleArguments,slotId:nextSlotId}),{code:"private_storage_refused"});
    assert.deepEqual(await prepareSlot.client.readCheckpointRecord("candidate",4*1024*1024),intended);
    await prepareSlot.client.close();prepareSlot=null;
    const nextPrepared=await prepare(actualInput,{...options,slotId:nextSlotId});
    assert.equal(nextPrepared.state,"prepared_locally");assert.notEqual(nextPrepared.manifestHash,prepared.manifestHash);
    await assert.rejects(review(actualInput,reviewOptions),{code:"checkpoint_source_differs"});
    await assert.rejects(review(actualInput,{...reviewOptions,slotId:nextSlotId}),{code:"invalid_checkpoint_record"});
    const reviewedC=await review(actualInput,{...bundleArguments,slotId:nextSlotId,
      expectedManifestHash:nextPrepared.manifestHash,expectedDescriptorHash:nextPrepared.descriptorHash});
    assert.deepEqual(reviewedC.candidate,{revision:2,manifestHash:nextPrepared.manifestHash,descriptorHash:nextPrepared.descriptorHash});
    assert.deepEqual([reviewedC.commitPermitted,reviewedC.editorResumePermitted],[false,false]);
    assert.equal(reviewedC.review.changed,1);assert.ok(reviewedC.assetReview);
    const {signText:sign}=await runtimeImport("identity.mjs");
    const guests=[generateIdentity("Readiness test one"),generateIdentity("Readiness test two")];
    const roster=guests.map((id,i)=>({participantId:"guest-"+i,keyId:id.keyId,publicKey:id.publicKey,stageId:randomUUID()}));
    const cOptions={...bundleArguments,slotId:nextSlotId,expectedManifestHash:nextPrepared.manifestHash,
      expectedDescriptorHash:nextPrepared.descriptorHash};
    const challenge=await createRound(actualInput,cOptions,roster);
    assert.equal(challenge.body.candidateDescriptorHash,nextPrepared.descriptorHash);
    // Independent test-only signed receipts. Actual Guest staging and
    // Editor admission are a separate integration/field criterion.
    const receipts=roster.map((guest,i)=>{
      const body={kind:"teamforge-private-readiness-receipt-v1",
        roundHash:createHash("sha256").update(JSON.stringify(challenge.body)).digest("hex"),
        participantId:guest.participantId,keyId:guest.keyId,stageId:guest.stageId,savedCandidateMatches:true};
      return {...body,signature:sign(guests[i],JSON.stringify(body))};
    });
    const proof={challenge,expectedRoster:roster,expectedRoundId:challenge.body.roundId,receipts};
    const confirmed=await reviewRound(actualInput,cOptions,proof);
    assert.deepEqual([confirmed.participants,confirmed.commitPermitted,confirmed.editorResumePermitted],[2,false,false]);
    await assert.rejects(reviewRound(actualInput,cOptions,{...proof,receipts:[receipts[0]]}),{code:"private_readiness_invalid"});
    const newer=await createRound(actualInput,cOptions,roster);
    await assert.rejects(reviewRound(actualInput,cOptions,{...proof,challenge:newer,expectedRoundId:newer.body.roundId}),{code:"private_readiness_invalid"});
    await writeFile(changed,"unexpected change after round");
    await assert.rejects(reviewRound(actualInput,cOptions,proof),{code:"checkpoint_source_differs"});
    await writeFile(changed,"explicit different C attempt");
    assert.deepEqual(await reviewRound(actualInput,cOptions,proof),confirmed);
    console.log("PASS actual packaged Windows authenticated readiness round, exact complete receipts and stale save refusal; no activation");
    const {openWindowsHostBundleSlot:bundleSlot}=await runtimeImport("windows-private-checkpoint-slot.mjs");
    const bundleId=nextSlotId; // Equal IDs must remain separate in attempts/ and exports/.
    const exportOptions={...cOptions,bundleId,maxChunkBytes:4*1024*1024};
    await assert.rejects(exportBundle(actualInput,{...exportOptions,maxChunkBytes:1}),{code:"checkpoint_storage_budget"});
    const partial=await bundleSlot(actualInput,{...bundleArguments,bundleId});
    try{assert.equal(await partial.client.readCheckpointRecord("candidate",4*1024*1024),null);}
    finally{await partial.client.close();}
    const transport=await exportBundle(actualInput,exportOptions);
    assert.deepEqual([transport.state,transport.shared,transport.commitPermitted,transport.editorResumePermitted],
      ["private_candidate_exported",false,false,false]);
    const windowsAudits=[];
    const completed=await bundleSlot(actualInput,{...bundleArguments,bundleId});
    try{
      const exported=JSON.parse(await completed.client.readCheckpointRecord("candidate",4*1024*1024));
      assert.deepEqual(Object.keys(exported).sort(),["descriptor","manifest"]);
      assert.equal(exported.descriptor.descriptorHash,nextPrepared.descriptorHash);
      assert.equal(exported.manifest.manifestHash,nextPrepared.manifestHash);
      const incomingStore=makeStore(completed.client);
      await verifyContent(exported.manifest,incomingStore);

      // An explicit test of the existing ordinary Guest materializer on the
      // real Windows runtime. This does not enable the private Guest gate,
      // authenticate a readiness receipt, or approve the new Active revision.
      const {prepareGuestDestination}=await runtimeImport("guest-destination.mjs");
      const {prepareGuestStateRoot}=await runtimeImport("guest-state.mjs");
      const {writeGuestTrustPin,readGuestTrustPin,compareGuestTrustPin}=await runtimeImport("guest-trust.mjs");
      const {ManagedProjectStore}=await runtimeImport("managed-project.mjs");
      const {writePublicationMetadata}=await runtimeImport("publication-metadata.mjs");
      const {verifyOrphanActive}=await runtimeImport("orphan-active.mjs");
      const {assertPrivateTransitionMetadata}=await runtimeImport("private-transition-metadata.mjs");
      const {DOWNLOAD_STATES}=await runtimeImport("constants.mjs");
      assertPrivateTransitionMetadata(exported.descriptor,exported.manifest);
      assert.equal(exported.descriptor.projectId,initial.descriptor.projectId);
      assert.equal(exported.descriptor.projectUuid,prepareUuid);
      assert.equal(exported.descriptor.baselineRevision,initial.descriptor.baselineRevision+1);
      const inactivePaths=[],finalGuestChecks=[];
      for(let index=0;index<2;index++){
        const guestRoot=path.join(work,"Guest"+index),stateRoot=path.join(work,"Launcher"+index);
        const identity={projectId:initial.descriptor.projectId,projectUuid:prepareUuid};
        await prepareGuestDestination({destinationRoot:guestRoot,expectedProject:identity});
        await new ProjectPeerEngine({managedRoot:guestRoot}).ensureProject(identity);
        const state=await prepareGuestStateRoot({stateRoot,destinationRoot:guestRoot});
        await writeGuestTrustPin(state.guestRoot,initial.descriptor);
        const trust=await readGuestTrustPin(state.guestRoot,prepareUuid);
        assert.equal(compareGuestTrustPin(trust,exported.descriptor),"match");

        const ordinary=new ManagedProjectStore({managedRoot:guestRoot,projectUuid:prepareUuid,chunkStore:initial.store});
        const active=await ordinary.activate({descriptor:initial.descriptor,manifest:initial.manifest,
          requireLaunchableProject:true,trustApproval:async()=>true});
        assert.equal(active.state,DOWNLOAD_STATES.Complete);
        await writePublicationMetadata(path.join(ordinary.metadataRoot,"descriptors",initial.descriptor.descriptorHash+".json"),initial.descriptor);
        await writePublicationMetadata(path.join(ordinary.metadataRoot,"manifests",initial.manifest.manifestHash+".json"),initial.manifest);
        const localEdit=path.join(active.activePath,"Assets","Change.txt");
        const edit="Guest "+index+" unsent A edit";
        await writeFile(localEdit,edit);
        const before=await ordinary.validatedCurrent();
        const pointer=await readFile(ordinary.currentPath);
        assert.equal(before.descriptorHash,initial.descriptor.descriptorHash);

        const inactive=new ManagedProjectStore({managedRoot:guestRoot,projectUuid:prepareUuid,chunkStore:incomingStore});
        let checks=0;
        const staged=await inactive.activate({descriptor:exported.descriptor,manifest:exported.manifest,
          expectedCurrent:before,requireLaunchableProject:true,trustApproval:async(summary)=>{
            checks++;
            assert.equal(summary.manifestHash,exported.manifest.manifestHash);
            assert.equal(summary.baselineRevision,2);
            assert.equal(compareGuestTrustPin(await readGuestTrustPin(state.guestRoot,prepareUuid),exported.descriptor),"match");
            return false;
          }});
        assert.equal(checks,1);
        assert.equal(staged.state,DOWNLOAD_STATES.AwaitingTrust);
        assert.equal(staged.approved,false);
        assert.equal(path.dirname(staged.stagingPath),inactive.stagingRoot);
        const project=path.join(staged.stagingPath,"project");
        const witness=await verifyOrphanActive({activePath:project,descriptor:exported.descriptor,manifest:exported.manifest});
        const checkGuestState=async()=>{
          assert.equal(await readFile(localEdit,"utf8"),edit);
          assert.deepEqual(await readFile(ordinary.currentPath),pointer);
          assert.deepEqual(await ordinary.validatedCurrent(),before);
          assert.deepEqual(await readGuestTrustPin(state.guestRoot,prepareUuid),trust);
          await assert.rejects(stat(path.join(ordinary.activeRoot,`2-${exported.manifest.manifestHash.slice(0,12)}`)),{code:"ENOENT"});
          await assert.rejects(new ProjectPeerEngine({managedRoot:guestRoot}).loadPublication({...identity,
            manifestHash:exported.manifest.manifestHash,descriptorHash:exported.descriptor.descriptorHash,requireApproved:true}),
            {code:"baseline_not_approved"});
        };
        const checkGuest=async()=>{
          await witness.checkUnchanged();
          assert.equal(await readFile(path.join(project,"Assets","Change.txt"),"utf8"),"explicit different C attempt");
          await checkGuestState();
        };
        await checkGuest();
        finalGuestChecks.push(checkGuest);
        const guestIdentity=generateIdentity("Actually staged Windows Guest "+index);
        windowsAudits.push({identity:guestIdentity,participantId:"actual-windows-"+index,
          request:{managedRoot:guestRoot,stateRoot,...identity,stageId:path.basename(staged.stagingPath),
            previousDescriptorHash:initial.descriptor.descriptorHash,candidateDescriptorHash:exported.descriptor.descriptorHash,
            candidateManifestHash:exported.manifest.manifestHash},
          stagedFile:path.join(project,"Assets","Change.txt"), checkGuestState});
        inactivePaths.push(project);
      }
      assert.notEqual(inactivePaths[0],inactivePaths[1]);
      for(const check of finalGuestChecks) await check();
      console.log("PASS actual Windows native export fed to two ordinary Guest materializers: exact inactive candidate, A edits, Active pointers and Publisher trust preserved");
    }finally{await completed.client.close();}
    // The Host export reader is now closed. These receipts must be produced
    // from each independent saved Guest stage, not from supplied booleans.
    const {signWindowsPrivateReadiness}=await runtimeImport("private-readiness.mjs");
    await assertLiveA();
    const actualRoster=windowsAudits.map(guest=>({participantId:guest.participantId,keyId:guest.identity.keyId,
      publicKey:guest.identity.publicKey,stageId:guest.request.stageId}));
    const actualRound=await createRound(actualInput,cOptions,actualRoster);
    const actualSign=(guest,opts=bundleArguments)=>signWindowsPrivateReadiness({
      challenge:actualRound,request:guest.request,participantId:guest.participantId,identity:guest.identity},opts);
    await assert.rejects(actualSign(windowsAudits[0],{...bundleArguments,manifestSha256:"0".repeat(64)}),
      {code:"private_storage_runtime_unverified"});
    await assert.rejects(actualSign({...windowsAudits[0],request:windowsAudits[1].request}),
      {code:"private_readiness_invalid"});
    await assert.rejects(actualSign({...windowsAudits[0],request:{...windowsAudits[0].request,bundleRoot:work}}),
      {code:"checkpoint_platform_unverified"});
    const stagedBytes=await readFile(windowsAudits[0].stagedFile);
    const differentBytes=Buffer.from(stagedBytes);
    differentBytes[0]^=1;
    await writeFile(windowsAudits[0].stagedFile,differentBytes);
    try{await assert.rejects(actualSign(windowsAudits[0]),{code:"active_revision_exists"});}
    finally{await writeFile(windowsAudits[0].stagedFile,stagedBytes);}
    const actualReceipts=await Promise.all(windowsAudits.map(guest=>actualSign(guest)));
    const actualProof={challenge:actualRound,expectedRoster:actualRoster,expectedRoundId:actualRound.body.roundId,receipts:actualReceipts};
    const verifiedActual=await reviewRound(actualInput,cOptions,actualProof);
    assert.deepEqual([verifiedActual.participants,verifiedActual.commitPermitted,verifiedActual.editorResumePermitted],[2,false,false]);
    await assert.rejects(reviewRound(actualInput,cOptions,{...actualProof,receipts:[actualReceipts[0]]}),
      {code:"private_readiness_invalid"});
    for(const guest of windowsAudits) await guest.checkGuestState();
    console.log("PASS two saved Windows Guest stages independently audited and signed after export reader closed; tampered bytes and missing receipt refused, no activation");
    const cutRequest={confirmation:"ALL_PARTICIPANTS_SAVED_AND_LEFT",options:cOptions,proof:actualProof};
    const denied=await liveHost.closePrivateOfflineTransition({...cutRequest,confirmation:"CLOSE_REVIEWED_A"});
    // Close before a historical cut and prepared generation must refuse
    // before touching A's owned Seed.
    assert.equal(denied.state,"needs_action");assert.equal(denied.failure.rawCode,"private_storage_refused");
    assert.equal(liveHost.seedHandle,originalSeed);
    const unconfirmed=await liveHost.preparePrivateOfflineTransition({...cutRequest,confirmation:"UNCONFIRMED"});
    assert.equal(unconfirmed.failure.rawCode,"private_pause_unavailable");
    const invalid=await liveHost.recordPrivateOfflineTransition({...cutRequest,options:{...cOptions,manifestSha256:"0".repeat(64)}});
    assert.equal(invalid.state,"needs_action");
    assert.equal(invalid.failure.rawCode,"private_storage_runtime_unverified");
    const incomplete=await liveHost.recordPrivateOfflineTransition({...cutRequest,proof:{...actualProof,receipts:[actualReceipts[0]]}});
    assert.equal(incomplete.failure.rawCode,"private_readiness_invalid");
    assert.equal(liveHost.seedHandle,originalSeed);
    await assertLiveA();
    const busy=await liveHost.recordPrivateOfflineTransition(cutRequest);
    assert.equal(busy.state,"needs_action");
    assert.equal(busy.failure.rawCode,"private_pause_project_busy");
    assert.equal(editingSocket.readyState,WebSocket.OPEN);
    assert.notEqual(liveHost.seedHandle,originalSeed);originalSeed=liveHost.seedHandle;
    await disconnectEditor();
    // The actual owner-local record path validates and saves while fenced,
    // then resumes the exact A. Complete preparation and close stay blocked.
    const {persistWindowsPrivateOfflineTransition:saveHistory,readWindowsPrivateOfflineTransition:readHistory}=await runtimeImport("host-private-checkpoint.mjs");
    let cut;
    const deadline=Date.now()+3000;
    do {
      cut=await liveHost.recordPrivateOfflineTransition(cutRequest);
      if(cut.failure?.rawCode!=="private_pause_project_busy")break;
      await new Promise(resolve=>setTimeout(resolve,10));
    }while(Date.now()<deadline);
    assert.equal(cut.state,"private_offline_recorded",JSON.stringify(cut.failure));
    assert.deepEqual([cut.aResumed,cut.commitPermitted,cut.editorResumePermitted,cut.participants,
      cut.historicalOnly,cut.freshOfflineCutRequired,cut.generationPrepared],[true,false,false,2,true,true,false]);
    // Recording the cut deliberately stops and rebinds A's Seed. Pin that
    // verified replacement here, before testing the separate generation.
    // Generation creation must not replace it again or alter A's pointers.
    assert.notEqual(liveHost.seedHandle,originalSeed);originalSeed=liveHost.seedHandle;
    await assertLiveA();
    const saved=await readHistory(actualInput,cOptions);
    assert.deepEqual(saved.checkpoints,cut.checkpoints);
    assert.equal(saved.candidateDescriptorHash,cut.candidateDescriptorHash);
    assert.equal(saved.roundId,cut.roundId);
    // Exact previous record is immutable; checking it again does not create
    // a new cut or confer authority, even after A has resumed.
    assert.deepEqual(await saveHistory(actualInput,cOptions,actualProof,cut.checkpoints),saved);
    const mismatch=structuredClone(cut.checkpoints);mismatch[0].revision++;
    await assert.rejects(saveHistory(actualInput,cOptions,actualProof,mismatch),{code:"private_transition_intent_conflict"});
    assert.deepEqual(await readHistory(actualInput,cOptions),saved);
    console.log("WINDOWS_NATIVE_HOST_HISTORICAL_RECORD: owner-local actual fence, retained record, generation and activation blocked");
    const {prepareWindowsPrivateOfflineGeneration:prepareGeneration}=await runtimeImport("host-private-checkpoint.mjs");
    const lengthSlot=await slotFactory(actualInput,{...bundleArguments,slotId:nextSlotId});
    try{
      const candidatePathLength=path.join(lengthSlot.root,".offline-transition","generation",".generation-"+"0".repeat(36)+".tmp","durable-sessions.sqlite").length;
      const shortPathLength=path.join(lengthSlot.root,".g-"+"0".repeat(32),"g.db").length;
      console.log(`WINDOWS_NATIVE_SQLITE_PATH_LENGTHS: prior temporary ${candidatePathLength}; short temporary ${shortPathLength}`);
      assert.ok(shortPathLength<candidatePathLength);
    }finally{await lengthSlot.client.close();}
    const generation=await prepareGeneration(actualInput,cOptions);
    assert.deepEqual([generation.generationPrepared,generation.historicalOnly,generation.commitPermitted,generation.editorResumePermitted],
      [true,true,false,false]);
    assert.equal(generation.generationDescriptorHash,nextPrepared.descriptorHash);
    const generationSlot=await slotFactory(actualInput,{...bundleArguments,slotId:nextSlotId});
    let generationPath,generationBytes;
    try{
      generationPath=path.join(generationSlot.root,".offline-transition","generation","durable-sessions.sqlite");
      generationBytes=await readFile(generationPath);
      assert.equal(generationBytes.subarray(0,16).toString(),"SQLite format 3\0");
    }finally{await generationSlot.client.close();}
    assert.deepEqual(await prepareGeneration(actualInput,cOptions),generation);
    assert.deepEqual(await readFile(generationPath),generationBytes);
    const {DatabaseSync}=await import("node:sqlite");
    const generationUri=pathToFileURL(generationPath);generationUri.searchParams.set("mode","ro");generationUri.searchParams.set("immutable","1");
    const generationDb=new DatabaseSync(generationUri.href,{readOnly:true});
    try{
      assert.equal(generationDb.prepare("SELECT count(*) AS n FROM session_checkpoints").get().n,0);
      assert.equal(generationDb.prepare("SELECT count(*) AS n FROM operation_results").get().n,0);
    }finally{generationDb.close();}
    assert.deepEqual(await readFile(generationPath),generationBytes);
    await assertLiveA();
    console.log("WINDOWS_NATIVE_EMPTY_GENERATION: exact empty closed SQLite B, reused bytes, A still active, no activation");

    // Signed candidate content can now enter the ordinary managed cache,
    // but neither the protected SQLite file nor a route is installed there.
    const {stageWindowsPrivateManagedContent:stageContent}=await runtimeImport("host-private-checkpoint.mjs");
    const candidateIdentity={projectId:"fixture",projectUuid:prepareUuid,
      manifestHash:nextPrepared.manifestHash,descriptorHash:nextPrepared.descriptorHash};
    await assert.rejects(engine.loadPublication({...candidateIdentity,requireApproved:true}),{code:"baseline_not_approved"});
    const stagedContent=await stageContent(actualInput,cOptions);
    assert.deepEqual([stagedContent.managedContentPrepared,stagedContent.managedGenerationPrepared,stagedContent.shared,
      stagedContent.commitPermitted,stagedContent.editorResumePermitted],[true,false,false,false,false]);
    const storedCandidate=await engine.loadPublication({...candidateIdentity,requireApproved:false});
    assert.equal(storedCandidate.descriptor.descriptorHash,nextPrepared.descriptorHash);
    const changedFile=storedCandidate.manifest.files.find(file=>file.path==="Assets/Change.txt");
    const chunks=[];for(const chunk of changedFile.chunks)chunks.push(await storedCandidate.store.read(chunk.hash,chunk.size));
    assert.equal(Buffer.concat(chunks).toString(),"explicit different C attempt");
    const changedChunkPath=storedCandidate.store.pathForHash(changedFile.chunks[0].hash);
    const changedChunkIdentity=await stat(changedChunkPath,{bigint:true});
    assert.deepEqual(await stageContent(actualInput,cOptions),stagedContent);
    assert.equal((await stat(changedChunkPath,{bigint:true})).ino,changedChunkIdentity.ino);
    await assert.rejects(engine.loadPublication({...candidateIdentity,requireApproved:true}),{code:"baseline_not_approved"});
    await assert.rejects(stat(path.join(workManaged,".teamforge-coordinator","generation-routes",prepareUuid,nextPrepared.descriptorHash)),{code:"ENOENT"});
    await assert.rejects(stat(path.join(workManaged,".teamforge-coordinator","generations",nextPrepared.descriptorHash)),{code:"ENOENT"});
    assert.deepEqual(await readFile(generationPath),generationBytes);
    await assertLiveA();
    for(const guest of windowsAudits)await guest.checkGuestState();
    console.log("WINDOWS_NATIVE_MANAGED_CONTENT_DRAFT: exact signed chunks/metadata staged and retried, A retained, no managed B DB/route/approval");

    const {stageWindowsPrivateManagedDraft:stageDraft}=await runtimeImport("host-private-checkpoint.mjs");
    const managedDraft=await stageDraft(actualInput,cOptions);
    assert.deepEqual([managedDraft.managedContentPrepared,managedDraft.managedGenerationPrepared,managedDraft.shared,
      managedDraft.commitPermitted,managedDraft.editorResumePermitted],[true,true,false,false,false]);
    const managedDb=path.join(workManaged,".teamforge-coordinator","generations",nextPrepared.descriptorHash,"durable-sessions.sqlite");
    assert.deepEqual(await readFile(managedDb),generationBytes);
    const managedDbIdentity=await stat(managedDb,{bigint:true});
    // Now invoke the actual owner-local Host preparation path on the same
    // approved A and privately staged B. It must record and resume A again,
    // then reuse the exact prepared files, not publish or start B.
    let preparedHost;const prepareDeadline=Date.now()+3000;
    do{
      preparedHost=await liveHost.preparePrivateOfflineTransition(cutRequest);
      if(preparedHost.failure?.rawCode!=="private_pause_project_busy")break;
      await new Promise(resolve=>setTimeout(resolve,10));
    }while(Date.now()<prepareDeadline);
    assert.equal(preparedHost.state,"private_transition_prepared",JSON.stringify(preparedHost.failure));
    assert.deepEqual([preparedHost.aResumed,preparedHost.generationPrepared,preparedHost.managedDraftPrepared,
      preparedHost.managedContentPrepared,preparedHost.managedGenerationPrepared,preparedHost.commitPermitted,preparedHost.editorResumePermitted],
      [true,true,true,true,true,false,false]);
    assert.equal(preparedHost.managedDraftDescriptorHash,nextPrepared.descriptorHash);
    assert.equal(preparedHost.managedDraftManifestHash,nextPrepared.manifestHash);
    assert.deepEqual(preparedHost.checkpoints,cut.checkpoints);
    assert.notEqual(liveHost.seedHandle,originalSeed);originalSeed=liveHost.seedHandle;
    assert.equal((await stat(managedDb,{bigint:true})).ino,managedDbIdentity.ino);
    assert.deepEqual(await readFile(managedDb),generationBytes);
    assert.deepEqual(await readFile(generationPath),generationBytes);
    const {openBundledWindowsManagedGeneration:openManagedGeneration}=await runtimeImport("windows-private-storage-bundle.mjs");
    const inspected=await openManagedGeneration({...bundleArguments,managedRoot:workManaged,descriptorHash:nextPrepared.descriptorHash,create:false});
    try{
      assert.equal(inspected.created,false);
      assert.deepEqual(await inspected.client.readCheckpointRecord("generation",1024*1024),generationBytes);
      await assert.rejects(inspected.client.acquirePrepareLease(),{code:"private_storage_refused"});
      await assert.rejects(inspected.client.createDirectory("unexpected"),{code:"private_storage_refused"});
      await assert.rejects(inspected.client.readCheckpointRecord("candidate",1024),{code:"private_storage_refused"});
    }finally{await inspected.client.close();}
    await assert.rejects(stat(path.join(workManaged,".teamforge-coordinator","generation-routes",prepareUuid,nextPrepared.descriptorHash)),{code:"ENOENT"});
    await assert.rejects(engine.loadPublication({...candidateIdentity,requireApproved:true}),{code:"baseline_not_approved"});
    await assertLiveA();
    for(const guest of windowsAudits)await guest.checkGuestState();
    console.log("WINDOWS_NATIVE_MANAGED_GENERATION: exact protected unrouted B database and retry, A retained, no B approval");
    console.log("WINDOWS_NATIVE_HOST_PREPARED_B: actual owner-local fenced record, A resumed, B content and generation reused; no route or approval");

    assert.equal(cut.previousDescriptorHash,a.baseline.descriptorHash);
    assert.equal(cut.candidateDescriptorHash,nextPrepared.descriptorHash);
    assert.equal(cut.roundId,actualRound.body.roundId);
    assert.equal(cut.checkpoints.length,1);
    assert.equal(cut.checkpoints[0].revision,edit.serverRevision);
    assert.equal(cut.checkpoints[0].lineageId,editorAck.durableSessionId);
    assert.equal(liveHost.seedHandle,originalSeed);
    const resumed=await connectEditor();
    assert.equal(resumed.type,"hello_ack");
    assert.equal(resumed.durableSessionId,editorAck.durableSessionId);
    const current=await matchingFrame(frame=>frame.type==="hierarchy_snapshot");
    assert.equal(current.serverRevision,edit.serverRevision);
    assert.deepEqual(current.objects[0].localPosition,position);
    await disconnectEditor();
    await assertLiveA();
    for(const guest of windowsAudits) await guest.checkGuestState();
    console.log("WINDOWS_NATIVE_REVIEW_OBSERVATION: exact signed readiness, busy Editor refusal, A recorded cut/cancel retains edit; complete prepare verified, no activation");
    assert.deepEqual(await exportBundle(actualInput,exportOptions),transport);
    await writeFile(changed,"changed after transport");
    await assert.rejects(exportBundle(actualInput,exportOptions),{code:"checkpoint_source_differs"});
    await writeFile(changed,"explicit different C attempt");
    console.log("PASS real packaged Windows local transport: interrupted budget, exact sealed metadata and chunks, no Host-private fields or activation");
    const nextRecovered=await prepare(actualInput,{...options,slotId:nextSlotId});
    assert.deepEqual(nextRecovered,{...nextPrepared,state:"recovered_locally"});
    prepareSlot=await slotFactory(actualInput,bundleArguments);
    assert.deepEqual(await prepareSlot.client.readCheckpointRecord("candidate",4*1024*1024),intended);
    await prepareSlot.client.close();prepareSlot=null;
    const selected=await slotFactory(actualInput,{...bundleArguments,slotId:nextSlotId});
    try {
      assert.equal(path.basename(selected.root),nextSlotId);
      const nextBytes=await selected.client.readCheckpointRecord("candidate",4*1024*1024);
      assert.notDeepEqual(nextBytes,intended);
      assert.equal(JSON.parse(nextBytes).descriptor.manifestHash,nextPrepared.manifestHash);
    } finally { await selected.client.close(); }
    assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
    assert.deepEqual(await readFile(approvedPath),aPointer);
    await assertLiveA();
    for(const draft of [prepared,nextPrepared]) await assert.rejects(engine.loadPublication({projectId:"fixture",projectUuid:prepareUuid,
      manifestHash:draft.manifestHash,descriptorHash:draft.descriptorHash,requireApproved:true}),
      {code:"baseline_not_approved"});
    if(process.env.TEAMFORGE_TEST_CLOSED_A==="1"){
      console.log("WINDOWS_NATIVE_BEGIN_CLOSE");
      // Explicitly close the exact verified A now. This separate fixture
      // has not injected a health failure and uses the real owned process.
      const closeRequest={...cutRequest,confirmation:"CLOSE_REVIEWED_A"};
      const refuse=await liveHost.closePrivateOfflineTransition({...closeRequest,confirmation:"UNCONFIRMED"});
      assert.equal(refuse.failure.rawCode,"private_pause_unavailable");
      assert.equal(liveHost.seedHandle,originalSeed);
      const wrongProof=await liveHost.closePrivateOfflineTransition({...closeRequest,proof:{...actualProof,receipts:[actualReceipts[0]]}});
      assert.equal(wrongProof.failure.rawCode,"private_readiness_invalid");
      await assertLiveA();
      let closed;const closeDeadline=Date.now()+3000;
      do{
        closed=await liveHost.closePrivateOfflineTransition(closeRequest);
        if(closed.failure?.rawCode!=="private_pause_project_busy")break;
        await new Promise(resolve=>setTimeout(resolve,10));
      }while(Date.now()<closeDeadline);
      assert.equal(closed.state,"private_transition_a_closed",JSON.stringify(closed.failure));
      assert.deepEqual([closed.aStopped,closed.closedReceiptRecorded,closed.historicalOnly,closed.commitPermitted,closed.editorResumePermitted],
        [true,true,true,false,false]);
      assert.equal(liveHost.coordinatorHandle,null);assert.equal(liveHost.seedHandle,null);
      const {readWindowsPrivateClosedA:readClosed}=await runtimeImport("host-private-checkpoint.mjs");
      const receipt=await readClosed(actualInput,cOptions);
      assert.equal(receipt.closedReceiptHash,closed.closedReceiptHash);
      const {verifyClosedDurableSessionCut}=await import(pathToFileURL(path.join(executable,"backend","server","src","durable-session-store.mjs")).href);
      const aDatabase=path.join(workManaged,".teamforge-coordinator","generations",a.baseline.descriptorHash,"durable-sessions.sqlite");
      assert.deepEqual(verifyClosedDurableSessionCut(aDatabase,a.baseline.descriptorHash,cut.checkpoints),cut.checkpoints);
      assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
      assert.deepEqual(await readFile(approvedPath),aPointer);
      assert.deepEqual(await readFile(managedDb),generationBytes);
      assert.deepEqual(await readFile(generationPath),generationBytes);
      await assert.rejects(engine.loadPublication({...candidateIdentity,requireApproved:true}),{code:"baseline_not_approved"});
      await assert.rejects(stat(path.join(workManaged,".teamforge-coordinator","generation-routes",prepareUuid,nextPrepared.descriptorHash)),{code:"ENOENT"});
      for(const guest of windowsAudits)await guest.checkGuestState();
      console.log("WINDOWS_NATIVE_CLOSED_A_RECEIPT: authenticated owned process stop, actual exact closed SQLite cut and signed receipt, B remains unrouted/unapproved");
      const priorABytes=await readFile(aDatabase);
      const successor={confirmation:"START_REVIEWED_B_BLOCKED",pin:actualInput,options:cOptions};
      const killPointer=process.env.TEAMFORGE_TEST_POINTER_KILL==="1";
      const {inspectWindowsPrivateCommittedInterruption:inspectInterruption}=await runtimeImport("host-private-checkpoint.mjs");
      if(killPointer)await assert.rejects(inspectInterruption(actualInput,cOptions),{code:"host_checkpoint_stale"});
      const refused=await liveHost.startPrivateOfflineSuccessor({...successor,confirmation:"PUBLISH"});
      assert.equal(refused.state,"needs_action");assert.equal(liveHost.coordinatorHandle,null);
      const recover=await liveHost.startPrivateOfflineSuccessor({...successor,confirmation:"RECOVER_REVIEWED_B_BLOCKED"});
      assert.equal(recover.failure.rawCode,"private_successor_unavailable");
      // A missing prepared B cannot be rebuilt as a side effect of startup.
      const retainedDb=path.join(path.dirname(path.dirname(managedDb)),".retained-fixture-"+randomUUID()+".sqlite");
      await rename(managedDb,retainedDb);
      try{
        const missing=await liveHost.startPrivateOfflineSuccessor(successor);
        assert.equal(missing.state,"needs_action");assert.equal(liveHost.coordinatorHandle,null);
        await assert.rejects(stat(managedDb),{code:"ENOENT"});
      }finally{await rename(retainedDb,managedDb);}
      assert.deepEqual(await readFile(managedDb),generationBytes);
      const start=await liveHost.startPrivateOfflineSuccessor(successor);
      assert.equal(start.state,"private_successor_started_blocked",JSON.stringify(start.failure));
      assert.equal(start.candidateDescriptorHash,nextPrepared.descriptorHash);
      assert.deepEqual([start.admissionBlocked,start.commitPermitted,start.editorResumePermitted],[true,false,false]);
      assert.equal(liveHost.coordinatorHandle.owned,true);assert.equal(liveHost.seedHandle,null);
      const health=await fetch(serverAddress+"/health").then(r=>r.json());
      assert.deepEqual([health.privateSuccessorBlocked,health.projectRegistries,health.sessions],[true,0,0]);
      async function assertBlocked(){
        const health=await fetch(serverAddress+"/health").then(r=>r.json());
        assert.deepEqual([health.privateSuccessorBlocked,health.projectRegistries,health.sessions],[true,0,0]);
        const socket=new WebSocket(serverAddress.replace("http:","ws:")+"/ws");
        const response=await new Promise((resolve,reject)=>{
          const timeout=setTimeout(()=>{socket.terminate();reject(new Error("Blocked successor response timed out."));},10000);
          socket.once("unexpected-response",(_request,reply)=>{clearTimeout(timeout);reply.resume();socket.terminate();resolve(reply.statusCode);});
          socket.once("open",()=>{clearTimeout(timeout);socket.terminate();reject(new Error("Private B accepted a websocket."));});
          socket.on("error",()=>{});
        });
        assert.equal(response,503);
      }
      await assertBlocked();
      const storeURL=pathToFileURL(path.join(executable,"backend","server","src","durable-session-store.mjs")).href;
      const tryWriter=()=>spawnSync(process.execPath,["--input-type=module","-e",
        'import {openDurableSessionStore} from '+JSON.stringify(storeURL)+';try{openDurableSessionStore({filePath:process.argv[1],existingOnly:true,generationDescriptorHash:process.argv[2]}).close();console.log("WROTE_OPEN")}catch(e){console.log(e.code,e.cause?.errcode);process.exitCode=23}',aDatabase,a.baseline.descriptorHash],{encoding:"utf8",timeout:10000});
      const blockedWriter=tryWriter();assert.equal(blockedWriter.status,23,blockedWriter.stdout);assert.match(blockedWriter.stdout,/STORAGE_ERROR (5|6)\b/u);
      const commit={...successor,confirmation:"COMMIT_REVIEWED_B"};
      const route=path.join(workManaged,".teamforge-coordinator","generation-routes",prepareUuid,nextPrepared.descriptorHash);
      assert.equal((await liveHost.commitPrivateOfflineSuccessor(successor)).failure.rawCode,"private_successor_unavailable");
      await assert.rejects(liveHost.lifecycle.commitCoordinatorPrivateSuccessor(liveHost.coordinatorHandle,
        {...commit,options:{...cOptions,slotId:randomUUID()}}),{code:"private_successor_unavailable"});
      await assert.rejects(liveHost.lifecycle.commitCoordinatorPrivateSuccessor(liveHost.coordinatorHandle,
        {...commit,options:{...cOptions,manifestSha256:"0".repeat(64)}}),{code:"private_successor_unavailable"});
      assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);assert.deepEqual(await readFile(approvedPath),aPointer);
      await assert.rejects(engine.loadPublication({...candidateIdentity,requireApproved:true}),{code:"baseline_not_approved"});
      await assert.rejects(stat(route),{code:"ENOENT"});
      for(const guest of windowsAudits)await guest.checkGuestState();
      // The exact B cannot be committed if reviewed source bytes change
      // after blocked startup; no pointer decision has occurred. Close the
      // child before restoring the fixture and starting a fresh attempt.
      await writeFile(changed,"different after blocked start");
      const stale=await liveHost.commitPrivateOfflineSuccessor(commit);
      assert.equal(stale.state,"needs_action",JSON.stringify(stale.failure));
      assert.equal(stale.failure.rawCode,"checkpoint_source_differs");
      assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);assert.deepEqual(await readFile(approvedPath),aPointer);
      await assert.rejects(stat(route),{code:"ENOENT"});
      await assertBlocked();
      assert.equal(tryWriter().status,23);
      assert.equal((await liveHost.stop()).state,"idle");
      assert.equal(tryWriter().status,0);
      assert.deepEqual(await readFile(aDatabase),priorABytes);
      await writeFile(changed,"explicit different C attempt");
      const killWitness=path.join(work,"native-pointer-kill-witness");
      const originalFork=liveHost.lifecycle.forkProcess;
      if(killPointer){
        // Test child only: call the actual packaged native helper and
        // terminate after its verified pointer replacement response, before
        // the caller can replace the source or create a route. No production
        // hooks or changes to the manifest-verified Runtime bytes.
        const preload=path.join(work,"kill-after-native-pointer.mjs");
        const clientUrl=pathToFileURL(path.join(executable,"backend","project-peer","src","windows-private-storage-client.mjs")).href;
        await writeFile(preload,'import {WindowsPrivateStorageClient} from '+JSON.stringify(clientUrl)+';'+
          'import {writeFileSync} from "node:fs";'+
          'const original=WindowsPrivateStorageClient.prototype.replaceReviewedPointer;'+
          'WindowsPrivateStorageClient.prototype.replaceReviewedPointer=async function(...args){'+
          'const result=await original.apply(this,args);'+
          'if(args[0].toLowerCase()==='+JSON.stringify(workManaged.toLowerCase())+'&&args[1]==='+JSON.stringify(prepareUuid)+'&&args[4]?.validateOnly!==true)'+
          '{writeFileSync('+JSON.stringify(killWitness)+',"native pointer replacement verified",{flag:"wx"});process.kill(process.pid,"SIGKILL");}return result;};');
        liveHost.lifecycle.forkProcess=(modulePath,args,config)=>originalFork(modulePath,args,
          {...config,execArgv:[...(config.execArgv??[]),"--import",pathToFileURL(preload).href]});
      }
      let restarted;
      try{restarted=await liveHost.startPrivateOfflineSuccessor(successor);}
      finally{liveHost.lifecycle.forkProcess=originalFork;}
      assert.equal(restarted.state,"private_successor_started_blocked",JSON.stringify(restarted.failure));
      await assertBlocked();
      assert.equal(tryWriter().status,23);
      const committingChild=liveHost.lifecycle.records.get(liveHost.coordinatorHandle.handleId).child;
      console.log("WINDOWS_NATIVE_BEGIN_COMMIT");
      const committed=await liveHost.commitPrivateOfflineSuccessor(commit);
      if(killPointer){
        assert.equal(committed.state,"needs_action",JSON.stringify(committed.failure));
        assert.equal(committed.commitOutcomeUnconfirmed,true);
        assert.equal(committed.editorResumePermitted,false);
        assert.equal(committed.failure.rawCode,"lifecycle_child_exited");
        assert.equal(await readFile(killWitness,"utf8"),"native pointer replacement verified");
        assert.ok(committingChild.signalCode==="SIGKILL"||Number.isInteger(committingChild.exitCode)&&committingChild.exitCode!==0,
          "Owned Coordinator must have terminated before commit acknowledgement");
        const selected=JSON.parse(await readFile(approvedPath,"utf8"));
        assert.deepEqual([selected.descriptorHash,selected.manifestHash,selected.baselineRevision],
          [nextPrepared.descriptorHash,nextPrepared.manifestHash,2]);
        const committedPointer=await readFile(approvedPath);
        assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
        await assert.rejects(stat(route),{code:"ENOENT"});
        const snapshotDatabases=async()=>{
          const result=[];
          for(const db of [aDatabase,managedDb])for(const suffix of ["","-wal","-shm","-journal"]){
            const filename=db+suffix;
            try{result.push({filename,bytes:await readFile(filename)});}
            catch(error){if(error.code!=="ENOENT")throw error;}
          }
          return result;
        };
        const aftermath=await snapshotDatabases();
        assert.deepEqual(await readFile(aDatabase),priorABytes);
        assert.deepEqual(await readFile(managedDb),generationBytes);
        const {inspectBundledWindowsZeroWalGeneration:observeGeneration}=await runtimeImport("windows-private-storage-bundle.mjs");
        const inspectA=()=>observeGeneration({...bundleArguments,managedRoot:workManaged,
          descriptorHash:a.baseline.descriptorHash,successor:false});
        const inspectB=()=>observeGeneration({...bundleArguments,managedRoot:workManaged,
          descriptorHash:nextPrepared.descriptorHash,successor:true});
        for(const [inspect,db,bytes] of [[inspectA,aDatabase,priorABytes],[inspectB,managedDb,generationBytes]]){
          const observed=await inspect();
          assert.equal(observed.databaseLength,bytes.length);
          assert.equal(observed.walToken!==null,aftermath.some(entry=>entry.filename===db+"-wal"));
          assert.equal(observed.shmToken!==null,aftermath.some(entry=>entry.filename===db+"-shm"));
          assert.deepEqual(await inspect(),observed);
        }
        assert.deepEqual(await snapshotDatabases(),aftermath);
        console.log("WINDOWS_NATIVE_ZERO_WAL_PREFLIGHT: exact A and protected B native read-only observations matched crash aftermath; no SQLite open or cleanup");
        for(const guest of windowsAudits)await guest.checkGuestState();
        assert.equal((await liveHost.stop()).state,"idle");
        assert.equal(liveHost.coordinatorHandle,null);
        assert.equal(liveHost.seedHandle,null);
        // The owned Coordinator died without advancing the source/route.
        // A normal plan must not reopen A or admit B from an incomplete cut.
        const premature=await liveHost.planHost({launchSettingsPath:workLaunch});
        assert.equal(premature.state,"needs_action",JSON.stringify(premature));
        assert.ok(["baseline_not_approved","owner_metadata_mismatch"].includes(premature.failure.rawCode),JSON.stringify(premature.failure));
        assert.equal((await liveHost.stop()).state,"idle");
        assert.deepEqual(await readFile(approvedPath),committedPointer);
        assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
        await assert.rejects(stat(route),{code:"ENOENT"});
        assert.deepEqual(await snapshotDatabases(),aftermath);
        // A stale already-planned A child must be fenced before any writable SQLite open.
        const {TeamForgeProcessLifecycleManager}=await runtimeImport("process-lifecycle.mjs");
        const {hostCoordinatorEnvironment}=await runtimeImport("host-orchestrator.mjs");
        const stale=new TeamForgeProcessLifecycleManager({workspaceRoot:path.join(executable,"backend")});
        try{
          const staleEnvironment=(await hostCoordinatorEnvironment({managedRoot:workManaged})).variables;
          staleEnvironment.TEAMFORGE_DURABLE_SESSION_DB=aDatabase;
          await assert.rejects(stale.ensureCoordinator({host:"127.0.0.1",port:0,
            authToken:String(process.env.TEAMFORGE_AUTH_TOKEN??""),environment:staleEnvironment,
            requireOwnedStore:true,ownedProjectId:"fixture",ownedProjectUuid:prepareUuid,
            generationDescriptorHash:a.baseline.descriptorHash,resumeOwnedStore:true}),
          {code:"owner_metadata_mismatch"});
        }finally{await stale.stopAll();}
        assert.deepEqual(await snapshotDatabases(),aftermath);
        assert.deepEqual(await readFile(approvedPath),committedPointer);
        assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
        await assert.rejects(stat(route),{code:"ENOENT"});
        console.log("WINDOWS_NATIVE_STALE_A_WRITER_FENCE: stale planned A child refused before writable SQLite open; exact A/B bytes preserved");
        // Historical signed receipt and the approved B pointer, both native
        // observations, exact old cut and retained empty staged B image.
        // This is NOT a successful recovery; no SQLite sidecar is cleaned.
        const observed=await inspectInterruption(actualInput,cOptions);
        assert.deepEqual(observed,{
          interruptedGenerationsObserved:true,historicalOnly:true,
          descriptorHash:nextPrepared.descriptorHash,previousDescriptorHash:a.baseline.descriptorHash,
          closedReceiptHash:closed.closedReceiptHash,
          previousWal:aftermath.some(entry=>entry.filename===aDatabase+"-wal"),
          successorWal:aftermath.some(entry=>entry.filename===managedDb+"-wal"),
          commitPermitted:false,editorResumePermitted:false
        });
        assert.deepEqual(await snapshotDatabases(),aftermath);
        assert.deepEqual(await readFile(approvedPath),committedPointer);
        assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
        await assert.rejects(stat(route),{code:"ENOENT"});
        for(const guest of windowsAudits)await guest.checkGuestState();
        // Introduce a nonempty B WAL only in this disposable fixture. It
        // must be refused by the complete wrapper without touching either
        // generation, pointer or route; restore the original fixture afterward.
        const walFile=managedDb+"-wal",priorWal=aftermath.find(entry=>entry.filename===walFile);
        const unsafeWal=Buffer.from("fixture nonempty B WAL");
        await writeFile(walFile,unsafeWal,{flag:priorWal?"w":"wx"});
        try{
          await assert.rejects(inspectInterruption(actualInput,cOptions),{code:"private_storage_refused"});
          const refusedRecovery=await liveHost.reconcilePrivateOfflineSuccessor({...successor,confirmation:"RECONCILE_COMMITTED_B"});
          assert.equal(refusedRecovery.state,"needs_action",JSON.stringify(refusedRecovery.failure));
          assert.equal((await liveHost.stop()).state,"idle");
          assert.deepEqual(await readFile(walFile),unsafeWal);
          assert.deepEqual((await snapshotDatabases()).filter(entry=>entry.filename!==walFile),
            aftermath.filter(entry=>entry.filename!==walFile));
          assert.deepEqual(await readFile(approvedPath),committedPointer);
          assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
          await assert.rejects(stat(route),{code:"ENOENT"});
        }finally{
          if(priorWal)await writeFile(walFile,priorWal.bytes);
          else await unlink(walFile);
        }
        assert.deepEqual(await snapshotDatabases(),aftermath);
        console.log("WINDOWS_NATIVE_LOGICAL_ZERO_WAL_PREFLIGHT: signed history, exact A cut and retained B image; native observations bracket immutable reads; nonempty B WAL refused; all bytes and route unchanged");
        console.log("WINDOWS_NATIVE_BEGIN_POINTER_RECOVERY");
        const reconciliation={...successor,confirmation:"RECONCILE_COMMITTED_B"};
        const {acquireOwnedGenerationWriterFences}=await runtimeImport("owned-generation-writer-fence.mjs");
        const held=await acquireOwnedGenerationWriterFences(workManaged,[a.baseline.descriptorHash]);
        try{
          const busy=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
          assert.equal(busy.state,"needs_action",JSON.stringify(busy.failure));
          assert.equal(busy.failure.rawCode,"private_successor_conflict");
          assert.deepEqual(await snapshotDatabases(),aftermath);
          assert.deepEqual(await readFile(approvedPath),committedPointer);
          assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
          await assert.rejects(stat(route),{code:"ENOENT"});
        }finally{await held.close();}
        assert.equal((await liveHost.stop()).state,"idle");
        const recovered=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
        const sidecars=aftermath.filter(item=>item.filename!==aDatabase&&item.filename!==managedDb);
        assert.equal(recovered.state,"private_successor_reconciled",JSON.stringify(recovered.failure));
        assert.equal(recovered.descriptorHash,nextPrepared.descriptorHash);
        assert.equal(recovered.editorResumePermitted,false);
        assert.equal(JSON.parse(await readFile(sourceDescriptorPath,"utf8")).descriptorHash,nextPrepared.descriptorHash);
        assert.equal((await stat(route)).isDirectory(),true);
        assert.deepEqual(await snapshotDatabases(),aftermath.filter(item=>item.filename===aDatabase||item.filename===managedDb));
        assert.deepEqual(await readFile(approvedPath),committedPointer);
        assert.deepEqual(await readFile(aDatabase),priorABytes);
        assert.deepEqual(await readFile(managedDb),generationBytes);
        assert.deepEqual(await readFile(generationPath),generationBytes);
        for(const guest of windowsAudits)await guest.checkGuestState();
        const repeated=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
        assert.equal(repeated.alreadyReconciled,true,JSON.stringify(repeated.failure));
        assert.equal((await liveHost.stop()).state,"idle");
        console.log("WINDOWS_NATIVE_POINTER_PROCESS_KILL: actual native B decision, killed owned Coordinator before source/route; old A and both Guest edits preserved; sidecars="+
          sidecars.map(({filename,bytes})=>path.basename(filename)+":"+bytes.length).join(",")+"; explicit forward recovery passed");
        // Distinguish an actual interrupted sidecar recovery from a platform
        // that happened to leave clean stores after terminating the child.
        assert.ok(sidecars.some(item=>item.filename.endsWith("-wal")),
          "The real pointer-kill fixture must observe an interrupted WAL to demonstrate actual zero-WAL recovery.");
        console.log("WINDOWS_NATIVE_ZERO_WAL_RECOVERY: real pointer-kill sidecars cleaned by SQLite; exact A/B main bytes and both Guest edits retained; route committed");
        const planB=await liveHost.planHost({launchSettingsPath:workLaunch});
        assert.equal(planB.state,"awaiting_publish_confirmation",JSON.stringify(planB.failure));
        const readyB=await liveHost.commitHost({planId:planB.planId,reviewFingerprint:planB.reviewFingerprint,
          confirmation:"PUBLISH",requireRealtimeBootstrap:true,realtimeJoinCode:joinCode,preferredSeedPort:seedPort});
        assert.equal(readyB.state,"host_ready",JSON.stringify(readyB.failure));
        assert.deepEqual([readyB.server.owned,readyB.seed.owned,readyB.baseline.descriptorHash],[true,true,nextPrepared.descriptorHash]);
        const {TeamForgeGuestOrchestrator}=await runtimeImport("guest-orchestrator.mjs");
        const freshGuest=new TeamForgeGuestOrchestrator();
        freshGuest.on("guestEvent",event=>{if(event.event==="trust")freshGuest.trust({challengeId:event.challengeId,approved:true});});
        const joined=await freshGuest.start({invite:readyB.bootstrapInvite,managedRoot:path.join(work,"PF"),stateRoot:path.join(work,"PS")});
        try{
          assert.equal(joined.baselineRevision,2);
          const handoffBytes=await readFile(joined.handoffPath);
          assert.equal(createHash("sha256").update(handoffBytes).digest("hex"),joined.handoffSha256);
          const handoff=JSON.parse(handoffBytes);
          assert.deepEqual([handoff.projectUuid,handoff.baselineRevision,handoff.descriptorHash,handoff.manifestHash,handoff.activeProjectPath],
            [prepareUuid,2,nextPrepared.descriptorHash,nextPrepared.manifestHash,joined.activePath]);
          assert.equal(await readFile(path.join(joined.activePath,"Assets","Change.txt"),"utf8"),"explicit different C attempt");
          assert.equal(await readFile(path.join(joined.activePath,"Assets","Scene.unity"),"utf8"),scene);
          for(const guest of windowsAudits)await guest.checkGuestState();
        }finally{freshGuest.cancel();assert.equal((await liveHost.stop()).state,"idle");}
        assert.deepEqual(await readFile(aDatabase),priorABytes);
        liveHost=null;
        console.log("WINDOWS_NATIVE_POINTER_RECOVERED_NORMAL_B: actual Host B and fresh signed Guest download after forced interruption");
      }else{
      assert.equal(committed.state,"private_successor_committed_blocked",JSON.stringify(committed.failure));
      assert.deepEqual([committed.published,committed.admissionBlocked,committed.editorResumePermitted],[true,true,false]);
      assert.equal(committed.descriptorHash,nextPrepared.descriptorHash);
      assert.equal(committed.manifestHash,nextPrepared.manifestHash);
      assert.equal(liveHost.seedHandle,null);
      await assertBlocked();
      assert.equal(tryWriter().status,23);
      const pointer=JSON.parse(await readFile(approvedPath,"utf8"));
      const sourceB=JSON.parse(await readFile(sourceDescriptorPath,"utf8"));
      for(const record of [pointer,sourceB]){
        assert.equal(record.descriptorHash,nextPrepared.descriptorHash);
        assert.equal(record.manifestHash,nextPrepared.manifestHash);
        assert.equal(record.baselineRevision,2);
      }
      const approvedB=await engine.loadPublication({...candidateIdentity,requireApproved:true});
      assert.deepEqual(approvedB.descriptor,storedCandidate.descriptor);
      const {openBundledWindowsManagedRoute:openRoute}=await runtimeImport("windows-private-storage-bundle.mjs");
      const nativeRoute=await openRoute({...bundleArguments,managedRoot:workManaged,projectUuid:prepareUuid,
        descriptorHash:nextPrepared.descriptorHash,mode:"existing"});
      try{assert.equal(nativeRoute.created,false);assert.equal(nativeRoute.root.toLowerCase(),route.toLowerCase());}
      finally{await nativeRoute.client.close();}
      for(const guest of windowsAudits)await guest.checkGuestState();
      assert.equal((await liveHost.commitPrivateOfflineSuccessor(commit)).state,"needs_action");
      const cleared=await liveHost.stop();assert.equal(cleared.state,"idle",JSON.stringify(cleared.failure));
      assert.equal(tryWriter().status,0);assert.deepEqual(await readFile(aDatabase),priorABytes);
      assert.deepEqual(await readFile(managedDb),generationBytes);
      assert.deepEqual(await readFile(generationPath),generationBytes);
      console.log("WINDOWS_NATIVE_BEGIN_SYNTHETIC_RECOVERY");
      const reconciliation={...successor,confirmation:"RECONCILE_COMMITTED_B"};
      const pointerBBytes=await readFile(approvedPath),sourceBBytes=await readFile(sourceDescriptorPath);
      const already=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
      assert.equal(already.state,"private_successor_reconciled",JSON.stringify(already.failure));
      assert.equal(already.alreadyReconciled,true);
      assert.deepEqual(await readFile(managedDb),generationBytes);
      // Construct the exact incomplete-decision state only inside this
      // disposable fixture: B pointer committed, old source, absent route.
      // This is not an end-to-end process kill or zero-WAL recovery proof.
      await rmdir(route);
      await writeFile(sourceDescriptorPath,aDescriptor);
      const wal=managedDb+"-wal",sidecar=Buffer.from("fixture unverified WAL");
      await writeFile(wal,sidecar,{flag:"wx"});
      try{
        const {inspectBundledWindowsZeroWalGeneration:observeGeneration}=await runtimeImport("windows-private-storage-bundle.mjs");
        await assert.rejects(observeGeneration({...bundleArguments,managedRoot:workManaged,
          descriptorHash:nextPrepared.descriptorHash,successor:true}),{code:"private_storage_refused"});
        assert.deepEqual(await readFile(wal),sidecar);
        const refused=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
        assert.equal(refused.state,"needs_action");
        assert.deepEqual(await readFile(wal),sidecar);
        assert.deepEqual(await readFile(approvedPath),pointerBBytes);
        assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
        assert.deepEqual(await readFile(aDatabase),priorABytes);
        assert.deepEqual(await readFile(managedDb),generationBytes);
        await assert.rejects(stat(route),{code:"ENOENT"});
      }finally{
        // Only the artificial test sidecar introduced above is removed.
        await unlink(wal);
      }
      assert.equal((await liveHost.stop()).state,"idle");
      const {acquireOwnedGenerationWriterFences}=await runtimeImport("owned-generation-writer-fence.mjs");
      const heldRecoveryFence=await acquireOwnedGenerationWriterFences(workManaged,[a.baseline.descriptorHash]);
      try{
        const busy=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
        assert.equal(busy.state,"needs_action",JSON.stringify(busy));
        assert.equal(busy.failure.rawCode,"private_successor_conflict");
        assert.deepEqual(await readFile(approvedPath),pointerBBytes);
        assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
        assert.deepEqual(await readFile(aDatabase),priorABytes);
        assert.deepEqual(await readFile(managedDb),generationBytes);
        await assert.rejects(stat(route),{code:"ENOENT"});
      }finally{await heldRecoveryFence.close();}
      assert.equal((await liveHost.stop()).state,"idle");
      const repaired=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
      assert.equal(repaired.state,"private_successor_reconciled",JSON.stringify(repaired.failure));
      assert.equal(repaired.descriptorHash,nextPrepared.descriptorHash);
      assert.equal(repaired.editorResumePermitted,false);
      assert.deepEqual(await readFile(approvedPath),pointerBBytes);
      assert.deepEqual(await readFile(sourceDescriptorPath),sourceBBytes);
      assert.deepEqual(await readFile(aDatabase),priorABytes);
      assert.deepEqual(await readFile(managedDb),generationBytes);
      const repeated=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
      assert.equal(repeated.alreadyReconciled,true,JSON.stringify(repeated.failure));
      for(const guest of windowsAudits)await guest.checkGuestState();
      console.log("WINDOWS_NATIVE_CLEAN_RECONCILIATION: fixture partial B decision repaired forward, nonempty WAL refused unchanged, exact B and prior A retained");
      assert.equal((await liveHost.stop()).state,"idle");
      console.log("WINDOWS_NATIVE_BEGIN_NORMAL_B");
      const startApprovedB=async()=>{
        const planB=await liveHost.planHost({launchSettingsPath:workLaunch});
        assert.equal(planB.state,"awaiting_publish_confirmation",JSON.stringify(planB.failure));
        const readyB=await liveHost.commitHost({planId:planB.planId,reviewFingerprint:planB.reviewFingerprint,
          confirmation:"PUBLISH",requireRealtimeBootstrap:true,realtimeJoinCode:joinCode,preferredSeedPort:seedPort});
        assert.equal(readyB.state,"host_ready",JSON.stringify(readyB.failure));
        assert.deepEqual([readyB.server.owned,readyB.seed.owned,readyB.baseline.revision],[true,true,2]);
        assert.equal(readyB.baseline.descriptorHash,nextPrepared.descriptorHash);
        assert.equal(readyB.baseline.manifestHash,nextPrepared.manifestHash);
        return readyB;
      };
      const readyB=await startApprovedB();
      const {TeamForgeGuestOrchestrator}=await runtimeImport("guest-orchestrator.mjs");
      const freshGuest=new TeamForgeGuestOrchestrator();
      freshGuest.on("guestEvent",event=>{if(event.event==="trust")freshGuest.trust({challengeId:event.challengeId,approved:true});});
      const joined=await freshGuest.start({invite:readyB.bootstrapInvite,managedRoot:path.join(work,"FreshB"),stateRoot:path.join(work,"FreshLauncher")});
      assert.equal(joined.baselineRevision,2);
      const handoffBytes=await readFile(joined.handoffPath);
      assert.equal(createHash("sha256").update(handoffBytes).digest("hex"),joined.handoffSha256);
      const bHandoff=JSON.parse(handoffBytes);
      assert.deepEqual([bHandoff.projectUuid,bHandoff.baselineRevision,bHandoff.descriptorHash,bHandoff.manifestHash,bHandoff.activeProjectPath],
        [prepareUuid,2,nextPrepared.descriptorHash,nextPrepared.manifestHash,joined.activePath]);
      assert.equal(await readFile(path.join(joined.activePath,"Assets","Change.txt"),"utf8"),"explicit different C attempt");
      assert.equal(await readFile(path.join(joined.activePath,"Assets","Scene.unity"),"utf8"),scene);
      const bAck=await connectEditor();
      assert.equal(bAck.type,"hello_ack");
      assert.equal(bAck.durableSessionRecoveryEnabled,true);
      assert.ok(typeof bAck.durableSessionId==="string"&&bAck.durableSessionId.length>0);
      assert.notEqual(bAck.authorityEpoch,editorAck.authorityEpoch);
      assert.equal((await matchingFrame(frame=>frame.type==="hierarchy_snapshot")).objects.length,0);
      const bTarget={userId,sceneId:sceneGuid,authorityEpoch:bAck.authorityEpoch,objectId};
      const bSeed=await request("hierarchy_seed",{userId,sceneId:sceneGuid,authorityEpoch:bAck.authorityEpoch,baseRevision:0,
        objects:[{objectId,name:"B only edit",parentObjectId:"",siblingIndex:0,
          localPosition:{x:0,y:0,z:0},localRotation:rotation,localScale:scale}]});
      assert.equal(bSeed.type,"hierarchy_seed_accepted");
      assert.equal((await request("lock_request",bTarget)).type,"lock_granted");
      const bPosition={x:17,y:18,z:19};
      const bEdit=await request("transform_update",{...bTarget,operationId:"actual-owned-b-edit",baseRevision:bSeed.serverRevision,
        localPosition:bPosition,localRotation:rotation,localScale:scale});
      assert.equal(bEdit.type,"transform_applied");
      assert.equal(bEdit.serverRevision,bSeed.serverRevision+1);
      // Independent owner-local reader must report an already-routed
      // decision without acquiring the live B store or stopping its Host.
      const independentRecovery=new TeamForgeHostOrchestrator({workspaceRoot:path.join(executable,"backend"),enablePrivateOfflinePause:true});
      const liveNoOp=await independentRecovery.reconcilePrivateOfflineSuccessor(reconciliation);
      assert.equal(liveNoOp.alreadyReconciled,true,JSON.stringify(liveNoOp.failure));
      assert.equal(independentRecovery.coordinatorHandle,null);
      assert.equal((await liveHost.health()).state,"host_ready");
      assert.deepEqual(await readFile(approvedPath),pointerBBytes);
      assert.deepEqual(await readFile(sourceDescriptorPath),sourceBBytes);
      await disconnectEditor();
      const staleId="stale-a-editor";
      const staleAck=await connectEditor(staleId);
      assert.equal(staleAck.type,"hello_ack");
      const {projectId:ignoredProjectId,descriptorSchemaVersion:ignoredSchemaVersion,...oldWire}=initial.descriptor;
      const announce=await request("project_peer_announce",{...oldWire,userId:staleId,
        completeBaseline:false,availableChunkCount:0,totalChunkCount:1,endpoint:"http://127.0.0.1:5091/teamforge-transfer/v1",
        transferToken:"0123456789abcdef0123456789abcdef",ownerProofSignature:""});
      assert.ok(["project_peer_joined","project_peer_updated","project_sync_required"].includes(announce.type),JSON.stringify(announce));
      const sync=announce.type==="project_sync_required"?announce:await matchingFrame(frame=>frame.type==="project_sync_required");
      assert.equal(sync.reason,"baseline_outdated");
      const staleLock=await request("lock_request",{userId:staleId,sceneId:sceneGuid,authorityEpoch:staleAck.authorityEpoch,objectId});
      assert.equal(staleLock.code,"project_sync_required");
      await disconnectEditor();
      assert.equal((await liveHost.stop()).state,"idle");
      assert.deepEqual(await readFile(aDatabase),priorABytes);
      assert.notDeepEqual(await readFile(managedDb),generationBytes);
      for(const guest of windowsAudits)await guest.checkGuestState();
      await startApprovedB();
      const resumedB=await connectEditor();
      assert.equal(resumedB.type,"hello_ack");
      assert.equal(resumedB.durableSessionRecoveryEnabled,true);
      assert.equal(resumedB.durableSessionId,bAck.durableSessionId);
      assert.notEqual(resumedB.authorityEpoch,bAck.authorityEpoch);
      const resumedSnapshot=await matchingFrame(frame=>frame.type==="hierarchy_snapshot");
      assert.equal(resumedSnapshot.serverRevision,bEdit.serverRevision);
      assert.equal(resumedSnapshot.objects.length,1);
      assert.equal(resumedSnapshot.objects[0].objectId,objectId);
      assert.equal(resumedSnapshot.objects[0].name,"B only edit");
      assert.deepEqual(resumedSnapshot.objects[0].localPosition,bPosition);
      await disconnectEditor();
      assert.equal((await liveHost.stop()).state,"idle");
      assert.deepEqual(await readFile(aDatabase),priorABytes);
      assert.deepEqual(await readFile(generationPath),generationBytes);
      const editedB=await readFile(managedDb);
      assert.notDeepEqual(editedB,generationBytes);
      const postEdit=await liveHost.reconcilePrivateOfflineSuccessor(reconciliation);
      assert.equal(postEdit.alreadyReconciled,true,JSON.stringify(postEdit.failure));
      assert.deepEqual(await readFile(managedDb),editedB);
      assert.deepEqual(await readFile(approvedPath),pointerBBytes);
      assert.deepEqual(await readFile(sourceDescriptorPath),sourceBBytes);
      for(const guest of windowsAudits)await guest.checkGuestState();
      console.log("WINDOWS_NATIVE_NORMAL_B: actual owned Host B, signed fresh Guest download, new B edit and restart retain it; stale A lock refused; A DB and both Guest Active edits retained");
      liveHost=null;
      console.log("WINDOWS_NATIVE_BLOCKED_B: exact A writer lease blocked B admission, stale attempt refused, graceful stop releases A");
      console.log("WINDOWS_NATIVE_COMMITTED_B_BLOCKED: explicit exact B pointer/source/protected route, A and two Guest copies retained, 503 and old writer excluded until stop");
      }
    }else{
    // Simulate an unavailable final Seed health observation after real B
    // staging. The first health result remains real; the second is refused.
    // This does not terminate the fixture Seed, so normal owned Stop remains
    // independently verifiable below.
    const originalStatus=liveHost.lifecycle.seedStatus.bind(liveHost.lifecycle);
    let healthCalls=0;
    liveHost.lifecycle.seedStatus=async(...args)=>{
      const observed=await originalStatus(...args);
      return ++healthCalls===2?{...observed,coordinatorConnected:false}:observed;
    };
    let rejectedReady;
    try{
      const retryDeadline=Date.now()+3000;
      do{
        rejectedReady=await liveHost.preparePrivateOfflineTransition(cutRequest);
        if(rejectedReady.failure?.rawCode!=="private_pause_project_busy")break;
        healthCalls=0;await new Promise(resolve=>setTimeout(resolve,10));
      }while(Date.now()<retryDeadline);
    }finally{liveHost.lifecycle.seedStatus=originalStatus;}
    assert.equal(healthCalls,2);
    assert.equal(rejectedReady.state,"needs_action");assert.equal(rejectedReady.failure.rawCode,"private_prepared_a_unavailable");
    assert.equal(liveHost.ready,null);
    assert.equal(liveHost.coordinatorHandle,originalCoordinator);
    assert.deepEqual(await readFile(sourceDescriptorPath),aDescriptor);
    assert.deepEqual(await readFile(approvedPath),aPointer);
    assert.deepEqual(await readFile(managedDb),generationBytes);
    await assert.rejects(engine.loadPublication({...candidateIdentity,requireApproved:true}),{code:"baseline_not_approved"});
    for(const guest of windowsAudits)await guest.checkGuestState();
    console.log("WINDOWS_NATIVE_PREPARE_FINAL_HEALTH_REFUSAL: injected lost readiness after actual B preparation, A pointer and B bytes retained, no approval");
    const stopped=await liveHost.stop();
    assert.equal(stopped.state,"idle",JSON.stringify(stopped.failure));
    assert.equal(stopped.stopped.length,2);
    assert.ok(stopped.stopped.every(item=>item.owned&&item.stopped&&item.graceful));
    liveHost=null;
    }
    console.log("PASS actual packaged Windows private candidate transport and signed Guest readiness preserved A data; no implicit B activation");
    console.log("PASS actual packaged Windows explicit second attempt preserves B and excludes concurrent project preparation");
    console.log("PASS actual packaged Windows read-only exact candidate review, absent slot, stale B and wrong C digest refusal");


  } finally {
    editingSocket?.terminate();
    if(liveHost)await liveHost.stop().catch(()=>{});
    if(previousRuntimeKind===undefined)delete process.env.TEAMFORGE_RUNTIME_KIND;
    else process.env.TEAMFORGE_RUNTIME_KIND=previousRuntimeKind;
    if(productSlot)await productSlot.client.close().catch(()=>{});
    if(prepareSlot)await prepareSlot.client.close().catch(()=>{});
    if(slotClient)await slotClient.close().catch(()=>{});
    await first.client.close().catch(()=>{});
    if(second) await second.client.close();
    if(createdSlot) await rm(childPath,{recursive:true});
    if(createdProductSlot) await rm(path.join(first.root,projectUuid),{recursive:true});
    if(createdPrepareSlot) await rm(path.join(first.root,prepareUuid),{recursive:true});
    if(first.created) await rmdir(first.root);
  }
}
