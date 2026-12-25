// Exact GUID-mode assembly-definition edges only, from already verified candidate
// sources. No load, compilation, activation or edits. Names/package resolution and
// compatibility of platform/define constraints remain Unity review.
export function reviewAssemblyCycles(scans, identities, guidPaths, projectAssemblyPath, limit) {
  const paths=[], byGuid=new Map();
  for(const [path,result] of scans){
    if(!result.assemblyName || !projectAssemblyPath(path)) continue;
    const guid=identities.get(path+".meta");
    if(!guid || /^0{32}$/u.test(guid) || guidPaths.get(guid)?.length!==1) continue;
    byGuid.set(guid,paths.length); paths.push(path);
  }
  const links=paths.map(()=>[]), reverse=paths.map(()=>[]);
  for(const [i,path] of paths.entries()){
    const targets=new Set();
    for(const ref of scans.get(path).refs){
      const j=byGuid.get(ref.guid);
      if(ref.kind==="assemblyDefinitionReference" && j!==undefined) targets.add(j);
    }
    for(const j of targets){links[i].push(j);reverse[j].push(i);}
  }
  // Iterative Kosaraju: O(definitions + indexed edges); long dependency
  // chains must not overflow the JS call stack. Enumerating every distinct
  // circuit in a mutually reachable group would be exponential.
  const seen=new Uint8Array(paths.length), order=[];
  for(let i=0;i<paths.length;i++){
    if(seen[i]) continue;
    const stack=[[i,0]]; seen[i]=1;
    while(stack.length){
      const frame=stack.at(-1), [v,n]=frame;
      if(n===links[v].length){order.push(v);stack.pop();continue;}
      const w=links[v][n]; frame[1]++;
      if(!seen[w]){seen[w]=1;stack.push([w,0]);}
    }
  }
  let groupCount=0; const samples=[]; seen.fill(0);
  while(order.length){
    const i=order.pop(); if(seen[i]) continue;
    const stack=[i], members=[]; seen[i]=1; let size=0;
    while(stack.length){
      const v=stack.pop(); size++;
      if(members.length<5) members.push(paths[v]);
      for(const w of reverse[v]) if(!seen[w]){seen[w]=1;stack.push(w);}
    }
    if(size===1 && !links[i].includes(i)) continue;
    groupCount++;
    if(samples.length<limit) samples.push({definitionCount:size,paths:members.sort()});
  }
  return {groupCount,samples,omittedSamples:groupCount-samples.length};
}
