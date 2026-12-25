"""Exercise actual validators in a non-UTF-8 default Python locale."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]

class SiteUtf8Tests(unittest.TestCase):
    def run_validator(self, script, root):
        env = {**os.environ, 'PYTHONUTF8': '0', 'PYTHONCOERCECLOCALE': '0',
               'LC_ALL': 'C', 'PYTHONIOENCODING': 'utf-8'}
        return subprocess.run([sys.executable, '-X', 'utf8=0', str(ROOT/'scripts'/script), str(root)],
                              env=env, capture_output=True, encoding='utf-8', timeout=30)

    def test_git_reader_preserves_utf8_and_failure_semantics(self):
        from site_git import git_output
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            subprocess.run(["git", "init", "-q", str(root)], check=True)
            subprocess.run(["git", "-C", str(root), "-c", "user.name=Fixture",
                            "-c", "user.email=fixture@example.invalid",
                            "commit", "--allow-empty", "-qm", "한글 · العربية"], check=True)
            self.assertEqual(git_output(root, "log", "-1", "--format=%s"), "한글 · العربية")
            with self.assertRaises(subprocess.CalledProcessError) as caught:
                git_output(root, "rev-parse", "--verify", "refs/heads/nonexistent-fixture")
            self.assertNotEqual(caught.exception.returncode, 0)
            self.assertTrue(caught.exception.output)
            env = {**os.environ, "PYTHONUTF8": "0", "PYTHONCOERCECLOCALE": "0",
                   "LC_ALL": "C", "PYTHONIOENCODING": "utf-8"}
            result = subprocess.run([sys.executable, "-X", "utf8=0", "-c",
                "from site_git import git_output; from pathlib import Path; import sys; "
                "print(git_output(Path(sys.argv[1]), 'log', '-1', '--format=%s'))", str(root)],
                cwd=ROOT / "scripts", env=env, capture_output=True, encoding="utf-8", timeout=30)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(result.stdout.strip(), "한글 · العربية")

    def test_real_locale_registry_with_non_utf8_default(self):
        result = self.run_validator('verify_site_locale_data.py', ROOT)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('Verified 20 locale homepage manifests', result.stdout)

    def test_duplicate_fragment_targets_fail_only_within_one_route(self):
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            base = 'https://eun-si123.github.io/teamforge-unity-collab/'
            favicon = '<link rel="icon" type="image/svg+xml" href="' + base + 'assets/teamforge-cube.svg">'
            (root / 'assets').mkdir()
            (root / 'assets/teamforge-cube.svg').write_text('<svg/>', encoding='utf-8')
            (root / 'i18n').mkdir()
            (root / 'i18n/locales.json').write_text('{"locales":[{"path":""}]}', encoding='utf-8')
            page = favicon + '<h1>도움말</h1><div id="지원"></div>'
            (root / 'index.html').write_text(
                page + '<div id="main"></div><div id="demo"></div><div id="status"></div>',
                encoding='utf-8')
            for slug in ('docs', 'about', 'contributing'):
                (root / slug).mkdir()
                (root / slug / 'index.html').write_text(page + '<a href="#지원">지원</a>', encoding='utf-8')
            valid = self.run_validator('verify-site-experience.py', root)
            self.assertEqual(valid.returncode, 0, valid.stderr)

            (root / 'docs/index.html').write_text(page + '<section id="지원"></section>', encoding='utf-8')
            invalid = self.run_validator('verify-site-experience.py', root)
            self.assertNotEqual(invalid.returncode, 0, valid.stdout)
            self.assertIn("docs/index.html: duplicate id '지원'", invalid.stderr.replace(os.sep, '/'))

    def test_generated_route_utf8_and_invalid_bytes(self):
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            (root/'i18n').mkdir()
            (root/'i18n/locales.json').write_text('{"locales":[{"path":"","label":"한국어"}]}', encoding='utf-8')
            ids = ('main','demo','status')
            page = '<head></head><h1>한글 · العربية</h1>' + ''.join(f'<div id="{i}"></div>' for i in ids)
            (root/'index.html').write_text(page, encoding='utf-8')
            for slug in ('docs','about','contributing'):
                (root/slug).mkdir()
                (root/slug/'index.html').write_text('<head></head><h1>한국어</h1>', encoding='utf-8')
            asset = root / 'assets/teamforge-cube.svg'
            asset.parent.mkdir()
            source = (ROOT / 'site/assets/teamforge-cube.svg').read_bytes()
            asset.write_bytes(source)
            for _ in range(2):  # Reapplying must not duplicate the icon.
                setup = self.run_validator('add-site-favicon.py', root)
                self.assertEqual(setup.returncode, 0, setup.stderr)
            result = self.run_validator('verify-site-experience.py', root)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn('Verified 4 human routes', result.stdout)
            asset.unlink()
            missing = self.run_validator('verify-site-experience.py', root)
            self.assertNotEqual(missing.returncode, 0)
            self.assertIn('missing local target', missing.stderr)
            asset.write_bytes(source)
            (root/'docs/index.html').write_bytes(b'<h1>\xff</h1>')
            result = self.run_validator('verify-site-experience.py', root)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('UnicodeDecodeError', result.stderr)

if __name__ == '__main__':
    unittest.main()
