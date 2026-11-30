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

    def test_real_locale_registry_with_non_utf8_default(self):
        result = self.run_validator('verify_site_locale_data.py', ROOT)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn('locale bundles', result.stdout)

    def test_generated_route_utf8_and_invalid_bytes(self):
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            (root/'i18n').mkdir()
            (root/'i18n/locales.json').write_text('{"locales":[{"path":"","label":"한국어"}]}', encoding='utf-8')
            ids = ('main','demo','collabLab','moveButton','peerMoveButton','lockButton','resetButton','loadDemo','status')
            page = '<h1>한글 · العربية</h1>' + ''.join(f'<div id="{i}"></div>' for i in ids)
            (root/'index.html').write_text(page, encoding='utf-8')
            for slug in ('docs','about','contributing'):
                (root/slug).mkdir()
                (root/slug/'index.html').write_text('<h1>한국어</h1>', encoding='utf-8')
            result = self.run_validator('verify-site-experience.py', root)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn('Verified 4 human routes', result.stdout)
            (root/'docs/index.html').write_bytes(b'<h1>\xff</h1>')
            result = self.run_validator('verify-site-experience.py', root)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('UnicodeDecodeError', result.stderr)

if __name__ == '__main__':
    unittest.main()
