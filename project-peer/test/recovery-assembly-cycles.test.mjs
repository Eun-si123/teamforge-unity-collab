import assert from "node:assert/strict";
import test from "node:test";
import { reviewAssemblyCycles } from "../src/recovery-assembly-cycles.mjs";

test("long chains and large strongly connected groups terminate with bounded review samples",()=>{
  const n=14009, scans=new Map(),identities=new Map(),guidPaths=new Map();
  const id=i=>(i+1).toString(16).padStart(32,"0"), p=i=>"Assets/"+i+"/Def.asmdef";
  for(let i=0;i<n;i++){
    const targets=i===n-1?[i]:i===n-2?[n-8]:[i+1];
    scans.set(p(i),{assemblyName:"D"+i, refs:targets.map(j=>({kind:"assemblyDefinitionReference",guid:id(j)}))});
    identities.set(p(i)+".meta",id(i));guidPaths.set(id(i),[p(i)]);
  }
  const run=limit=>reviewAssemblyCycles(scans,identities,guidPaths,()=>true,limit);
  const r=run(200);
  assert.equal(r.groupCount,2);
  const large=r.samples.find(x=>x.definitionCount===7);
  assert.equal(large.paths.length,5); assert.ok(large.paths.every(x=>Number(x.split("/")[1])>=n-8));
  assert.deepEqual(r.samples.find(x=>x.definitionCount===1).paths,[p(n-1)]);
  assert.equal(run(1).omittedSamples,1);
});
