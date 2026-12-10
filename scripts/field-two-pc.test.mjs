import test from "node:test";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { networkInterfaces, tmpdir } from "node:os";
import path from "node:path";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { configFromEnv, fixture, sshGuest, verifyGuestReceipt } from "./field-two-pc.mjs";

import { uniqueManifestChunks } from "../project-peer/src/manifest.mjs";
import { ChunkStore } from "../project-peer/src/content-store.mjs";
import { DirectTransferClient } from "../project-peer/src/direct-transfer-client.mjs";
import { DirectTransferServer, createTransferToken } from "../project-peer/src/direct-transfer-server.mjs";
import { SwarmDownloader } from "../project-peer/src/swarm-downloader.mjs";

const valid={TEAMFORGE_FIELD_GUEST_SSH:"tester@guest-pc",
  TEAMFORGE_FIELD_HOST_IPV4:"192.168.219.5",
  TEAMFORGE_FIELD_GUEST_SCRIPT:"C:/TeamForge/scripts/field-two-pc.mjs"};

test("required configuration and remote shell arguments fail closed",()=>{
  assert.throws(()=>configFromEnv({}),{code:"field_environment_missing"});
  assert.throws(()=>configFromEnv({...valid,TEAMFORGE_FIELD_GUEST_SSH:"user@pc;whoami"}),{code:"invalid_ssh_target"});
  assert.throws(()=>configFromEnv({...valid,TEAMFORGE_FIELD_GUEST_SCRIPT:"C:/Program Files/code.mjs"}),{code:"invalid_remote_script"});
  assert.throws(()=>configFromEnv({...valid,TEAMFORGE_FIELD_GUEST_SCRIPT:"C:/../evil.mjs"}),{code:"invalid_remote_script"});
  assert.throws(()=>configFromEnv({...valid,TEAMFORGE_FIELD_HOST_IPV4:"192.168.219."}),{code:"invalid_host_ipv4"});
  assert.throws(()=>configFromEnv({...valid,TEAMFORGE_FIELD_HOST_IPV4:"127.0.0.1"}),{code:"invalid_host_ipv4"});
  assert.throws(()=>configFromEnv({...valid,TEAMFORGE_FIELD_HOST_IPV4:"198.51.100.7"}),{code:"host_ipv4_not_local"});
});

test("a valid local interface is accepted with bounded fixture size",()=>{
  const nic=Object.values(networkInterfaces()).flat().find(n=>n && n.family==="IPv4" && !n.internal);
  if(!nic)return;
  const env={...valid,TEAMFORGE_FIELD_HOST_IPV4:nic.address};
  assert.equal(configFromEnv(env).size,2);
  assert.throws(()=>configFromEnv({...env,TEAMFORGE_FIELD_SIZE_MIB:"999"}),{code:"invalid_asset_size"});
});

test("transfer Guest requires an unchanged clean checkout through signed download and replay",async()=>{
  const {execFileSync}=await import("node:child_process");
  const {randomUUID}=await import("node:crypto");
  const {hostname,tmpdir}=await import("node:os");
  const {mkdtemp,writeFile,readFile}=await import("node:fs/promises");
  const {join}=await import("node:path");
  const {guestRun}=await import("./field-two-pc.mjs");
  const {DirectTransferServer,createTransferToken}=await import("../project-peer/src/direct-transfer-server.mjs");
  const workspace=await mkdtemp(join(tmpdir(),"tf-transfer-source-"));
  const git=(...args)=>execFileSync("git",["-c","user.name=Fixture","-c","user.email=fixture@example.invalid",
    "-c","commit.gpgsign=false","-c","core.hooksPath=.git/no-fixture-hooks",...args],
    {cwd:workspace,encoding:"utf8",timeout:5000,windowsHide:true}).trim();
  const source=join(workspace,"source.txt");
  let data,server;
  try{
    git("init","-q","--object-format=sha1");
    await writeFile(source,"clean source");
    git("add","source.txt");git("commit","-qm","fixture");
    const head=git("rev-parse","HEAD");
    const index=await readFile(join(workspace,".git","index"));
    data=await fixture(1);
    const token=createTransferToken(),sessionId=randomUUID();
    let mutateOnRead="",reads=0,changed=0;
    const store={read:async (...args)=>{
      const mode=mutateOnRead;
      mutateOnRead="";
      reads++;
      if(mode){
        changed++;
        await writeFile(source,"source edited during download");
        if(mode==="commit"){git("add","source.txt");git("commit","-qm","new source");}
      }
      return data.store.read(...args);
    }};
    server=new DirectTransferServer({host:"127.0.0.1",port:0,sessionId,transferToken:token,
      projectUuid:data.projectUuid,manifest:data.manifest,descriptor:data.descriptor,store});
    const bound=await server.start();
    const frame={version:1,head,hostName:hostname()+"-other",token,sessionId,
      endpoint:"http://127.0.0.1:"+bound.port+bound.basePath,projectUuid:data.projectUuid,
      manifestHash:data.manifest.manifestHash,ownerKeyId:data.owner.keyId};
    // Only the Windows platform guard and choice of disposable checkout are seams.
    const context={platform:"win32",sourceRoot:workspace};
    const clean=await guestRun(frame,context);
    assert.equal(clean.ok,true);
    assert.equal(clean.head,head);
    assert.ok(clean.transferredBytes>=1048576);
    assert.equal(clean.resumedBytes,clean.transferredBytes);
    assert.ok(clean.verifiedChunks>0);
    assert.deepEqual(await readFile(join(workspace,".git","index")),index);

    const previousReads=reads;
    await writeFile(source,"dirty before download");
    await assert.rejects(guestRun(frame,context),{code:"guest_source_dirty"});
    assert.equal(reads,previousReads);
    await writeFile(source,"clean source");

    mutateOnRead="dirty";
    await assert.rejects(guestRun(frame,context),{code:"guest_source_dirty"});
    assert.equal(changed,1);
    assert.ok(reads>previousReads);
    assert.equal(git("rev-parse","HEAD"),head);
    await writeFile(source,"clean source");

    mutateOnRead="commit";
    await assert.rejects(guestRun(frame,context),{code:"guest_source_changed"});
    assert.equal(changed,2);
    assert.notEqual(git("rev-parse","HEAD"),head);
  }finally{
    if(server)await server.stop();
    if(data)await rm(data.dir,{recursive:true,force:true});
    await rm(workspace,{recursive:true,force:true});
  }
});

