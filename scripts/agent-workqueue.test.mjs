import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { auditMarkdown, checkIssue, evaluateClaims, linkedPullRequests, planQueue, runCli, summarizeAudit } from "./agent-workqueue.mjs";

const makeIssue = (number, body = "", labels = []) => ({
  number, state: "open", title: "Issue " + number, html_url: "https://github.com/example/repo/issues/" + number,
  body, labels: labels.map(name => ({ name })),
});
const marker = (priority = "p1", readiness = "agent-ready") =>
  "<!-- teamforge-task-v1 " + JSON.stringify({ priority, readiness, area: "unity" }) + " -->";
const time = "2026-10-20T11:00:00.000Z";
const claim = (kind, branch = "agent/wp6-safe-task", expiresAt = "2026-10-20T12:00:00.000Z") =>
  ({ id: kind === "claim" ? 1 : 2, created_at: kind === "claim" ? "2026-10-20T10:00:00.000Z" : "2026-10-20T10:15:00.000Z",
     body: "<!-- teamforge-agent-" + kind + "-v1 " + JSON.stringify({ agent: "runner-1", branch, expiresAt }) + " -->" });

test("unclassified GitHub issues are never automatically selected", () => {
  const rows = planQueue([makeIssue(3), makeIssue(4, marker())], []);
  assert.deepEqual(rows.map(x => x.issue), [4, 3]);
  assert.equal(rows[0].selection, "CHECK_CLAIMS_BEFORE_WORK");
  assert.equal(rows[1].priority, "untriaged");
  assert.equal(rows[1].selection, "NOT_AUTO_SELECTABLE");
});
test("conflicting priority labels or body metadata fail closed", () => {
  const item = makeIssue(7, marker(), ["priority:p0", "agent:agent-ready"]);
  assert.equal(planQueue([item])[0].selection, "NOT_AUTO_SELECTABLE");
  assert.equal(planQueue([item])[0].metadataConflict, true);
});
test("linked PR blocks selection; unrelated issue numbers do not match", () => {
  const issue = makeIssue(30, marker());
  const pulls = [{ number: 4, state: "open", title: "Fixes #300", body: "Other", head: { ref: "agent/other" } },
    { number: 5, state: "open", title: "Fixes #30", body: "", head: { ref: "agent/same" } }];
  assert.equal(linkedPullRequests(issue, pulls).length, 1);
  assert.equal(planQueue([issue], pulls)[0].selection, "NOT_AUTO_SELECTABLE");
});
test("active claim signals conflict, release clears same-agent lease", () => {
  const issue = makeIssue(30, marker());
  const owned = checkIssue(issue, [], [claim("claim")], time);
  assert.equal(owned.result, "CONFLICT_OR_OWNED");
  assert.equal(owned.exclusiveOwnershipGuaranteed, false);
  const released = checkIssue(issue, [], [claim("claim"), claim("release")], time);
  assert.equal(released.result, "NO_CLAIM_OBSERVED_RECHECK_AND_CONFIRM");
});
test("expired claims don't imply exclusivity and invalid leases are flagged", () => {
  assert.equal(evaluateClaims([claim("claim")], "2026-10-20T13:00:00.000Z").activeClaims.length, 0);
  const tooLong = claim("claim", "agent/wp6-safe-task", "2026-10-21T12:00:00Z");
  assert.equal(evaluateClaims([tooLong], time).rejectedEvents, 1);
  assert.equal(checkIssue(makeIssue(4, marker()), [], [tooLong], time).result, "NOT_READY_OR_UNCERTAIN");
});
test("malformed / accessory metadata never elevates task readiness", () => {
  const issue = makeIssue(9, '<!-- teamforge-task-v1 {"priority":"p0","readiness":"invalid","area":"unity"} -->');
  assert.equal(planQueue([issue])[0].selection, "NOT_AUTO_SELECTABLE");
});
test("truncated task marker cannot be overridden by ready labels", () => {
  const labels = ["priority:p1", "agent:agent-ready"];
  for (const body of [
    '<!-- teamforge-task-v1 {"priority":"p1"',
    '<!-- teamforge-task-v1 broken -->',
    '<!-- teamforge-task-v1\n{"priority":"p1","readiness":"agent-ready"} -->',
    marker() + '\n<!-- teamforge-task-v1 truncated',
  ]) {
    const row = planQueue([makeIssue(9, body, labels)])[0];
    assert.equal(row.selection, "NOT_AUTO_SELECTABLE");
    assert.equal(row.metadataConflict, true);
  }
});

