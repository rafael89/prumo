#!/usr/bin/env bash
set -Eeuo pipefail

repository="ghcr.io/${GITHUB_REPOSITORY,,}"
sha=$(git rev-parse HEAD)
services=()
for service in api worker frontend; do
  name="${service^^}_CHANGED"
  if [[ "${!name}" == true ]]; then services+=("$service"); fi
done

push_as() {
  docker tag "$1" "$2"
  docker push "$2"
}

if [[ -n "$RELEASE" ]]; then
  # A retry may reuse a version already published by this commit, never replace it.
  for service in api worker frontend; do
    target="$repository-$service:$RELEASE"
    if result=$(docker manifest inspect "$target" 2>&1); then
      docker pull "$target"
      revision=$(docker inspect -f '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$target")
      [[ "$revision" == "$sha" ]] || { echo "Version conflict: $target" >&2; exit 1; }
    elif grep -Eiq 'manifest unknown|no such manifest|manifest_unknown' <<< "$result"; then
      push_as "prumo-$service:ci" "$target"
    else
      echo "$result" >&2
      exit 1
    fi
  done

  # Recheck remote tags after the build, before promoting the complete release.
  refs=$(git ls-remote --tags --refs origin)
  highest=$(sed -nE 's|^[a-f0-9]+[[:space:]]+refs/tags/v?([0-9.]+)$|\1|p' <<< "$refs" |
    grep -E '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' | sort -V | tail -1)
  if [[ "$highest" == "$RELEASE" ]]; then
    for service in api worker frontend; do
      push_as "$repository-$service:$RELEASE" "$repository-$service:latest"
    done
  fi
fi

main=$(git ls-remote --exit-code origin refs/heads/main | cut -f1)
[[ "$main" == "$sha" ]] || exit 0
for service in "${services[@]}"; do
  target="$repository-$service:edge"
  source="prumo-$service:ci"
  if [[ -n "$RELEASE" && "$service" == frontend ]]; then source=prumo-frontend:edge; fi
  push_as "$source" "$repository-$service:$sha"
  push_as "$source" "$target"
  image=$(docker image inspect --format '{{range .RepoDigests}}{{println .}}{{end}}' "$target" | grep -m1 -F "$repository-$service@sha256:")
  [[ -n "$image" ]]
  echo "${service}_image=$image" >> "$GITHUB_OUTPUT"
done
echo "edge=true" >> "$GITHUB_OUTPUT"
