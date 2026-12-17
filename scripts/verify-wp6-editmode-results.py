#!/usr/bin/env python3
"""Fail closed if any source-declared WP6 Unity EditMode NUnit test was not run.

The ordinary GameCI step can succeed when a particular test class was not
discovered or was silently skipped. Read *this run's exact source XML* and
require every [Test] method declared in WP6 EditMode C# sources to be Passed.
The workflow can also require exact NUnit methods or enum cases outside WP6.
Do not consume stale artifacts, a clone-only filtered XML, or Unity logs.
"""
import argparse
from collections import Counter
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

MAX_XML_BYTES = 16 * 1024 * 1024
MAX_SOURCE_BYTES = 512 * 1024
NAMESPACE = "EunSung.TeamForge.Tests"
CLASS = re.compile(r"\b(?:public|internal)\s+(?:sealed\s+)?class\s+([A-Za-z_]\w*)\b")
TEST_MARKER = re.compile(r"(?m)^[ \t]*\[Test\][ \t]*$")
TEST_METHOD = re.compile(
    r"(?m)^[ \t]*\[Test\][ \t]*\r?\n"
    r"[ \t]*public[ \t]+(?:void|System\.Collections\.IEnumerator)"
    r"[ \t]+([A-Za-z_]\w*)[ \t]*\("
)


def source_methods(test_directory: Path) -> dict[str, str]:
    if not test_directory.is_dir() or test_directory.is_symlink():
        raise ValueError("WP6 Unity test source directory is missing or redirected")
    expected = {}
    for file in sorted(test_directory.glob("TeamForgeWp6*Tests.cs")):
        if file.is_symlink() or not file.is_file() or file.stat().st_size > MAX_SOURCE_BYTES:
            raise ValueError(f"unsafe WP6 test source: {file.name}")
        source = file.read_text(encoding="utf-8")
        if re.search(r"(?m)^[ \t]*\[(?:TestCase|TestCaseSource|UnityTest)(?:\(|\])", source):
            raise ValueError(f"unsupported WP6 NUnit attribute requires evidence parser update: {file.name}")
        classes = CLASS.findall(source)
        if len(classes) != 1 or classes[0] != file.stem:
            raise ValueError(f"WP6 test class differs from file name: {file.name}")
        methods = TEST_METHOD.findall(source)
        if len(methods) != len(TEST_MARKER.findall(source)) or not methods:
            raise ValueError(f"unrecognized WP6 [Test] declaration: {file.name}")
        for method in methods:
            full_name = f"{NAMESPACE}.{file.stem}.{method}"
            if full_name in expected:
                raise ValueError(f"duplicate WP6 test source declaration: {full_name}")
            expected[full_name] = file.name
    return expected


