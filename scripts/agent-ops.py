#!/usr/bin/env python3
"""Dependency-free, read-only agent discovery/preflight/review; opt-in review receipts.

No LLM dispatch, exclusive leases, release publication, or autonomous code edits.
"""
import argparse
import datetime as dt
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
CONFIG = ROOT / '.github' / 'agent-areas.json'
RECEIPTS = ROOT / '.github' / 'agent-inspections'
SOURCE = {'.py', '.mjs', '.js', '.ts', '.tsx', '.cs', '.kt', '.java', '.go', '.sh'}
TEST_NAME = re.compile(r'(^|/)(tests?/|__tests__/|test_[^/]+\.|[^/]*[._-]test\.|[^/]*Tests?\.)', re.I)
FLAG = re.compile(r'\b(TODO|FIXME|HACK)\b')
API_PAGE_SIZE = 100  # GitHub REST per_page maximum
PR_FILE_LIMIT = 3000  # GitHub REST list-pull-request-files response limit


def git(*args, check=True):
    run = subprocess.run(['git', '-C', str(ROOT), *args], capture_output=True, text=True)
    if check and run.returncode:
        raise RuntimeError(f'git {args[0]} failed: {run.stderr.strip()[:280]}')
    return run.stdout.strip()


def config():
    cfg = json.loads(CONFIG.read_text(encoding='utf-8'))
    if cfg.get('schema') != 1 or not isinstance(cfg.get('areas'), dict) or not cfg['areas']:
        raise ValueError('Invalid area configuration')
    for area, paths in cfg['areas'].items():
        if not re.fullmatch(r'[a-z][a-z0-9-]{1,40}', area) or not isinstance(paths, list) or not paths:
            raise ValueError('Invalid area or path list')
        if any(not isinstance(p, str) or not p or p.startswith('/') or '..' in p.split('/') or '\\' in p for p in paths):
            raise ValueError('Unsafe area path')
    return cfg


def belongs(filename, prefixes):
    return any(filename == p.rstrip('/') or filename.startswith(p.rstrip('/') + '/') for p in prefixes)


def changed(base):
    # Triple-dot uses the merge base; shallow/local clones without it fail closed.
    return nul_git_paths('diff', '--name-only', '-z', '--no-renames', f'{base}...HEAD', '--')


def age_and_changes(area, paths, receipt):
    if not receipt:
        return None, None
    sha = receipt.get('commit')
    if not isinstance(sha, str) or not re.fullmatch('[a-f0-9]{40}', sha) or not receipt.get('evidence'):
        return None, 'invalid-receipt'
    if subprocess.run(['git', '-C', str(ROOT), 'merge-base', '--is-ancestor', sha, 'HEAD'], capture_output=True).returncode:
        return None, 'nonancestor-or-missing-commit'
    count = sum(belongs(p, paths) for p in nul_git_paths('diff', '--name-only', '-z', '--no-renames', sha, 'HEAD', '--', *paths))
    return count, None


def todo_hints(files, cap=6):
    found = []
    for name in files:
        if len(found) >= cap:
            break
        p = ROOT / name
        if p.suffix not in SOURCE or TEST_NAME.search(name) or not p.is_file() or p.stat().st_size > 128000:
            continue
        try:
            for number, line in enumerate(p.read_text(encoding='utf-8').splitlines(), 1):
                if FLAG.search(line):
                    found.append({'path': name, 'line': number, 'kind': FLAG.search(line).group(1)})
                    break
        except (UnicodeError, OSError):
            continue
    return found


def read_token():
    token = os.environ.get('GITHUB_TOKEN') or os.environ.get('GH_TOKEN')
    if token:
        return token
    try:
        run = subprocess.run(['gh', 'auth', 'token', '--hostname', 'github.com'],
                             capture_output=True, text=True, timeout=5,
                             stdin=subprocess.DEVNULL)
    except (OSError, subprocess.TimeoutExpired):
        return None
    return (run.stdout.strip() or None) if run.returncode == 0 else None


