"""Shared Git text reader for generated site discovery outputs."""
from pathlib import Path
import subprocess


def git_output(repo_root: Path, *args: str) -> str:
    return subprocess.check_output(
        ["git", *args],
        cwd=repo_root,
        encoding="utf-8",
        errors="strict",
        stderr=subprocess.STDOUT,
    ).strip()

