# TeamForge Agent commit attribution and privacy

## Commit attribution and privacy

- For **owner-directed AI work on these repositories**, keep the owner's **public GitHub account** visible in commit attribution: author name `Eun-si123` with GitHub no-reply `267835237+Eun-si123@users.noreply.github.com`. Credit the agent **alongside**, using a Git commit trailer such as `Co-authored-by: Privacy Guard Agent <ai-assisted@users.noreply.github.com>`. This joint credit is requested by the owner; **never replace it with a private legal name, phone number, or personal email**. Do not add the owner's credit to unrelated third-party work without permission.
- **Agent naming is creative and unconstrained except for its suffix:** each agent independently chooses a distinguishable display name, and its final word MUST be exactly `Agent`. `AI Coding Agent` is one option, NOT a mandatory title. `Network Reliability Agent`, `Privacy Guard Agent`, and other freely selected names work. Multiple participants may each receive their own `Co-authored-by` trailer. Put the actual co-authors together in the final trailer block, without blank lines between trailers. Before publication compare `git show -s --format=%B HEAD | git interpret-trailers --parse --no-divider` with the intended contributors; separate `-m` paragraphs may leave a name in the body rather than recognized by Git. A shared unlinked Agent email is attribution text, not proof of a separate authenticated account. The agent trailer must use a no-reply email; never invent a real human co-author or claim a genuine GitHub bot account unless authenticated as that bot.
- When doing owner-directed AI work in a Git checkout, set **repository-local** `git config user.name Eun-si123` and `git config user.email 267835237+Eun-si123@users.noreply.github.com`; add the chosen `... Agent` trailer to the commit message. Check `git var GIT_AUTHOR_IDENT`, `git var GIT_COMMITTER_IDENT`, `GIT_AUTHOR_*`/`GIT_COMMITTER_*` overrides, messages, and returned remote commit metadata. The committer may reflect an authenticated service, but it must not expose private contact details. For independently authored human contributions, preserve the real contributor's chosen legitimate public identity and do not synthesize owner authorship.
- **Warning policy (maximum three reminders, no infinite loop):** if authorship is ambiguous, a generated Agent name lacks the suffix, or a value looks private, issue up to three concise warnings without echoing the detected data. Fix or confirm the **public handle/no-reply version** and then proceed without repeated prompts. A fourth warning for the same resolved issue is not required. **Never automatically publish known private names, personal emails, phone numbers, or secrets after the warning limit**: sanitize first or explicitly return a blocking privacy error. Formatting-only warnings may be acknowledged and continued; confirmed private-data disclosure is not a formatting warning.
- Before publishing changes, verify author, committer, `Co-authored-by`/`Signed-off-by` identity trailers and any other emitted artifacts; run the read-only `Commit identity privacy` check. GitHub API commit creation and squash merges can unexpectedly select the authenticated user's private profile; use local Git with explicit public no-reply attribution when possible, and **verify the actual resulting commit**. Do not rewrite protected/shared history or force-push merely to clean old metadata. GitHub account email privacy settings do not retroactively scrub historical commits.


### Merge-created metadata, warning limit and outside contributors

- **Pre-publication gate:** owner-directed Agent work credits public `Eun-si123` plus a distinct, freely named `... Agent` no-reply co-author. Independently authorized contributors use their own legitimate public Git identities; never assign the owner to someone else's work. A genuine authenticated bot may use its actual bot identity. Do not assume that signing or a GitHub `Verified` badge makes an author name private-safe.
- The **three-warning maximum** applies to repeated ambiguity or harmless naming/formatting issues per active task. It does **not** mean a fourth warning grants permission to publish a real name, private email, phone number, token or other sensitive content. Confirmed exposure is one blocking privacy incident: sanitize before publishing or stop. Do not echo the sensitive value in an error message or Issue.
- PR commit identity CI examines the proposed commits before merge, but **GitHub-created merge/squash commits are new objects** and may use the authenticated account's profile display name rather than the desired public handle. For owner-directed merges, inspect the active GitHub profile/merge method and use a path that can control and verify the resulting Git author, committer, trailers, and signature. If this cannot be guaranteed, do not create the merge commit through that path. Never rewrite shared/protected history as an automatic fix.
- `.github/workflows/commit-identity-mainline.yml` audits commits introduced by pushes to `main`, including merge-generated commits. This is **post-publication detection only**, not a way to prevent an exposure or to cleanse historical Git objects. Review any failure privately, correct the publication workflow for future commits, and plan separate remediation if sensitive metadata is already public. Apply this discipline to humans, other agents, CI bots and future contributors without impersonating their identities.


