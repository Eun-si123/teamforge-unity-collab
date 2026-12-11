import assert from "node:assert/strict";
import test from "node:test";
import { rm, writeFile } from "node:fs/promises";
import { ChunkStore } from "../src/content-store.mjs";
import { createRecoveryMaterializationReader } from "../src/recovery-materialization-reader.mjs";
import { temporaryRoot, cleanup } from "./helpers.mjs";

async function fixture(t) {
  const root=await temporaryRoot("teamforge-recovery-reader-");
  t.after(()=>cleanup(root));
  const store=new ChunkStore(root);
  const chunks=[];
  for (const text of ["aaaa","bbbb","cccc","dddddddd"]) {
    const bytes=Buffer.from(text);
    chunks.push({hash:await store.put(bytes),size:bytes.length,bytes});
  }
  let calls=0;
  const counted={async read(...args){calls++;return store.read(...args);}};
  return {store,chunks,counted,calls:()=>calls};
}

const files=chunks=>[{chunks}];
const read=(reader,chunk)=>reader.read(chunk.hash,chunk.size);

test("only repeated chunks are retained, with last-use release and exact counts",async t=>{
  const {chunks:[a,b,c],counted,calls}=await fixture(t);
  const reader=createRecoveryMaterializationReader(counted,files([a,b,a,c,b]));
  for(const chunk of [a,b,a,c,b]) assert.deepEqual(await read(reader,chunk),chunk.bytes);
  assert.equal(calls(),3);
  assert.deepEqual(reader.metrics,{storeReads:3,storeReadBytes:12,reusedReads:2,reusedBytes:8,
    peakRetainedBytes:8,peakRetainedChunks:2,evictions:0});
  reader.clear();
  assert.deepEqual(await read(reader,a),a.bytes);
  assert.equal(calls(),4);
});

test("LRU obeys both byte and entry limits, oversized chunks are streamed",async t=>{
  const {chunks:[a,b,c,d],counted,calls}=await fixture(t);
  const order=[a,b,a,c,b,c,d,d];
  const reader=createRecoveryMaterializationReader(counted,files(order),undefined,{maxBytes:8,maxEntries:1});
  for(const chunk of order) assert.deepEqual(await read(reader,chunk),chunk.bytes);
  assert.equal(calls(),6);
  assert.equal(reader.metrics.peakRetainedChunks,1);
  assert.equal(reader.metrics.peakRetainedBytes,8);
  assert.equal(reader.metrics.evictions,2);
  const bytesOnly=createRecoveryMaterializationReader(counted,files([a,b,c,a,b,c,d,d]),undefined,{maxBytes:4,maxEntries:128});
  for(const chunk of [a,b,c,a,b,c,d,d]) assert.deepEqual(await read(bytesOnly,chunk),chunk.bytes);
  assert.equal(bytesOnly.metrics.peakRetainedBytes,4);
  assert.equal(bytesOnly.metrics.reusedReads,1);
  assert.equal(bytesOnly.metrics.evictions,2);
  // A one-use miss must not evict a retained future hit.
  const oneUse=createRecoveryMaterializationReader(counted,files([a,b,a]),undefined,{maxBytes:4,maxEntries:1});
  for(const chunk of [a,b,a]) assert.deepEqual(await read(oneUse,chunk),chunk.bytes);
  assert.equal(oneUse.metrics.evictions,0);
  assert.equal(oneUse.metrics.reusedReads,1);
});

test("verified retained bytes can survive a later disk mutation; evicted bytes must be read again",async t=>{
  const {store,chunks:[a,b],counted}=await fixture(t);
  const reader=createRecoveryMaterializationReader(counted,files([a,a,b,b]));
  assert.deepEqual(await read(reader,a),a.bytes);
  await writeFile(store.pathForHash(a.hash),Buffer.from("xxxx"));
  assert.deepEqual(await read(reader,a),a.bytes);
  await assert.rejects(read(reader,a),{code:"invalid_stored_chunk"});
  await rm(store.pathForHash(b.hash));
  await assert.rejects(read(reader,b),{code:"chunk_unavailable"});
  await store.put(b.bytes,b.hash);
  assert.deepEqual(await read(reader,b),b.bytes);
  assert.deepEqual(await read(reader,b),b.bytes);
  assert.equal(reader.metrics.reusedReads,2);
});

test("failed reads and size mismatch cannot create successful entries; cancellation also checks hits",async t=>{
  const {chunks:[a,b],counted,calls}=await fixture(t);
  const controller=new AbortController();
  const reader=createRecoveryMaterializationReader(counted,files([a,a,b,b]),controller.signal);
  await assert.rejects(reader.read(a.hash,a.size+1),{code:"invalid_stored_chunk"});
  assert.deepEqual(await read(reader,a),a.bytes);
  await assert.rejects(reader.read(a.hash,a.size+1),{code:"invalid_stored_chunk"});
  assert.deepEqual(await read(reader,b),b.bytes);
  controller.abort();
  await assert.rejects(read(reader,a),{code:"download_cancelled"});
  assert.equal(calls(),3);
  const lateController=new AbortController();
  const late=createRecoveryMaterializationReader({async read(){lateController.abort();return b.bytes;}},
    files([b,b]),lateController.signal);
  await assert.rejects(read(late,b),{code:"download_cancelled"});
  assert.equal(late.metrics.peakRetainedBytes,0);
});