test("truncated claim or release cannot appear to be an idle task", () => {
  const issue = makeIssue(44, marker());
  for (const body of [
    '<!-- teamforge-agent-claim-v1 {"agent":"runner-1"',
    '<!-- teamforge-agent-claim-v1 broken -->',
    '<!-- teamforge-agent-release-v1\n{"agent":"runner-1"} -->',
    claim("claim").body + '\n<!-- teamforge-agent-release-v1 truncated',
  ]) {
    const comments = [{ id: 1, created_at: time, body }];
    const result = checkIssue(issue, [], comments, time);
    assert.equal(result.result, "NOT_READY_OR_UNCERTAIN");
    assert.ok(result.rejectedEvents > 0);
    assert.equal(summarizeAudit([issue], [], { "44": comments }, time).counts.noClaimObserved, 0);
  }
});

test("legacy resume entry points carry explicit archival warning", () => {
  for (const path of ["CURRENT_STATE.md", "NEXT_SESSION.md", "CHANGED_FILES.md", "PROJECT_CONTEXT.md", "TEST_EVIDENCE.md"]) {
    const text = readFileSync(new URL("../docs/work-state/" + path, import.meta.url), "utf8");
    assert.match(text.split("\n").slice(0, 7).join("\n"), /ARCHIVED HISTORICAL CHECKPOINT — NOT CURRENT TASK INSTRUCTIONS/u);
  }
});


test("hourly audit never upgrades missing claim comments to a free lease", () => {
  const issues = [makeIssue(10, marker()), makeIssue(11, marker("p2", "needs-field-test")), makeIssue(12)];
  const missing = summarizeAudit(issues, [], {}, time);
  assert.equal(missing.counts.openIssues, 3);
  assert.equal(missing.counts.uncertain, 1);
  assert.equal(missing.counts.noClaimObserved, 0);
  assert.equal(missing.issues.find(x => x.issue === 10).result, "CLAIM_CHECK_MISSING_FAIL_CLOSED");
  const checked = summarizeAudit(issues, [], { "10": [claim("claim")] }, time);
  assert.equal(checked.counts.activeOrConflicting, 1);
  assert.equal(checked.counts.claimChecksPerformed, 1);
  const idle = summarizeAudit(issues, [], { "10": [] }, time);
  assert.equal(idle.counts.noClaimObserved, 1);
  assert.match(auditMarkdown(idle), /does not claim an issue/);
  assert.doesNotMatch(auditMarkdown(idle), /LOCK_ACQUIRED/);
});
test("audit sanitizes Markdown injection and distinguishes fixtures", async () => {
  const issue = makeIssue(44, marker());
  issue.title = "Bad | heading\n<unsafe>";
  const report = summarizeAudit([issue], [], { "44": [] }, time);
  assert.doesNotMatch(auditMarkdown(report), /Bad \| heading/);
  assert.doesNotMatch(auditMarkdown(report), /<unsafe>/);
  const { mkdtemp, writeFile, rm } = await import("node:fs/promises");
  const { tmpdir } = await import("node:os");
  const { join } = await import("node:path");
  const dir = await mkdtemp(join(tmpdir(), "tf-queue-"));
  try {
    const filename = join(dir, "fixture.json");
    await writeFile(filename, JSON.stringify({ now: time, issues: [issue], pulls: [], comments: { "44": [] } }));
    const result = await runCli(["audit", "--fixture", filename]);
    assert.equal(result.source, "OFFLINE_FIXTURE");
    assert.equal(result.counts.noClaimObserved, 1);
    assert.equal(result.mode, "READ_ONLY_NO_WORK_DISPATCH");
  } finally { await rm(dir, { recursive: true, force: true }); }
});

