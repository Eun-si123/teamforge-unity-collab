// Direct cross-file dependency conflicts in a detached draft. This is
// conservative source-byte evidence, not an Editor dependency resolver.
import { throwIfDownloadCancelled } from "./errors.mjs";

const unit = name => name.replace(/\.meta$/iu,"").toLowerCase();
const prefabMeta = name => /\.prefab\.meta$/iu.test(name);
const instanceFile = name => /^(Assets|Packages)\/.*\.(unity|prefab)$/iu.test(name);
const byPath = manifest => new Map(manifest.files.map(file=>[file.path,file]));
const equal = (a,b) => a?.fileHash===b?.fileHash;
const sampleLimit=200;

function sourceVersions(files, identities) {
  const result=new Map();
  for(const [meta,guid] of identities) {
    if(!prefabMeta(meta)) continue;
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
  let instance=false;
  let partial=false, sawDocument=false;
  for(const match of text.matchAll(/^---[^\r\n]*\r?$|^  m_SourcePrefab:[^\r\n]*\r?$/gmu)) {
    const line=match[0].replace(/\r$/u,"");
    if(line.startsWith("---")) {
      if(instance) partial=true; // previous instance had no canonical source
      sawDocument=true;
      instance=/^--- !u!1001 &-?[1-9][0-9]*$/u.test(line);
      if (!instance && /^--- !u!1001(?: |$)/u.test(line)) partial=true;
      continue;
    }
    if(!instance) continue;
    const source=/^  m_SourcePrefab: \{fileID: 100100000, guid: ([0-9a-fA-F]{32}), type: 3\}$/u.exec(line);
    if(!source) {partial=true;continue;}
    guids.add(source[1].toLowerCase());
    instance=false;
  }
  return {guids,partial:partial||instance||!sawDocument};
}

export async function inspectPrefabDependencyConflicts({base,local,host,snapshots,readFile,signal}) {
  const files={base:byPath(base),local:byPath(local),host:byPath(host)};
  const versions=Object.fromEntries(Object.entries(files).map(([name,map])=>
    [name,sourceVersions(map,snapshots[name].identities)]));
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
  const blocked=new Map(), queue=[], samples=[], dependents=new Map();
  const coverage={scanned:0,partial:0,unavailable:0,notNeeded:drift.size===0};
  const changedLocalUnits=new Set([...new Set([...files.base.keys(),...files.local.keys()])]
    .filter(name=>!equal(files.base.get(name),files.local.get(name)) &&
      !equal(files.host.get(name),files.local.get(name))).map(unit));
  function block(key,reason) {
    if(!changedLocalUnits.has(key)||blocked.has(key)) return;
    blocked.set(key,reason);
    queue.push(key);
    if(samples.length<sampleLimit) samples.push({unit:key,...reason});
  }
  if(drift.size) {
    for(const side of ["local","host"]) {
      for(const [name,file] of files[side]) {
        if(!instanceFile(name)||equal(file,files.base.get(name))) continue;
        throwIfDownloadCancelled(signal);
        let result;
        try {result=directSources(await readFile(file));}
        catch(error) {
          if(error.code!=="chunk_unavailable"&&error.code!=="invalid_stored_chunk") throw error;
          result=null;
        }
        if(!result) {coverage.unavailable++;continue;}
        coverage.scanned++;
        if(result.partial) coverage.partial++;
        for(const guid of result.guids) {
          const source=drift.get(guid);
          if(!source) continue;
          const key=unit(name);
          if(side==="local") {
            if(!dependents.has(guid)) dependents.set(guid,new Map());
            dependents.get(guid).set(key,name);
            if(source.hostChanged) block(key,{reason:"host_prefab_source_changed",dependentPath:name,sourceGuid:guid,sourcePaths:source.paths,omittedSourcePaths:source.omittedPaths});
          } else if(source.localChanged) {
            for(const sourceUnit of source.units)
              block(sourceUnit,{reason:"guest_prefab_source_changed",dependentPath:name,sourceGuid:guid,sourcePaths:source.paths,omittedSourcePaths:source.omittedPaths});
          }
        }
      }
    }
    // If a local source was withheld, don't apply another changed local
    // instance/variant that expected its bytes. Follow changed direct edges.
    for(let i=0;i<queue.length;i++) {
      throwIfDownloadCancelled(signal);
      for(const guid of guidByUnit.get(queue[i])??[]) {
        for(const [key,name] of dependents.get(guid)??[])
          block(key,{reason:"guest_prefab_source_withheld",dependentPath:name,sourceGuid:guid,sourcePaths:drift.get(guid).paths,omittedSourcePaths:drift.get(guid).omittedPaths});
      }
    }
  }
  throwIfDownloadCancelled(signal);
  return {blocked,report:{state:"direct_prefab_dependency_review",divergentSources:drift.size,
    blockedAssetUnits:blocked.size,coverage,samples,omittedSamples:blocked.size-samples.length,requiresUnityReview:true}};
}
