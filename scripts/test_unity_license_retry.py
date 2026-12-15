"""No network or Actions writes: exercise the controller with fake API data."""
import copy
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("retry", Path(__file__).with_name("unity-license-retry.py"))
retry = importlib.util.module_from_spec(spec)
spec.loader.exec_module(retry)

REPO = "fixture-owner/fixture-repo"
SHA = "a" * 40
SEAT_LOG = "\n".join([
    retry.RUNNER, "##[endgroup]", "##[group]Unity test",
    "Requesting activation (personal license via Unity account)",
    "No license activation found for this computer. (UnityEntitlementLicense.xml)",
    retry.ERRORS[0], retry.ERRORS[1], "##[endgroup]", retry.ERRORS[2],
    "##[group]Run actions/upload-artifact@fixture", "##[endgroup]",
])


def step(name, conclusion):
    return {"name": name, "status": "completed", "conclusion": conclusion}


def job(job_id=7, name="Unity Realtime Authority E2E", failed_step="Run Unity EditMode tests"):
    return {"id": job_id, "name": name, "status": "completed", "conclusion": "failure",
            "steps": [step("Checkout", "success"), step(failed_step, "failure"),
                      step("Verify actual evidence", "skipped"), step("Cleanup", "success")]}


class ApiCaptureTests(unittest.TestCase):
    def test_allow_escapes_only_for_raw_job_logs_captured_in_a_file(self):
        log_path = f"repos/{REPO}/actions/jobs/7/logs"
        run_path = f"repos/{REPO}/actions/runs/42"
        post_path = run_path + "/rerun-failed-jobs"
        colored = "payload \x1b[36mline\x1b[0m"

        def fake_run(args, *, stdout, stderr, timeout, check):
            self.assertEqual(stderr, retry.subprocess.DEVNULL)
            self.assertEqual(timeout, 60)
            self.assertFalse(check)
            if args[-1] == log_path and args[3] == "GET":
                self.assertIn("--allow-escape-sequences", args)
                stdout.write(colored.encode("utf-8"))
            else:
                self.assertNotIn("--allow-escape-sequences", args)
                stdout.write(b'{"id":42}')
            return retry.subprocess.CompletedProcess(args, 0)

        with patch.object(retry.subprocess, "run", side_effect=fake_run) as runner:
            self.assertEqual(retry.api(log_path, raw=True), colored)
            self.assertEqual(retry.api(run_path), {"id": 42})
            self.assertEqual(retry.api(run_path, raw=True), '{"id":42}')
            self.assertIsNone(retry.api(post_path, post=True))
            self.assertEqual(runner.call_count, 4)