- **Owner-merge preflight:** before asking GitHub to create a merge/squash commit on the owner's behalf, run `GITHUB_REPOSITORY=OWNER/REPO GITHUB_TOKEN="$(gh auth token)" node scripts/preflight-merge-identity.mjs`. A mismatch blocks that API merge path; do not treat the three-warning limit or the future `Verified` badge as an override. This guard does not authorize merges for other users/bots, does not change account settings, and cannot guarantee a new commit's identity: inspect the remote result after publication. For a separate authorized human contributor, preserve their chosen legitimate identity and use their own contributor workflow, not the owner's credentials.


**Owner-directed Agent pre-push gate:** Before publishing local Agent commits to any branch, run `node scripts/preflight-push-identity.mjs --base origin/main` on the reviewed checkout, or use the exact trusted ancestor ref for that task. This validates the unpublished commit author, committer and Agent co-author without printing sensitive values. Do not publish when it fails; do not retry by substituting an unrelated base. It is a deliberately strict owner-directed Agent mode, **not** a rule that independently authored human contributors must impersonate the owner; those contributors use their own authorized identities and the PR CI policy. The checker is not an automatic Git hook, so each participating Agent must invoke it explicitly. For local non-Agent human-only commits, use the human contributor workflow instead.

**Claude compatibility:** Keep the required owner + distinct Agent credit. When Claude requires its own co-author, Claude or a recognized Claude model label with noreply@anthropic.com is allowed as an additional co-author only, not author/committer/sign-off or proof of authenticated bot identity. All other unexpected addresses remain blocked. Never override higher-priority runtime instructions; if required metadata would disclose private data or cannot pass the checks, stop before publication and report the conflict. Do not publish private session links or credentials.

## Owner-authorized PR merges (verified GitHub rules, 2026-10-23)

- Owner `Eun-si123` (ID `267835237`) is a `User` bypass actor (`pull_request`) for **Require external review** (ruleset `23691928`). On an explicit owner merge request, `REVIEW_REQUIRED` or `BLOCKED` alone is not grounds to stop or repeatedly request approval.
- The separate **Protect main** ruleset (ID `20962478`) has **no bypass actor** and requires CI statuses, including server, peer, launcher, and Dependency Review. Before merging, re-read current PR head SHA, mergeability, branch freshness, failing/pending CI, and current rules. Wait for required tests, do not disable any protections, and use a normal GitHub merge with an expected PR head SHA. If the API refuses, report the *actual* blocker rather than assuming review is required.
- An **explicit owner merge request** authorizes that merge and existing `main`-push CI (including Pages redeployment; mention it, don't re-ask). It **does not** authorize a new site, new releases, private-data exposure, billing changes or unrelated deployments.
- This is a checked repository-specific rule, not a blanket GitHub policy. Reverify GitHub rulesets if settings change. Keep normal code review, tests and risk assessment in place.

## AI provenance in PRs

For AI-assisted PRs, record who did the work, the public service/provider, and
how the work started. Put one line in the PR body, not in each commit:

```text
AI provenance: June Agent | ChatGPT Dot (OpenAI) | direct request
AI provenance: June Agent | ChatGPT Dot (OpenAI) | Heartbeat scheduled run
AI provenance: Example Agent | ChatGPT (OpenAI) | scheduled run
AI provenance: Example Agent | Codex (OpenAI) | direct request
AI provenance: Example Agent | Pickle | direct request
AI provenance: Example Agent | Claude (Anthropic) | direct request
```

Use only the applicable examples, and record the service actually used. If several agents made substantial
contributions, use a separate line for each. Use `unknown` for an unverified
field; a branch name, owner account, or co-author trailer alone does not establish
the service or trigger. Human-only PRs can omit the line. Model versions are
optional, and private session links, account identifiers, or credentials do
not belong here. This is a review convention, not authentication, a new CI
gate, or a replacement for existing commit attribution.

### GitHub app attribution

GitHub can display the owner account alongside an app (for example,
`Eun-si123 with Pickle`) when that app makes a supported write on behalf of
the user. GitHub supplies the app name from authentication; a PR body, commit
trailer, or ordinary user-authenticated GitHub CLI call cannot set the badge.
Only rely on it when GitHub actually reports the app. If the same app is used
for both a direct request and a scheduled run, the badge cannot distinguish
them. Use the PR provenance line for that distinction. See GitHub’s
[user-to-server authentication guide](https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/authenticating-with-a-github-app-on-behalf-of-a-user).
