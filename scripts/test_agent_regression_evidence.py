"""Evidence runner negative controls: failures and missing tools cannot become success."""
import json
from pathlib import Path
from subprocess import CompletedProcess
import sys
import subprocess
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from agent_feature_map import MAP, validate
from agent_regression_evidence import build_receipt, checkout_matches, resolve_commit, run_one, select_report, selected_tests


class AgentRegressionEvidenceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.features = validate(json.loads(MAP.read_text()))

    def test_source_change_selects_exact_known_tests(self):
        paths = selected_tests(self.features, ["server/src/session-authority.mjs"])
        self.assertIn("server/test/session-authority.test.mjs", paths)
        self.assertNotIn("project-peer/test/direct-transfer.test.mjs", paths)

    def test_changed_test_alone_does_not_reclassify_source(self):
        row = select_report(self.features, ["server/test/session-authority.test.mjs"])
        self.assertEqual(row["regressions"], [])
        self.assertEqual(row["execution"], "not-run")

    def test_missing_or_unmapped_changes_cannot_fabricate_pass(self):
        receipt = build_receipt(self.features, ["server/src/unknown.mjs"],
                                runner=lambda x: self.fail("should not run"),
                                state=lambda: ("a"*40, True))
        self.assertEqual(receipt["status"], "not-applicable")
        self.assertEqual(receipt["fieldEvidence"], "not-run")
        self.assertEqual(receipt["tests"], [])

    def test_editor_regression_is_advisory_not_an_attempted_node_test(self):
        source = "unity-package/com.eunsung.teamforge/Editor/UX/TeamForgeBaselineFingerprint.cs"
        regression = "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeGuestHandoffRecoveryTests.cs"
        receipt = build_receipt(self.features, [source],
                                runner=lambda _: self.fail("Node must not run an Editor test"),
                                state=lambda: ("a"*40, True))
        self.assertEqual(receipt["status"], "not-applicable")
        self.assertEqual(receipt["advisoryRegressions"], [regression])
        self.assertEqual(receipt["tests"], [])
        self.assertEqual(receipt["fieldEvidence"], "not-run")

    def test_mixed_regression_selection_runs_node_only_and_retains_unrun_editor_evidence(self):
        node_source = "server/src/session-authority.mjs"
        editor_source = "unity-package/com.eunsung.teamforge/Editor/UX/TeamForgeBaselineFingerprint.cs"
        regression = "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeGuestHandoffRecoveryTests.cs"
        invoked = []
        def runner(path):
            invoked.append(path)
            return {"testFile": path, "status": "passed"}
        receipt = build_receipt(self.features, [node_source, editor_source],
                                runner=runner, state=lambda: ("a"*40, True))
        self.assertIn("server/test/session-authority.test.mjs", invoked)
        self.assertNotIn(regression, invoked)
        self.assertEqual(receipt["status"], "passed")
        self.assertEqual(receipt["advisoryRegressions"], [regression])
        self.assertEqual(receipt["advisoryExecution"], "not-run")

    def test_real_exit_code_is_required(self):
        def fake_runner(argv, **kwargs):
            return CompletedProcess(argv, 19, stdout=b"FAIL test fixture", stderr=b"failed")
        row = run_one("server/test/session-authority.test.mjs", executor=fake_runner)
        self.assertEqual(row["status"], "failed")
        self.assertEqual(row["exitCode"], 19)
        self.assertNotEqual(row["stdoutSha256"], "")
        self.assertNotIn("FAIL test fixture", str(row))
        self.assertNotIn("failed", row.get("stderrTail", ""))

    def test_zero_exit_without_a_valid_summary_cannot_claim_pass(self):
        row = run_one("example.test.mjs", executor=lambda argv, **kw:
                      CompletedProcess(argv, 0, stdout=b"", stderr=b""))
        self.assertEqual(row["failureKind"], "invalid-test-summary")
        self.assertEqual(row["status"], "failed")

    def test_actual_node_reports_pass_skip_todo_and_zero_observed_cases(self):
        from shutil import which
        node = which("node")
        if not node or int(subprocess.check_output([node, "-p", "process.versions.node.split('.')[0]"])) < 22:
            self.skipTest("Node 22 or later is required for the test event fixture")
        introductions = {
            "skip": 'test.skip("skip", () => {});',
            "todo": 'test.todo("todo");',
            "pass": 'test("pass", () => {}); test.skip("skip", () => {});',
            "not-a-test": 'console.log("sample");',
        }
        with tempfile.TemporaryDirectory() as folder:
            for name, body in introductions.items():
                with self.subTest(name=name):
                    target = Path(folder) / (name + ".test.mjs")
                    target.write_text('import test from "node:test";' + body)
                    row = run_one(str(target))
                    self.assertEqual(row["exitCode"], 0)
                    if name in ("skip", "todo"):
                        self.assertEqual(row["failureKind"], "no-passing-tests")
                        self.assertEqual(row["counts"]["passed"], 0)
                    elif name == "pass":
                        self.assertEqual(row["status"], "passed")
                        self.assertEqual(row["counts"]["passed"], 1)
                        self.assertEqual(row["counts"]["skipped"], 1)
                    else:
                        # Node emits a file-level success for a module without tests.
                        self.assertEqual(row["failureKind"], "no-passing-tests")

    def test_actual_nonzero_node_preserves_observed_case_counts(self):
        from shutil import which
        node = which("node")
        if not node or int(subprocess.check_output([node, "-p", "process.versions.node.split('.')[0]"])) < 22:
            self.skipTest("Node 22 or later is required for the test event fixture")
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder) / "mixed.test.mjs"
            target.write_text(
                'import test from "node:test";'
                'test("passed", () => {});'
                'test("failed", () => { throw new Error("private fixture detail"); });'
                'test.skip("skipped", () => {});'
            )
            row = run_one(str(target))
        self.assertEqual(row["status"], "failed")
        self.assertEqual(row["failureKind"], "nonzero-exit")
        self.assertNotEqual(row["exitCode"], 0)
        self.assertEqual(row["counts"], {"passed": 1, "failed": 1, "cancelled": 0, "skipped": 1, "todo": 0})
        self.assertNotIn("private fixture detail", str(row))

    def test_nonzero_exit_keeps_failure_when_summary_is_absent(self):
        row = run_one("example.test.mjs", executor=lambda argv, **kw:
                      CompletedProcess(argv, 1, stdout=b"", stderr=b""))
        self.assertEqual(row["failureKind"], "nonzero-exit")
        self.assertNotIn("counts", row)

    def test_exit_code_precedes_counts_and_conflicting_success_stays_invalid(self):
        summary = dict(passed=1, failed=0, cancelled=0, skipped=0, todo=0)
        row = run_one("example.test.mjs", executor=lambda argv, **kw:
                      CompletedProcess(argv, -15, stdout=json.dumps(summary).encode(), stderr=b""))
        self.assertEqual(row["failureKind"], "signal-termination")
        self.assertEqual(row["status"], "failed")
        self.assertEqual(row["counts"], summary)

        summary["cancelled"] = 1
        row = run_one("example.test.mjs", executor=lambda argv, **kw:
                      CompletedProcess(argv, 0, stdout=json.dumps(summary).encode(), stderr=b""))
        self.assertEqual(row["failureKind"], "invalid-test-summary")
        self.assertEqual(row["status"], "failed")
        self.assertNotIn("counts", row)

    def test_missing_executable_does_not_claim_pass(self):
        def missing(argv, **kwargs):
            raise FileNotFoundError("node")
        row = run_one("server/test/session-authority.test.mjs", executor=missing)
        self.assertEqual(row["status"], "failed")
        self.assertEqual(row["error"], "FileNotFoundError")

    def test_host_suite_budget_is_exact_bounded_and_override_is_respected(self):
        host = "project-peer/test/host-orchestrator.test.mjs"
        calls = []
        def completed(argv, **kwargs):
            calls.append(kwargs["timeout"])
            counts = dict(passed=1, failed=0, cancelled=0, skipped=0, todo=0)
            return CompletedProcess(argv, 0, stdout=json.dumps(counts).encode(), stderr=b"")
        for path, override, expected in [(host, None, 240), (host, 1, 1),
                ("server/test/session-authority.test.mjs", None, 120),
                ("another/" + host, None, 120)]:
            row = run_one(path, timeout=override, executor=completed)
            self.assertEqual(row["status"], "passed")
            self.assertEqual(row["timeoutSeconds"], expected)
        self.assertEqual(calls, [240, 1, 120, 120])
        def expired(argv, **kwargs):
            raise subprocess.TimeoutExpired(argv, kwargs["timeout"])
        row = run_one(host, executor=expired)
        self.assertEqual(row["status"], "failed")
        self.assertEqual(row["failureKind"], "timeout")
        self.assertEqual(row["timeoutSeconds"], 240)

    def test_timeout_does_not_claim_pass(self):
        from subprocess import TimeoutExpired
        def timeout(argv, **kwargs):
            raise TimeoutExpired(argv, 1)
        row = run_one("server/test/session-authority.test.mjs", executor=timeout)
        self.assertEqual(row["status"], "failed")
        self.assertEqual(row["error"], "timeout")

    def test_success_requires_all_selected_tests_passing(self):
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=lambda x: {"testFile": x, "status": "passed"},
                                state=lambda: ("a"*40, True))
        self.assertEqual(receipt["status"], "passed")
        self.assertEqual(receipt["sourceCommit"], "a"*40)
        self.assertEqual(receipt["fieldEvidence"], "not-run")

    def test_a_single_failed_test_blocks_success(self):
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=lambda x: {"testFile": x, "status": "failed"},
                                state=lambda: ("b"*40, True))
        self.assertEqual(receipt["status"], "failed")

    def test_checkout_changes_during_execution_invalidate_receipt(self):
        states = iter([("a"*40, True), ("b"*40, True)])
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=lambda x: {"testFile": x, "status": "passed"},
                                state=lambda: next(states))
        self.assertEqual(receipt["status"], "incomplete")
        self.assertEqual(receipt["sourceCommitAfter"], "b"*40)

    def test_tracked_change_during_execution_invalidates_receipt(self):
        states = iter([("a"*40, True), ("a"*40, False)])
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=lambda x: {"testFile": x, "status": "passed"},
                                state=lambda: next(states))
        self.assertEqual(receipt["status"], "incomplete")
        self.assertFalse(receipt["trackedClean"])

    def test_unrelated_checkout_never_runs_selected_tests(self):
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=lambda x: self.fail("wrong checkout must not execute"),
                                state=lambda: ("c"*40, True),
                                source_matches=lambda commit: False)
        self.assertEqual(receipt["status"], "incomplete")
        self.assertFalse(receipt["checkoutMatchesSelection"])
        self.assertEqual(receipt["tests"], [])

    def test_workflow_pins_checkout_to_the_commit_it_uses_for_pr_selection(self):
        workflow = (Path(__file__).resolve().parents[1] / ".github/workflows/agent-feature-contract.yml").read_text()
        self.assertIn("ref: ${{ github.event.pull_request.head.sha || github.sha }}", workflow)

    def test_real_git_checkout_accepts_head_or_exact_pr_merge(self):
        with tempfile.TemporaryDirectory() as tmp:
            def git(*args):
                return subprocess.check_output(
                    ["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                     "-c", "commit.gpgsign=false", *args], cwd=tmp,
                    text=True, stderr=subprocess.DEVNULL).strip()
            git("init", "-b", "main")
            git("commit", "--allow-empty", "-m", "base")
            base = resolve_commit("HEAD", tmp)
            git("switch", "-c", "feature")
            git("commit", "--allow-empty", "-m", "feature")
            head = resolve_commit("HEAD", tmp)
            git("switch", "main")
            git("commit", "--allow-empty", "-m", "base advances")
            updated_base = resolve_commit("HEAD", tmp)
            git("merge", "--no-ff", "feature", "-m", "PR merge")
            merge = resolve_commit("HEAD", tmp)
            # After a queued PR's base advances, the immutable PR head is
            # still valid for the original event; the newer merge is not.
            git("switch", "--detach", head)
            self.assertTrue(checkout_matches(base, head, resolve_commit("HEAD", tmp), tmp))
            self.assertTrue(checkout_matches(updated_base, head, head, tmp))
            self.assertTrue(checkout_matches(updated_base, head, merge, tmp))
            self.assertFalse(checkout_matches(base, head, merge, tmp))
            self.assertFalse(checkout_matches(updated_base, head, updated_base, tmp))
            self.assertFalse(checkout_matches(head, updated_base, merge, tmp))

    def test_interruption_preserves_completed_tests_but_never_pass(self):
        snapshots = []
        def run(path):
            if snapshots[-1]["tests"]:
                raise KeyboardInterrupt()
            return {"testFile": path, "status": "passed"}
        with self.assertRaises(KeyboardInterrupt):
            build_receipt(self.features, ["server/src/session-authority.mjs"],
                          runner=run, state=lambda: ("a"*40, True),
                          checkpoint=lambda row: snapshots.append(json.loads(json.dumps(row))))
        self.assertEqual(len(snapshots), 2)
        self.assertEqual(snapshots[0]["tests"], [])
        self.assertEqual(len(snapshots[-1]["tests"]), 1)
        self.assertEqual(len(snapshots[-1]["pendingTests"]), 1)
        self.assertEqual(snapshots[-1]["status"], "incomplete")
        self.assertEqual(snapshots[-1]["fieldEvidence"], "not-run")

    def test_checkpoint_does_not_reuse_old_pass_after_failure(self):
        snapshots = []
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=lambda x: {"testFile": x, "status": "failed"},
                                state=lambda: ("a"*40, True),
                                checkpoint=lambda row: snapshots.append(json.loads(json.dumps(row))))
        self.assertTrue(all(r["status"] == "incomplete" for r in snapshots))
        self.assertEqual(receipt["status"], "failed")
        self.assertEqual(receipt["pendingTests"], [])

    def test_failure_categories_preserve_observed_cause(self):
        for code, expected in [(1, "nonzero-exit"), (19, "nonzero-exit"),
                               (-9, "signal-termination")]:
            with self.subTest(code=code):
                row = run_one("test.mjs", executor=lambda argv, **kw:
                              CompletedProcess(argv, code, stdout=b"", stderr=b""))
                self.assertEqual(row["failureKind"], expected)
                self.assertEqual(row["status"], "failed")
                self.assertTrue(row["recoveryHint"])
        for error, expected in [(subprocess.TimeoutExpired(["node"], 1), "timeout"),
                                (FileNotFoundError("node"), "launch-unavailable"),
                                (PermissionError("node"), "launch-unavailable"),
                                (OSError("other"), "launch-error")]:
            def fail(*args, **kwargs):
                raise error
            with self.subTest(error=type(error).__name__):
                row = run_one("test.mjs", executor=fail)
                self.assertEqual(row["failureKind"], expected)
                self.assertEqual(row["status"], "failed")
                self.assertTrue(row["recoveryHint"])

    def test_common_launch_failure_leaves_other_tests_pending(self):
        calls = []
        def missing(path):
            calls.append(path)
            return {"testFile": path, "status": "failed",
                    "failureKind": "launch-unavailable"}
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=missing, state=lambda: ("a"*40, True))
        self.assertEqual(len(calls), 1)
        self.assertEqual(len(receipt["pendingTests"]), 1)
        self.assertEqual(receipt["status"], "failed")
        self.assertEqual(receipt["haltReason"], "launch-unavailable")

    def test_source_drift_stops_remaining_execution(self):
        calls = []
        states = iter([("a"*40, True), ("b"*40, True)])
        def run(path):
            calls.append(path)
            return {"testFile": path, "status": "passed"}
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=run, state=lambda: next(states))
        self.assertEqual(len(calls), 1)
        self.assertEqual(len(receipt["pendingTests"]), 1)
        self.assertEqual(receipt["status"], "incomplete")
        self.assertEqual(receipt["haltReason"], "source-changed")

    def test_timeout_does_not_prevent_independent_test(self):
        calls = []
        def run(path):
            calls.append(path)
            return {"testFile": path, "status": "failed" if len(calls)==1 else "passed",
                    "failureKind": "timeout" if len(calls)==1 else None}
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=run, state=lambda: ("a"*40, True))
        self.assertEqual(len(calls), 2)
        self.assertEqual(receipt["pendingTests"], [])
        self.assertEqual(receipt["status"], "failed")
        self.assertIsNone(receipt["haltReason"])

    def test_dirty_tree_cannot_claim_commit_bound_evidence(self):
        receipt = build_receipt(self.features, ["server/src/session-authority.mjs"],
                                runner=lambda x: {"testFile": x, "status": "passed"},
                                state=lambda: ("c"*40, False))
        self.assertEqual(receipt["status"], "incomplete")
        self.assertFalse(receipt["trackedClean"])


if __name__ == "__main__":
    unittest.main()
