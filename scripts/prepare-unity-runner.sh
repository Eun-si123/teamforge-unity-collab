#!/usr/bin/env bash
# Unity images need room for both downloaded layers and extraction. These SDKs
# are unused by this disposable, Linux container-only Unity job.
set -euo pipefail

if [[ "${GITHUB_ACTIONS:-}" != true || "${RUNNER_ENVIRONMENT:-}" != github-hosted || "${RUNNER_OS:-}" != Linux ]]; then
  echo 'Unity disk preparation requires a disposable GitHub-hosted Linux runner.' >&2
  exit 2
fi

docker_root="$(docker info --format '{{.DockerRootDir}}')"
if [[ "$docker_root" != /* ]]; then
  echo 'Docker storage location is unavailable; Unity has not been started.' >&2
  exit 2
fi
minimum_kib=$((30 * 1024 * 1024))
# Skip expensive cleanup only with substantially more headroom than the
# extraction/import prerequisite. Small runner disks keep the original cleanup.
skip_cleanup_kib=$((80 * 1024 * 1024))
read_available_kib() {
  df -Pk "$docker_root" | awk 'NR == 2 { print $4 }'
}
echo 'Docker storage before removing unused hosted SDKs:'
df -h "$docker_root"
if ! before_kib="$(read_available_kib)" || [[ ! "$before_kib" =~ ^(0|[1-9][0-9]{0,14})$ ]]; then
  echo 'Docker available capacity could not be read before preparation; Editor tests are NOT RUN.' >&2
  exit 2
fi
if (( before_kib >= skip_cleanup_kib )); then
  printf 'Docker already has at least 80 GiB free; preserving unused hosted SDKs.\n'
else
  sudo rm -rf -- /usr/share/dotnet /usr/local/lib/android /opt/ghc \
    /usr/share/swift /opt/microsoft/powershell/7 /opt/hostedtoolcache/CodeQL /opt/az
fi

# Retain the same minimum verification and capacity evidence on both paths.
echo 'Docker storage after preparation:'
df -h "$docker_root"

capacity_status=0
available_kib="$(read_available_kib)" || capacity_status=$?
printf 'Docker available capacity: %s KiB (minimum %s KiB).\n' "$available_kib" "$minimum_kib"
if (( capacity_status != 0 )) || [[ ! "$available_kib" =~ ^(0|[1-9][0-9]{0,14})$ ]] || (( available_kib < minimum_kib )); then
  echo 'Less than 30 GiB is available for Unity image extraction and clone import; Editor tests are NOT RUN.' >&2
  exit 2
fi
