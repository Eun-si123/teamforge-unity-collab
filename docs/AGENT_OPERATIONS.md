# Agent discovery, concurrency and independent review

Start with [AGENTS.md](../AGENTS.md). Use [discovery](#1-discover-useful-work-without-manufacturing-activity) to find work or [preflight](#2-coordinate-independent-agents) to check a planned change. Neither grants merge or release permission.

## 1. Discover useful work without manufacturing activity

- `python3 scripts/agent-ops.py scan` scans committed source areas, surfaces bounded TODO/FIXME/HACK hints, and ranks areas without a review receipt or with changes since a verified review commit. Markers are only leads; investigate the actual failure before writing code or opening an Issue. Committed review history is distinct from the current worktree: WORKTREE_REVIEW_REQUIRED identifies an area or receipt with local staged, unstaged or untracked changes. Open PR overlap remains visible; unrelated dirty paths do not invalidate another area. The scan is advisory and does not change the index or reset work. Committed path comparisons use exact Git path bytes, including non-ASCII filenames and both sides of moves.
- `python3 scripts/agent-ops.py scan --remote` additionally queries open GitHub PRs **and their changed files** and marks overlapping areas. Uses environment tokens, existing github.com CLI authentication, or anonymous public API reads. Failed, inaccessible, rate-limited or truncated reads fail closed. Reads continue through full REST pages rather than an arbitrary page count; repeated rows stop the scan. For multi-page PR file lists, including GitHub’s documented 3,000-file response limit, the returned count and observed head/base must agree with PR details or the scan remains inconclusive. Issue claim-history comments also paginate. These live lists can still change while reading; they are not an exclusive lease or atomic snapshot. The GitHub Actions scheduled scan uses the ephemeral read-only token and posts its result in the job summary, not in an ever-growing status commit.
- Choose the highest-impact **confirmed** bug, a meaningful unreviewed area, or a specific improvement backed by tests. Compare with no change. A candidate rank is not an authorization, proof of a bug, or a request to maximize commits.
- The schedule is best effort and only discovers candidates. It does **not** launch a coding agent or guarantee a particular completion time. Existing external hourly development agents must explicitly consult these results and current source.

## 2. Coordinate independent agents

Check the live Issue, PRs, CI and local worktrees before claiming work. Use a distinct branch or worktree. Preflight accepts the actual literal valid Git task branch (including `claude/`, `june/` or a normal feature name), not a mandatory prefix; `main` remains the integration base. Before editing, run the read-only preflight with your [area](../.github/agent-areas.json) and branch. Add `--issue N` for a specific Issue.

```sh
python3 scripts/agent-ops.py preflight --area engineering-ci --branch agent/engineering-ci/check-workflows
```

On a conflict, compare the reported PR head and area paths with your planned change, including both sides of a rename. A matching branch name is excluded only for the same repository, checked-out task branch and matching local task/worktree commits; a missing or moved head needs reconciliation. An occupied area blocks automatic selection, not independent investigation. Path overlap cannot detect every shared contract. See [useful evidence exchange](AGENT_WORK_QUEUE.md#exchange-useful-evidence-at-coordination-points) for coordinating a split.

The preflight also reports the observed remote main, worktree HEAD and existing task ref on a clean overlap result. A fresh origin/main is not proof that either local checkout contains it. BASE_REVIEW_REQUIRED means inspect divergence or incomplete history before editing; an ahead branch containing current main remains valid. No automatic reset, rebase or checkout.

Recheck before writing or submitting. Preflight covers open PRs only: a manually dispatched CI trial may be running on a branch without a PR. Check the existing Actions run's repository, branch and exact head against current main and planned paths; a retry gap or failed run is not proof its owner stopped. Failed or incomplete reads leave ownership unknown. Neither a clean preflight nor Actions concurrency reserves work. Never discard another agent's edits, force-push over their branch or close an unfamiliar PR or Issue.

## 3. Independent review is separate from authorship

- `python3 scripts/agent-ops.py review --base origin/main` performs a separate diff/whitespace and risk-sensitive path review, identifying source changes without changed test files. It returns failure for bad `git diff --check`; warnings require investigation, not automatic code rejection.
- The GitHub Actions PR job runs this checklist and its isolated tests. Product-specific CI must still run to validate actual compilation/unit/integration behavior. Prefer a **different agent or reviewer** for semantic threat-model, edge-case and regression analysis when the change is important.
- Record exact-source test/CI links, negative paths, what was **not** tested, physical-device/Unity/Windows limits, and rollback plans in the PR. An automated checklist is not independent physical test evidence or a security audit.

## 4. Durable inspection receipts (no database)

- An agent may write an inspection record **only after actual review**: on a clean checkout at the reviewed commit, `python3 scripts/agent-ops.py record --area AREA --evidence 'tests/checks and PR or report link'`. This writes `.github/agent-inspections/AREA.json` on the current task branch; review and merge it normally.
- Each receipt records the inspected commit, UTC time and bounded evidence. Scans use Git ancestry/diff to detect changes since that commit and automatically raise the area for reinspection. A stale, nonancestor or invalid receipt cannot prove anything.
- Never write a receipt merely because a scan passed; do not put tokens, session URLs, user IP addresses, raw diagnostics or private paths in receipts (including private repos that may be published later). Record findings in the existing Issue/PR/architecture owners instead of duplicating the full evidence here.
- Review receipts are separate from tests and release readiness. Initial missing receipts are expected; let them accumulate through real investigations rather than bulk stamping all areas 'reviewed'.

## Bounded milestone continuation

An owner-authorized “continue” request should resume the current product objective using live status, roadmap, work queue, code and open PRs. Reconcile in-flight work and its evidence before creating a competing change. A commit, test pass or PR is a checkpoint, not automatically completion of the requested milestone. Within the available session and permissions, advance successive coherent acceptance steps. Isolate a blocked gate, record its precise unmet evidence and next safe action in the existing task checkpoint, and continue independent work if justified. Do not treat field evidence as passed, repeat an unchanged failing attempt, bypass required validation, or invent work to meet a quota. Stop when the requested scope is complete, a real limit is reached or no safe justified next step exists. The stop/escalation conditions in [agent governance](AGENT_GOVERNANCE.md#6-stop-or-escalate-conditions) still govern the affected work.

## Maintenance and recovery

`python3 -m unittest discover -s scripts -p 'test_agent_ops*.py'` verifies discovery, stale-receipt detection, invalid paths, diff checks and conflict behavior with temporary Git fixtures. The scanner uses Python standard library and local `git`, no new service, vector DB, SQLite, or runtime dependencies. The scheduled job performs read-only HTTP GETs, does not write Issues/PRs, and produces no Actions artifacts (avoids storage churn).

When resuming, compare the last checkpoint's base and head with live commits, local edits and CI. Carry forward the last verified result, any uncommitted work and the next unresolved step in the existing handoff. An inspection receipt alone cannot tell you whether a branch has moved.
