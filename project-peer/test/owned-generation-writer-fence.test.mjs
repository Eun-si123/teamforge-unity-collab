import assert from "node:assert/strict";
import {spawn} from "node:child_process";
import {once} from "node:events";
import {mkdir,readFile,readdir,symlink,writeFile} from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import {withOwnedGenerationWriterFences as fence,acquireOwnedGenerationWriterFences as acquire} from "../src/owned-generation-writer-fence.mjs";
import {cleanup,temporaryRoot} from "./helpers.mjs";

const a="a".repeat(64),b="b".repeat(64);
const opts={skip:!["linux","win32"].includes(process.platform)};
async function fixture(t){
 const root=await temporaryRoot("teamforge-owned-fence-");
 t.after(()=>cleanup(root));
 const ns=path.join(root,".teamforge-coordinator","generations");
 await mkdir(ns,{recursive:true});
 for(const h of [a,b])await mkdir(path.join(ns,h));
 return {root,ns};
}
test("both generation fences exclude a live owner; failed second lock releases first",opts,async t=>{
 const {root,ns}=await fixture(t);
 await fence(root,[b],async()=>{
   await assert.rejects(fence(root,[b,a],async()=>assert.fail("busy pair entered")),{code:"durable_generation_fence_busy"});
   await fence(root,[a],async()=>{});
 });
 await fence(root,[b,a],async recheck=>{
   await recheck();
   await assert.rejects(fence(root,[a],async()=>assert.fail("A entered")),{code:"durable_generation_fence_busy"});
   await assert.rejects(fence(root,[b],async()=>assert.fail("B entered")),{code:"durable_generation_fence_busy"});
 });
 assert.deepEqual((await readdir(ns)).sort(),[a,b]);
 assert.deepEqual(await readdir(path.join(ns,a)),[]);
 assert.deepEqual(await readdir(path.join(ns,b)),[]);
});
test("crashed pair releases OS fences and only recognized lock records are reclaimed",opts,async t=>{
 const {root,ns}=await fixture(t);
 const url=new URL("../src/owned-generation-writer-fence.mjs",import.meta.url).href;
 const child=spawn(process.execPath,["--input-type=module","-e",
   'import {withOwnedGenerationWriterFences as fence} from '+JSON.stringify(url)+
   ';await fence(process.argv[1],['+JSON.stringify(b)+','+JSON.stringify(a)+'],async()=>{console.log("LOCKED");await new Promise(()=>setInterval(()=>{},1000))})',root],
   {stdio:["ignore","pipe","pipe"]});
 const exited=once(child,"exit");
 t.after(async()=>{if(child.exitCode===null&&child.signalCode===null){child.kill("SIGKILL");await exited}});
 let output="";
 for await(const chunk of child.stdout){output+=chunk;if(output.includes("LOCKED"))break}
 assert.match(output,/LOCKED/u);
 await assert.rejects(fence(root,[a,b],async()=>assert.fail("live process pair entered")),{code:"durable_generation_fence_busy"});
 child.kill("SIGKILL");await exited;
 for(const h of [a,b])assert.match(await readFile(path.join(ns,".writer-"+h+".lock"),"utf8"),/teamforge-process-bound-lock/u);
 await fence(root,[a,b],async()=>{});
 assert.deepEqual((await readdir(ns)).sort(),[a,b]);
});
test("noncanonical hashes, missing namespace and ambiguous marker refuse without mutation",opts,async t=>{
 const {root,ns}=await fixture(t);
 for(const hashes of [[],[a,a],["../bad"],[a,b,"c".repeat(64)]])
  await assert.rejects(fence(root,hashes,async()=>assert.fail("invalid input entered")),{code:"durable_generation_fence_unverified"});
 await assert.rejects(fence(path.join(root,"not-present"),[a],async()=>assert.fail("missing namespace entered")),{code:"ENOENT"});
 const lock=path.join(ns,".writer-"+a+".lock");
 await writeFile(lock,"legacy");
 await assert.rejects(fence(root,[a],async()=>assert.fail("ambiguous owner entered")),{code:"durable_generation_fence_busy"});
 assert.equal(await readFile(lock,"utf8"),"legacy");
 if(process.platform!=="win32"){
   const redirect=path.join(root,"redirect");await symlink(ns,redirect);
   await assert.rejects(fence(path.join(root,"redirect"),[a],async()=>assert.fail("redirect entered")));
 }
});

test("explicit lifetime holds pair across asynchronous work and closes idempotently",opts,async t=>{
 const {root,ns}=await fixture(t);
 const lease=await acquire(root,[b,a]);
 try{
   await lease.recheck();
   await assert.rejects(acquire(root,[b]),{code:"durable_generation_fence_busy"});
 }finally{await lease.close();}
 await lease.close();
 await fence(root,[a,b],async()=>{});
 assert.deepEqual((await readdir(ns)).sort(),[a,b]);
});
