"""Source-independent positive and negative controls for cross-agent feature routing."""
import copy
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from agent_feature_map import MAP, git_diff, summarize, validate
from agent_regression_evidence import select_report


class FeatureMapTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.real = json.loads(MAP.read_text(encoding="utf-8"))

    def test_committed_map_points_to_existing_sources_and_tests(self):
        self.assertTrue({"session-authority", "realtime-reconnect", "direct-project-transfer"}
                        <= {feature["id"] for feature in validate(self.real)})

    def test_change_without_test_update_cannot_claim_pass(self):
        report = summarize(validate(self.real), ["server/src/session-authority.mjs"])
        item = report["affectedFeatures"][0]
        self.assertEqual(item["feature"], "session-authority")
        self.assertEqual(item["automatedEvidence"], "not-run")
        self.assertEqual(item["fieldStatus"], "not-run")
        self.assertEqual(item["review"], "review-existing-regressions-for-new-behavior")

    def test_regression_edit_is_a_review_lead_not_test_pass(self):
        report = summarize(validate(self.real),
                           ["server/src/session-authority.mjs", "server/test/session-authority.test.mjs"])
        item = report["affectedFeatures"][0]
        self.assertEqual(item["review"], "regression-test-change-present")
        self.assertEqual(item["automatedEvidence"], "not-run")

    def test_recovery_source_changes_route_to_observed_regression_leads(self):
        source_changes = [
            ("durable-session-receipts", "server/src/durable-session-store.mjs",
             "server/test/primitive-collaboration.test.mjs"),
            ("signed-publication-recovery", "project-peer/src/publication-metadata.mjs",
             "project-peer/test/publication-recovery.test.mjs"),
        ]
        report = summarize(validate(self.real), [
            source_changes[0][1], source_changes[1][1], source_changes[1][2],
        ])
        by_id = {item["feature"]: item for item in report["affectedFeatures"]}
        self.assertEqual(set(by_id), {event[0] for event in source_changes})
        self.assertEqual(report["unmappedSourceFiles"], [])
        for feature, source, regression in source_changes:
            item = by_id[feature]
            with self.subTest(feature=feature):
                self.assertEqual(item["changedSource"], [source])
                self.assertIn(regression, item["existingRegressionTests"])
                self.assertEqual(item["automatedEvidence"], "not-run")
                self.assertEqual(item["fieldStatus"], "not-run")
        self.assertEqual(by_id["durable-session-receipts"]["changedRegressionTests"], [])
        self.assertEqual(by_id["signed-publication-recovery"]["changedRegressionTests"],
                         [source_changes[1][2]])
        self.assertEqual(by_id["signed-publication-recovery"]["review"],
                         "regression-test-change-present")

    def test_signed_baseline_changes_select_coordinator_regression_without_claiming_pass(self):
        coordinator = "server/src/project-coordinator-core.mjs"
        gateway = "server/src/teamforge-server.mjs"
        regression = "server/test/project-coordinator.test.mjs"
        features = validate(self.real)
        for source in (coordinator, gateway):
            with self.subTest(source=source):
                report = summarize(features, [source])
                self.assertEqual(report["unmappedSourceFiles"], [])
                route = next(item for item in report["affectedFeatures"]
                             if item["feature"] == "signed-baseline-admission")
                self.assertEqual(route["changedSource"], [source])
                self.assertEqual(route["existingRegressionTests"], [regression])
                self.assertEqual(route["automatedEvidence"], "not-run")
                self.assertEqual(route["fieldStatus"], "not-run")
                selection = select_report(features, [source])
                self.assertEqual(selection["regressions"].count(regression), 1)
                self.assertEqual(selection["execution"], "not-run")
                self.assertEqual(selection["fieldEvidence"], "not-run")
                if source == gateway:
                    self.assertIn("server/test/realtime-transport-recovery.test.mjs",
                                  selection["regressions"])

    def test_guest_activation_routes_include_current_pointer_and_interrupted_recovery(self):
        source_files = [
            "project-peer/src/managed-project.mjs",
            "project-peer/src/orphan-active.mjs",
            "project-peer/src/guest-orchestrator.mjs",
        ]
        report = summarize(validate(self.real), source_files)
        self.assertEqual(report["unmappedSourceFiles"], [])
        self.assertEqual(len(report["affectedFeatures"]), 1)
        route = report["affectedFeatures"][0]
        self.assertEqual(route["feature"], "guest-active-activation")
        self.assertEqual(route["changedSource"], sorted(source_files))
        self.assertEqual(route["existingRegressionTests"], [
            "project-peer/test/managed-project.test.mjs",
            "project-peer/test/guest-refresh.test.mjs",
            "project-peer/test/orphan-active-activation.test.mjs",
        ])
        self.assertEqual(route["changedRegressionTests"], [])
        self.assertEqual(route["review"], "review-existing-regressions-for-new-behavior")
        self.assertEqual(route["automatedEvidence"], "not-run")
        self.assertEqual(route["fieldStatus"], "not-run")

    def test_host_source_capture_routes_manifest_and_review_changes(self):
        manifest = "project-peer/src/manifest.mjs"
        host = "project-peer/src/host-orchestrator.mjs"
        for source in (manifest, host):
            with self.subTest(source=source):
                report = summarize(validate(self.real), [source])
                self.assertEqual(report["unmappedSourceFiles"], [])
                route, = report["affectedFeatures"]
                self.assertEqual(route["feature"], "host-source-capture")
                self.assertEqual(route["changedSource"], [source])
                self.assertEqual(route["existingRegressionTests"], [
                    "project-peer/test/manifest-path.test.mjs",
                    "project-peer/test/manifest-source-safety.test.mjs",
                    "project-peer/test/manifest-capture-boundary.test.mjs",
                    "project-peer/test/host-orchestrator.test.mjs",
                ])
                self.assertEqual(route["automatedEvidence"], "not-run")
                self.assertEqual(route["fieldStatus"], "not-run")

    def test_large_scene_edits_route_node_and_native_editor_regressions(self):
        features = validate(self.real)
        for source in ("server/src/hierarchy-model.mjs",
                       "unity-package/com.eunsung.teamforge/Editor/HierarchySync/TeamForgeHierarchySyncService.Messages.cs",
                       "unity-package/com.eunsung.teamforge/Editor/HierarchySync/TeamForgeHierarchyIdentityRegistry.cs"):
            with self.subTest(source=source):
                route, = summarize(features, [source])["affectedFeatures"]
                self.assertEqual(route["feature"], "large-scene-paste-convergence")
                selection = select_report(features, [source])
                self.assertEqual(selection["regressions"], ["server/test/hierarchy-model.test.mjs"])
                self.assertEqual(selection["advisoryRegressions"], [
                    "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeRealServerE2ETests.LargeScenes.cs",
                    "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeRealServerE2ETests.Pastes.cs",
                ])
                self.assertEqual(route["fieldStatus"], "not-run")
                self.assertEqual(selection["advisoryExecution"], "not-run")

    def test_loaded_guest_scene_routes_real_editor_regression_without_claiming_pass(self):
        source = "unity-package/com.eunsung.teamforge/Editor/UX/TeamForgeBaselineFingerprint.cs"
        reconnect = "unity-package/com.eunsung.teamforge/Editor/UX/TeamForgeVerifiedGuestReconnect.cs"
        regression = "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeGuestHandoffRecoveryTests.cs"
        features = validate(self.real)
        for path in (source, reconnect):
            with self.subTest(source=path):
                route, = summarize(features, [path])["affectedFeatures"]
                self.assertEqual(route["feature"], "guest-loaded-scene-activation")
                self.assertEqual(route["existingRegressionTests"], [regression])
                self.assertEqual(route["automatedEvidence"], "not-run")
                self.assertEqual(route["fieldStatus"], "not-run")
                selection = select_report(features, [path])
                self.assertEqual(selection["regressions"], [])
                self.assertEqual(selection["advisoryRegressions"], [regression])
                self.assertEqual(selection["execution"], "not-run")

    def test_component_edit_and_saved_guest_paths_route_native_regressions(self):
        features = validate(self.real)
        for name, source, regression in (
            ("component-edit-convergence",
             "unity-package/com.eunsung.teamforge/Editor/HierarchySync/TeamForgeHierarchySyncService.ComponentEdits.cs",
             "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeRealServerE2ETests.RandomWork.cs"),
            ("guest-saved-session-credential",
             "unity-package/com.eunsung.teamforge/Editor/UX/TeamForgeHomeWindow.cs",
             "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeGuestCredentialLifecycleTests.cs"),
        ):
            with self.subTest(feature=name):
                route, = summarize(features, [source])["affectedFeatures"]
                self.assertEqual(route["feature"], name)
                self.assertIn(regression, route["existingRegressionTests"])
                self.assertEqual(route["automatedEvidence"], "not-run")
                selection = select_report(features, [source])
                self.assertEqual(selection["regressions"], [])
                self.assertIn(regression, selection["advisoryRegressions"])
                self.assertEqual(selection["advisoryExecution"], "not-run")

    def test_unmapped_production_file_remains_visible(self):
        report = summarize(validate(self.real), ["server/src/not-yet-mapped.mjs"])
        self.assertEqual(report["unmappedSourceFiles"], ["server/src/not-yet-mapped.mjs"])
        self.assertEqual(report["affectedFeatures"], [])

    def test_bad_schema_and_duplicate_feature_fail(self):
        invalid = copy.deepcopy(self.real)
        invalid["features"].append(copy.deepcopy(invalid["features"][0]))
        with self.assertRaisesRegex(ValueError, "duplicate/invalid"):
            validate(invalid)
        invalid = copy.deepcopy(self.real)
        invalid["schemaVersion"] = 99
        with self.assertRaisesRegex(ValueError, "schemaVersion"):
            validate(invalid)

    def test_missing_regression_and_path_escape_fail(self):
        for bad in ("../private/secret", "/etc/hosts", "missing-test.mjs"):
            invalid = copy.deepcopy(self.real)
            invalid["features"][0]["regressions"][0] = bad
            with self.assertRaises(ValueError):
                validate(invalid)

    def test_symlink_out_of_repo_fails(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            (root / "server/src").mkdir(parents=True)
            (root / "server/test").mkdir(parents=True)
            (root / "docs").mkdir()
            (root / "server/src/link.mjs").symlink_to("/etc/hosts")
            (root / "server/test/source.test.mjs").write_text("", encoding="utf-8")
            (root / "docs/STATUS.md").write_text("", encoding="utf-8")
            data = {"schemaVersion": 1, "features": [{
                "id": "linked-file", "source": ["server/src/link.mjs"],
                "regressions": ["server/test/source.test.mjs"],
                "fieldEvidence": ["docs/STATUS.md"]
            }]}
            with self.assertRaisesRegex(ValueError, "out-of-root"):
                validate(data, root)

    def test_malicious_git_ref_rejected_before_git(self):
        with self.assertRaisesRegex(ValueError, "invalid Git reference"):
            git_diff("--exec=evil", "HEAD")


if __name__ == "__main__":
    unittest.main()