test("generated project fixture retains signed descriptor/manifest identities",async()=>{
  const data=await fixture(1);
  try{
    assert.equal(data.manifest.projectUuid,data.projectUuid);
    assert.equal(data.descriptor.manifestHash,data.manifest.manifestHash);
    assert.match(data.manifest.manifestHash,/^[0-9a-f]{64}$/u);
  }finally{await rm(data.dir,{recursive:true,force:true});}
});

test("invalid remote frame does not produce a passing field result",()=>{
  const result=spawnSync(process.execPath,["scripts/field-two-pc.mjs","guest"],{
    input:"{}\n",encoding:"utf8",timeout:10000,
  });
  assert.notEqual(result.status,0);
  const line=result.stdout.split(/\r?\n/u).find(s=>s.startsWith("TF_FIELD_RESULT "));
  assert.ok(line);
  assert.equal(JSON.parse(line.slice("TF_FIELD_RESULT ".length)).ok,false);
});


test("a passing Guest receipt must account for the Host fixture's verified transfer and cache replay",async()=>{
  const data=await fixture(1);
  try{
    const context={head:"a".repeat(40),hostName:"Host-PC",manifest:data.manifest};
    const chunks=uniqueManifestChunks(data.manifest);
    const bytes=chunks.reduce((sum,chunk)=>sum+chunk.size,0);
    const exact={
      ok:true,head:context.head,hostName:context.hostName,guestName:"Guest-PC",
      verifiedChunks:chunks.length,transferredBytes:bytes,resumedBytes:bytes,elapsedMs:0,
    };
    assert.doesNotThrow(()=>verifyGuestReceipt(exact,context));
    for(const delta of [
      {verifiedChunks:undefined},{verifiedChunks:chunks.length-1},{transferredBytes:0},
      {transferredBytes:String(bytes)},{resumedBytes:bytes-1},{elapsedMs:-1},{elapsedMs:1.5},
      {guestName:""},{ok:false},
    ]) assert.throws(()=>verifyGuestReceipt({...exact,...delta},context),{code:"invalid_guest_result"});
    for(const delta of [{head:"b".repeat(40)},{hostName:"different-PC"},{guestName:"host-pc"}]) {
      assert.throws(()=>verifyGuestReceipt({...exact,...delta},context),{code:"field_peer_identity_mismatch"});
    }
  }finally{await rm(data.dir,{recursive:true,force:true});}
});


test("actual loopback transfer and cache replay satisfy the field receipt accounting", {timeout: 20_000},async()=>{
  const data=await fixture(1);
  const dir=await mkdtemp(path.join(tmpdir(),"tf-field-receipt-"));
  const transferToken=createTransferToken(),sessionId="field-receipt-loopback";
  const server=new DirectTransferServer({
    host:"127.0.0.1",port:0,sessionId,transferToken,
    projectUuid:data.projectUuid,manifest:data.manifest,descriptor:data.descriptor,store:data.store,
  });
  try{
    const bound=await server.start();
    const client=new DirectTransferClient({
      endpoint:"http://127.0.0.1:"+bound.port+bound.basePath,sessionId,transferToken,
      projectUuid:data.projectUuid,manifestHash:data.manifest.manifestHash,
    });
    const signal=AbortSignal.timeout(15_000);
    const store=new ChunkStore(path.join(dir,"chunks"));
    const manifest=await client.manifest(signal);
    const args={manifest,seeds:[{id:"host",client}],sessionId,signal};
    const initial=await new SwarmDownloader({store}).download(args);
    const replay=await new SwarmDownloader({store}).download(args);
    assert.equal(replay.transferredBytes,0);
    const head="a".repeat(40),hostName="Host-fixture";
    assert.doesNotThrow(()=>verifyGuestReceipt({
      ok:true,head,hostName,guestName:"Guest-fixture",elapsedMs:0,
      verifiedChunks:initial.completedChunks,transferredBytes:initial.transferredBytes,resumedBytes:replay.resumedBytes,
    },{head,hostName,manifest:data.manifest}));
  }finally{
    try{await server.stop();}finally{
      await Promise.all([rm(dir,{recursive:true,force:true}),rm(data.dir,{recursive:true,force:true})]);
    }
  }
});