class ControllerTests(unittest.TestCase):
    def setUp(self):
        self.run = {"id": 42, "name": "Unity Tests", "path": retry.WORKFLOW, "event": "pull_request",
                    "status": "completed", "conclusion": "failure", "run_attempt": 1,
                    "repository": {"full_name": REPO}, "head_repository": {"full_name": REPO},
                    "head_branch": "agent/fix", "head_sha": SHA}
        self.event = {"workflow_run": {"id": 42, "run_attempt": 1, "head_sha": SHA}}
        self.jobs = [job(), {"id": 8, "name": "Realtime Authority Chaos E2E",
                             "status": "completed", "conclusion": "success"}]
        self.logs = {7: SEAT_LOG}
        self.count = None
        self.ref_sha = SHA
        self.changed_run = None
        self.changed_ref = None
        self.run_reads = 0
        self.ref_reads = 0
        self.posts = []
        self.log_reads = []

    def api(self, path, *, post=False, raw=False):
        prefix = f"repos/{REPO}"
        if post:
            self.assertEqual(path, prefix + "/actions/runs/42/rerun-failed-jobs")
            self.posts.append(path)
            return None
        if path == prefix + "/actions/runs/42":
            self.run_reads += 1
            return copy.deepcopy(self.changed_run if self.run_reads > 1 and self.changed_run else self.run)
        if path == prefix + "/git/ref/heads/agent/fix":
            self.ref_reads += 1
            return {"object": {"sha": self.changed_ref if self.ref_reads > 1 and self.changed_ref else self.ref_sha}}
        if path == prefix + "/actions/runs/42/attempts/1/jobs?per_page=100":
            return {"total_count": self.count if self.count is not None else len(self.jobs),
                    "jobs": copy.deepcopy(self.jobs)}
        if raw:
            job_id = int(path.split("/")[-2])
            self.log_reads.append(job_id)
            return self.logs[job_id]
        self.fail("unexpected API call")

    def decide(self, expected=False):
        message = retry.retry(self.event, REPO, self.api)
        self.assertEqual(len(self.posts), int(expected), message)
        self.assertTrue(message.startswith("requested" if expected else "skip"), message)

    def test_exact_seat_denial(self):
        self.decide(True)
        self.assertEqual(self.log_reads, [7])

    def test_two_license_jobs_one_request(self):
        self.jobs.append(job(9, "Unity Lock Contention E2E (6000.3.28f1)", "Run Unity lock contention tests"))
        self.logs[9] = SEAT_LOG
        self.decide(True)
        self.assertEqual(self.log_reads, [7, 9])

    def test_clone_failure_uses_final_gameci_invocation(self):
        self.jobs[0] = job(failed_step="Open clone in a separate sequential Editor")
        self.logs[7] = retry.RUNNER + "\ntest-case result=Passed\n" + SEAT_LOG
        self.decide(True)

    def test_assertion_failure_not_retried(self):
        self.logs[7] = retry.RUNNER + "\nAssertionException\n" + retry.ERRORS[2]
        self.decide()

    def test_compile_failure_not_retried(self):
        self.logs[7] = SEAT_LOG.replace(retry.ERRORS[0], "##[error]error CS1234")
        self.decide()

    def test_mixed_error_in_same_step(self):
        self.logs[7] = SEAT_LOG.replace(retry.ERRORS[2], "##[error]unexpected error\n" + retry.ERRORS[2])
        self.decide()

    def test_prior_seat_denial_not_used_for_later_failure(self):
        self.logs[7] = SEAT_LOG + "\n" + retry.RUNNER + "\n" + retry.ERRORS[2]
        self.decide()

    def test_missing_activation_signature(self):
        self.logs[7] = SEAT_LOG.replace("Requesting activation", "Missing activation")
        self.decide()

    def test_nunit_evidence_failure(self):
        self.jobs[0] = job(failed_step="Verify actual WP6 EditMode NUnit execution evidence")
        self.decide()
        self.assertEqual(self.log_reads, [])

    def test_cleanup_failure_not_retried(self):
        self.jobs[0]["steps"].append(step("Cleanup", "failure"))
        self.decide()

    def test_mixed_nonunity_job_failure(self):
        self.jobs[1]["conclusion"] = "failure"
        self.decide()
        self.assertEqual(self.log_reads, [])

    def test_mixed_unity_failure(self):
        self.jobs.append(job(9, "Unity Lock Contention E2E", "Run Unity lock contention tests"))
        self.logs[9] = "ordinary test failure"
        self.decide()

    def test_second_attempt_not_retried(self):
        self.run["run_attempt"] = 2
        self.decide()

    def test_fork_run_not_retried(self):
        self.run["head_repository"]["full_name"] = "fork/fixture-repo"
        self.decide()

    def test_unexpected_workflow_not_retried(self):
        self.run["path"] = ".github/workflows/unrelated.yml"
        self.decide()

    def test_cancelled_job_not_retried(self):
        self.jobs[1]["conclusion"] = "cancelled"
        self.decide()

    def test_incomplete_job_list_not_retried(self):
        self.count = 101
        self.decide()

    def test_stale_head_not_retried(self):
        self.ref_sha = "b" * 40
        self.decide()

    def test_manual_retry_race(self):
        self.changed_run = {**self.run, "run_attempt": 2, "status": "in_progress"}
        self.decide()

    def test_new_push_during_inspection(self):
        self.changed_ref = "b" * 40
        self.decide()

    def test_duplicate_job_id_not_retried(self):
        self.jobs.append(copy.deepcopy(self.jobs[0]))
        self.decide()

    def test_unavailable_log_fails_closed(self):
        del self.logs[7]
        with self.assertRaises(KeyError):
            retry.retry(self.event, REPO, self.api)
        self.assertEqual(self.posts, [])

    def test_timestamped_realistic_log(self):
        self.logs[7] = "\n".join("2026-11-30T12:14:50.7657992Z " + line for line in SEAT_LOG.splitlines())
        self.decide(True)


if __name__ == "__main__":
    unittest.main()