def verify(results: Path, test_directory: Path, allow_empty_legacy: bool = False,
           required_methods: tuple[str, ...] = (),
           required_cases: tuple[str, ...] = ()) -> tuple[int, int]:
    case_methods = {}
    for name in required_cases:
        match = re.fullmatch(r"(?:[A-Za-z_]\w*\.)+([A-Za-z_]\w*)\([A-Za-z_]\w*\)", name)
        if not match:
            raise ValueError("required NUnit case must name one exact enum value")
        case_methods[name] = match[1]
    expected = source_methods(test_directory)
    if not expected:
        if not allow_empty_legacy:
            raise ValueError("WP6 source test set is empty; this CI gate requires execution evidence")
        if not required_methods and not required_cases:
            print("SKIP: this checkout has no WP6 EditMode NUnit source tests")
            return (0, 0)
    additional = (set(required_methods) | set(required_cases)) - set(expected)
    required_names = set(expected) | additional

    if results.is_symlink() or not results.is_file() or not 0 < results.stat().st_size <= MAX_XML_BYTES:
        raise ValueError("fresh, bounded Unity EditMode test result XML is missing")
    # Avoid parsing expanding entities or unbounded files even if an
    # untrusted artifact changes between stat and open.
    with results.open("rb") as stream:
        raw = stream.read(MAX_XML_BYTES + 1)
    if len(raw) > MAX_XML_BYTES or b"<!DOCTYPE" in raw.upper() or b"<!ENTITY" in raw.upper():
        raise ValueError("Unity result XML is oversized or contains disallowed XML declarations")
    try:
        root = ET.fromstring(raw)
    except ET.ParseError as error:
        raise ValueError(f"malformed Unity EditMode XML: {error}") from error
    if root.tag != "test-run":
        raise ValueError("expected NUnit test-run XML, not a clone/other result file")
    # A fixture can fail in suite teardown after its individual cases passed.
    # Ignore ordinary skipped suites, but never accept a run-level or suite-level failure.
    for node in root.iter():
        if node.tag in {"test-run", "test-suite"} and (
            node.get("result", "").partition(":")[0] == "Failed"
            or node.find("failure") is not None
        ):
            raise ValueError(f"Unity result {node.tag} reports a failure")
    counts = {}
    for label in ("total", "passed", "failed", "skipped", "inconclusive"):
        value = root.get(label, "")
        if not re.fullmatch(r"[0-9]+", value):
            raise ValueError(f"Unity result root lacks a valid {label} count")
        counts[label] = int(value)
    if counts["total"] != sum(counts[name] for name in (
        "passed", "failed", "skipped", "inconclusive"
    )) or counts["passed"] == 0 or counts["failed"] or counts["inconclusive"]:
        raise ValueError("Unity result root reports invalid or failing tests")

    all_cases = list(root.iter("test-case"))
    if len(all_cases) != counts["total"]:
        raise ValueError("Unity result summary differs from actual NUnit test-case count")
    # A correct total is not sufficient: each summary bucket must agree
    # with the actual cases, including cases outside the named WP6 cohort.
    observed = Counter(case.get("result", "") for case in all_cases)
    expected_counts = {label.capitalize(): counts[label] for label in (
        "passed", "failed", "skipped", "inconclusive"
    ) if counts[label]}
    if observed != expected_counts:
        raise ValueError("Unity result summary differs from actual NUnit case outcomes")
    actual = {}
    for case in all_cases:
        name = case.get("fullname", "")
        if name in required_names:
            if name in actual:
                scope = "WP6" if name in expected else "required NUnit"
                raise ValueError(f"duplicate {scope} result: {name}")
            actual[name] = case.get("result", "")
            class_name, short_name = name.rsplit(".", 1)
            if (case.get("methodname") != case_methods.get(name, short_name)
                    or (name in case_methods and (case.get("name") != short_name
                                                 or case.get("classname") != class_name))):
                raise ValueError(f"WP6 test identity mismatched in NUnit XML: {name}")

    missing = sorted(required_names - set(actual))
    invalid = sorted((name, result) for name, result in actual.items()
                     if result != "Passed")
    if missing or invalid:
        detail = []
        if missing:
            detail.append("missing from Unity run: " + ", ".join(missing[:12]))
        if invalid:
            detail.append("not passed: " + ", ".join(
                f"{name}={result}" for name, result in invalid[:12]
            ))
        raise ValueError("; ".join(detail))
    print(f"PASS: {len(expected)} WP6 EditMode test methods in "
          f"{len(set(expected.values()))} source classes actually passed "
          f"(Unity run passed={counts['passed']}, skipped={counts['skipped']})")
    if additional:
        print("PASS: additional required EditMode tests: " + ", ".join(sorted(additional)))
    return (len(expected), len(set(expected.values())))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--results", type=Path, required=True,
                        help="Exact game-ci primary EditMode XML path for this run")
    parser.add_argument("--allow-empty-legacy", action="store_true",
                        help="Explicit compatibility for older branches without WP6 tests; not used by current CI")
    parser.add_argument("--require-method", action="append", default=[],
                        help="Also require this exact non-parameterized NUnit method name")
    parser.add_argument("--require-case", action="append", default=[],
                        help="Also require this exact enum-parameterized NUnit case")
    parser.add_argument("--tests-dir", type=Path,
                        default=Path(__file__).resolve().parent.parent /
                        "unity-package/com.eunsung.teamforge/Tests/Editor")
    args = parser.parse_args()
    try:
        verify(args.results, args.tests_dir, args.allow_empty_legacy,
               tuple(args.require_method), tuple(args.require_case))
    except (OSError, ValueError, UnicodeError) as error:
        print(f"WP6 Unity execution evidence refused: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
