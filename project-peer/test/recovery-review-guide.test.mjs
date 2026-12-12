import assert from "node:assert/strict";
import test from "node:test";
import { createRecoveryReviewGuide } from "../src/recovery-review-guide.mjs";

function fixture(conflicts) {
  return {
    report:{previousRevision:1,currentRevision:2,applied:[],alreadyEqual:[],conflicts,
      semanticReview:{merged:[],unresolved:[]},
      prefabDependencyReview:{samples:[],coverage:{}},
      referenceReview:{potentialIssues:0,unverified:0,issueSamples:[],coverage:{}},
      guidReview:{unidentifiedMetadata:[],duplicateGuids:[]}},
    plan:{files:[],recovery:[],reviewRoot:key=>key,reviewAliases:()=>undefined},
  };
}

test("review guide bounds groups, escapes control characters and labels deletions",()=>{
  const path="Assets/odd\u202ename.txt";
  const {report,plan}=fixture([{path,localDeleted:true},...Array.from({length:201},(_,i)=>({path:"Assets/"+i+".txt"}))]);
  plan.files=[{path}];
  const guide=createRecoveryReviewGuide(report,plan);
  assert.equal(guide.groups,202);
  assert.equal(guide.shownGroups,200);
  assert.equal(guide.truncated,true);
  assert.ok(guide.text.includes("odd\\u{202e}name.txt"));
  assert.ok(!guide.text.includes("\u202e"));
  assert.ok(guide.text.includes("Guest deletion"));
  assert.ok(guide.text.includes("2 additional groups not shown"));
  assert.ok(guide.text.includes("Preview limited"));
  assert.ok(Buffer.byteLength(guide.text)<=1024*1024);
});

test("guide byte budget is explicit and still includes the final review warning",()=>{
  const {report,plan}=fixture(Array.from({length:200},(_,i)=>({path:"Assets/"+i+"x".repeat(10000)})));
  const guide=createRecoveryReviewGuide(report,plan);
  assert.equal(guide.truncated,true);
  assert.ok(guide.shownGroups<200);
  assert.ok(Buffer.byteLength(guide.text)<=1024*1024);
  assert.match(guide.text,/creation-time evidence only/);
});

test("a cancelled guide cannot complete a review",()=>{
  const {report,plan}=fixture([{path:"Assets/A.txt"}]);
  const controller=new AbortController();
  controller.abort();
  assert.throws(()=>createRecoveryReviewGuide(report,plan,controller.signal),{code:"download_cancelled"});
});