def api(path):
    token = read_token()
    headers = {
        'Accept': 'application/vnd.github+json',
        'User-Agent': 'agent-readiness-2026',
        'X-GitHub-Api-Version': '2022-11-28',
    }
    if token:
        headers['Authorization'] = 'Bearer ' + token
    # Anonymous public reads are allowed; failed reads still fail closed.
    request = urllib.request.Request('https://api.github.com/' + path.lstrip('/'), headers=headers)
    try:
        with urllib.request.urlopen(request, timeout=15) as response:
            return json.load(response)
    except (urllib.error.URLError, ValueError) as ex:
        raise RuntimeError('GitHub live read failed; no task may be claimed') from ex


def paginated_list(path, label, identity, *, limit=None):
    """Read numeric REST pages until complete; repeated rows are inconclusive."""
    rows, seen = [], set()
    separator = '&' if '?' in path else '?'
    page = 1
    while True:
        batch = api(f'{path}{separator}per_page={API_PAGE_SIZE}&page={page}')
        if not isinstance(batch, list) or len(batch) > API_PAGE_SIZE:
            raise RuntimeError(f'{label} response is invalid; fail closed')
        for entry in batch:
            key = entry.get(identity) if isinstance(entry, dict) else None
            valid = (isinstance(key, str) and bool(key)) if identity == 'filename' else (type(key) is int and key > 0)
            if not valid:
                raise RuntimeError(f'{label} entry lacks a valid {identity}; fail closed')
            if key in seen:
                raise RuntimeError(f'{label} repeated identity; snapshot incomplete; fail closed')
            seen.add(key)
            rows.append(entry)
        if limit is not None and len(rows) >= limit:
            if len(rows) > limit:
                raise RuntimeError(f'{label} exceeds documented API limit; fail closed')
            return rows
        if len(batch) < API_PAGE_SIZE:
            return rows
        page += 1


def open_prs(repo):
    return paginated_list(f'repos/{repo}/pulls?state=open', 'Open PR list', 'number')


def pr_areas(repo, prs, cfg, *, detail_area=None):
    """Classify both sides of open PR changes, refusing incomplete metadata."""
    occupied = {area: [] for area in cfg['areas']}
    for pr in prs:
        path = f'repos/{repo}/pulls/{pr["number"]}'
        label = f'PR #{pr["number"]} file'
        entries = paginated_list(path + '/files', label, 'filename', limit=PR_FILE_LIMIT)
        if len(entries) >= API_PAGE_SIZE:
            # Pages can span different revisions; the open-PR list lacks
            # changed_files. Also, GitHub stops at 3,000 even for larger PRs.
            # A full first page requires this check even if the next page is empty.
            # Reconcile the count and observed revisions after multi-page reads.
            detail = api(path)
            if (not isinstance(detail, dict) or detail.get('changed_files') != len(entries)
                    or any(not (pr.get(side) or {}).get('sha')
                           or (pr.get(side) or {}).get('sha') != (detail.get(side) or {}).get('sha')
                           for side in ('head', 'base'))):
                raise RuntimeError(f'{label} multipage list is not proven complete for the observed revision; fail closed')
        files = []
        for entry in entries:
            files.append(entry['filename'])
            # A rename removes the old path even when its destination is elsewhere.
            if entry.get('status') == 'renamed' or 'previous_filename' in entry:
                previous = entry.get('previous_filename')
                if not isinstance(previous, str) or not previous:
                    raise RuntimeError(f'{label} rename lacks a valid previous filename; fail closed')
                files.append(previous)
        if not files:
            raise RuntimeError(f'{label} list is empty; fail closed')
        for area, paths in cfg['areas'].items():
            if not any(belongs(name, paths) for name in files):
                continue
            head = pr['head']
            row = {'number': pr['number'], 'branch': head['ref']}
            # Keep the scheduled overview small. Only an explicit preflight needs
            # the revision and paths to reconcile with another contributor.
            if area == detail_area:
                row.update(head_repository=(head.get('repo') or {}).get('full_name'),
                           head_sha=head.get('sha'),
                           paths=sorted({name for name in files if belongs(name, paths)}))
            occupied[area].append(row)
    return occupied


