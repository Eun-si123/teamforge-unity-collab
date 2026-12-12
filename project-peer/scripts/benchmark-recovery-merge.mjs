import {performance} from "node:perf_hooks";
import {fileURLToPath,pathToFileURL} from "node:url";
import path from "node:path";
import assert from "node:assert/strict";
// Optional checkout argument makes a paired comparison with a previous
// commit possible while using the same benchmark fixture and assertions.
const mode=process.argv[2]??"instances", n=Number(process.argv[3]??1000);
const root=path.resolve(process.argv[4]??fileURLToPath(new URL("../..",import.meta.url)));
if (!["instances","objects"].includes(mode)||!Number.isSafeInteger(n)||n<2||n>30000)
  throw new Error("Usage: benchmark-recovery-merge.mjs [instances|objects] [2..30000] [checkout]");
const {mergeUnityText,indexPlainPrefabSource}=await import(pathToFileURL(root+"/project-peer/src/recovery-unity-text-merge.mjs"));
const {prefabSource,prefabGuid,instanceScene,overrideRow,objectText,sceneGraphText}=await import("../test/recovery-unity-text-fixture.mjs");
function input(x,y) {
 if(mode==="objects") {
   const objects=Array.from({length:n},(_,i)=>objectText(String(2*i+1),String(2*i+2),"Object"+i,{position:i===0?x:"0"}));
   return Buffer.from(sceneGraphText(objects,Array.from({length:n},(_,i)=>String(2*i+2))).replace("m_Name: Object1","m_Name: Object"+y));
 }
 const chunks=[], roots=[];
 for(let i=0;i<n;i++){
   const instance=100+2*i, placeholder=instance+1;
   const text=instanceScene([overrideRow("11","m_LocalPosition.x",x),overrideRow("11","m_LocalPosition.y",y)]);
   chunks.push(text.slice(text.indexOf("--- !u!1001"),text.indexOf("--- !u!1660057539"))
      .replaceAll("&100\n","&"+instance+"\n").replaceAll("&101 stripped","&"+placeholder+" stripped")
      .replaceAll("m_PrefabInstance: {fileID: 100}","m_PrefabInstance: {fileID: "+instance+"}"));
   roots.push("  - {fileID: "+placeholder+"}");
 }
 return Buffer.from("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n"+chunks.join("")+
  "--- !u!1660057539 &9223372036854775807\nSceneRoots:\n  m_Roots:\n"+roots.join("\n")+"\n");
}
const inputs=[input("0","0"),input("3","0"),input("0","4")];
const expected=input("3","4");
const opts={prefabSources:new Map([[prefabGuid,indexPlainPrefabSource(Buffer.from(prefabSource()))]])};
const times=[];
for(let i=0;i<4;i++){
 global.gc?.();
 const start=performance.now(), result=mergeUnityText(...inputs,opts);
 const elapsed=performance.now()-start;
 assert.equal(result.state,"merged");
 assert.deepEqual(result.bytes,expected);
 if(i) times.push(elapsed);
}
console.log(JSON.stringify({node:process.version,mode,n,bytes:inputs[0].length,ms:times.map(x=>Math.round(x)),medianMs:Math.round(times.sort((a,b)=>a-b)[1]),maxRssMiB:Math.round(process.resourceUsage().maxRSS/1024)}));
