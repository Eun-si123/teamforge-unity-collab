// Cross-file dependency conflicts in a detached draft. This is
// conservative source-byte evidence, not an Editor dependency resolver.
import { mergeUnityText } from "./recovery-unity-text-merge.mjs";
import { throwIfDownloadCancelled } from "./errors.mjs";

const unit = name => name.replace(/\.meta$/iu,"").toLowerCase();
// Model Prefabs are imported rather than serialized as .prefab files.
// Detect drift in their captured payload/importer pair, not their generated subassets.
const prefabSourceMeta = name => /\.(?:prefab|fbx)\.meta$/iu.test(name);
const instanceFile = name => /^(Assets|Packages)\/.*\.(unity|prefab)$/iu.test(name);
const byPath = manifest => new Map(manifest.files.map(file=>[file.path,file]));
const equal = (a,b) => a?.fileHash===b?.fileHash;
const sampleLimit=200;

function sourceVersions(files, { identities, modelSources }) {
  const result=new Map();
  for(const [meta,guid] of identities) {
    // The verified top-level ModelImporter identifies other model formats, e.g. OBJ.
    if(!prefabSourceMeta(meta) && !modelSources?.has(meta)) continue;
    const name=meta.slice(0,-5);
    if(!result.has(guid)) result.set(guid,[]);
    result.get(guid).push({name,meta,hash:files.get(name)?.fileHash??null,metaHash:files.get(meta)?.fileHash??null});
  }
  for(const rows of result.values()) rows.sort((a,b)=>a.name<b.name?-1:a.name>b.name?1:0);
  return result;
}
const sameSource=(a,b)=>JSON.stringify(a??[])===JSON.stringify(b??[]);

