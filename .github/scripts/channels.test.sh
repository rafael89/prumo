#!/usr/bin/env bash
# Exercise the publication policy without contacting GitHub or Docker.
set -Eeuo pipefail
cd "$(dirname "$0")"
export GITHUB_REPOSITORY=owner/prumo API_CHANGED=true WORKER_CHANGED=true FRONTEND_CHANGED=true
export GITHUB_OUTPUT
GITHUB_OUTPUT=$(mktemp)
trap 'rm -f "$GITHUB_OUTPUT"' EXIT

git() {
  case "$1 $2" in
    'rev-parse HEAD'|'rev-parse refs/tags/v1.10.0^{commit}') echo abcdef1 ;;
    'ls-remote --exit-code') echo "$MAIN" ;;
    'ls-remote --tags') printf 'abcdef1\trefs/tags/v%s\n' 1.9.0 1.10.0 2.0.0-rc.1 ;;
    'tag --merged') printf '%s\n' v1.9.0 1.10.0 v2.0.0-beta ;;
    'rev-list --count') echo "$DISTANCE" ;;
    'merge-base --is-ancestor') return 0 ;;
    *) echo "Unexpected git call: $*" >&2; return 2 ;;
  esac
}
docker() {
  case "$1" in
    manifest) [[ -n "${EXISTING:-}" ]] || { echo 'no such manifest'; return 1; } ;;
    inspect) echo "$EXISTING" ;;
    image) echo "${5%:*}@sha256:abcd" ;;
    push|tag|pull) echo "$*" ;;
    *) return 2 ;;
  esac
}
export -f git docker

[[ "$(DISTANCE=3 GITHUB_REF=refs/heads/main bash version.sh)" == edge_version=1.10.0-dev.3 ]]
[[ "$(DISTANCE=0 GITHUB_REF=refs/tags/v1.10.0 bash version.sh)" == $'release=1.10.0\nedge_version=1.10.0' ]]

export MAIN=abcdef1
result=$(RELEASE='' WORKER_CHANGED=false bash publish.sh)
[[ "$result" == *prumo-api:edge* && "$result" != *worker* && "$result" != *:latest* ]]
grep -q '^frontend_image=ghcr.io/owner/prumo-frontend@sha256:' "$GITHUB_OUTPUT"

result=$(RELEASE=1.10.0 bash publish.sh)
[[ "$result" == *'tag prumo-frontend:edge ghcr.io/owner/prumo-frontend:edge'* ]]
[[ $(grep -c '^push .*:latest$' <<< "$result") == 3 ]]
[[ $(grep -c '^push .*:1.10.0$' <<< "$result") == 3 ]]

result=$(MAIN=abcdef2 RELEASE=1.9.0 bash publish.sh)
[[ "$result" == *:1.9.0* && "$result" != *:edge* && "$result" != *:latest* ]]
result=$(MAIN=abcdef2 RELEASE=1.10.0 EXISTING=abcdef1 bash publish.sh)
[[ "$result" == *:latest* && "$result" != *:edge* && "$result" != *'push ghcr.io/owner/prumo-api:1.10.0'* ]]
if RELEASE=1.10.0 EXISTING=abcdef2 bash publish.sh > /dev/null 2>&1; then exit 1; fi
echo 'Channel tests passed'