test("transfer SSH adapter rejects duplicate completion instead of accepting the first receipt", {
  skip: process.platform === "win32" ? "POSIX fake ssh fixture" : false,
}, async () => {
  const dir = await mkdtemp(path.join(tmpdir(), "tf-field-duplicate-result-"));
  const originalPath = process.env.PATH;
  const fixtureData = await fixture(1);
  try {
    const head = "a".repeat(40), hostName = "host-pc";
    const chunks = uniqueManifestChunks(fixtureData.manifest);
    const bytes = chunks.reduce((n, chunk) => n + chunk.size, 0);
    const valid = {ok:true,head,hostName,guestName:"guest-pc",verifiedChunks:chunks.length,
      transferredBytes:bytes,resumedBytes:bytes,elapsedMs:0};
    process.env.PATH = dir + path.delimiter + originalPath;
    const run = async (...results) => {
      await writeFile(path.join(dir,"ssh"), "#!/bin/sh\ncat <<'TF_RESULTS'\n" +
        results.map(receipt => "TF_FIELD_RESULT " + JSON.stringify(receipt)).join("\n") +
        "\nTF_RESULTS\n", {mode:0o700});
      return sshGuest({guest:"test@localhost",script:"unused"},{head,hostName});
    };
    const receipt = await run(valid);
    assert.deepEqual(receipt, valid);
    verifyGuestReceipt(receipt, {head,hostName,manifest:fixtureData.manifest});
    await assert.rejects(run(valid, {...valid, ok:false,code:"replay_failed"}), {
      code:"duplicate_guest_result",
    });
  } finally {
    process.env.PATH = originalPath;
    await Promise.all([rm(dir,{recursive:true,force:true}),rm(fixtureData.dir,{recursive:true,force:true})]);
  }
});

test("transfer SSH deadline rejects a buffered receipt before late clean shutdown", {
  skip: process.platform === "win32" ? "POSIX fake ssh fixture" : false,
  timeout: 15_000,
}, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), "tf-field-transfer-timeout-"));
  const originalPath = process.env.PATH, ssh = path.join(dir, "ssh");
  const schedule = globalThis.setTimeout;
  let expire, childPid;
  t.mock.method(globalThis, "setTimeout", (fn, ms, ...args) => {
    if (ms === 120_000) expire = fn;
    return schedule(fn, ms, ...args);
  });
  try {
    await writeFile(ssh, [
      "#!/usr/bin/env node",
      'process.on("SIGTERM", () => process.exit(0));',
      'setInterval(() => {}, 60_000);',
      'process.stdout.write(\'TF_FIELD_RESULT {"ok":true}\\n\', () => {',
      '  const fs = require("node:fs");',
      '  fs.writeFileSync(__filename+".tmp", String(process.pid));',
      '  fs.renameSync(__filename+".tmp", __filename+".ready");',
      '});',
      "",
    ].join("\n"), {mode:0o700});
    process.env.PATH = dir + path.delimiter + originalPath;
    const result = sshGuest({guest:"test@localhost",script:"unused"}, {});
    // Arm rejection handling before any work can fail; fire the real deadline
    // callback only after the owned subprocess has flushed an otherwise valid receipt.
    const checked = assert.rejects(result, {code:"ssh_guest_timeout"});
    checked.catch(()=>{});
    const until = performance.now() + 8_000;
    while (!childPid && performance.now() < until) {
      try { childPid = Number(await readFile(ssh+".ready","utf8")); }
      catch (e) { if(e.code !== "ENOENT") throw e; }
      if(!childPid) await new Promise(r => schedule(r, 20));
    }
    assert.ok(Number.isSafeInteger(childPid) && childPid > 0, "child did not flush its receipt");
    assert.equal(typeof expire, "function");
    expire();
    await checked;
    const retiredBy = performance.now() + 2_000;
    for (;;) {
      try { process.kill(childPid, 0); }
      catch (e) { if(e.code === "ESRCH") break; throw e; }
      assert.ok(performance.now() < retiredBy, "owned SSH process was not retired");
      await new Promise(r => schedule(r, 20));
    }
  } finally {
    if (expire) expire(); // also retire the fixture if an assertion above failed
    process.env.PATH = originalPath;
    await rm(dir, {recursive:true,force:true});
  }
});