function directSources(bytes) {
  if(!bytes) return null;
  let text;
  try {text=new TextDecoder("utf-8",{fatal:true}).decode(bytes);}
  catch{return null;}
  if(!text.startsWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n") &&
     !text.startsWith("%YAML 1.1\r\n%TAG !u! tag:unity3d.com,2011:\r\n")) return null;
  const guids=new Set();
  // Match only source fields on actual PrefabInstance documents.
  let instance=false, sourceCount=0, instanceType=false;
  let partial=false, sawDocument=false;
  for(const match of text.matchAll(/^---[^\r\n]*\r?$|^PrefabInstance:\r?$|^  m_SourcePrefab:[^\r\n]*\r?$/gmu)) {
    const line=match[0].replace(/\r$/u,"");
    if(line.startsWith("---")) {
      if(instance && (sourceCount!==1||!instanceType)) partial=true;
      sawDocument=true;
      instance=/^--- !u!1001 &-?[1-9][0-9]*$/u.test(line);
      sourceCount=0;
      instanceType=false;
      if (!instance && /^--- !u!1001(?: |$)/u.test(line)) partial=true;
      continue;
    }
    if(!instance) continue;
    if(line==="PrefabInstance:") {
      if(instanceType) partial=true;
      instanceType=true;
      continue;
    }
    sourceCount++;
    // The closing brace ends the mapping; a YAML comment requires separation.
    const pointer=/^  m_SourcePrefab: \{fileID: 100100000, guid: ([0-9a-fA-F]{32}), type: 3\}(?:[ \t]+(?:#[^\r\n]*)?)?$/u;
    let source=pointer.exec(line);
    // As with reference review, accept a single immediate, more-indented
    // continuation after either comma, then reapply the exact source grammar.
    if(!source && line.endsWith(",")) {
      const next=match.index+match[0].length+1;
      const newline=text.indexOf("\n",next);
      const end=newline<0?text.length:newline;
      if(next<text.length && end-next<=256*1024) {
        const continuation=text.slice(next,end).replace(/\r$/u,"");
        const indent=continuation.search(/[^ ]/u);
        if(indent>2) source=pointer.exec(line+" "+continuation.slice(indent));
      }
    }
    if(!source||!instanceType) {partial=true;continue;}
    guids.add(source[1].toLowerCase());
  }
  return {guids,partial:partial||(instance&&(sourceCount!==1||!instanceType))||!sawDocument};
}

export async function inspectPrefabDependencyConflicts({base,local,host,snapshots,readFile,signal}) {
  const files={base:byPath(base),local:byPath(local),host:byPath(host)};
  const versions=Object.fromEntries(Object.entries(files).map(([name,map])=>
    [name,sourceVersions(map,snapshots[name])]));
  const drift=new Map(), guidByUnit=new Map();
  for(const guid of new Set(Object.values(versions).flatMap(map=>[...map.keys()]))) {
    const b=versions.base.get(guid),l=versions.local.get(guid),h=versions.host.get(guid);
    if(sameSource(l,h)) continue;
    const localChanged=!sameSource(b,l),hostChanged=!sameSource(b,h);
    if(!localChanged&&!hostChanged) continue;
    const rows=[...(b??[]),...(l??[]),...(h??[])];
    const units=new Set(rows.map(row=>unit(row.name)));
    const paths=[...new Set(rows.map(row=>row.name))];
    drift.set(guid,{localChanged,hostChanged,units,paths:paths.slice(0,5),omittedPaths:Math.max(0,paths.length-5)});
    for(const key of units) {
      if(!guidByUnit.has(key)) guidByUnit.set(key,new Set());
      guidByUnit.get(key).add(guid);
    }
  }
  const blocked=new Map(), queue=[], samples=[];
  let propagateWithheld = () => [];
  const coverage={scanned:0,partial:0,unavailable:0,notNeeded:drift.size===0,
    uniqueReads:0,reusedScans:0,readBytes:0,graphEdges:0,graphBudgetOmitted:0};
  const changes = side => new Set([...new Set([...files.base.keys(),...files[side].keys()])]
    .filter(name=>!equal(files.base.get(name),files[side].get(name)) &&
      (side!=="local" || !equal(files.host.get(name),files.local.get(name)))).map(unit));
  const changedLocalUnits=changes("local"), changedHostUnits=changes("host");
  function block(key,reason) {
    if(!changedLocalUnits.has(key)||blocked.has(key)) return;
    blocked.set(key,reason);
    queue.push(key);
    if(samples.length<sampleLimit) samples.push({unit:key,...reason});
  }
  if(drift.size) {
    // Scan unchanged intermediate Prefabs as well as changed instances.
    // Identical verified bytes are parsed once; only compact edges survive.
    const cache=new Map();
    const graphs={};
    let edgeCount=0, cachedEdges=0;
    for(const side of ["local","host"]) {
      const changed=side==="local"?changedLocalUnits:changedHostUnits;
      const graph={forward:new Map(),reverse:new Map(),ids:new Map(),paths:new Map()};
      graphs[side]=graph;
      for(const [guid,rows] of versions[side])
        for(const row of rows) {
          const key=unit(row.name);
          if(!graph.ids.has(key)) graph.ids.set(key,new Set());
          graph.ids.get(key).add(guid);
        }
      for(const [name,file] of files[side]) {
        if(!instanceFile(name)) continue;
        const key=unit(name);
        if(!/\.prefab$/iu.test(name)&&!changed.has(key)) continue;
        throwIfDownloadCancelled(signal);
        let result;
        if(cache.has(file.fileHash)) {
          result=cache.get(file.fileHash);
          coverage.reusedScans++;
        } else {
          coverage.uniqueReads++;
          try {
            const bytes=await readFile(file);
            if(bytes) coverage.readBytes+=bytes.length;
            result=directSources(bytes);
          }
          catch(error) {
            if(error.code!=="chunk_unavailable"&&error.code!=="invalid_stored_chunk") throw error;
            result=null;
          }
          // Never cache unavailable reads: another layout can still work.
          if(result&&cache.size<50000&&cachedEdges+result.guids.size<=250000) {
            cache.set(file.fileHash,result);
            cachedEdges+=result.guids.size;
          }
        }
        if(!result) {coverage.unavailable++;continue;}
        coverage.scanned++;
        if(result.partial) coverage.partial++;
        if(edgeCount+result.guids.size>500000) {coverage.graphBudgetOmitted++;continue;}
        edgeCount+=result.guids.size;
        coverage.graphEdges=edgeCount;
        graph.paths.set(key,name);
        graph.forward.set(key,result.guids);
        for(const guid of result.guids) {
          if(!graph.reverse.has(guid)) graph.reverse.set(guid,new Set());
          graph.reverse.get(guid).add(key);
        }
      }
    }
    const reasonFor=(reason,guid,name,depth)=>({reason,dependentPath:name,sourceGuid:guid,
      sourcePaths:drift.get(guid)?.paths??[],omittedSourcePaths:drift.get(guid)?.omittedPaths??0,dependencyDepth:depth});
    // Multi-source traversal, once per GUID. No recursive stack or
    // per-source graph walk; cycles and shared subgraphs terminate.
    function downstream(seeds,reason,visited=new Set()) {
      const graph=graphs.local, pending=[];
      for(const guid of seeds) {
        if(visited.has(guid)) continue;
        visited.add(guid);
        pending.push({guid,origin:guid,depth:0});
      }
      for(let i=0;i<pending.length;i++) {
        throwIfDownloadCancelled(signal);
        const {guid,origin,depth}=pending[i];
        for(const key of graph.reverse.get(guid)??[]) {
          block(key,reasonFor(reason,origin,graph.paths.get(key),depth+1));
          for(const next of graph.ids.get(key)??[]) {
            if(visited.has(next)) continue;
            visited.add(next);
            pending.push({guid:next,origin,depth:depth+1});
          }
        }
      }
    }
    downstream([...drift].filter(([,row])=>row.hostChanged).map(([guid])=>guid),"host_prefab_source_changed");
    // Reverse direction: walk upstream from changed Host dependents.
    // A Guest-changed ancestor must not replace the source they expect.
    const graph=graphs.host, seenUnits=new Set(changedHostUnits), seenGuids=new Set();
    const pending=[...changedHostUnits].map(key=>({key,path:graph.paths.get(key),depth:0}));
    for(let i=0;i<pending.length;i++) {
      throwIfDownloadCancelled(signal);
      const {key,path,depth}=pending[i];
      for(const guid of graph.forward.get(key)??[]) {
        if(seenGuids.has(guid)) continue;
        seenGuids.add(guid);
        const source=drift.get(guid);
        if(source?.localChanged)
          for(const sourceUnit of source.units)
            block(sourceUnit,reasonFor("guest_prefab_source_changed",guid,path,depth+1));
        for(const row of versions.host.get(guid)??[]) {
          const next=unit(row.name);
          if(seenUnits.has(next)) continue;
          seenUnits.add(next);
          pending.push({key:next,path,depth:depth+1});
        }
      }
    }
    // The Guest did not touch TagManager, so the draft retains the Host's
    // different mapping. A one-sided source edit cannot be accepted first
    // and then removed late: modified dependents must see it as withheld.
    const tagManager="ProjectSettings/TagManager.asset";
    if (equal(files.base.get(tagManager),files.local.get(tagManager)) &&
        !equal(files.local.get(tagManager),files.host.get(tagManager))) {
      for (const [guid,change] of drift) {
        if (!change.localChanged || change.hostChanged) continue;
        const before=versions.base.get(guid), after=versions.local.get(guid);
        if (before?.length!==1 || after?.length!==1) continue;
        const [{name,metaHash}]=before, [incoming]=after;
        if (!/\.prefab$/iu.test(name) || name!==incoming.name || metaHash!==incoming.metaHash || before[0].hash===incoming.hash ||
            !before[0].hash || !incoming.hash || blocked.has(unit(name))) continue;
        throwIfDownloadCancelled(signal);
        let compatible=false;
        try {
          const baseBytes=await readFile(files.base.get(name)), localBytes=await readFile(files.local.get(name));
          if(baseBytes && localBytes) {
            const review=mergeUnityText(baseBytes,localBytes,baseBytes,{tagLayerDonors:{host:true,local:false}});
            compatible=review.state==="merged" && review.bytes.equals(localBytes);
          }
        } catch(error) {
          if(error.code!=="chunk_unavailable" && error.code!=="invalid_stored_chunk") throw error;
        }
        if (!compatible) block(unit(name),reasonFor("guest_prefab_settings_review",guid,name,0));
      }
    }
    // Propagate all withheld source units through unchanged intermediate
    // Prefabs, not just changed direct dependents. One walk suffices.
    const withheldVisited=new Set();
    propagateWithheld = units => {
      const seeds=new Set();
      for(const key of units)
        for(const guid of guidByUnit.get(key)??[]) seeds.add(guid);
      const before=queue.length;
      downstream(seeds,"guest_prefab_source_withheld",withheldVisited);
      return queue.slice(before);
    };
    propagateWithheld(queue);
  }
  throwIfDownloadCancelled(signal);
  return {blocked,propagateWithheld,isDivergentSourceUnit:key=>guidByUnit.has(key),
    get report() { return {state:"transitive_prefab_dependency_review",divergentSources:drift.size,
      blockedAssetUnits:blocked.size,coverage,samples,omittedSamples:blocked.size-samples.length,requiresUnityReview:true}; }};
}
