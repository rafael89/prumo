#!/usr/bin/env bash
set -Eeuo pipefail

stable='^v?(0|[1-9][0-9]*)[.](0|[1-9][0-9]*)[.](0|[1-9][0-9]*)$'

if [[ "$GITHUB_REF" == refs/tags/* ]]; then
  tag=${GITHUB_REF#refs/tags/}
  [[ "$tag" =~ $stable ]] || { echo "Invalid stable tag: $tag" >&2; exit 1; }
  git merge-base --is-ancestor HEAD origin/main || { echo 'Release is outside main' >&2; exit 1; }
  [[ "$(git rev-parse "$GITHUB_REF^{commit}")" == "$(git rev-parse HEAD)" ]]
  echo "release=${tag#v}"
fi

base=$(git tag --merged HEAD | awk -v stable="$stable" '$0 ~ stable {tag=$0; sub(/^v/, ""); print $0, tag}' |
  sort -Vr | awk 'NR == 1 {print $2}')
version=dev
if [[ -n "$base" ]]; then
  version=${base#v}
  distance=$(git rev-list --count "refs/tags/$base..HEAD")
  if (( distance > 0 )); then version+="-dev.$distance"; fi
fi
echo "edge_version=$version"
