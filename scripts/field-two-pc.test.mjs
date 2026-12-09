import test from "node:test";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { networkInterfaces, tmpdir } from "node:os";
import path from "node:path";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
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
