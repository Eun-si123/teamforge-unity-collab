#!/usr/bin/env python3
"""Apply llms.txt v2 discovery links and Markdown mirrors to TeamForge Pages."""

from __future__ import annotations

import argparse
import json
import re
from pathlib import Path
from urllib.parse import urlsplit

from build_homepage_locales import BASE_URL, REPOSITORY_URL, load_registry, locales
from doc_markdown import FENCE_RE, resolve_link
from render_doc_pages import (
    PAGES, document_path, document_variants, locale_documents, localized_metadata, route_for,
)

RAW_URL = REPOSITORY_URL.replace("github.com", "raw.githubusercontent.com") + "/main/"
HEAD_START = "<!-- teamforge-llms-v2:start -->"
HEAD_END = "<!-- teamforge-llms-v2:end -->"
SEMANTIC_SITEMAP_ALTERNATE = (
    f'<link rel="alternate" type="text/markdown" href="{BASE_URL}sitemap.md" '
    'title="TeamForge semantic sitemap">'
)
SEMANTIC_SITEMAP_RELATED = (
    f'<link rel="related" type="text/markdown" href="{BASE_URL}sitemap.md" '
    'title="TeamForge semantic sitemap">'
)

LLMS_LINK_RE = re.compile(
    r"^- \[[^\]]+\]\(([^)]+)\)(?:: .+)?$"
)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("repo_root", type=Path)
    parser.add_argument("site_root", type=Path)
    parser.add_argument(
        "--check",
        action="store_true",
        help="Verify v2 mirrors/discovery without modifying generated files.",
    )
    return parser.parse_args()


def remove_marker_block(text: str) -> str:
    end = HEAD_END + "\n"
    while HEAD_START in text and end in text:
        before, remainder = text.split(HEAD_START, 1)
        _, after = remainder.split(end, 1)
        text = before + after
    return text


def page_sources(registry: dict, site_root: Path):
    """Use the same routes, source files and translations as the HTML renderer."""
    routes = {route_for(page) for page in PAGES}
    for locale in locales(registry, published_only=True):
        extra = locale_documents(locale).keys() - routes
        if extra:
            raise RuntimeError(f"unrecognized localized document routes: {sorted(extra)}")
        suffix = "" if locale["code"] == registry["defaultLocale"] else "." + locale["code"]
        name = f"readme{suffix}.txt"
        if not suffix or (site_root / name).is_file():
            yield locale["path"], {"source": name, "repo_source": f"README{suffix}.md"}, locale
    for page in PAGES:
        route = route_for(page)
        for locale in document_variants(registry, route):
            meta = localized_metadata(page, locale, route)
            path = document_path(registry, locale, route)
            if not path or path.startswith("/") or not path.endswith("/"):
                raise RuntimeError(f"invalid document route: {path!r}")
            yield path, dict(meta, slug=page["slug"]), locale


def hub_markdown(data: dict, heading: str, locale: dict) -> str:
    """The hub source is navigation data, not a Markdown document."""
    routes = {REPOSITORY_URL + "/blob/main/" + p["repo_source"]: route_for(p) for p in PAGES}

    def link(item):
        path = routes.get(item["href"], item["href"])
        spec = locale.get("documents", {}).get(path)
        url = path if path.startswith("https://") else BASE_URL + (spec["path"] if spec else path)
        return f"[{item['label']}]({url})"

    lines = ["# " + heading]
    for group in data["groups"]:
        lines.extend(["", "## " + group["heading"], ""])
        lines.extend(f"- {link(item)} — {item['description']}" for item in group["links"])
    if data.get("languageShortcut"):
        lines.extend(["", data["languageShortcut"]])
    for section in data["sections"]:
        lines.extend(["", "## " + section["heading"]])
        for paragraph in section["paragraphs"]:
            lines.extend(["", " · ".join(map(link, paragraph))])
    return "\n".join(lines) + "\n"


# Match this site's inline Markdown syntax, including badges inside links.
INLINE_TARGET = re.compile(r"`[^`\n]*`|(?P<opener>!\[[^\]\n]*\]\(|\]\()(?P<url>[^\s()]+)\)")


