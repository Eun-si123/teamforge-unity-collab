import test from "node:test";
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { networkInterfaces } from "node:os";
import { rm } from "node:fs/promises";
import { configFromEnv, fixture } from "./field-two-pc.mjs";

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
