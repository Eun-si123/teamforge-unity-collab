import test from "node:test";
import assert from "node:assert/strict";
import { applyRecoverySceneChoices } from "../src/recovery-scene-choices.mjs";

const file=(path,fileHash)=>({path,fileHash});
function fixture(n=2) {
  const entries=Array.from({length:n},(_,i)=>{
    const name="Assets/"+i+".unity";
    return {name,base:file(name,"b"+i),host:file(name,"h"+i),local:file(name,"l"+i),meta:file(name+".meta","m"+i)};
  });
  return {
    plan:{mergeCandidates:entries,files:entries.flatMap(e=>[e.host,e.meta]),
      recovery:entries.flatMap(e=>[e.local,e.meta]),conflicts:entries.map(e=>({path:e.name}))},
    semantic:{unresolved:entries.map(e=>({path:e.name,reason:"property_conflict"}))},
  };
}
function apply(f,tokens=[],overrides={}) {
  return applyRecoverySceneChoices(f.plan,f.semantic,{previousDescriptorHash:"prev",
    currentDescriptorHash:"current",localManifestHash:"captured",takeGuestTokens:tokens,...overrides});
}

test("multiple choices resolve exact matching entries and never mutate original Guest copies",()=>{
  const preview=apply(fixture());
  const tokens=preview.report.offers.map(r=>r.token);
  const f=fixture(), result=apply(f,tokens);
  assert.equal(result.report.selected.length,2);
  assert.equal(f.plan.conflicts.length,0);
  assert.equal(f.semantic.unresolved.length,0);
  assert.equal(f.plan.recovery.length,4);
  assert.deepEqual(f.plan.files.map(r=>r.fileHash),["l0","m0","l1","m1"]);
  assert.deepEqual(result.replacedHost.map(r=>r.fileHash),["h0","m0","h1","m1"]);
});

test("both signed descriptor identities bind choices; invalid batch does not alter plan",()=>{
  const tokens=apply(fixture()).report.offers.map(r=>r.token);
  for(const override of [{previousDescriptorHash:"new"},{currentDescriptorHash:"new"},{localManifestHash:"new"}]) {
    const f=fixture(), before=structuredClone(f);
    assert.throws(()=>apply(f,tokens,override),{code:"stale_recovery_choice"});
    assert.deepEqual(f,before);
  }
});

test("offers are bounded and missing metadata pairs cannot be selected",()=>{
  const f=fixture(205);
  f.plan.recovery=f.plan.recovery.filter(row=>row.path!=="Assets/0.unity.meta");
  const result=apply(f);
  assert.equal(result.report.eligible,204);
  assert.equal(result.report.offers.length,200);
  assert.equal(result.report.omitted,4);
  assert.ok(!result.report.offers.some(row=>row.path==="Assets/0.unity"));
});
