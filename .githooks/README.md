# Secret scanning

Gitleaks scans pushes to main, manual dispatches and weekly runs. For PRs targeting main, the read-only observer uses a completed ordinary CI run to identify the exact base and head, and checks the source as bare Git data from a trusted default-branch workflow. It uses the pinned scanner and the base's configuration only. A missing or changed PR is not scanned. Its run summary is **not a PR check or a merge gate**.

## Optional local pre-push guard

1. Install [Gitleaks](https://github.com/gitleaks/gitleaks/releases), ideally v8.30.1.
2. Run `gitleaks git . --log-opts="--all" --redact=100` for committed history. Run `gitleaks dir . --redact=100` for worktree files (synthetic test fixtures can cause false positives in directory mode; assess rather than broadly suppress).
3. Check `git config --local --get core.hooksPath`. If it is unset, opt in with `git config --local core.hooksPath .githooks`. If already configured, integrate manually rather than overwriting existing hooks.

The hook also reads Git's pre-push standard input to scan **explicit pushed commits outside ordinary local refs**. Without Gitleaks installed the opt-in hook fails closed. It does not run automatically after cloning. Windows Git Bash supports the `sh` hook.

## Scan scope of the pre-push hook

The hook scans the commits that the current push introduces, not all local history. The independent CI scan keeps `--log-opts="--all"`, so full history is still checked on the server side.

| Pushed ref | Scope | Why it is safe |
| --- | --- | --- |
| Fast-forward (`remote tip` is a verified ancestor of the pushed tip) | `remote-tip..pushed-tip` | Every excluded commit is already published by an earlier push |
| New branch or tag, and `HEAD` pushed to a new ref | `pushed-tip --not --remotes` | Only commits that no remote-tracking ref reaches are scanned, so commits that wait on a local branch stay in scope |
| Deletion only | nothing | The push publishes no commit; the reason is printed |
| Force push, or a remote tip that is absent locally | the pushed tip's whole history | The hook cannot prove an incremental range, so it widens instead of guessing |
| Malformed or unverifiable input line, missing pushed commit object | refuse before scanning | Fail closed, as before |

`TEAMFORGE_PREPUSH_FULL_SCAN=1` restores the previous `gitleaks git . --log-opts="--all"` behaviour for the whole repository. A manual run with no Git-provided input list also keeps the full scan. A shallow clone scans every commit it has, prints a warning that history before the shallow boundary is absent, and never claims coverage it does not have.

Nothing narrows the scope by excluding other local branches, and no pushed commit is dropped without a line on stderr that names the ref and the reason. `--redact=100 --no-banner` are unchanged, so a finding is still printed redacted and still fails the push.

Measured on 2026-12-07 with Gitleaks v8.30.1 (official linux-x64 release, SHA-256 `551f6fc8…70eb`) on a full clone of this repository (1655 scanned commits, 17.57 MB of history):

| Command | Wall time |
| --- | --- |
| `--log-opts="--all"` | ~2.9 s scan (3.2 s process) |
| `--log-opts="HEAD~3..HEAD"` | ~0.6 s process (startup dominated) |

`npm run test:prepush-scan` (run by `npm run validate:engineering`) rebuilds every row of the scope table in synthetic repositories with a mock scanner that records its arguments, and includes one real `git push` that the hook must block. It needs no Gitleaks binary, no network and no secret.

## If a finding appears

Never paste the detected value in a public issue/PR/log. Verify whether it is a real live credential or a synthetic fixture. Revoke and rotate actual exposed credentials immediately; removing a line does not remove it from history. Do not add broad rule/path exceptions merely to make CI green.

A green scan does not certify absence of secrets in custom formats, untracked files, issue comments, runner logs or archives. GitHub PR checks run after PR commits have been sent to GitHub; the local hook helps avoid public exposure before Push when deliberately enabled.