test("incomplete offline claim fixtures fail closed instead of claiming idle work", async () => {
  const { mkdtemp, writeFile, rm } = await import("node:fs/promises");
  const { tmpdir } = await import("node:os");
  const { join } = await import("node:path");
  const dir = await mkdtemp(join(tmpdir(), "tf-queue-missing-comments-"));
  try {
    const filename = join(dir, "fixture.json");
    const fixture = { now: time, issues: [makeIssue(44, marker())], pulls: [] };
    await writeFile(filename, JSON.stringify(fixture));
    const audit = await runCli(["audit", "--fixture", filename]);
    assert.equal(audit.issues[0].result, "CLAIM_CHECK_MISSING_FAIL_CLOSED");
    assert.equal(audit.counts.noClaimObserved, 0);
    assert.equal(audit.counts.uncertain, 1);
    await assert.rejects(runCli(["check", "--fixture", filename, "--issue", "44"]),
      /missing or invalid claim comments/i);
    fixture.comments = { "44": [] };
    await writeFile(filename, JSON.stringify(fixture));
    const complete = await runCli(["check", "--fixture", filename, "--issue", "44"]);
    assert.equal(complete.check.result, "NO_CLAIM_OBSERVED_RECHECK_AND_CONFIRM");
  } finally { await rm(dir, { recursive: true, force: true }); }
});

test("incomplete claim comment bodies never look like an unclaimed task", async () => {
  const issue = makeIssue(44, marker());
  const { mkdtemp, writeFile, rm } = await import("node:fs/promises");
  const { tmpdir } = await import("node:os");
  const { join } = await import("node:path");
  const dir = await mkdtemp(join(tmpdir(), "tf-queue-comment-body-"));
  try {
    const filename = join(dir, "fixture.json");
    for (const invalid of [
      { id: 1, created_at: time },
      { id: 1, created_at: time, body: null },
      { id: 1, created_at: time, body: 42 },
      null,
    ]) {
      const comments = [invalid];
      assert.throws(() => evaluateClaims(comments, time), /missing or invalid claim comments/i);
      assert.throws(() => checkIssue(issue, [], comments, time), /missing or invalid claim comments/i);
      const report = summarizeAudit([issue], [], { "44": comments }, time);
      assert.equal(report.issues[0].result, "CLAIM_CHECK_MISSING_FAIL_CLOSED");
      assert.equal(report.counts.noClaimObserved, 0);
      assert.equal(report.counts.uncertain, 1);
      await writeFile(filename, JSON.stringify({ now: time, issues: [issue], pulls: [], comments: { "44": comments } }));
      assert.equal((await runCli(["audit", "--fixture", filename])).issues[0].result,
        "CLAIM_CHECK_MISSING_FAIL_CLOSED");
      await assert.rejects(runCli(["check", "--fixture", filename, "--issue", "44"]),
        /missing or invalid claim comments/i);
    }
    assert.throws(() => evaluateClaims(undefined, time), /missing or invalid claim comments/i);
    assert.throws(() => checkIssue(issue, [], undefined, time), /missing or invalid claim comments/i);
    const empty = [{ id: 1, created_at: time, body: "" }];
    assert.equal(checkIssue(issue, [], empty, time).result, "NO_CLAIM_OBSERVED_RECHECK_AND_CONFIRM");
    assert.equal(summarizeAudit([issue], [], { "44": empty }, time).counts.noClaimObserved, 1);
    assert.equal(checkIssue(issue, [], [claim("claim")], time).result, "CONFLICT_OR_OWNED");
  } finally { await rm(dir, { recursive: true, force: true }); }
});