def markdown_links(text: str, source: str, variants: dict[str, str]) -> str:
    """Rebase repository-relative prose links when moving a document to Pages."""
    def replace(match: re.Match[str]) -> str:
        target = match["url"]
        if not target or target.startswith(("#", "/", "?")) or urlsplit(target).scheme:
            return match[0]
        url = resolve_link(target, source)
        if match["opener"].startswith("!"):
            url = url.replace(REPOSITORY_URL + "/blob/main/", RAW_URL, 1)
        # Keep fragments on the original document, where the heading IDs belong.
        return match["opener"] + variants.get(url, url) + ")"

    result = []
    fenced = False
    for line in text.splitlines(keepends=True):
        if FENCE_RE.match(line):
            fenced = not fenced
            result.append(line)
        else:
            result.append(line if fenced else INLINE_TARGET.sub(replace, line))
    return "".join(result)


def mirror_path(site_root: Path, route: str) -> Path:
    return site_root / route / "index.md" if route else site_root / "index.md"


def html_path(site_root: Path, route: str) -> Path:
    return site_root / route / "index.html" if route else site_root / "index.html"


def build_mirrors(
    repo_root: Path,
    site_root: Path,
    *,
    check_only: bool,
) -> dict[str, str]:
    """Build Markdown page variants and return HTML-relative-path -> Markdown URL."""
    alternate_by_html: dict[str, str] = {}

    pages = list(page_sources(load_registry(repo_root), site_root))
    variants = {
        REPOSITORY_URL + "/blob/main/" + meta["repo_source"]: BASE_URL + route + "index.md"
        for route, meta, _ in pages
    }
    for name in ("release-contract.json", "builds/published-candidate.json"):
        variants[REPOSITORY_URL + "/blob/main/" + name] = BASE_URL + Path(name).name
    for route, meta, locale in pages:
        source_name = meta["source"]
        source = site_root / source_name
        html = html_path(site_root, route)
        destination = mirror_path(site_root, route)

        if not source.is_file() or source.stat().st_size == 0:
            raise RuntimeError(f"llms.txt v2 source mirror is missing: {source_name}")
        if not html.is_file() or html.stat().st_size == 0:
            raise RuntimeError(
                f"llms.txt v2 HTML page is missing for route {route or '/'}: {html}"
            )

        content = source.read_text(encoding="utf-8")
        if meta.get("slug") == "docs":
            content = hub_markdown(json.loads(content), meta["heading"], locale)
        else:
            content = markdown_links(content, meta["repo_source"], variants)
        if check_only:
            if not destination.is_file():
                raise RuntimeError(f"llms.txt v2 Markdown mirror is missing: {destination}")
            if destination.read_text(encoding="utf-8") != content:
                raise RuntimeError(
                    f"llms.txt v2 Markdown mirror drifted from {source_name}: {destination}"
                )
        else:
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_text(content, encoding="utf-8")

        html_relative = html.relative_to(site_root).as_posix()
        alternate_by_html[html_relative] = BASE_URL + route + "index.md"

    return alternate_by_html


def head_block(markdown_url: str | None) -> str:
    lines = [
        HEAD_START,
        f'  <link rel="describedby" href="{BASE_URL}llms.txt">',
    ]
    if markdown_url is not None:
        lines.append(
            f'  <link rel="alternate" type="text/markdown" href="{markdown_url}">'
        )
    lines.append(HEAD_END)
    return "\n".join(lines)


def apply_html_discovery(
    site_root: Path,
    alternate_by_html: dict[str, str],
    *,
    check_only: bool,
) -> int:
    touched = 0
    for path in sorted(site_root.rglob("*.html")):
        text = path.read_text(encoding="utf-8")
        if "</head>" not in text:
            continue

        relative = path.relative_to(site_root).as_posix()
        markdown_url = alternate_by_html.get(relative)
        expected = head_block(markdown_url)

        if check_only:
            if expected not in text:
                raise RuntimeError(
                    f"llms.txt v2 discovery links are missing or stale in {relative}"
                )
            if markdown_url and SEMANTIC_SITEMAP_ALTERNATE in text:
                raise RuntimeError(
                    f"{relative} still advertises sitemap.md as the page's Markdown alternate"
                )
        else:
            text = remove_marker_block(text)
            # Before v2, the homepage advertised the semantic sitemap as a Markdown
            # alternate. Keep it discoverable, but do not let agents mistake it for
            # the Markdown representation of the current page.
            text = text.replace(
                SEMANTIC_SITEMAP_ALTERNATE,
                SEMANTIC_SITEMAP_RELATED,
            )
            text = text.replace("</head>", expected + "\n</head>", 1)
            path.write_text(text, encoding="utf-8")

        touched += 1

    if touched == 0:
        raise RuntimeError("llms.txt v2 discovery found no HTML pages")
    return touched


