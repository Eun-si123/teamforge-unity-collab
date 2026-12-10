#!/usr/bin/env python3
"""Add the same local tab icon to published TeamForge routes after rendering."""
from pathlib import Path
import sys

ICON = '<link rel="icon" type="image/svg+xml" href="https://eun-si123.github.io/teamforge-unity-collab/assets/teamforge-cube.svg">'


def apply(root: Path) -> None:
    if not (root / "assets/teamforge-cube.svg").is_file():
        raise SystemExit("Missing TeamForge favicon asset.")
    for page in sorted(root.rglob("index.html")):
        text = page.read_text(encoding="utf-8")
        if text.count(ICON) == 1:
            continue
        if text.count("</head>") != 1:
            raise SystemExit(f"Missing or ambiguous head in {page.relative_to(root)}")
        page.write_text(text.replace("</head>", "  " + ICON + "\n</head>", 1), encoding="utf-8")


if __name__ == "__main__":
    apply(Path(sys.argv[1]))
