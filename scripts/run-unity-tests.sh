#!/usr/bin/env bash
set -euo pipefail

if [[ "${UNITY_EDITOR:-}" != /* || ! -f "$UNITY_EDITOR" || ! -x "$UNITY_EDITOR" ]]; then
  echo "Set UNITY_EDITOR to the absolute Unity 6000.3.x executable file path." >&2
  exit 2
fi
if ! command -v python3 >/dev/null 2>&1; then
  echo "python3 is required to validate Unity EditMode result XML." >&2
  exit 2
fi

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
project_dir="$(cd "$script_dir/../unity-project" && pwd)"
results_root="$script_dir/../artifacts/unity-tests"
mkdir -p "$results_root"
# A unique directory binds evidence to this invocation, even when wrappers run
# concurrently. Keep previous runs available for diagnosis.
results_dir="$(mktemp -d "$results_root/run.XXXXXXXX")"
results_file="$results_dir/editmode-results.xml"
log_file="$results_dir/unity-editor.log"
echo "Unity EditMode artifacts: $results_dir"

"$UNITY_EDITOR" \
  -batchmode \
  -nographics \
  -projectPath "$project_dir" \
  -runTests \
  -testPlatform EditMode \
  -testResults "$results_file" \
  -logFile "$log_file"

python3 - "$results_file" <<'PY'
from collections import Counter
import re
import sys
import xml.etree.ElementTree as ET

try:
    root = ET.parse(sys.argv[1]).getroot()
    if root.tag != "test-run":
        raise ValueError("expected a test-run root")
    counts = {}
    for name in ("total", "passed", "failed", "skipped", "inconclusive"):
        value = root.get(name, "")
        if not re.fullmatch(r"[0-9]+", value):
            raise ValueError(f"invalid or missing {name} count")
        counts[name] = int(value)
    if counts["total"] != sum(counts[name] for name in ("passed", "failed", "skipped", "inconclusive")):
        raise ValueError("inconsistent test counts")
    cases = list(root.iter("test-case"))
    outcomes = Counter(case.get("result") for case in cases)
    if len(cases) != counts["total"] or any(
        outcomes[name.capitalize()] != counts[name]
        for name in ("passed", "failed", "skipped", "inconclusive")
    ):
        raise ValueError("test-run summary differs from the actual NUnit cases")
    # Unity can label a run Skipped:Ignored when optional cases are ignored,
    # even though the remaining cases executed and passed. Never accept an
    # ignored-only run or an unexplained skipped summary.
    result = root.get("result")
    acceptable_summary = result == "Passed" or (
        result == "Skipped:Ignored" and any(
            case.get("result") == "Skipped" and case.get("label") == "Ignored" for case in cases
        )
    )
    if (not acceptable_summary or counts["passed"] == 0
            or counts["failed"] != 0 or counts["inconclusive"] != 0):
        raise ValueError("expected positive passing tests without failures or inconclusive results")
except (OSError, ET.ParseError, ValueError) as error:
    print(f"Unity EditMode result validation failed: {error}", file=sys.stderr)
    sys.exit(1)
PY

echo "Unity EditMode results: $results_file"
