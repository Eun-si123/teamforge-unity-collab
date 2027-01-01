"""Regressions observed while reviewing the generated documentation in a browser."""
import unittest
from doc_markdown import render_markdown

class DocumentRendering(unittest.TestCase):
    def test_status_keeps_the_four_e2e_jobs_under_their_unity_run(self):
        from pathlib import Path
        source = Path(__file__).resolve().parent.parent / "docs/STATUS.md"
        result = render_markdown(source.read_text(encoding="utf-8"), "docs/STATUS.md")
        self.assertIn(
            "<li>Unity Tests run #73 — <strong>PASS</strong>\n<ul>\n"
            "<li>Unity Lock Contention E2E</li>\n"
            "<li>Unity Realtime Authority E2E</li>\n"
            "<li>Realtime Authority Chaos E2E</li>\n"
            "<li>Project Transfer Resume E2E</li>\n</ul>\n</li>\n"
            "<li>Earlier local Unity Test Runner:",
            result,
        )

    def test_mixed_nested_list_preserves_parent_and_following_paragraph(self):
        result = render_markdown(
            "1. Outer\n   - First child\n     1. Grandchild\n"
            "   - Last child\n2. Sibling\n\nAfter the list.", "docs/example.md"
        )
        self.assertEqual(
            result,
            "<ol>\n<li>Outer\n<ul>\n<li>First child\n<ol>\n"
            "<li>Grandchild</li>\n</ol>\n</li>\n"
            "<li>Last child</li>\n</ul>\n</li>\n"
            "<li>Sibling</li>\n</ol>\n<p>After the list.</p>",
        )

    def test_code_inside_link_keeps_text_and_code_semantics(self):
        result = render_markdown('[`release-contract.json`](../release-contract.json)', 'docs/architecture.md')
        self.assertIn('<code>release-contract.json</code></a>', result)
        self.assertNotIn('@@TF', result)
    def test_warning_keeps_content_and_emphasis_without_raw_gfm_marker(self):
        result = render_markdown('> [!WARNING]\n> **Early Public Preview**\n\n_Last review_', 'docs/STATUS.md')
        self.assertIn('notice-warning', result)
        self.assertIn('<strong>Early Public Preview</strong>', result)
        self.assertIn('<em>Last review</em>', result)
        self.assertNotIn('[!WARNING]', result)
    def test_inline_html_remains_escaped(self):
        result = render_markdown('<script>alert(1)</script>', 'docs/example.md')
        self.assertNotIn('<script>', result)
    def test_mermaid_source_stays_inert_but_readable_without_javascript(self):
        result = render_markdown('```mermaid\nflowchart LR\n    HU["Host"] --> S["Server"]\n```', 'docs/HOW_IT_WORKS.md')
        self.assertIn('<pre><code class="language-mermaid">', result)
        self.assertIn('flowchart LR', result)
        self.assertIn('Host', result)
        self.assertNotIn('<svg', result)
        self.assertNotIn('<script', result)

class LocalizedDocumentNavigation(unittest.TestCase):
    def test_explicit_english_link_leaves_active_locale(self):
        from pathlib import Path
        from build_homepage_locales import load_registry, locale_by_code
        from render_doc_pages import build_page, PAGES, BASE_URL
        registry = load_registry(Path(__file__).resolve().parent.parent)
        page = next(page for page in PAGES if page['slug'] == 'status')
        for code in ('ko', 'zh-Hans'):
            with self.subTest(locale=code):
                result = build_page(page, '# Status\n\n[English](STATUS.md)', {}, registry, locale_by_code(registry, code))
                self.assertIn(f'<a href="{BASE_URL}status/">English</a>', result)
                self.assertNotIn(f'<a href="{BASE_URL}{code}/status/">English</a>', result)

