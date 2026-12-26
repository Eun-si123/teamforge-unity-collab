"""Model PASS and stale artifacts cannot stand in for a real lifecycle Editor run."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location(
    "structure_evidence", Path(__file__).with_name("verify-component-structure-e2e-results.py"))
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class ComponentStructureEvidenceTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="teamforge-structure-evidence-")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.xml = self.root / "results.xml"
        self.case = f'<test-case fullname="{MODULE.TEST}" result="Passed" />'
        self.xml.write_text(f'<test-run total="1" failed="0" inconclusive="0">{self.case}</test-run>')
        self.editor = {"passed": True, "editorCount": 1, "nodePeerCount": 1,
                       "unityVersion": "6000.3.21f1", "sourceSha": "a" * 40,
                       **{check: True for check in MODULE.CHECKS}}
        self.peer = {"passed": True, "remoteCommitted": True, "sourceSha": "a" * 40,
                     "evidenceClass": "one-unity-editor-plus-node-peer", "unityVersion": "6000.3.21f1"}
        self.write("result.json", self.editor)
        self.write("fixture-result.json", self.peer)
        self.write("peer-result.json", {"remoteCommitted": True})

    def write(self, name, value):
        (self.root / name).write_text(json.dumps(value))

    def verify(self, **options):
        MODULE.verify(self.xml, self.root, "a" * 40, "6000.3.21f1", **options)

    def test_expected_editor_binds_both_receipts_to_matrix(self):
        for version in ("6000.3.28f1", "", "latest"):
            with self.subTest(version=version):
                self.write("result.json", {**self.editor, "unityVersion": version})
                self.write("fixture-result.json", {**self.peer, "unityVersion": version})
                with self.assertRaisesRegex(ValueError, "expected Unity Editor"):
                    self.verify()
                if version == "6000.3.28f1":
                    MODULE.verify(self.xml, self.root, "a" * 40, version)
                else:
                    with self.assertRaisesRegex(ValueError, "exact Unity Editor"):
                        MODULE.verify(self.xml, self.root, "a" * 40, version)

    def test_real_matching_case_and_all_evidence_pass(self):
        self.verify()

    def test_inspector_rejoin_requires_both_exact_artifacts_and_distinct_operations(self):
        with self.assertRaisesRegex(ValueError, "inspector-edit-rejoined.json"):
            self.verify(require_inspector_rejoin=True)
        rejoin = {"sourceSha": "a" * 40, "originalComponentId": "original", "componentId": "removed"}
        peer = {**rejoin, "addOperationId": "add-1", "removeOperationId": "remove-1"}
        self.write("inspector-edit-rejoined.json", rejoin)
        with self.assertRaisesRegex(ValueError, "inspector-edit-rejoin-verified.json"):
            self.verify(require_inspector_rejoin=True)
        for field, value in (("sourceSha", "b" * 40), ("componentId", "unrelated"),
                             ("originalComponentId", "removed"), ("addOperationId", None),
                             ("removeOperationId", "add-1")):
            with self.subTest(field=field):
                self.write("inspector-edit-rejoin-verified.json", {**peer, field: value})
                with self.assertRaisesRegex(ValueError, "Native Inspector rejoin"):
                    self.verify(require_inspector_rejoin=True)
        self.write("inspector-edit-rejoin-verified.json", peer)
        self.verify(require_inspector_rejoin=True)

    def test_primitive_gate_requires_each_editor_step_and_node_confirmation(self):
        with self.assertRaisesRegex(ValueError, "Shared primitive"):
            self.verify(require_primitive=True)
        editor = {**self.editor, **dict.fromkeys(MODULE.PRIMITIVE_CHECKS, True)}
        self.write("result.json", editor)
        with self.assertRaisesRegex(ValueError, "Shared primitive"):
            self.verify(require_primitive=True)
        self.write("fixture-result.json", {**self.peer, "primitiveVerified": True})
        for name in MODULE.PRIMITIVE_CHECKS:
            self.write("result.json", {**editor, name: False})
            with self.assertRaisesRegex(ValueError, "Shared primitive"):
                self.verify(require_primitive=True)
        self.write("result.json", editor)
        self.verify(require_primitive=True)

    def test_durable_gate_requires_distinct_epochs_exact_source_and_both_participants(self):
        self.write("result.json", {**self.editor, **dict.fromkeys(MODULE.PRIMITIVE_CHECKS, True),
                                  "durableRestartVerified": True})
        self.write("fixture-result.json", {**self.peer, "primitiveVerified": True})
        restart = {"sourceSha": "a" * 40, "durableRestartVerified": True, "serverRevision": 23,
                   "oldEpoch": "8ea94499-1fb3-4525-840f-f32a0e27d3ba",
                   "newEpoch": "c59546e2-c443-4323-ae43-70f4c7071dd3",
                   "durableSessionId": "c36552f6-c078-4da0-8c51-09a45f56817a",
                   "sphereComponentId": "tf:c:" + "a" * 32, "cubeObjectId": "tf:" + "b" * 32,
                   "sphereObjectId": "tf:" + "d" * 32, "cubeComponentId": "tf:c:" + "b" * 32}
        resubmit = {"sourceSha": "a" * 40, "durableResubmitVerified": True, "serverRevision": 24,
                    "authorityEpoch": restart["newEpoch"], "componentId": restart["sphereComponentId"], "value": 2.5}
        self.write("durable-restart-result.json", restart)
        self.write("durable-resubmit-result.json", resubmit)
        with self.assertRaisesRegex(ValueError, "Durable Session"):
            self.verify(require_durable=True)
        self.write("fixture-result.json", {**self.peer, "primitiveVerified": True, "durableRestartVerified": True})
        for name, value in [("sourceSha", "b" * 40), ("newEpoch", restart["oldEpoch"]),
                            ("durableSessionId", "malformed"), ("serverRevision", True),
                            ("durableRestartVerified", False)]:
            self.write("durable-restart-result.json", {**restart, name: value})
            with self.assertRaisesRegex(ValueError, "Durable Session"):
                self.verify(require_durable=True)
        self.write("durable-restart-result.json", restart)
        for name, value in [("authorityEpoch", restart["oldEpoch"]), ("componentId", "tf:c:" + "b" * 32),
                            ("value", 1.25), ("serverRevision", restart["serverRevision"])]:
            self.write("durable-resubmit-result.json", {**resubmit, name: value})
            with self.assertRaisesRegex(ValueError, "Durable Session"):
                self.verify(require_durable=True)
        self.write("durable-resubmit-result.json", resubmit)
        self.verify(require_durable=True)
        self.write("result.json", {**self.editor, **dict.fromkeys(MODULE.PRIMITIVE_CHECKS, True),
                                  "durableRestartVerified": True, "durableTransformVerified": True})
        self.write("fixture-result.json", {**self.peer, "primitiveVerified": True,
                                        "durableRestartVerified": True, "durableTransformVerified": True})
        transform = {"sourceSha": "a" * 40, "durableTransformVerified": True, "serverRevision": 25,
                     "authorityEpoch": restart["newEpoch"], "durableSessionId": restart["durableSessionId"],
                     "objectId": restart["cubeObjectId"], "localPosition": {"x": 6, "y": 1, "z": -2},
                     "localScale": {"x": 1.5, "y": 2, "z": 0.75}}
        for name, value in [("authorityEpoch", restart["oldEpoch"]), ("objectId", "tf:" + "c" * 32),
                            ("serverRevision", resubmit["serverRevision"]), ("localPosition", {"x": 4, "y": 1, "z": -2})]:
            self.write("durable-transform-result.json", {**transform, name: value})
            with self.assertRaisesRegex(ValueError, "Reviewed Transform"):
                self.verify(require_durable_transform=True)
        self.write("durable-transform-result.json", transform)
        self.verify(require_durable_transform=True)
        self.write("result.json", {**self.editor, **dict.fromkeys(MODULE.PRIMITIVE_CHECKS, True),
                                  "durableRestartVerified": True, "durableTransformVerified": True,
                                  "durableHierarchyVerified": True})
        self.write("fixture-result.json", {**self.peer, "primitiveVerified": True, "durableRestartVerified": True,
                                        "durableTransformVerified": True, "durableHierarchyVerified": True})
        before = {"sourceSha": "a" * 40, "serverRevision": 25, "hierarchyRevision": 1,
                  "objectId": "GlobalObjectId_V1-2-" + "a" * 32 + "-10-0", "authorityEpoch": restart["newEpoch"],
                  "durableSessionId": restart["durableSessionId"], "name": "M2 authoritative owner before Collider join"}
        renamed = {**before, "serverRevision": 26, "operationId": "rename-op", "durableHierarchyVerified": True,
                   "name": "M4 reviewed local Hierarchy name"}
        self.write("durable-hierarchy-ready.json", before)
        for name, value in [("authorityEpoch", restart["oldEpoch"]), ("objectId", restart["cubeObjectId"]),
                            ("serverRevision", before["serverRevision"]), ("name", before["name"]), ("operationId", "")]:
            self.write("durable-hierarchy-result.json", {**renamed, name: value})
            with self.assertRaisesRegex(ValueError, "Reviewed Hierarchy"):
                self.verify(require_durable_hierarchy=True)
        self.write("durable-hierarchy-result.json", renamed)
        self.verify(require_durable_hierarchy=True)
        self.write("result.json", {**self.editor, **dict.fromkeys(MODULE.PRIMITIVE_CHECKS, True),
                                  "durableRestartVerified": True, "durableTransformVerified": True,
                                  "durableHierarchyVerified": True, "durableReparentVerified": True})
        self.write("fixture-result.json", {**self.peer, "primitiveVerified": True, "durableRestartVerified": True,
                                        "durableTransformVerified": True, "durableHierarchyVerified": True,
                                        "durableReparentVerified": True})
        before_placement = {"sourceSha": "a" * 40, "serverRevision": 26, "hierarchyRevision": 17, "transformRevision": 0,
                            "objectId": restart["sphereObjectId"], "parentObjectId": "", "authorityEpoch": restart["newEpoch"],
                            "durableSessionId": restart["durableSessionId"], "localPosition": {"x": -3, "y": 2, "z": 1}}
        placement = {**before_placement, "serverRevision": 27, "operationId": "move-op", "durableReparentVerified": True,
                     "parentObjectId": restart["cubeObjectId"], "siblingIndex": 0, "localPosition": {"x": .25, "y": .5, "z": .75},
                     "localRotation": {"x": 0, "y": 0, "z": 0, "w": 1}, "localScale": {"x": 1, "y": 1, "z": 1}}
        self.write("durable-reparent-ready.json", before_placement)
        for name, value in [("parentObjectId", ""), ("objectId", restart["cubeObjectId"]), ("siblingIndex", False),
                            ("serverRevision", 26), ("localPosition", {"x": 5, "y": .5, "z": .75}), ("operationId", "")]:
            self.write("durable-reparent-result.json", {**placement, name: value})
            with self.assertRaisesRegex(ValueError, "Reviewed reparent"):
                self.verify(require_durable_reparent=True)
        self.write("durable-reparent-result.json", placement)
        clean_close = {**before_placement, "serverRevision": 35, "name": "Saved child", "operationId": "old-op"}
        reopened = {**clean_close, "serverRevision": 36, "name": "Peer rename", "operationId": "ci-m3-rename-closed-child"}
        self.write("durable-inflight-insertion-result.json", clean_close)
        self.write("durable-dirty-reopen-restored.json", clean_close)
        self.write("durable-dirty-reopen-closed.json", clean_close)
        self.write("durable-dirty-reopen-result.json", reopened)
        self.write("durable-dirty-reopen-observed.json", reopened)
        for name, row, field, wrong in [
            ("verified", {**reopened, "editorHierarchyCommands": 0}, "editorHierarchyCommands", 1),
            ("verified", {**reopened, "editorHierarchyCommands": 0}, "editorHierarchyCommands", False),
            ("observed", reopened, "operationId", clean_close["operationId"]),
            ("result", reopened, "authorityEpoch", restart["oldEpoch"]),
            ("closed", clean_close, "objectId", restart["cubeObjectId"]),
            ("restored", clean_close, "serverRevision", reopened["serverRevision"]),
        ]:
            self.write("durable-dirty-reopen-verified.json", {**reopened, "editorHierarchyCommands": 0})
            file = "durable-dirty-reopen-" + name + ".json"
            self.write(file, {**row, field: wrong})
            with self.assertRaisesRegex(ValueError, "Dirty reopen"):
                self.verify(require_durable_reparent=True)
            self.write(file, row)
        (self.root / "durable-dirty-reopen-verified.json").unlink()
        with self.assertRaisesRegex(ValueError, "Missing .*durable-dirty-reopen-verified"):
            self.verify(require_durable_reparent=True)
        self.write("durable-dirty-reopen-verified.json", {**reopened, "editorHierarchyCommands": 0})
        native = {"sourceSha": "a" * 40, "authorityEpoch": restart["newEpoch"],
                  "durableSessionId": restart["durableSessionId"], "objectId": "tf:" + "1" * 32,
                  "otherObjectId": "tf:" + "2" * 32}
        self.write("native-reparent-undo-ready.json", {**native, "parentObjectId": renamed["objectId"], "serverRevision": 30})
        steps = []
        for i in range(4):
            step = {**native, "operationId": f"native-op-{i}", "serverRevision": 31 + i,
                    "parentObjectId": renamed["objectId"] if i % 2 else ""}
            steps.append(step)
            self.write(f"native-reparent-undo-{i}.json", step)
            self.write(f"native-reparent-undo-{i}-observed.json", step)
        completed = {**native, "parentObjectId": renamed["objectId"], "serverRevision": 34,
                     "operationIds": [step["operationId"] for step in steps], "editorHierarchyCommands": 4}
        self.write("native-reparent-undo-verified.json", completed)
        receive = {**native, "independentId": "tf:" + "3" * 32}
        receive_ready = {**receive, "operationId": "independent-create", "kind": "create_object", "serverRevision": 35}
        self.write("received-reparent-undo-ready.json", receive_ready)
        self.write("received-reparent-undo-cleanup.json", receive_ready)
        receive_steps = []
        for i in range(6):
            receipt = {**receive, "operationId": f"receive-{i}", "serverRevision": 36 + i,
                       "kind": "reparent_object" if i in (1, 5) else "transform_update"}
            receive_steps.append(receipt)
            self.write(f"received-reparent-undo-{i}.json", receipt)
            self.write(f"received-reparent-undo-{i}-observed.json", receipt)
        receive_ops = [row["operationId"] for row in receive_steps]
        receive_verified = {**receive, "operationIds": receive_ops,
                            "editorOperationIds": [receive_ops[i] for i in (0, 2, 3, 4)],
                            "serverRevision": 42, "cleanupOperationId": "independent-delete"}
        self.write("received-reparent-undo-verified.json", receive_verified)
        self.verify(require_durable_reparent=True)
        for field, value in (("editorOperationIds", receive_ops), ("serverRevision", 41),
                             ("cleanupOperationId", receive_ops[0]), ("independentId", native["objectId"])):
            self.write("received-reparent-undo-verified.json", {**receive_verified, field: value})
            with self.assertRaisesRegex(ValueError, "Received reparent Undo"):
                self.verify(require_durable_reparent=True)
        self.write("received-reparent-undo-verified.json", receive_verified)
        self.write("received-reparent-undo-2-observed.json", {**receive_steps[2], "operationId": receive_ops[3]})
        with self.assertRaisesRegex(ValueError, "Received reparent Undo"):
            self.verify(require_durable_reparent=True)
        self.write("received-reparent-undo-2-observed.json", receive_steps[2])
        for step, wrong in [(1, {"parentObjectId": ""}), (2, {"operationId": steps[1]["operationId"]}),
                            (3, {"serverRevision": 33}), (0, {"otherObjectId": native["objectId"]})]:
            filename = f"native-reparent-undo-{step}.json"
            self.write(filename, {**steps[step], **wrong})
            with self.assertRaisesRegex(ValueError, "Native reparent Undo"):
                self.verify(require_durable_reparent=True)
            self.write(filename, steps[step])
        self.write("native-reparent-undo-verified.json", {**completed, "editorHierarchyCommands": 5})
        with self.assertRaisesRegex(ValueError, "Native reparent Undo"):
            self.verify(require_durable_reparent=True)
        self.write("native-reparent-undo-verified.json", completed)

        self.write("result.json", {**self.editor, **dict.fromkeys(MODULE.PRIMITIVE_CHECKS, True),
                                  **dict.fromkeys(("durableRestartVerified", "durableTransformVerified",
                                                   "durableHierarchyVerified", "durableReparentVerified",
                                                   "durableSiblingVerified", "durableDeleteVerified"), True)})
        self.write("fixture-result.json", {**self.peer, **dict.fromkeys(("primitiveVerified", "durableRestartVerified",
                                        "durableTransformVerified", "durableHierarchyVerified",
                                        "durableReparentVerified", "durableSiblingVerified", "durableDeleteVerified"), True)})
        owner, cube, sphere = renamed["objectId"], restart["cubeObjectId"], restart["sphereObjectId"]
        before_sibling = {"sourceSha": "a" * 40, "authorityEpoch": restart["newEpoch"],
                          "durableSessionId": restart["durableSessionId"], "objectId": owner, "parentObjectId": "",
                          "order": [owner, cube, sphere], "serverRevision": 28, "hierarchyRevision": 26}
        after_sibling = {**before_sibling, "order": [cube, sphere, owner], "serverRevision": 29, "hierarchyRevision": 29,
                         "operationId": "reorder-op", "transformUnchanged": True, "durableSiblingVerified": True}
        self.write("durable-sibling-ready.json", before_sibling)
        for name, value in [("order", [sphere, cube, owner]), ("parentObjectId", cube), ("transformUnchanged", False),
                            ("serverRevision", 30), ("objectId", sphere), ("operationId", "")]:
            self.write("durable-sibling-result.json", {**after_sibling, name: value})
            with self.assertRaisesRegex(ValueError, "Reviewed sibling"):
                self.verify(require_durable_sibling=True)
        self.write("durable-sibling-result.json", after_sibling)
        extra = "tf:" + "e" * 32
        concurrent = {"sourceSha": "a" * 40, "authorityEpoch": restart["newEpoch"], "durableSessionId": restart["durableSessionId"],
                      "movedObjectId": cube, "deletedObjectId": extra, "beforeOrder": [cube, sphere, owner, extra],
                      "draftOrder": [sphere, owner, extra, cube], "serverRevision": 30}
        deleted = {**concurrent, "serverRevision": 31, "operationId": "delete-op", "finalOrder": [cube, sphere, owner]}
        self.write("durable-sibling-concurrent-ready.json", concurrent)
        for name, value in [("serverRevision", 32), ("finalOrder", [sphere, owner, cube]), ("deletedObjectId", cube)]:
            self.write("durable-sibling-concurrent-result.json", {**deleted, name: value})
            with self.assertRaisesRegex(ValueError, "Concurrent sibling delete"):
                self.verify(require_durable_sibling=True)
        self.write("durable-sibling-concurrent-result.json", deleted)
        before_delete = {"sourceSha": "a" * 40, "authorityEpoch": restart["newEpoch"], "durableSessionId": restart["durableSessionId"],
                         "objectId": cube, "componentId": restart["cubeComponentId"], "createdRevision": 14, "serverRevision": 31}
        held_delete = {"objectId": cube, "operationId": "held-delete", "serverRevision": 32}
        after_delete = {**before_delete, **held_delete, "hierarchyTombstone": True, "colliderTombstone": True}
        self.write("durable-delete-before.json", before_delete)
        self.write("durable-delete-held.json", held_delete)
        for name, value in [("serverRevision", 33), ("objectId", sphere), ("operationId", "replayed"), ("colliderTombstone", False),
                            ("componentId", restart["sphereComponentId"]), ("authorityEpoch", restart["oldEpoch"])]:
            self.write("durable-delete-result.json", {**after_delete, name: value})
            with self.assertRaisesRegex(ValueError, "Reviewed primitive deletion"):
                self.verify(require_durable_sibling=True)
        self.write("durable-delete-result.json", after_delete)
        self.verify(require_durable_sibling=True)

    def test_missing_skipped_duplicate_or_different_test_cannot_pass(self):
        for cases, total in [("", "0"), (self.case.replace("Passed", "Skipped"), "1"),
                             (self.case + self.case, "2"),
                             (self.case.replace("ColliderStructureE2ETests", "ModelTests"), "1")]:
            self.xml.write_text(f'<test-run total="{total}" failed="0" inconclusive="0">{cases}</test-run>')
            with self.assertRaises(ValueError):
                self.verify()

    def test_failing_or_inconsistent_suite_and_xml_entities_are_refused(self):
        for summary in ['total="1" failed="1" inconclusive="0"',
                        'total="2" failed="0" inconclusive="0"',
                        'total="1" failed="0" inconclusive="1"']:
            self.xml.write_text(f'<test-run {summary}>{self.case}</test-run>')
            with self.assertRaises(ValueError):
                self.verify()
        self.xml.write_text('<!DOCTYPE test-run [<!ENTITY x "unsafe">]><test-run/>')
        with self.assertRaises(ValueError):
            self.verify()

    def test_every_lifecycle_phase_and_both_source_pins_are_required(self):
        for name in [*MODULE.CHECKS, "passed", "sourceSha"]:
            self.write("result.json", {**self.editor, name: "b" * 40 if name == "sourceSha" else False})
            with self.assertRaises(ValueError):
                self.verify()
        self.write("result.json", self.editor)
        for name, value in [("passed", False), ("sourceSha", "b" * 40),
                            ("evidenceClass", "node-only"), ("unityVersion", "different"),
                            ("remoteCommitted", False)]:
            self.write("fixture-result.json", {**self.peer, name: value})
            with self.assertRaises(ValueError):
                self.verify()

    def test_false_editor_counts_duplicate_json_and_missing_remote_are_refused(self):
        for name in ["editorCount", "nodePeerCount"]:
            self.write("result.json", {**self.editor, name: True})
            with self.assertRaises(ValueError):
                self.verify()
        self.write("result.json", self.editor)
        file = self.root / "result.json"
        file.write_text(file.read_text()[:-1] + ',"passed":true}')
        with self.assertRaises(ValueError):
            self.verify()
        self.write("result.json", self.editor)
        (self.root / "peer-result.json").unlink()
        with self.assertRaises(ValueError):
            self.verify()


if __name__ == "__main__":
    unittest.main()