test("malformed comment ordering metadata cannot hide an active claim", () => {
  const issue = makeIssue(44, marker());
  const active = { ...claim("claim"), id: 30 };
  const expired = { ...claim("claim", "agent/wp6-safe-task", "2026-10-20T09:00:00.000Z"),
    id: 10, created_at: "2026-10-20T08:00:00.000Z" };
  const incomplete = { body: "" };
  const comments = [active, incomplete, expired];
  // A NaN comparator can preserve this order and let an older expired claim
  // overwrite the active one. Missing sort keys must fail closed instead.
  assert.throws(() => evaluateClaims(comments, time), /missing or invalid claim comments/i);
  assert.throws(() => checkIssue(issue, [], comments, time), /missing or invalid claim comments/i);
  const audit = summarizeAudit([issue], [], { "44": comments }, time);
  assert.equal(audit.issues[0].result, "CLAIM_CHECK_MISSING_FAIL_CLOSED");
  assert.equal(audit.counts.noClaimObserved, 0);
  assert.equal(audit.counts.uncertain, 1);
  for (const bad of [
    { body: "", created_at: time },
    { body: "", id: 4 },
    { body: "", id: "4", created_at: time },
    { body: "", id: 0, created_at: time },
    { body: "", id: 4, created_at: "not-a-date" },
  ]) {
    assert.throws(() => evaluateClaims([bad], time), /missing or invalid claim comments/i);
  }
  assert.equal(checkIssue(issue, [], [active, expired], time).result, "CONFLICT_OR_OWNED");
});

test("hourly agent audit stays on Linux self-hosted runner and minute-zero schedule", () => {
  const workflow = readFileSync(new URL("../.github/workflows/agent-workqueue-audit.yml", import.meta.url), "utf8");
  assert.match(workflow, /^    - cron: '0 \* \* \* \*'$/m);
  assert.match(workflow, /^    runs-on: \[self-hosted, Linux, shared-minipc\]$/m);
  assert.doesNotMatch(workflow, /runs-on: ubuntu-latest/);
  assert.match(workflow, /^  contents: read$/m);
  assert.match(workflow, /^  issues: read$/m);
  assert.match(workflow, /^  pull-requests: read$/m);
  assert.match(workflow, /npm run agent:queue -- audit/);
});

function claimBy(id, agent, createdAt, expiresAt, kind = "claim", branch = "agent/shared-work") {
  return {
    id, created_at: createdAt,
    body: "<!-- teamforge-agent-" + kind + "-v1 " +
      JSON.stringify({ agent, branch, expiresAt }) + " -->",
  };
}

test("normal Git branch names work across independent agents; malformed refs fail closed", () => {
  const at = "2026-10-20T10:00:00Z", expiry = "2026-10-20T15:00:00Z";
  for (const branch of ["claude/glb-models", "june/map-native-regression-leads-20261229",
    "agent/shared-work", "feature/작업", "topic"]) {
    const claim = claimBy(10, "agent-one", at, expiry, "claim", branch);
    const release = claimBy(11, "agent-one", "2026-10-20T10:30:00Z", expiry, "release", branch);
    const active = evaluateClaims([claim], time);
    assert.equal(active.rejectedEvents, 0, branch);
    assert.equal(active.activeClaims[0].branch, branch);
    assert.equal(evaluateClaims([claim, release], time).activeClaims.length, 0, branch);
  }
  for (const branch of ["agent/foo.lock", "agent/foo.", "agent/foo/", "agent/.foo",
    "agent/a..b", "agent/a//b", "agent/a b", "agent/a\u0000b", "@{-1}", "HEAD", "-topic"]) {
    const claim = claimBy(10, "agent-one", at, expiry, "claim", branch);
    const result = evaluateClaims([claim], time);
    assert.equal(result.rejectedEvents, 1, branch);
    assert.equal(checkIssue(makeIssue(44, marker()), [], [claim], time).result,
      "NOT_READY_OR_UNCERTAIN", branch);
  }
});

test("an expired newer claimant on the same branch cannot hide a different active claimant", () => {
  const earlier = claimBy(10, "agent-one", "2026-10-20T10:00:00Z", "2026-10-20T15:00:00Z");
  const later = claimBy(20, "agent-two", "2026-10-20T10:15:00Z", "2026-10-20T10:45:00Z");
  const observed = "2026-10-20T11:00:00Z";
  const state = evaluateClaims([earlier, later], observed);
  assert.deepEqual(state.activeClaims.map(x => x.agent), ["agent-one"]);
  assert.equal(checkIssue(makeIssue(44, marker()), [], [earlier, later], observed).result,
    "CONFLICT_OR_OWNED", "the active earlier lease cannot be misreported as idle");
  assert.equal(summarizeAudit([makeIssue(44, marker())], [], { "44": [earlier, later] }, observed)
    .counts.noClaimObserved, 0);
});

