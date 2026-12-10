#!/usr/bin/env python3
"""Check generated human routes, fragments, assets and progressive-enhancement contracts."""
from html.parser import HTMLParser
from pathlib import Path
from urllib.parse import urlsplit, unquote
import sys
import json

BASE = 'https://eun-si123.github.io/teamforge-unity-collab/'
class Page(HTMLParser):
    def __init__(self, text):
        self.duplicate_ids = set()
        super().__init__()
        self.links, self.assets, self.ids, self.videos, self.h1 = [], [], set(), [], 0
        self.icons = []
        self.feed(text)
    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if identifier := attrs.get('id'):
            if identifier in self.ids:
                self.duplicate_ids.add(identifier)
            self.ids.add(identifier)
        if tag == 'h1': self.h1 += 1
        if tag == 'a' and 'href' in attrs: self.links.append(attrs['href'])
        if tag in ('script', 'img', 'source') and attrs.get('src'): self.assets.append(attrs['src'])
        if tag == 'video':
            self.videos.append(attrs)
            if attrs.get('poster'): self.assets.append(attrs['poster'])
        if tag == 'link' and 'icon' in attrs.get('rel', '').split():
            self.icons.append((attrs.get('type'), attrs.get('href')))
            if attrs.get('href'):
                self.assets.append(attrs['href'])
        if tag == 'link' and attrs.get('rel') == 'stylesheet': self.assets.append(attrs['href'])

def verify(root):
    root = root.resolve()
    pages = {p.resolve(): Page(p.read_text(encoding='utf-8')) for p in root.rglob('*.html') if not p.name.startswith('__')}
    errors = []
    routes = {p: page for p, page in pages.items() if p.name == 'index.html'}
    for path, page in routes.items():
        label = str(path.relative_to(root))
        if page.h1 != 1: errors.append(f'{label}: expected one h1, got {page.h1}')
        if page.icons != [('image/svg+xml', BASE + 'assets/teamforge-cube.svg')]:
            errors.append(f'{label}: expected one project-scoped TeamForge SVG favicon')
        for href in page.links + page.assets:
            url = urlsplit(href)
            if url.scheme and not href.startswith(BASE): continue
            if href.startswith('//'): continue
            relative = url.path
            if relative.startswith('/teamforge-unity-collab/'): relative = relative[len('/teamforge-unity-collab/'):]
            target = root / relative.lstrip('/') if url.scheme or relative.startswith('/') else path.parent / relative
            if not relative: target = path
            if target.is_dir(): target /= 'index.html'
            target = target.resolve()
            if not target.is_relative_to(root) or not target.exists():
                errors.append(f'{label}: missing local target {href}')
            elif url.fragment and target in pages and unquote(url.fragment) not in pages[target].ids:
                errors.append(f'{label}: missing fragment {href}')
        for video in page.videos:
            if 'autoplay' in video or video.get('preload') != 'none' or 'controls' not in video:
                errors.append(f'{label}: evidence video must be user-controlled and not eagerly loaded')
        for identifier in sorted(page.duplicate_ids):
            errors.append(f'{label}: duplicate id {identifier!r}')
    registry = json.loads((root / 'i18n/locales.json').read_text(encoding='utf-8'))
    for locale in [item['path'] for item in registry['locales'] if item.get('publish', True)]:
        page = routes[root / locale / 'index.html']
        required = {'main', 'demo', 'status'}
        if required - page.ids: errors.append(f'{locale}: missing landing targets {required - page.ids}')
    for slug in ('docs', 'about', 'contributing'):
        if root / slug / 'index.html' not in routes: errors.append(f'missing {slug} route')
    if errors: raise SystemExit('\n'.join(errors))
    print(f'Verified {len(routes)} human routes: single titles, local links/fragments/assets, landing targets and user-controlled evidence video.')

if __name__ == '__main__': verify(Path(sys.argv[1]))