def validate_llms_structure(site_root: Path) -> int:
    path = site_root / "llms.txt"
    if not path.is_file() or path.stat().st_size == 0:
        raise RuntimeError("generated site is missing llms.txt")

    text = path.read_text(encoding="utf-8-sig")
    lines = text.splitlines()
    nonblank = [idx for idx, line in enumerate(lines) if line.strip()]
    if not nonblank:
        raise RuntimeError("llms.txt is empty")

    first = nonblank[0]
    if not lines[first].startswith("# ") or lines[first].startswith("## "):
        raise RuntimeError("llms.txt v2 must start with a single H1")

    h1_count = 0
    first_h2: int | None = None
    for idx, line in enumerate(lines):
        stripped = line.strip()
        if stripped.startswith("# "):
            h1_count += 1
            if idx != first:
                raise RuntimeError("llms.txt v2 permits only the initial H1")
        if stripped.startswith("###"):
            raise RuntimeError(
                f"llms.txt v2 H2 file-list sections must not contain H3+ headings: line {idx + 1}"
            )
        if stripped.startswith("## ") and first_h2 is None:
            first_h2 = idx

    if h1_count != 1:
        raise RuntimeError(f"llms.txt v2 requires exactly one H1, found {h1_count}")

    summary_idx = next(
        (idx for idx in nonblank if idx > first),
        None,
    )
    if summary_idx is None or not lines[summary_idx].lstrip().startswith("> "):
        raise RuntimeError("llms.txt v2 should place a blockquote summary after the H1")

    if first_h2 is None:
        raise RuntimeError("llms.txt v2 requires at least one H2 file-list section")

    section_name: str | None = None
    section_links = 0
    total_links = 0
    internal_links: list[str] = []

    for idx in range(first_h2, len(lines)):
        stripped = lines[idx].strip()
        if not stripped:
            continue
        if stripped.startswith("## "):
            if section_name is not None and section_links == 0:
                raise RuntimeError(f"llms.txt v2 section has no links: {section_name}")
            section_name = stripped[3:].strip()
            section_links = 0
            continue
        match = LLMS_LINK_RE.match(stripped)
        if match is None:
            raise RuntimeError(
                "llms.txt v2 H2 sections may contain only Markdown file-list bullets; "
                f"line {idx + 1}: {stripped!r}"
            )
        section_links += 1
        total_links += 1
        target = match.group(1)
        if target.startswith(BASE_URL):
            internal_links.append(target)

    if section_name is not None and section_links == 0:
        raise RuntimeError(f"llms.txt v2 section has no links: {section_name}")

    for url in internal_links:
        relative = url[len(BASE_URL):].split("#", 1)[0].split("?", 1)[0]
        target = site_root / relative
        if not target.is_file():
            raise RuntimeError(f"llms.txt points to missing generated resource: {url}")

    return total_links


def apply_llms_v2(
    repo_root: Path,
    site_root: Path,
    *,
    check_only: bool = False,
) -> tuple[int, int, int]:
    repo_root = repo_root.resolve()
    site_root = site_root.resolve()

    alternate_by_html = build_mirrors(
        repo_root,
        site_root,
        check_only=check_only,
    )
    html_count = apply_html_discovery(
        site_root,
        alternate_by_html,
        check_only=check_only,
    )
    link_count = validate_llms_structure(site_root)
    return len(alternate_by_html), html_count, link_count


def main() -> None:
    args = parse_args()
    mirrors, html_pages, llms_links = apply_llms_v2(
        args.repo_root,
        args.site_root,
        check_only=args.check,
    )
    verb = "Verified" if args.check else "Applied"
    print(
        f"{verb} llms.txt v2 compatibility: "
        f"{mirrors} Markdown mirrors, {html_pages} HTML discovery pages, "
        f"{llms_links} llms.txt resource links."
    )


if __name__ == "__main__":
    main()
