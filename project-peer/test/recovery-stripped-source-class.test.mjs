import assert from 'node:assert/strict';
import test from 'node:test';
import { mergeUnityText,indexPlainPrefabSource } from '../src/recovery-unity-text-merge.mjs';
import { prefabGuid, prefabSource, overrideRow, instanceScene, objectText } from './recovery-unity-text-fixture.mjs';
const schema=indexPlainPrefabSource(Buffer.from(prefabSource()));
assert.equal(schema.get('10')?.type,'GameObject:');assert.equal(schema.get('11')?.type,'Transform:');
const merge=(...docs)=>mergeUnityText(...docs.map(x=>Buffer.from(x)),{prefabSources:new Map([[prefabGuid,schema]])});
const xy=(x,y)=>[overrideRow('11','m_LocalPosition.x',x),overrideRow('11','m_LocalPosition.y',y)];
const doc=(a,b)=>{
const first=instanceScene(xy(...a)),second=instanceScene(xy(...b),{id:'200'}).replaceAll('&101 stripped','&201 stripped');
const cut=(s)=>s.split('--- !u!1660057539')[0];
return cut(first)+cut(second).slice(second.indexOf('--- !u!1001'))+first.slice(first.indexOf('--- !u!1660057539')).trimEnd()+'\n  - {fileID: 201}\n';
};
const base=doc(['0','0'],['0','0']),local=doc(['3','0'],['0','5']),host=doc(['0','4'],['6','0']);
test('two instances of the same source keep their own override changes',()=>{
  const exact=doc(['3','4'],['6','5']);
  const r=merge(base,local,host);
  assert.equal(r.kind,'prefab_overrides');
  assert.equal(r.bytes.toString(),exact);
});
test('a stripped anchor must match the verified source class, not just an existing ID',()=>{
  const anchor=(s,id)=>s.replace('m_CorrespondingSourceObject: {fileID: 11','m_CorrespondingSourceObject: {fileID: '+id);
  const run=f=>merge(...[base,local,host].map(f)).state;
  for(const id of ['999','10','12']) assert.equal(run(s=>anchor(s,id)), 'prefab_override_conflict',id);
  const as=(s,kind)=>s.replace('!u!4 &101 stripped\nTransform:',kind);
  assert.equal(run(s=>as(s,'!u!1 &101 stripped\nGameObject:')),'prefab_override_conflict','GameObject -> Transform');
  assert.equal(run(s=>as(anchor(s,'12'),'!u!114 &101 stripped\nMonoBehaviour:')),'prefab_override_conflict','opaque type must not be assumed valid');
});

test('a stripped binding cannot point at an existing ordinary local Transform as its instance',()=>{
  const add=s=>s.replace('--- !u!1660057539',objectText('399','400','Ordinary')+'--- !u!1660057539').trimEnd()+'\n  - {fileID: 400}\n';
  const wrong=s=>add(s).replace('m_PrefabInstance: {fileID: 100}','m_PrefabInstance: {fileID: 400}');
  const ok=merge(...[base,local,host].map(add));
  assert.equal(ok.bytes.toString(),add(doc(['3','4'],['6','5'])));
  assert.equal(merge(...[base,local,host].map(wrong)).state,'prefab_override_conflict');
});
