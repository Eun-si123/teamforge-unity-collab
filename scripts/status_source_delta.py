#!/usr/bin/env python3
"""Read-only Git delta since the last edit of STATUS. Not runtime or field verification."""
import argparse
import json
import os
import re
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
AREAS = {
    "server": ("server/",),
    "project-peer": ("project-peer/",),
    "launcher": ("launcher/",),
    "unity-package": ("unity-package/",),
    "release-contract": ("release-contract.json", "builds/published-candidate.json"),
}
PATHS = tuple(path for values in AREAS.values() for path in values)


def git(root: Path, *args: str, preserve_output: bool = False) -> str:
    result = subprocess.run(["git", *args], cwd=root, capture_output=True, timeout=15, check=True)
    output = os.fsdecode(result.stdout)
    return output if preserve_output else output.strip()


def is_ancestor(root: Path, ancestor: str, descendant: str) -> bool:
    result = subprocess.run(
        ["git", "merge-base", "--is-ancestor", ancestor, descendant],
        cwd=root, capture_output=True, timeout=15,
    )
    if result.returncode not in (0, 1):
        result.check_returncode()
    return result.returncode == 0


def require_known_status_history(root: Path, status_commit: str, head: str) -> None:
    if git(root, "rev-parse", "--is-shallow-repository") != "true":
        return

    # Git treats shallow commits as root commits. A boundary can therefore
    # appear to have edited STATUS even when the actual edit is much older.
    # A boundary on another merged branch can also hide source commits in the
    # requested range. Require evidence that every reachable boundary lies
    # strictly before the selected STATUS commit; unrelated branches do not
    # affect this checkout. No full-history fetch is necessary when the
    # available graph already proves the entire STATUS..HEAD interval.
    shallow_path = Path(git(root, "rev-parse", "--git-path", "shallow"))
    if not shallow_path.is_absolute():
        shallow_path = root / shallow_path
    boundaries = shallow_path.read_text(encoding="ascii").splitlines()
    if not boundaries or any(not re.fullmatch(r"[0-9a-f]{40}", commit) for commit in boundaries):
        raise ValueError("Shallow Git history has unknown boundaries; source freshness is UNKNOWN.")
    reachable_boundary = False
    for boundary in boundaries:
        if not is_ancestor(root, boundary, head):
            continue
        reachable_boundary = True
        if boundary == status_commit or not is_ancestor(root, boundary, status_commit):
            raise ValueError(
                "Shallow Git history does not prove the last STATUS edit or all later source commits; "
                "source freshness is UNKNOWN. Deepen the current branch history "
                "(git fetch --deepen=100 origin) and retry; do not mark source as current."
            )

    # A shallow boundary before STATUS can still hide an ancestor of STATUS
    # that is visible from a later merge's other parent. Such a commit appears
    # in STATUS..HEAD even though it was already in the full STATUS history.
    # Only trust a shallow graph if the entire observed range is descended
    # from STATUS. Unrelated shallow boundaries were ignored above.
    if reachable_boundary:
        interval = status_commit + ".." + head
        all_commits = git(root, "rev-list", "--count", interval)
        descendants = git(root, "rev-list", "--ancestry-path", "--count", interval)
        if all_commits != descendants:
            raise ValueError(
                "Shallow Git merge history does not prove all ancestors of the last STATUS edit; "
                "source freshness is UNKNOWN. Deepen the current branch history "
                "(git fetch --deepen=100 origin) and retry; do not mark source as current."
            )


def report(root: Path) -> dict:
    try:
        status_line = git(root, "log", "-1", "--format=%H%x09%cI", "--", "docs/STATUS.md")
    except subprocess.CalledProcessError as e:
        raise ValueError("No tracked docs/STATUS.md revision; source freshness is unknown.") from e
    match = re.fullmatch(r"([0-9a-f]{40})\t([^\s]+)", status_line)
    if not match:
        raise ValueError("No tracked docs/STATUS.md revision; source freshness is unknown.")
    status_commit, edited_at = match.groups()
    head = git(root, "rev-parse", "HEAD")
    git(root, "merge-base", "--is-ancestor", status_commit, head)
    require_known_status_history(root, status_commit, head)
    # NUL-delimited output preserves non-ASCII/whitespace paths. A move counts
    # both changed paths so a cross-area move is not hidden from the old area.
    changed = git(root, "diff", "--name-only", "-z", "--no-renames", status_commit, head, "--", *PATHS,
                  preserve_output=True)
    files = changed.removesuffix("\0").split("\0") if changed else []
    by_area = {
        area: sum(any(f == path or f.startswith(path) for path in paths) for f in files)
        for area, paths in AREAS.items()
    }
    commits = int(git(root, "rev-list", "--count", status_commit + ".." + head, "--", *PATHS))
    return {
        "head": head,
        "statusCommit": status_commit,
        "statusEditedAt": edited_at,
        "sourceCommits": commits,
        "changedFiles": len(files),
        "byArea": by_area,
        "state": "SOURCE_ADVANCED" if commits else "NO_TRACKED_SOURCE_COMMITS",
    }


def markdown(data: dict) -> str:
    area_text = " / ".join(name + ": " + str(n) for name, n in data["byArea"].items())
    note = (
        "Inspect current source, tests, PRs and CI before claiming new functionality. "
        "Dated release and physical two-PC evidence never advance automatically."
        if data["sourceCommits"]
        else "No tracked source commits followed this STATUS edit. "
             "This does not verify runtime behavior, release readiness or physical tests."
    )
    return "\n".join([
        "## TeamForge source changes since the last STATUS edit",
        "",
        "- Checkout HEAD: " + data["head"],
        "- Last STATUS edit: " + data["statusCommit"] + " (" + data["statusEditedAt"] + ")",
        "- Source commits since STATUS edit: **" + str(data["sourceCommits"]) + "**",
        "- Changed tracked paths (net): **" + str(data["changedFiles"]) + "**",
        "- Areas: " + area_text,
        "- Classification: **" + data["state"] + "**",
        "",
        note,
        "",
        "Read-only Git history signal, NOT Unity/Windows/field validation and NOT automatic document approval.",
        "",
    ])


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--repo-root", type=Path, default=ROOT)
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--summary", action="store_true")
    args = parser.parse_args()
    try:
        data = report(args.repo_root.resolve())
    except (subprocess.CalledProcessError, subprocess.TimeoutExpired, ValueError, OSError) as e:
        print("Unable to determine source/status delta (unknown, not current): " + str(e), file=__import__("sys").stderr)
        return 1
    text = json.dumps(data, indent=2) if args.json else markdown(data)
    print(text)
    if args.summary and os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as f:
            f.write(markdown(data) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