def nul_git_paths(*args):
    run = subprocess.run(['git', '--no-optional-locks', '-C', str(ROOT), *args],
                         capture_output=True)
    if run.returncode:
        raise RuntimeError(f'git {args[0]} failed; Git path evidence unavailable')
    if run.stdout and not run.stdout.endswith(b'\0'):
        raise RuntimeError('Incomplete Git path output')
    return [os.fsdecode(entry) for entry in run.stdout.split(b'\0')[:-1]]


def worktree_changed_paths():
    # Disable rename detection: both the old and new paths appear independently.
    # Porcelain v1 -z is root-relative, unquoted and stable across user settings.
    rows = nul_git_paths('status', '--porcelain=v1', '-z',
                         '--untracked-files=all', '--no-renames', '--ignore-submodules=none')
    changed_paths = set()
    for row in rows:
        if len(row) < 4 or row[2] != ' ':
            raise RuntimeError('Unexpected Git worktree status; inspect before selecting work')
        changed_paths.add(row[3:])
    return changed_paths


def scan(remote=False):
    cfg = config()
    files = nul_git_paths('ls-tree', '-r', '--name-only', '-z', 'HEAD')
    if not files:
        raise RuntimeError('No committed files: refusing empty discovery')
    worktree_paths = worktree_changed_paths()
    occupancy = pr_areas(cfg['repository'], open_prs(cfg['repository']), cfg) if remote else {}
    areas = []
    for area, paths in cfg['areas'].items():
        selected = [f for f in files if belongs(f, paths)]
        if not selected:
            raise RuntimeError(f'Configured area {area} has no tracked files')
        receipt_path = RECEIPTS / (area + '.json')
        receipt = json.loads(receipt_path.read_text(encoding='utf-8')) if receipt_path.exists() else None
        changes, error = age_and_changes(area, paths, receipt)
        hints = todo_hints(selected)
        blocked = occupancy.get(area, [])
        worktree_count = sum(belongs(name, paths) for name in worktree_paths)
        receipt_changed = receipt_path.relative_to(ROOT).as_posix() in worktree_paths
        status = 'NEEDS_REINSPECTION' if changes is None or changes else 'REVIEWED_UNCHANGED'
        if worktree_count or receipt_changed:
            status = 'WORKTREE_REVIEW_REQUIRED'
        if blocked:
            status = 'ACTIVE_PR_CHECK_BEFORE_WORK'
        score = (100 if changes is None else min(changes, 20) * 3) + min(len(hints), 6) * 2
        areas.append({'area': area, 'status': status, 'score': score, 'files': len(selected),
                      'changes_since_review': changes, 'receipt_error': error,
                      'worktree_changes': worktree_count, 'receipt_worktree_changed': receipt_changed,
                      'active_prs': blocked, 'hints': hints})
    # A high review score never makes an occupied area available for new work.
    # Keep occupied areas visible for PR reconciliation, not fresh claims.
    if remote:
        order = {'NEEDS_REINSPECTION': 0, 'ACTIVE_PR_CHECK_BEFORE_WORK': 1,
                 'WORKTREE_REVIEW_REQUIRED': 2, 'REVIEWED_UNCHANGED': 3}
        areas.sort(key=lambda a: (order[a['status']], -a['score'], a['area']))
    else:
        areas.sort(key=lambda a: (-a['score'], a['area']))
    return {'repository': cfg['repository'], 'head': git('rev-parse', 'HEAD'),
            'mode': 'READ_ONLY_CANDIDATES_NOT_AI_TASKS', 'remote_verified': remote,
            'worktree_config_changed': CONFIG.relative_to(ROOT).as_posix() in worktree_paths,
            'areas': areas, 'warning': 'Committed review history and current worktree state are separate. TODOs are hints, not defects. A review receipt is not a test pass.'}


