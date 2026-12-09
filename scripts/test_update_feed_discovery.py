import importlib.util
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from llms_v2 import apply_html_discovery


def load_update_feed_discovery():
    spec = importlib.util.spec_from_file_location(
        "update_feed_discovery", Path(__file__).with_name("add-update-feed-discovery.py")
    )
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class FeedDiscoveryTests(unittest.TestCase):
    def setUp(self):
        self.feed = load_update_feed_discovery()
        base = self.feed.BASE_URL
        self.homepage = (
            f'<html><head><title>Example</title></head><body>'
            f'<a href="{base}feed.atom">Separate feed link</a>'
            f'<a class="btn" href="{base}llms-full.txt">Full AI context</a>'
            '</body></html>\n'
        )

    def test_second_full_discovery_pass_keeps_homepage_and_locale_bytes(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            homepage = root / "index.html"
            locale = root / "ko.html"
            homepage.write_text(self.homepage, encoding="utf-8")
            locale.write_text("<html><head><title>한국어</title></head></html>\n", encoding="utf-8")
            alternate = {"index.html": self.feed.BASE_URL + "index.md"}

            def run_discovery():
                homepage.write_text(
                    self.feed.advertise_homepage(homepage.read_text(encoding="utf-8")),
                    encoding="utf-8",
                )
                apply_html_discovery(root, alternate, check_only=False)
                return homepage.read_bytes(), locale.read_bytes()

            first = run_discovery()
            self.assertEqual(run_discovery(), first)
            rendered = first[0].decode()
            for term in ("application/atom+xml", "application/rss+xml", ">Update feed</a>", ">Separate feed link</a>"):
                self.assertEqual(rendered.count(term), 1)

    def test_consolidates_historical_duplicate_buttons_at_the_generated_anchor(self):
        first = self.feed.advertise_homepage(self.homepage)
        link = f'\n          <a class="btn" href="{self.feed.BASE_URL}feed.atom">Update feed</a>'
        previous = first.replace(link, link * 3, 1)
        self.assertEqual(self.feed.advertise_homepage(previous), first)


if __name__ == "__main__":
    unittest.main()
