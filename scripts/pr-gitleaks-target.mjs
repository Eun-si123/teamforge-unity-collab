const SHA = /^[a-f0-9]{40}$/u;
const PR_NUMBER = n => Number.isSafeInteger(n) && n > 0;
const repoIs = (repo, policy) => repo?.id === policy.repoId && repo?.full_name === policy.repository;
const LINKED = "not-a-unique-current-pr";
export function selectPrAuditTarget(event, livePr, policy) {
  const r = event?.workflow_run;
  if (event?.action !== "completed" || r?.status !== "completed"
      || r.event !== "pull_request" || !repoIs(event.repository, policy)
      || !repoIs(r.repository, policy) || r.workflow_id !== policy.workflowId
      || r.path !== policy.workflowPath || !SHA.test(r.head_sha ?? "")) {
    return { ok: false, reason: "not-a-trusted-ci-completion" };
  }
  const links = r.pull_requests;
  if (!Array.isArray(links) || links.length !== 1) {
    return { ok: false, reason: "missing-or-ambiguous-pr-link" };
  }
  const [linked] = links;
  if (!PR_NUMBER(linked?.number) || livePr?.number !== linked.number || livePr.state !== "open"
      || linked?.base?.repo?.id !== policy.repoId || !repoIs(livePr.base?.repo, policy)
      || linked.base.ref !== policy.baseRef || livePr.base?.ref !== policy.baseRef
      || !SHA.test(linked.base.sha ?? "") || livePr.base.sha !== linked.base.sha
      || linked.head?.sha !== r.head_sha || livePr.head?.sha !== r.head_sha
      || !PR_NUMBER(linked.head?.repo?.id) || livePr.head?.repo?.id !== linked.head.repo.id
      || r.head_repository?.id !== linked.head.repo.id) {
    return { ok: false, reason: LINKED };
  }
  return { ok: true, number: linked.number, baseSha: linked.base.sha, headSha: r.head_sha };
}
