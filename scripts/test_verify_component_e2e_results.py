"""A green model suite must not substitute for a missing real Unity roundtrip."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location("component_evidence", Path(__file__).with_name("verify-component-e2e-results.py"))
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class ComponentEvidenceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="teamforge-component-evidence-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.xml = self.root / "results.xml"
        self.case = f'<test-case fullname="{MODULE.TEST}" result="Passed" />'
        self.xml.write_text(f'<test-run total="1" failed="0" inconclusive="0">{self.case}</test-run>')
        self.editor = {"passed": True, "editorCount": 1, "nodePeerCount": 1, "unityVersion": "6000.3.21f1",
                       "continuousEdit": True, "conditionalUndoRedo": True, "remoteApply": True,
                       "nativeUndoConflict": True, "pendingAckLossRecovery": True, "reconnectRecovery": True}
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

    def test_matching_editor_and_peer_pass(self):
        self.verify()

    def test_primary_requires_editor_and_relay_automatic_reconnect_evidence(self):
        def verify_required():
            self.verify(require_automatic_reconnect=True)

        self.verify()  # Existing nonprimary evidence is accepted.
        with self.assertRaises(ValueError):
            verify_required()  # A passing NUnit case alone is not enough.
        self.write("relay-interrupted.json", {"closed": True})
        self.write("relay-released.json", {"released": True, "blockedAttempts": 1})
        with self.assertRaises(ValueError):
            verify_required()
        self.write("result.json", {**self.editor, "automaticReconnect": True})
        verify_required()
        for blocked in (0, True, "1"):
            self.write("relay-released.json", {"released": True, "blockedAttempts": blocked})
            with self.assertRaises(ValueError):
                verify_required()

    def write_prefab_evidence(self):
        scene = "Assets/fixture.unity"
        self.write("request.json", {"unityVersion": "6000.3.21f1", "scenePath": scene,
                                    "prefabPath": "Assets/fixture.prefab"})
        guid = "a" * 32
        ids = ["tf:left", "tf:right"]
        root = "7535226020677613841"
        sources = ["2082269419764370429", "1299486468235390305"]
        order = "".join(f"{guid}:{v}:{2 if i == 0 else 0}\n" for i, v in enumerate([root, *sources]))
        for role in ("sender", "active-sender"):
            active = role == "active-sender"
            self.write(f"prefab-{role}-admitted.json", {"ids": ids, "rootSourceId": root,
                      "sourceIds": sources, "guid": guid, "operationId": role})
            self.write("prefab-active-create.json" if active else "prefab-create.json", {
                "kind": "create_object", "operationId": role, "prefabAssetGuid": guid,
                "prefabSourceOrderHash": hashlib.sha256(order.encode()).hexdigest(),
                "prefabChildActiveIds" if active else "prefabChildScaleIds": [ids[1 if active else 0]],
                "activeState": "active" if active else "inactive",
                "prefabParts": [{"objectId": ids[0], "activeState": "active"},
                                {"objectId": ids[1], "activeState": "active" if active else "inactive"}]})
        for role in ("active-matching", "matching", "reordered"):
            self.write(f"prefab-{role}-sent.json", {"operationId": "place-" + role,
                      "signedScene": True, "matchesSignedPrefab": role != "reordered", "serverRevision": 1})

    def test_required_prefab_evidence_is_not_optional(self):
        self.verify()
        with self.assertRaises(ValueError):
            self.verify(require_prefab_placement=True)
        self.write_prefab_evidence()
        self.verify(require_prefab_placement=True)
        for name in ("prefab-active-create.json", "prefab-active-matching-sent.json", "prefab-reordered-sent.json"):
            (self.root / name).unlink()
            with self.assertRaises(ValueError):
                self.verify(require_prefab_placement=True)
            self.write_prefab_evidence()

    def test_prefab_wrong_child_source_order_and_receiver_rejected(self):
        for field, value in (("prefabChildActiveIds", ["tf:left"]), ("prefabSourceOrderHash", "0" * 64),
                             ("operationId", "unrelated"), ("prefabParts", [])):
            self.write_prefab_evidence()
            path = self.root / "prefab-active-create.json"
            self.write(path.name, {**json.loads(path.read_text()), field: value})
            with self.assertRaises(ValueError):
                self.verify(require_prefab_placement=True)
        self.write_prefab_evidence()
        self.write("prefab-reordered-sent.json", {"operationId": "place-reordered", "signedScene": True,
                   "matchesSignedPrefab": True, "serverRevision": 1})
        with self.assertRaises(ValueError):
            self.verify(require_prefab_placement=True)

    def test_skipped_missing_duplicate_and_unsafe_nunit_fail(self):
        for xml in ['<test-run total="0" failed="0" inconclusive="0" />',
                    f'<test-run total="1" failed="0" inconclusive="0">{self.case.replace("Passed", "Skipped")}</test-run>',
                    f'<test-run total="2" failed="0" inconclusive="0">{self.case}{self.case}</test-run>',
                    "<!DOCTYPE test-run><test-run />"]:
            self.xml.write_text(xml)
            with self.assertRaises(ValueError):
                self.verify()

    def test_missing_or_partial_peer_evidence_and_wrong_source_fail(self):
        for field, value in [("passed", False), ("sourceSha", "b" * 40), ("unityVersion", "6000.6.8f1")]:
            self.write("fixture-result.json", {**self.peer, field: value})
            with self.assertRaises(ValueError):
                self.verify()
        self.write("fixture-result.json", self.peer)
        self.write("result.json", {**self.editor, "reconnectRecovery": False})
        with self.assertRaises(ValueError):
            self.verify()
        self.write("result.json", self.editor)
        (self.root / "peer-result.json").unlink()
        with self.assertRaises(ValueError):
            self.verify()

    def test_failed_or_inconsistent_run_summary_cannot_hide_a_passing_target(self):
        for summary in ['total="1" failed="1" inconclusive="0"',
                        'total="2" failed="0" inconclusive="0"',
                        'total="1" failed="0" inconclusive="1"', '']:
            self.xml.write_text(f'<test-run {summary}>{self.case}</test-run>')
            with self.assertRaises(ValueError):
                self.verify()


if __name__ == "__main__":
    unittest.main()