class SharedReadingDesign(unittest.TestCase):
    def test_contents_precedes_article_in_generated_keyboard_order(self):
        from pathlib import Path
        from build_homepage_locales import load_registry, locale_by_code
        from render_doc_pages import build_page, PAGES
        registry = load_registry(Path(__file__).resolve().parent.parent)
        page = next(page for page in PAGES if page['slug'] == 'status')
        for code in ('en', 'ar'):
            with self.subTest(locale=code):
                rendered = build_page(
                    page, '# Status\n\n## First topic\n\n[Link](STATUS.md)',
                    {}, registry, locale_by_code(registry, code))
                self.assertLess(rendered.index('class="doc-toc"'),
                                rendered.index('class="doc-content"'))
                self.assertIn('<a href="#first-topic">First topic</a>', rendered)
                self.assertIn('id="first-topic"', rendered)

    def test_all_document_routes_use_native_brand_layout(self):
        from pathlib import Path
        from build_homepage_locales import load_registry, locale_by_code
        from render_doc_pages import build_page, PAGES, document_url, route_for
        registry = load_registry(Path(__file__).resolve().parent.parent)
        for locale_code in ('en', 'ko', 'ja'):
            locale = locale_by_code(registry, locale_code)
            for page in PAGES:
                if document_url(registry, locale, route_for(page)) is None:
                    continue  # Partial translation coverage is explicit in locale registry.
                with self.subTest(locale=locale_code, route=page['slug']):
                    source = (Path(__file__).resolve().parent.parent / 'site/docs-hub.json').read_text() if page['slug'] == 'docs' else '# Example\n\nThis is text.'
                    markup = build_page(page, source, {}, registry, locale)
                    self.assertIn('reading-design.css', markup)
                    self.assertIn(f'class="site-reading doc-{page["slug"]}"', markup)
                    self.assertIn('class="doc-main"', markup)
                    self.assertIn('class="doc-header"', markup)
                    self.assertIn('site-theme.css', markup)
                    self.assertIn('theme-toggle.js', markup)
                    self.assertIn('doc-diagrams.js', markup)

    def test_only_docs_hub_opts_into_shared_locale_sections(self):
        from pathlib import Path
        from build_homepage_locales import load_registry
        from render_doc_pages import build_page, PAGES, document_variants, localized_metadata, route_for
        root = Path(__file__).resolve().parent.parent
        registry = load_registry(root)
        for page in PAGES:
            route = route_for(page)
            for locale in document_variants(registry, route):
                with self.subTest(locale=locale["code"], route=route):
                    if page["slug"] == "docs":
                        metadata = localized_metadata(page, locale, route)
                        source = (root / metadata["repo_source"]).read_text()
                        result = build_page(page, source, {}, registry, locale)
                        self.assertIn('data-locale-shared-sections="machine-resources more-resources"', result)
                        for anchor in ("machine-resources", "more-resources"):
                            self.assertEqual(result.count(f'id="{anchor}"'), 1)
                    else:
                        result = build_page(page, '# Example', {}, registry, locale)
                        self.assertNotIn("data-locale-shared-sections", result)

    def test_base_styles_are_shared_but_homepage_visuals_are_scoped(self):
        from pathlib import Path
        root = Path(__file__).resolve().parent.parent
        reading = (root / 'site' / 'reading-design.css').read_text()
        self.assertIn('.site-reading', reading)
        self.assertNotIn('.site-home', reading)
        homepage = (root / 'site' / 'homepage.css').read_text()
        self.assertIn('.site-home', homepage)
        self.assertNotIn('.site-reading', homepage)