test("one agent's release never clears another agent's claim on the same branch", () => {
  const first = claimBy(10, "agent-one", "2026-10-20T10:00:00Z", "2026-10-20T15:00:00Z");
  const second = claimBy(20, "agent-two", "2026-10-20T10:15:00Z", "2026-10-20T14:00:00Z");
  const release = claimBy(30, "agent-two", "2026-10-20T10:30:00Z", "2026-10-20T14:00:00Z", "release");
  const state = evaluateClaims([second, release, first], "2026-10-20T11:00:00Z");
  assert.deepEqual(state.activeClaims.map(x => x.agent), ["agent-one"]);
  assert.equal(checkIssue(makeIssue(44, marker()), [], [first, second, release], "2026-10-20T11:00:00Z")
    .result, "CONFLICT_OR_OWNED");
});

test("simultaneous independent same-branch claims remain visible as a collision", () => {
  const first = claimBy(10, "agent-one", "2026-10-20T10:00:00Z", "2026-10-20T15:00:00Z");
  const second = claimBy(20, "agent-two", "2026-10-20T10:15:00Z", "2026-10-20T14:00:00Z");
  const state = evaluateClaims([second, first], "2026-10-20T11:00:00Z");
  assert.deepEqual(state.activeClaims.map(x => x.agent), ["agent-one", "agent-two"]);
  assert.equal(state.exclusiveOwnershipGuaranteed, false);
});
test("same-second release follows comment ID, not input order or another claimant", () => {
  const at = "2026-10-20T10:00:00Z", until = "2026-10-20T12:00:00Z";
  const first = claimBy(101, "agent-one", at, until);
  const release = claimBy(102, "agent-one", at, until, "release");
  const other = claimBy(103, "agent-two", at, until);
  const reclaim = claimBy(104, "agent-one", at, until);
  assert.deepEqual(evaluateClaims([release, first, other], time).activeClaims.map(x=>x.agent), ["agent-two"]);
  assert.deepEqual(evaluateClaims([reclaim, other, release, first], time).activeClaims.map(x=>x.agent).sort(), ["agent-one","agent-two"]);
  assert.equal(evaluateClaims([{...release,id:100},first],time).activeClaims.length,1);
  assert.throws(()=>evaluateClaims([first,{...release,id:first.id}],time), /invalid claim comments/i);
  assert.throws(()=>evaluateClaims([first,{...other,id:0}],time), /invalid claim comments/i);
  // Multiple markers in one comment do not establish a later comment order.
  assert.equal(evaluateClaims([{...first,body:first.body+"\n"+release.body}],time).activeClaims.length,1);
});

test("focused workqueue check reads only its issue, all pull pages and its comments", async t => {
  const calls = [];
  const respond = (status, payload) => ({ ok: status === 200, status, json: async () => payload });
  t.mock.method(globalThis, "fetch", async input => {
    const url = new URL(input);
    const endpoint = url.pathname.replace("/repos/example/repo/", "");
    calls.push(endpoint + url.search);
    if (endpoint === "pulls") {
      if (url.searchParams.get("page") === "1") return respond(200, Array.from({ length: 100 },
        (_, i) => ({ number: i + 100, state: "open", title: "Unrelated", body: "" })));
      return respond(200, [{ number: 242, state: "open", title: "Fixes #42", body: "" }]);
    }
    if (endpoint === "issues/42") return respond(200, makeIssue(42, marker()));
    if (endpoint === "issues/42/comments") return respond(200, []);
    return respond(503, null); // An unrelated issue-list outage cannot block this read.
  });
  const result = await runCli(["check", "--repo", "example/repo", "--issue", "42"]);
  assert.equal(result.check.result, "CONFLICT_OR_OWNED");
  assert.deepEqual(result.check.activePRs.map(pr => pr.number), [242]);
  assert.deepEqual(calls, [
    "pulls?state=open&per_page=100&page=1",
    "pulls?state=open&per_page=100&page=2",
    "issues/42",
    "issues/42/comments?per_page=100&page=1",
  ]);
  calls.length = 0;
  await assert.rejects(runCli(["check", "--repo", "example/repo", "--issue", "0"]), /positive integer/);
  assert.deepEqual(calls, []);
});