def task_branch_valid(branch):
    # The literal Git ref is authoritative, not an agent's naming convention.
    # main is the integration base, not an independent task branch.
    if (not isinstance(branch, str) or not branch or '\0' in branch or
            branch in ('HEAD', 'main') or branch.startswith('-')):
        return False
    result = subprocess.run(['git', '-C', str(ROOT), 'check-ref-format',
                             'refs/heads/' + branch], capture_output=True)
    if result.returncode not in (0, 1):
        raise RuntimeError('Git branch validation unavailable; refusing to infer overlap')
    return result.returncode == 0


def preflight(area, branch, issue):
    cfg = config()
    if area not in cfg['areas'] or not task_branch_valid(branch):
        raise ValueError('Unknown area or invalid independent task branch')
    repo = cfg['repository']
    remote_main = api(f'repos/{repo}/branches/main')['commit']['sha']
    local_base = git('rev-parse', 'origin/main')
    if remote_main != local_base:
        raise RuntimeError('Local base is stale; fetch/reconcile before claiming')
    # A fetch updates a shared remote-tracking ref, not each worktree or
    # existing task branch. Check the exact commits as well as the remote ref.
    worktree_head = git('rev-parse', 'HEAD')
    worktree_branch = git('symbolic-ref', '--quiet', '--short', 'HEAD', check=False)
    local_head = git('show-ref', '--verify', '--hash', f'refs/heads/{branch}', check=False)
    observed = {'remote_main': remote_main, 'worktree_head': worktree_head,
                'target_head': local_head or None, 'worktree_branch': worktree_branch or None}
    for head in dict.fromkeys([worktree_head, local_head or worktree_head]):
        ancestry = subprocess.run(['git', '-C', str(ROOT), 'merge-base',
                                   '--is-ancestor', remote_main, head], capture_output=True)
        if ancestry.returncode == 1:
            return {'result': 'BASE_REVIEW_REQUIRED', 'area': area, 'branch': branch,
                    **observed, 'reason': 'Current main is not proven to be an ancestor.',
                    'warning': 'Inspect divergence or missing history. Preserve work; for a new task use a fresh isolated branch and recheck. No automatic checkout, reset or rebase.'}
        if ancestry.returncode != 0:
            raise RuntimeError('Could not establish worktree/target ancestry; inspect Git history before claiming')
    prs = open_prs(repo)
    occupied = pr_areas(repo, prs, cfg, detail_area=area)[area]
    # A name alone is not evidence that this checkout has the observed head.
    # A missing, moved or different-worktree ref needs review.
    foreign = [pr for pr in occupied if pr['branch'] != branch or
               (pr.get('head_repository') or '').casefold() != repo.casefold() or
               not local_head or pr.get('head_sha') != local_head or
               worktree_head != local_head or worktree_branch != branch]
    if foreign:
        return {'result': 'CONFLICT_OR_REVIEW_REQUIRED', 'area': area, **observed, 'active_prs': foreign}
    if issue:
        info = api(f'repos/{repo}/issues/{issue}')
        if info.get('state') != 'open' or 'pull_request' in info:
            raise RuntimeError('Issue is not an open, independently scoped Issue')
        comments = paginated_list(f'repos/{repo}/issues/{issue}/comments', 'Issue comments', 'id')
        if any('agent-claim' in str(c.get('body', '')).lower() for c in comments):
            return {'result': 'CLAIM_HISTORY_CHECK_MANUALLY', 'area': area}
        if any(re.search(r'(?<!\d)#' + str(issue) + r'(?!\d)', str(p.get('body', '')) + ' ' + str(p.get('title', ''))) for p in prs):
            return {'result': 'CONFLICT_OR_REVIEW_REQUIRED', 'area': area, 'reason': 'open-PR-references-Issue'}
    return {'result': 'NO_CONFLICT_OBSERVED_NOT_A_LOCK', 'area': area, 'branch': branch,
            **observed, 'warning': 'Nonatomic snapshot of open PRs only. Check non-PR branches, active CI and local worktrees before writing; respect project-specific claim rules.'}