class MarkdownAlternates(unittest.TestCase):
    def test_pages_alternates_use_the_document_registry_and_work_from_nested_routes(self):
        from pathlib import Path
        from tempfile import TemporaryDirectory
        from build_homepage_locales import BASE_URL, load_registry
        from llms_v2 import build_mirrors
        from render_doc_pages import PAGES, document_path, document_variants, localized_metadata, route_for

        root = Path(__file__).resolve().parent.parent
        registry = load_registry(root)
        with TemporaryDirectory() as folder:
            site = Path(folder)

            def stage(route, name, source):
                (site / route).mkdir(parents=True, exist_ok=True)
                (site / route / "index.html").write_text("<html></html>", encoding="utf-8")
                target = site / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes((root / source).read_bytes())

            stage("", "readme.txt", "README.md")
            stage("ko/", "readme.ko.txt", "README.ko.md")
            for page in PAGES:
                route = route_for(page)
                for locale in document_variants(registry, route):
                    meta = localized_metadata(page, locale, route)
                    stage(document_path(registry, locale, route), meta["source"], meta["repo_source"])

            alternates = build_mirrors(root, site, check_only=False)
            self.assertEqual(set(alternates), {p.relative_to(site).as_posix() for p in site.rglob("index.html")})
            self.assertIn(f"]({BASE_URL}status/index.md)", (site / "index.md").read_text(encoding="utf-8"))
            self.assertIn(f"]({BASE_URL}release-contract.json)",
                          (site / "compatibility/index.md").read_text(encoding="utf-8"))
            for prefix in ("", "ko/"):
                hub = (site / prefix / "docs/index.md").read_text(encoding="utf-8")
                self.assertTrue(hub.startswith("# "))
                self.assertIn(f"]({BASE_URL}{prefix}status/)", hub)
                self.assertIn(f"]({BASE_URL}{prefix}compatibility/)", hub)
            self.assertEqual((site / "readme.txt").read_bytes(), (root / "README.md").read_bytes())
            build_mirrors(root, site, check_only=True)
            (site / "ko/docs/index.md").write_text("{}", encoding="utf-8")
            with self.assertRaisesRegex(RuntimeError, "drifted"):
                build_mirrors(root, site, check_only=True)

    def test_prose_links_keep_fragments_and_leave_examples_and_remote_targets_alone(self):
        from llms_v2 import markdown_links
        from doc_markdown import REPOSITORY_URL
        examples = "`[x](demo.md)`\n```md\n[x](demo.md)\n```\n[local](#test) [web](https://example.org/a)\n[mail](mailto:a@example.org) [external](//example.org/a)\n"
        sample = "[docs](../docs/) [task](TEST_LAB.md#test) ![image](../demo.gif)\n" + examples
        actual = markdown_links(sample, "docs/SOURCE.md", {})
        self.assertEqual(actual, f"[docs]({REPOSITORY_URL}/tree/main/docs) "
                         f"[task]({REPOSITORY_URL}/blob/main/docs/TEST_LAB.md#test) "
                         "![image](https://raw.githubusercontent.com/Eun-si123/teamforge-unity-collab/main/demo.gif)\n" + examples)

class GeneratedMarkdownLinkIntegrity(unittest.TestCase):
    def test_independent_output_checker_rejects_missing_target_and_escaped_relative_path(self):
        import importlib.util
        from pathlib import Path
        from tempfile import TemporaryDirectory
        module_path = Path(__file__).resolve().parent / "verify-agent-site.py"
        spec = importlib.util.spec_from_file_location("verify_agent_site", module_path)
        verifier = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(verifier)
        with TemporaryDirectory() as directory:
            root = Path(directory)
            docs = root / "ko" / "docs"
            docs.mkdir(parents=True)
            target = root / "status"
            target.mkdir()
            (target / "index.html").write_text("Status")
            (target / "index.md").write_text("# Status")
            mirror = docs / "index.md"
            body = (
                "[relative](../../status/index.md)\n"
                "[absolute](" + verifier.BASE_URL + "status/)\n"
                "[external](https://example.org/missing)\n"
                "[anchor](#heading)\n"
                "`[example](missing.md)`\n"
                "```md\n[example](missing.md)\n```\n"
                "[demo]: ../../status/index.md\n"
            )
            mirror.write_text(body)
            self.assertEqual(verifier.verify_markdown_outputs(root), (2, 3))
            for bad in ("[missing](missing.md)", "[missing](" + verifier.BASE_URL + "missing.md)",
                        "[escape](../../../other.md)", "[empty](../../status/empty.md)"):
                with self.subTest(bad=bad):
                    (target / "empty.md").write_text("")
                    mirror.write_text(body + bad)
                    with self.assertRaisesRegex(SystemExit, "invalid local link"):
                        verifier.verify_markdown_outputs(root)

if __name__ == '__main__': unittest.main()
