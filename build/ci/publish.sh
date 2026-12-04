#!/usr/bin/env bash
# Stage a successful Woodpecker build for the maintainer-approved NuGet upload.
set -euo pipefail

tag=${1:-}
pipeline=${2:-}
if [ "$#" -ne 2 ] || ! [[ $tag =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9]+([.-][A-Za-z0-9]+)*)?$ && $pipeline =~ ^[1-9][0-9]*$ ]]; then
  echo 'Usage: build/ci/publish.sh <release-tag> <Woodpecker pipeline number>' >&2
  exit 2
fi
repo=eoniclabs/MethodCache
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
commit=$(gh api "repos/$repo/commits/$tag" --jq .sha)
[[ $commit =~ ^[0-9a-f]{40}$ ]]
state="${METHODCACHE_CI_STATE:-$HOME/.cache/methodcache-ci}"
archive="$state/releases/$commit/$pipeline.zip"
actual_pipeline=$(python3 "$here/release_bundle.py" verify "$archive" "${tag#v}" "$commit")
[[ $actual_pipeline == "$pipeline" ]]
bash "$here/check-release-ci.sh" "$commit" "$pipeline"
digest=$(shasum -a 256 "$archive" | cut -d ' ' -f1)

# Treat an existing, identical release asset as a retry. Never replace differing bytes.
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
gh release view "$tag" --repo "$repo" --json isDraft,assets > "$work/release.json"
if jq -e '.assets | any(.name == "methodcache-nuget.zip")' "$work/release.json" > /dev/null; then
  gh release download "$tag" --repo "$repo" --pattern methodcache-nuget.zip --dir "$work"
  cmp "$archive" "$work/methodcache-nuget.zip" || {
    echo 'The release already has a different package bundle.' >&2
    exit 1
  }
else
  cp "$archive" "$work/methodcache-nuget.zip"
  gh release upload "$tag" "$work/methodcache-nuget.zip" --repo "$repo"
fi
# The Actions read token can download the bundle once the release is public.
# Attach it before publishing so immutable releases work too.
if jq -e '.isDraft' "$work/release.json" > /dev/null; then
  gh release edit "$tag" --repo "$repo" --draft=false
fi
gh workflow run publish-nuget.yml --repo "$repo" --ref main -f "tag=$tag" -f "digest=$digest"
