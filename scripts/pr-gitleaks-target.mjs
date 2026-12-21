const SHA = /^[a-f0-9]{40}$/u;
const PR_NUMBER = n => Number.isSafeInteger(n) && n > 0;
const repoIs = (repo, policy) => repo?.id === policy.repoId && repo?.full_name === policy.repository;
const LINKED = "not-a-unique-current-pr";
export function selectPrAuditTarget(event, livePr, policy) {
  const r = event?.workflow_run;
  // Each refusal names the first check that failed (a fixed word, never a
  // value), so a no-scan says which part of the evidence did not match.
  const trusted = [
    ["action", event?.action === "completed"], ["status", r?.status === "completed"],
    ["event", r?.event === "pull_request"], ["repository", repoIs(event?.repository, policy)],
    ["run-repository", repoIs(r?.repository, policy)], ["workflow", r?.workflow_id === policy.workflowId],
    ["path", r?.path === policy.workflowPath], ["head-sha", SHA.test(r?.head_sha ?? "")],
  ].find(([, ok]) => !ok);
  if (trusted) return { ok: false, reason: "not-a-trusted-ci-completion", field: trusted[0] };
  const links = r.pull_requests;
  if (!Array.isArray(links) || links.length !== 1) {
    return { ok: false, reason: "missing-or-ambiguous-pr-link" };
  }
  const [linked] = links;
  // Checked in order and lazily: a later check may read what an earlier one proved present.
  const current = [
    ["number", () => PR_NUMBER(linked?.number) && livePr?.number === linked.number],
    ["state", () => livePr.state === "open"],
    ["base-repository", () => linked.base?.repo?.id === policy.repoId && repoIs(livePr.base?.repo, policy)],
    ["base-ref", () => linked.base.ref === policy.baseRef && livePr.base?.ref === policy.baseRef],
    ["base-sha", () => SHA.test(linked.base.sha ?? "") && livePr.base.sha === linked.base.sha],
    ["linked-head-sha", () => linked.head?.sha === r.head_sha],
    ["live-head-sha", () => livePr.head?.sha === r.head_sha],
    ["head-repository", () => PR_NUMBER(linked.head?.repo?.id) && livePr.head?.repo?.id === linked.head.repo.id &&
      r.head_repository?.id === linked.head.repo.id],
  ].find(([, ok]) => !ok());
  if (current) return { ok: false, reason: LINKED, field: current[0] };
  return { ok: true, number: linked.number, baseSha: linked.base.sha, headSha: r.head_sha };
}
