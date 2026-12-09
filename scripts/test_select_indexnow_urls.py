#!/usr/bin/env python3
"""Regression tests for search routing and source-aware homepage dates."""

import importlib.util
import os
import subprocess
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("select-indexnow-urls.py")
SPEC = importlib.util.spec_from_file_location("teamforge_indexnow_selector_tests", SCRIPT)
assert SPEC is not None and SPEC.loader is not None
selector = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(selector)
BASE = "https://eun-si123.github.io/teamforge-unity-collab/"
SITEMAP_SPEC = importlib.util.spec_from_file_location(
    "teamforge_sitemap_tests", Path(__file__).with_name("build-sitemap.py")
)
assert SITEMAP_SPEC is not None and SITEMAP_SPEC.loader is not None
sitemap = importlib.util.module_from_spec(SITEMAP_SPEC)
SITEMAP_SPEC.loader.exec_module(sitemap)



class HomepageSitemapFreshnessTests(unittest.TestCase):
    def test_homepage_dates_follow_live_capture_and_translations_not_retired_demo(self):
        locale_manifest = "site/i18n/ko-test-homepage.json"
        retired = (
            "site/editor-demo-v2.js", "site/editor-demo-v4.js", "site/editor-demo-localize.js",
        )
        capture = "site/assets/teamforge-demo-stacked.webm"
        registry = {"locales": [
            {"code": "en", "path": ""},
            {"code": "ko", "path": "ko/", "homepageManifest": locale_manifest},
            {"code": "ja", "path": "ja/", "indexable": False},
        ]}
        entries = dict(sitemap.homepage_entries(registry))
        self.assertEqual(set(entries), {"", "ko/"})
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp)

            def git(*args, date=None):
                env = os.environ.copy()
                if date:
                    env.update(GIT_AUTHOR_DATE=f"{date}T12:00:00+00:00",
                               GIT_COMMITTER_DATE=f"{date}T12:00:00+00:00")
                subprocess.run(["git", "-C", str(repo), *args], check=True,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)

            def write(relative, content):
                target = repo / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_text(content, encoding="utf-8")

            def commit(label, date):
                git("add", "-A")
                git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                    "commit", "-qm", label, date=date)

            def dates():
                return [sitemap.latest_source_date(repo, entries[route], "2099-01-01")
                        for route in ("", "ko/")]

            git("init", "-q")
            for relative in set(entries[""]) | set(entries["ko/"]) | set(retired):
                write(relative, "fixture")
            commit("baseline", "2025-01-01")
            self.assertEqual(dates(), ["2025-01-01", "2025-01-01"])

            for relative in retired:
                write(relative, "legacy test-only change")
            commit("retired demo edit", "2025-01-02")
            self.assertEqual(dates(), ["2025-01-01", "2025-01-01"])

            for relative in retired:
                (repo / relative).unlink()
            commit("retired demo removed", "2025-01-03")
            self.assertEqual(dates(), ["2025-01-01", "2025-01-01"])

            write(capture, "new recorded capture")
            commit("capture updated", "2025-01-04")
            self.assertEqual(dates(), ["2025-01-04", "2025-01-04"])

            write(locale_manifest, "Korean homepage translation")
            commit("only Korean copy changed", "2025-01-05")
            self.assertEqual(dates(), ["2025-01-04", "2025-01-05"])


class IndexNowSelectionTests(unittest.TestCase):
    def urls(self, *paths):
        return selector.select_html_urls(set(paths))

    def test_unrelated_unity_or_workflow_changes_do_not_submit(self):
        self.assertEqual(
            self.urls("server/src/index.mjs", "docs/work-state/example.md",
                      ".github/workflows/indexnow.yml", "site/sitemap-test.txt"),
            [],
        )

    def test_english_status_changes_indexable_homepages_and_documents(self):
        self.assertEqual(
            self.urls("docs/STATUS.md"),
            sorted([BASE, BASE + "ko/", BASE + "status/", BASE + "ko/status/"]),
        )

    def test_korean_status_change_does_not_submit_preview_locales(self):
        self.assertEqual(self.urls("docs/STATUS.ko.md"), [BASE + "ko/status/"])
        self.assertEqual(self.urls("docs/STATUS.ja.md"), [])

    def test_single_document_routes_only_its_own_html(self):
        self.assertEqual(self.urls("site/about.md"), [BASE + "about/"])
        self.assertEqual(self.urls("docs/HOW_IT_WORKS.ko.md"), [BASE + "ko/how-it-works/"])

    def test_site_wide_css_change_reaches_only_indexable_html(self):
        urls = self.urls("site/site-theme.css")
        self.assertEqual(len(urls), 19)
        self.assertIn(BASE + "security/", urls)
        self.assertIn(BASE + "ko/docs/", urls)
        self.assertNotIn(BASE + "ja/", urls)
        self.assertFalse(any(not x.endswith("/") for x in urls))

    def test_homepage_capture_changes_reach_only_indexable_homepages(self):
        for path in (
            "site/homepage-capture.js",
            "site/assets/teamforge-demo.mp4",
            "site/assets/teamforge-demo.webm",
            "site/assets/teamforge-demo-stacked.mp4",
            "site/assets/teamforge-demo-stacked.webm",
        ):
            with self.subTest(path=path):
                self.assertEqual(self.urls(path), [BASE, BASE + "ko/"])
        self.assertEqual(self.urls("site/assets/unrelated-video.mp4"), [])

    def test_retired_demo_does_not_route_homepage_notifications(self):
        retired = ("site/editor-demo-v2.js", "site/editor-demo-v4.js",
                   "site/editor-demo-localize.js")
        for path in retired:
            with self.subTest(path=path):
                self.assertEqual(self.urls(path), [])
        self.assertEqual(self.urls(*retired, "site/homepage-capture.js"), [BASE, BASE + "ko/"])

    def test_localized_hub_change_is_scoped(self):
        self.assertEqual(self.urls("site/i18n/docs-hub.ko.json"), [BASE + "ko/docs/"])
        self.assertEqual(self.urls("site/i18n/docs-hub.ja.json"), [])

    def test_no_machine_readable_resources_or_duplicates(self):
        urls = self.urls("scripts/render_doc_pages.py", "docs/STATUS.md",
                         "release-contract.json")
        self.assertEqual(urls, sorted(set(urls)))
        self.assertTrue(all(url.endswith("/") for url in urls))
        self.assertNotIn(BASE + "sitemap.xml", urls)
        self.assertNotIn(BASE + "feed.atom", urls)

    def test_first_deployment_bootstraps_all_indexable_html(self):
        self.assertEqual(len(selector.select_html_urls(set(), all_pages=True)), 19)


if __name__ == "__main__":
    unittest.main()
