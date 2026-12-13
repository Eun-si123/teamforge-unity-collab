"""Classify completed Unity CI failures and retry only seat-denial attempts."""
import json
import os
import re
import subprocess
import sys
import tempfile
from urllib.parse import quote

WORKFLOW = ".github/workflows/unity-tests.yml"
RUNNER = "##[group]Run game-ci/unity-test-runner@32e57712352b500e17974b245a6dce9e11a73213"
ERRORS = [
    "##[error] Unity processed the activation request but assigned no seat.",
    "##[error] Unity reports no Personal license activation for this editor on this account.",
    "##[error]Test run failed with exit code 1",
]
SUFFIXES = ("", " (6000.3.28f1)", " (6000.6.8f1 experimental)")
STEPS = {
    **{"Unity Realtime Authority E2E" + s: {"Run Unity EditMode tests"} for s in SUFFIXES},
    **{"Unity Lock Contention E2E" + s: {"Run Unity lock contention tests"} for s in SUFFIXES},
}
STEPS["Unity Realtime Authority E2E"].add("Open clone in a separate sequential Editor")
MAX_LOG_BYTES = 32 * 1024 * 1024


def eligible_run(run, repo):
    return (
        run.get("name") == "Unity Tests" and run.get("path") == WORKFLOW
        and run.get("event") in ("pull_request", "push", "workflow_dispatch")
        and run.get("status") == "completed" and run.get("conclusion") == "failure"
        and run.get("run_attempt") == 1
        and (run.get("repository") or {}).get("full_name") == repo
        and (run.get("head_repository") or {}).get("full_name") == repo
        and type(run.get("id")) is int and run["id"] > 0
        and isinstance(run.get("head_branch"), str) and bool(run["head_branch"])
        and isinstance(run.get("head_sha"), str)
        and re.fullmatch(r"[0-9a-f]{40}", run["head_sha"]) is not None
    )


def eligible_job(job):
    steps = job.get("steps")
    if (job.get("status") != "completed" or job.get("conclusion") != "failure"
            or job.get("name") not in STEPS or not isinstance(steps, list) or not steps
            or type(job.get("id")) is not int or job["id"] <= 0):
        return False
    if any(s.get("status") != "completed" or s.get("conclusion")
           not in ("success", "failure", "skipped") for s in steps):
        return False
    failures = [s["name"] for s in steps if s.get("conclusion") == "failure"]
    return len(failures) == 1 and failures[0] in STEPS[job["name"]]


def seat_denial(log):
    # The final GameCI invocation is the failing one. Earlier successful
    # primary tests must not be confused with a failed clone activation.
    lines = [re.sub(r"^\d{4}-\d\d-\d\dT\S+Z ", "", line)
             for line in log.splitlines()]
    starts = [i for i, line in enumerate(lines) if line == RUNNER]
    if not starts:
        return False
    section = lines[starts[-1]:]
    end = next((i for i, line in enumerate(section[1:], 1)
                if line.startswith("##[group]Run ")), len(section))
    section = section[:end]
    errors = [line for line in section if line.startswith("##[error]")]
    if errors != ERRORS:
        return False
    activation = "Requesting activation (personal license via Unity account)"
    missing = "No license activation found for this computer. (UnityEntitlementLicense.xml)"
    try:
        return (section.index(activation) < section.index(missing)
                < section.index(ERRORS[0]) < section.index(ERRORS[1])
                < section.index(ERRORS[2])
                and not any(re.search(r"(?i)(?:test-case|test run summary|test results:|error CS\d{4}|AssertionException)", line)
                            for line in section))
    except ValueError:
        return False


def api(path, *, post=False, raw=False):
    # Never print remote log content or interpolate it into shell commands.
    args = ["gh", "api", "--method", "POST" if post else "GET"]
    # GitHub's raw job logs include colored step commands. Let gh write
    # those bytes to the private file only; never forward them to a terminal.
    if raw and not post and re.fullmatch(
            r"repos/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/actions/jobs/[1-9][0-9]*/logs", path):
        args.append("--allow-escape-sequences")
    args.append(path)
    with tempfile.TemporaryFile() as output:
        result = subprocess.run(args, stdout=output, stderr=subprocess.DEVNULL,
                                timeout=60, check=False)
        if result.returncode != 0 or output.tell() > MAX_LOG_BYTES:
            raise RuntimeError("GitHub API request failed or response exceeded limit")
        if post:
            return None
        output.seek(0)
        data = output.read(MAX_LOG_BYTES + 1).decode("utf-8", errors="strict")
    return data if raw else json.loads(data)


def retry(event, repo, request=api):
    run_id = event.get("workflow_run", {}).get("id")
    if type(run_id) is not int or run_id <= 0:
        return "skip: invalid event run ID"
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repo):
        raise ValueError("invalid repository identity")
    prefix = f"repos/{repo}"
    run_path = f"{prefix}/actions/runs/{run_id}"
    run = request(run_path)
    if not eligible_run(run, repo) or run["id"] != run_id:
        return "skip: not a first-attempt same-repository Unity failure"
    if (event["workflow_run"].get("run_attempt") != 1
            or event["workflow_run"].get("head_sha") != run["head_sha"]):
        return "skip: stale or repeated completion event"
    # Don't restart an outdated branch/PR head after a newer push.
    ref = request(f"{prefix}/git/ref/heads/{quote(run['head_branch'], safe='/')}")
    if (ref.get("object") or {}).get("sha") != run["head_sha"]:
        return "skip: source branch advanced"
    page = request(f"{run_path}/attempts/1/jobs?per_page=100")
    jobs = page.get("jobs")
    if not isinstance(jobs, list) or page.get("total_count") != len(jobs) or not jobs:
        return "skip: incomplete job list"
    if any(j.get("status") != "completed" or j.get("conclusion")
           not in ("success", "failure", "skipped") for j in jobs):
        return "skip: cancelled, unfinished or unknown job"
    failed = [j for j in jobs if j["conclusion"] == "failure"]
    if not failed or not all(eligible_job(j) for j in failed):
        return "skip: mixed or non-Unity failure"
    if len({j["id"] for j in jobs}) != len(jobs):
        return "skip: duplicate job identity"
    for job in failed:
        if not seat_denial(request(f"{prefix}/actions/jobs/{job['id']}/logs", raw=True)):
            return "skip: failure is not the exact seat-denial signature"
    # Check again to avoid duplicating a manual or another automatic retry.
    latest = request(run_path)
    if (not eligible_run(latest, repo) or latest["id"] != run_id
            or latest["head_sha"] != run["head_sha"] or latest["head_branch"] != run["head_branch"]):
        return "skip: run changed during inspection"
    latest_ref = request(f"{prefix}/git/ref/heads/{quote(run['head_branch'], safe='/')}")
    if (latest_ref.get("object") or {}).get("sha") != run["head_sha"]:
        return "skip: source branch advanced during inspection"
    # One request handles multiple exclusively license-failed jobs atomically.
    # GitHub retains successful jobs, original source and test contracts.
    request(f"{run_path}/rerun-failed-jobs", post=True)
    return f"requested one retry for {len(failed)} license-failed Unity job(s)"


if __name__ == "__main__":
    try:
        with open(os.environ["GITHUB_EVENT_PATH"], encoding="utf-8") as file:
            event = json.load(file)
        print(retry(event, os.environ["GITHUB_REPOSITORY"]))
    except (OSError, ValueError, RuntimeError, KeyError, TypeError, subprocess.SubprocessError):
        # Avoid exposing API/log contents or credentials in exception messages.
        print("Unity license retry inspection failed closed.", file=sys.stderr)
        sys.exit(1)
