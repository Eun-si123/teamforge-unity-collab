#!/usr/bin/env bash
# Only wrap the two explicitly selected disposable EditMode invocations.
# Activation/return-license invocations must receive their arguments unchanged.
set -eu
args=("$@")
stage='' project='' token='' run=0
while (($#)); do
  case "$1" in
    -runTests) run=1 ;;
    -projectPath) project=$2; shift ;;
    -teamforgeCiCloneRun) token=$2; shift ;;
    -teamforgeCiCloneProbe) stage=B ;;
    -teamforgeCiReturnToSource) stage=A ;;
  esac
  shift
done
if [[ -z "$stage" || $run != 1 ]]; then exec "${args[@]}"; fi
[[ ${args[0]} == unity-editor ]]
set -o pipefail
caller_umask=$(umask)
umask 077
workspace=$(cd "$(dirname "$0")/.." && pwd -P)
node="$workspace/test-results/host-bridge-node/node"
prepare="$workspace/server/scripts/ci-sequential-handoff.mjs"
evidence="$workspace/test-results/component-structure-e2e"
"$node" "$prepare" prepare "$stage" "$token" "$project"
peer='' file=''
cleanup() {
  if [[ -n "$peer" ]]; then kill "$peer" 2>/dev/null || :; wait "$peer" 2>/dev/null || :; fi
  if [[ -n "$file" ]]; then rm -f -- "$file"; fi
}
trap cleanup EXIT
if [[ "$stage" == B ]]; then
  [[ ! -e "$evidence/version-b-ready.json" ]]
  (cd "$project" && exec "$node" "$workspace/server/scripts/ci-component-structure-peer.mjs" --version-b) &
  peer=$!
  for ((i=0; i<300; i++)); do
    [[ -f "$evidence/version-b-ready.json" ]] && break
    kill -0 "$peer" || exit 1
    sleep 0.1
  done
  [[ -f "$evidence/version-b-ready.json" ]]
fi
root="${XDG_DATA_HOME:-$HOME/.local/share}/TeamForge/Launcher/guest-core/handoff"
mkdir -p -- "$root"
file=$(mktemp "$root/ci-XXXXXXXXXX.json")
digest=$("$node" "$prepare" handoff "$stage" "$token" "$project" "$file")
[[ "$digest" =~ ^[a-f0-9]{64}$ ]]
# The owner-only handoff is already created with its verified 0600 mode.
# Restore normal Editor output permissions before running Unity: its
# existing public evidence and NUnit XML must be readable by the host runner.
umask "$caller_umask"
# Never pass the invitation or credentials in argv or persist the control values.
TEAMFORGE_GUEST_HANDOFF_PATH="$file" TEAMFORGE_GUEST_HANDOFF_SHA256="$digest" "${args[@]}"
[[ ! -e "$file" ]]
if [[ -n "$peer" ]]; then wait "$peer"; peer=''; fi
