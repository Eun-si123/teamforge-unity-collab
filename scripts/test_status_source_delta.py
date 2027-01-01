import importlib.util
import json
import subprocess
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).with_name("status_source_delta.py")
spec = importlib.util.spec_from_file_location("status_source_delta", SCRIPT)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

PIN_SCRIPT = Path(__file__).with_name("verify_localized_doc_revisions.py")
pin_spec = importlib.util.spec_from_file_location("verify_localized_doc_revisions", PIN_SCRIPT)
pins = importlib.util.module_from_spec(pin_spec)
pin_spec.loader.exec_module(pins)


def git(root, *args):
    subprocess.run(("git", *args), cwd=root, capture_output=True, text=True, check=True)


def commit(root, message):
    git(root, "add", "-A")
    git(root, "commit", "-q", "-m", message)


class LiveStatusTests(unittest.TestCase):
    def test_default_npm_test_catches_stale_translation_pins_before_pages(self):
        project = Path(__file__).resolve().parents[1]
        scripts = json.loads((project / "package.json").read_text())["scripts"]
        self.assertIn("npm run test:status-live", scripts["test"])
        self.assertIn(
            "python3 scripts/verify_translation_review_pins.py .",
            scripts["test:status-live"],
            "Ordinary npm test must detect stale translated documents before the Pages build",
        )

    def test_localized_source_review_detects_a_changed_canonical_file(self):
        with tempfile.TemporaryDirectory(prefix="tf-status-pins-") as tmp:
            root = Path(tmp)
            (root / "docs").mkdir()
            (root / "site/i18n").mkdir(parents=True)
            source = root / "docs/STATUS.md"
            source.write_text("initial source\n")
            (root / "docs/STATUS.ko.md").write_text("localized source\n")
            registry = {
                "schemaVersion": 1, "defaultLocale": "en",
                "locales": [
                    {"code": "en", "publish": True},
                    {"code": "ko", "publish": True, "documents": {
                        "status/": {
                            "repoSource": "docs/STATUS.ko.md",
                            "sourceRepoSource": "docs/STATUS.md",
                            "reviewedSourceBlob": pins.git_blob(root, "docs/STATUS.md"),
                        },
                    }},
                ],
            }
            self.assertEqual(pins.verify_localized_doc_revisions(root, registry), 1)
            source.write_text("revised canonical source\n")
            with self.assertRaisesRegex(RuntimeError, "requires translation review"):
                pins.verify_localized_doc_revisions(root, registry)
            registry["locales"][1]["documents"]["status/"]["reviewedSourceBlob"] = pins.git_blob(
                root, "docs/STATUS.md"
            )
            self.assertEqual(pins.verify_localized_doc_revisions(root, registry), 1)

    def test_homepage_only_locale_rejects_unreviewed_source_changes(self):
        pin_module = Path(__file__).with_name("verify_translation_review_pins.py")
        spec = importlib.util.spec_from_file_location("translation_review_pins", pin_module)
        review = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(review)

        with tempfile.TemporaryDirectory(prefix="tf-homepage-pins-") as tmp:
            root = Path(tmp)
            (root / "docs").mkdir()
            (root / "site/i18n").mkdir(parents=True)
            source = root / "docs/STATUS.md"
            source.write_text("initial source\n")
            manifest = root / "site/i18n/homepage.nl.json"
            manifest.write_text(json.dumps({
                "schemaVersion": 1, "locale": "nl",
                "reviewedSources": {"docs/STATUS.md": pins.git_blob(root, "docs/STATUS.md")},
            }))
            (root / "site/i18n/locales.json").write_text(json.dumps({
                "schemaVersion": 1, "defaultLocale": "en",
                "locales": [
                    {"code": "en", "label": "English", "htmlLang": "en",
                     "hreflang": "en", "path": "", "publish": True},
                    {"code": "nl", "label": "Nederlands", "htmlLang": "nl",
                     "hreflang": "nl", "path": "nl/", "publish": True,
                     "homepageManifest": "site/i18n/homepage.nl.json"},
                ],
            }))
            # No long-form translation exists; only a homepage review pin.
            self.assertEqual(review.verify_reviewed_sources(root), (0, 1))
            source.write_text("revised canonical source\n")
            with self.assertRaisesRegex(RuntimeError, "nl homepage translation review is required"):
                review.verify_reviewed_sources(root)
            data = json.loads(manifest.read_text())
            data["reviewedSources"]["docs/STATUS.md"] = pins.git_blob(root, "docs/STATUS.md")
            manifest.write_text(json.dumps(data))
            self.assertEqual(review.verify_reviewed_sources(root), (0, 1))

    def test_source_delta_is_not_confused_with_document_updates(self):
        with tempfile.TemporaryDirectory(prefix="tf-live-status-") as tmp:
            root = Path(tmp)
            git(root, "init", "-q")
            git(root, "config", "user.name", "Fixture Agent")
            git(root, "config", "user.email", "fixture@example.invalid")
            (root / "docs").mkdir()
            (root / "server").mkdir()
            (root / "docs/STATUS.md").write_text("evidence snapshot\n")
            (root / "server/index.mjs").write_text("export const ok = true;\n")
            commit(root, "baseline")
            self.assertEqual(module.report(root)["state"], "NO_TRACKED_SOURCE_COMMITS")
            (root / "server/index.mjs").write_text("export const ok = false;\n")
            commit(root, "change server")
            evidence = module.report(root)
            self.assertEqual(evidence["state"], "SOURCE_ADVANCED")
            self.assertEqual(evidence["sourceCommits"], 1)
            self.assertEqual(evidence["byArea"]["server"], 1)
            self.assertIn("never advance automatically", module.markdown(evidence))
            (root / "docs/README.md").write_text("docs-only\n")
            commit(root, "docs")
            self.assertEqual(module.report(root)["sourceCommits"], 1)
            (root / "docs/STATUS.md").write_text("updated evidence review\n")
            commit(root, "status")
            self.assertEqual(module.report(root)["state"], "NO_TRACKED_SOURCE_COMMITS")
            (root / "release-contract.json").write_text("{}")
            commit(root, "release contract change")
            self.assertEqual(module.report(root)["byArea"]["release-contract"], 1)

    def test_source_delta_counts_unicode_and_both_sides_of_cross_area_move(self):
        with tempfile.TemporaryDirectory(prefix="tf-live-status-paths-") as tmp:
            root = Path(tmp)
            git(root, "init", "-q")
            git(root, "config", "user.name", "Fixture Agent")
            git(root, "config", "user.email", "fixture@example.invalid")
            git(root, "config", "core.quotePath", "true")
            git(root, "config", "diff.renames", "true")
            for folder in ("docs", "server", "launcher"):
                (root / folder).mkdir()
            (root / "docs/STATUS.md").write_text("evidence snapshot\n")
            (root / "server/장면 이름.mjs").write_text("export const oldValue = true;\n")
            (root / "server/move.mjs").write_text("export const moved = 42;\n")
            commit(root, "baseline")

            (root / "server/장면 이름.mjs").write_text("export const oldValue = false;\n")
            commit(root, "edit a Unicode path")
            with self.subTest("Unicode file"):
                evidence = module.report(root)
                self.assertEqual(evidence["changedFiles"], 1)
                self.assertEqual(evidence["byArea"]["server"], 1)

            git(root, "mv", "server/move.mjs", "launcher/move.mjs")
            commit(root, "move a file to a different source area")
            with self.subTest("cross-area move"):
                evidence = module.report(root)
                self.assertEqual(evidence["changedFiles"], 3)
                self.assertEqual(evidence["byArea"]["server"], 2)
                self.assertEqual(evidence["byArea"]["launcher"], 1)

    def test_shallow_status_boundary_unknown_and_sufficient_history_known(self):
        with tempfile.TemporaryDirectory(prefix="tf-live-status-shallow-") as tmp:
            parent = Path(tmp)
            source = parent / "source"
            source.mkdir()
            git(source, "init", "-q", "-b", "main")
            git(source, "config", "user.name", "Fixture Agent")
            git(source, "config", "user.email", "fixture@example.invalid")
            (source / "README.md").write_text("first commit\n")
            commit(source, "root")
            (source / "README.md").write_text("before status\n")
            commit(source, "known earlier commit")
            (source / "docs").mkdir()
            (source / "server").mkdir()
            (source / "docs/STATUS.md").write_text("evidence snapshot\n")
            (source / "server/index.mjs").write_text("initial\n")
            commit(source, "status")
            (source / "server/index.mjs").write_text("changed\n")
            commit(source, "source change")

            path = source.resolve().as_uri()
            shallow = parent / "shallow"
            git(parent, "clone", "-q", "--depth=1", path, str(shallow))
            with self.assertRaisesRegex(ValueError, "source freshness is UNKNOWN"):
                module.report(shallow)
            result = subprocess.run(
                ["python3", str(SCRIPT), "--repo-root", str(shallow), "--json"],
                capture_output=True, text=True,
            )
            self.assertEqual(result.returncode, 1)
            self.assertIn("source freshness is UNKNOWN", result.stderr)
            self.assertNotIn("NO_TRACKED_SOURCE_COMMITS", result.stdout)

            # Depth 2 still treats the actual STATUS commit as a synthetic root.
            shallow2 = parent / "shallow2"
            git(parent, "clone", "-q", "--depth=2", path, str(shallow2))
            with self.assertRaisesRegex(ValueError, "source freshness is UNKNOWN"):
                module.report(shallow2)
            shallow3 = parent / "shallow3"
            git(parent, "clone", "-q", "--depth=3", path, str(shallow3))
            self.assertEqual(module.git(shallow3, "rev-parse", "--is-shallow-repository"), "true")
            self.assertEqual(module.report(shallow3), module.report(source))
            self.assertEqual(module.report(shallow3)["sourceCommits"], 1)

    def test_shallow_earlier_ancestor_visible_only_through_other_merge_parent(self):
        with tempfile.TemporaryDirectory(prefix="tf-live-status-asymmetric-") as tmp:
            parent = Path(tmp)
            source = parent / "source"
            source.mkdir()
            git(source, "init", "-q", "-b", "main")
            git(source, "config", "user.name", "Fixture Agent")
            git(source, "config", "user.email", "fixture@example.invalid")
            (source / "README.md").write_text("initial")
            commit(source, "root")
            (source / "server").mkdir()
            (source / "server/parent.mjs").write_text("parent before STATUS")
            commit(source, "P")
            git(source, "branch", "side")
            (source / "server/b.mjs").write_text("before STATUS")
            commit(source, "B")
            (source / "docs").mkdir()
            (source / "docs/STATUS.md").write_text("reviewed source")
            commit(source, "S")
            git(source, "branch", "before-merge")
            git(source, "switch", "-q", "side")
            (source / "server/x.mjs").write_text("other parent")
            commit(source, "X")
            git(source, "switch", "-q", "main")
            git(source, "merge", "--no-ff", "side", "-m", "H")
            expected = module.report(source)
            shallow = parent / "shallow"
            git(parent, "clone", "-q", "--depth=2", "--branch", "before-merge", source.as_uri(), str(shallow))
            git(shallow, "fetch", "--no-tags", "origin", "side:refs/heads/side")
            git(shallow, "fetch", "--no-tags", "origin", "main:refs/heads/merged")
            git(shallow, "switch", "-q", "merged")
            self.assertEqual(module.git(shallow, "rev-parse", "--is-shallow-repository"), "true")
            # The old guard accepted B even though P was reachable through X,
            # inflating the real source-commit count (2 -> 3).
            with self.assertRaisesRegex(ValueError, "source freshness is UNKNOWN"):
                module.report(shallow)
            git(shallow, "fetch", "--unshallow", "origin", "main")
            self.assertEqual(module.report(shallow), expected)

    def test_sufficient_shallow_history_with_merge_after_status(self):
        with tempfile.TemporaryDirectory(prefix="tf-live-status-merge-known-") as tmp:
            parent = Path(tmp)
            source = parent / "source"
            source.mkdir()
            git(source, "init", "-q", "-b", "main")
            git(source, "config", "user.name", "Fixture Agent")
            git(source, "config", "user.email", "fixture@example.invalid")
            (source / "README.md").write_text("root")
            commit(source, "root")
            (source / "README.md").write_text("earlier")
            commit(source, "boundary")
            (source / "docs").mkdir()
            (source / "docs/STATUS.md").write_text("reviewed")
            (source / "server").mkdir()
            (source / "server/initial.mjs").write_text("initial")
            commit(source, "STATUS")
            git(source, "branch", "side")
            (source / "server/main.mjs").write_text("main")
            commit(source, "main work")
            git(source, "switch", "-q", "side")
            (source / "server/side.mjs").write_text("side")
            commit(source, "side work")
            git(source, "switch", "-q", "main")
            git(source, "merge", "--no-ff", "side", "-m", "merge")
            shallow = parent / "shallow"
            git(parent, "clone", "-q", "--depth=4", source.as_uri(), str(shallow))
            self.assertEqual(module.git(shallow, "rev-parse", "--is-shallow-repository"), "true")
            self.assertEqual(module.report(shallow), module.report(source))

    def test_shallow_side_branch_can_hide_later_source_changes(self):
        with tempfile.TemporaryDirectory(prefix="tf-live-status-shallow-merge-") as tmp:
            parent = Path(tmp)
            source = parent / "source"
            source.mkdir()
            git(source, "init", "-q", "-b", "main")
            git(source, "config", "user.name", "Fixture Agent")
            git(source, "config", "user.email", "fixture@example.invalid")
            (source / "docs").mkdir()
            (source / "server").mkdir()
            (source / "docs/STATUS.md").write_text("old evidence\n")
            (source / "server/index.mjs").write_text("initial\n")
            commit(source, "root")
            git(source, "branch", "side")
            (source / "docs/STATUS.md").write_text("new evidence\n")
            commit(source, "status")
            git(source, "checkout", "-q", "side")
            for index in range(4):
                (source / "server/index.mjs").write_text(f"changed {index}\n")
                commit(source, f"source {index}")
            git(source, "checkout", "-q", "main")
            git(source, "merge", "--no-ff", "side", "-m", "merge side")
            shallow = parent / "shallow"
            git(parent, "clone", "-q", "--depth=3", "--single-branch", "--branch", "main",
                source.resolve().as_uri(), str(shallow))
            with self.assertRaisesRegex(ValueError, "source freshness is UNKNOWN"):
                module.report(shallow)
            full = parent / "full"
            git(parent, "clone", "-q", source.resolve().as_uri(), str(full))
            self.assertEqual(module.report(full), module.report(source))
            self.assertGreater(module.report(full)["sourceCommits"], 0)

    def test_missing_status_revision_is_unknown_not_success(self):
        with tempfile.TemporaryDirectory(prefix="tf-live-status-missing-") as tmp:
            root = Path(tmp)
            git(root, "init", "-q")
            with self.assertRaisesRegex(ValueError, "No tracked docs/STATUS.md revision"):
                module.report(root)


if __name__ == "__main__":
    unittest.main()
