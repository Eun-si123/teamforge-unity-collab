#!/usr/bin/env bash
# Prints the pull request run that already tested, with success, what the Unity
# jobs would test at $1. Reads "<head commit>\t<run>" lines, the newest first.
# Prints nothing if there is none, and the jobs run.
set -euo pipefail

target="$1"
# What the Unity jobs read. Release scripts, documents and the Launcher are not among it,
# so a pull request that changed only those in between costs no second run.
read_by_unity=(
  unity-project unity-package server project-peer package.json
  .github/workflows/unity-tests.yml scripts/find-tested-unity-run.sh
  scripts/add-render-pipelines.mjs scripts/prepare-unity-runner.sh
  scripts/unity-clone-probe.py scripts/test_unity_clone_probe.py scripts/unity-sequential-handoff.sh
  scripts/verify-wp6-editmode-results.py scripts/verify-component-e2e-results.py
  scripts/verify-component-structure-e2e-results.py
)
# Node's own tests do not matter either, but for the one that a Unity test starts.
not_read=(':(exclude)server/test/*.test.mjs' ':(exclude)project-peer/test/*.test.mjs')
started_by_unity=project-peer/test/detached-saved-work-recovery.test.mjs
for path in "${read_by_unity[@]}"; do
  git rev-parse --quiet --verify "$target:$path" > /dev/null || { echo "$path is gone, so nothing is skipped." >&2; exit 0; }
done

while IFS=$'\t' read -r head run; do
  # Only what was merged: a run of any other commit says nothing about this branch.
  git merge-base --is-ancestor "$head" "$target" 2> /dev/null || continue
  if git diff --quiet "$head" "$target" -- "${read_by_unity[@]}" "${not_read[@]}" &&
     git diff --quiet "$head" "$target" -- "$started_by_unity"; then
    echo "$run"
    exit 0
  fi
done