test("focused check keeps malformed claims or Issue metadata uncertain despite an open PR match", () => {
  const openPull = { number: 242, state: "open", title: "Fixes #42", body: "" };
  const malformed = { id: 99, created_at: time, body: "<!-- teamforge-agent-claim-v1 {broken}" };
  const row = checkIssue(makeIssue(42, marker()), [openPull], [malformed], time);
  assert.equal(row.result, "NOT_READY_OR_UNCERTAIN");
  assert.deepEqual(row.activePRs.map(item => item.number), [242]);
  assert.equal(row.exclusiveOwnershipGuaranteed, false);
  const brokenIssue = checkIssue(makeIssue(42, "<!-- teamforge-task-v1 {bad} -->"), [openPull], [], time);
  assert.equal(brokenIssue.metadataConflict, true);
  assert.equal(brokenIssue.result, "NOT_READY_OR_UNCERTAIN");
  assert.deepEqual(brokenIssue.activePRs.map(item => item.number), [242]);
});

test("focused workqueue check refuses incomplete pull or claim pages", async t => {
  let incomplete = "pulls";
  t.mock.method(globalThis, "fetch", async input => {
    const endpoint = new URL(input).pathname.replace("/repos/example/repo/", "");
    assert.notEqual(endpoint, "issues", "focused check never requests the unrelated issue list");
    if (endpoint === incomplete) return { ok: false, status: 503 };
    return { ok: true, json: async () => endpoint === "issues/42" ? makeIssue(42, marker()) : [] };
  });
  const args = ["check", "--repo", "example/repo", "--issue", "42"];
  await assert.rejects(runCli(args), /No claim can be inferred/);
  incomplete = "issues/42/comments";
  await assert.rejects(runCli(args), /No claim can be inferred/);
});

test("audit reports observed PR references even on non-ready issues without extra claim reads", () => {
  const issues = [makeIssue(10, marker()), makeIssue(11, marker("p0", "needs-field-test")),
    makeIssue(12), makeIssue(13, marker())];
  const pulls = [{number: 99, state: "open", title: "Work for #10 and #11", body: ""}];
  const report = summarizeAudit(issues, pulls, {"13": []}, time);
  assert.equal(report.counts.activeOrConflicting, 2);
  assert.equal(report.counts.triageOrBlocked, 1);
  assert.equal(report.counts.claimChecksPerformed, 1);
  assert.equal(report.counts.noClaimObserved, 1);
  assert.equal(report.counts.uncertain, 0);
  assert.equal(report.issues.find(row => row.issue === 11).result, "OPEN_PR_REFERENCE_OBSERVED");
  assert.equal(report.issues.find(row => row.issue === 10).result, "OPEN_PR_REFERENCE_OBSERVED");
});

test("focused queue reads beyond 500 pull rows and rejects repeated page identity", async t => {
  let repeat = false;
  const calls = [];
  t.mock.method(globalThis, "fetch", async input => {
    const url = new URL(input);
    const endpoint = url.pathname.replace("/repos/example/repo/", "");
    const page = Number(url.searchParams.get("page"));
    calls.push(endpoint + url.search);
    let payload;
    if (endpoint === "pulls") {
      payload = page <= 5 ? Array.from({length: 100}, (_, i) => ({
        number: (repeat ? 0 : (page - 1) * 100) + i + 1000,
        state: "open", title: "Other work", body: ""
      })) : [{number: 1500, state: "open", title: "Fixes #42", body: ""}];
    } else if (endpoint === "issues/42") payload = makeIssue(42, marker());
    else if (endpoint === "issues/42/comments") payload = [];
    else throw Error("Unexpected request");
    return {ok: true, json: async () => payload};
  });
  const args = ["check", "--repo", "example/repo", "--issue", "42"];
  const row = await runCli(args);
  assert.deepEqual(row.check.activePRs.map(p => p.number), [1500]);
  assert.equal(calls.filter(p => p.startsWith("pulls?")).length, 6);
  repeat = true; calls.length = 0;
  await assert.rejects(runCli(args), /repeated or invalid list identity/i);
  assert.equal(calls.length, 2);
});