def independent_review(base):
    files = changed(base)
    check = subprocess.run(['git', '-C', str(ROOT), 'diff', '--check', f'{base}...HEAD'], capture_output=True, text=True)
    sources = [f for f in files if Path(f).suffix in SOURCE and not TEST_NAME.search(f)]
    tests = [f for f in files if TEST_NAME.search(f)]
    risk = [f for f in files if re.search(r'(auth|security|identity|vpn|socket|protocol|release|sign|secret|\.github/workflows)', f, re.I)]
    warnings = []
    if sources and not tests:
        warnings.append('Production/tool source changed without an accompanying changed test: review existing test coverage and justify scope.')
    if risk:
        warnings.append('Risk-sensitive paths touched: independently check invariants, failures, rollback, and exact-source CI evidence.')
    return {'base': base, 'head': git('rev-parse', 'HEAD'), 'changed_files': files,
            'source_changes': sources, 'test_changes': tests, 'risk_paths': risk,
            'diff_check_pass': check.returncode == 0, 'warnings': warnings,
            'boundary': 'Static independent checklist only; does not certify runtime, security, device, or release.'}


def receipt(area, evidence):
    cfg = config()
    if area not in cfg['areas'] or not evidence.strip() or len(evidence) > 400:
        raise ValueError('Existing area and bounded actual evidence required')
    if git('status', '--porcelain'):
        raise RuntimeError('Refuse review receipt with dirty worktree; commit reviewed source first')
    # Receipt is written on the current branch; submit it through the same reviewed PR.
    RECEIPTS.mkdir(parents=True, exist_ok=True)
    path = RECEIPTS / (area + '.json')
    data = {'schema': 1, 'area': area, 'commit': git('rev-parse', 'HEAD'),
            'reviewed_at': dt.datetime.now(dt.timezone.utc).isoformat(timespec='seconds'),
            'evidence': evidence.strip()}
    path.write_text(json.dumps(data, indent=2) + '\n', encoding='utf-8')
    return {'written': str(path.relative_to(ROOT)), 'receipt': data}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    cmd = parser.add_subparsers(dest='command', required=True)
    s = cmd.add_parser('scan'); s.add_argument('--remote', action='store_true'); s.add_argument('--output')
    p = cmd.add_parser('preflight'); p.add_argument('--area', required=True); p.add_argument('--branch', required=True); p.add_argument('--issue', type=int)
    v = cmd.add_parser('review'); v.add_argument('--base', default='origin/main'); v.add_argument('--output')
    a = cmd.add_parser('record'); a.add_argument('--area', required=True); a.add_argument('--evidence', required=True)
    args = parser.parse_args()
    if args.command == 'scan': result = scan(args.remote)
    elif args.command == 'preflight': result = preflight(args.area, args.branch, args.issue)
    elif args.command == 'review': result = independent_review(args.base)
    else: result = receipt(args.area, args.evidence)
    output = json.dumps(result, indent=2, ensure_ascii=False) + '\n'
    if getattr(args, 'output', None):
        Path(args.output).write_text(output, encoding='utf-8')
    print(output)
    if args.command == 'review' and not result['diff_check_pass']:
        raise SystemExit(1)
    if args.command == 'preflight' and result['result'] != 'NO_CONFLICT_OBSERVED_NOT_A_LOCK':
        raise SystemExit(2)


if __name__ == '__main__':
    try:
        main()
    except (RuntimeError, ValueError, OSError, KeyError) as exc:
        print('agent-ops: ' + str(exc), file=sys.stderr)
        raise SystemExit(2)
