#!/usr/bin/env bash
# The CI gate must refer to the same Woodpecker pipeline as the bundle.
set -euo pipefail
commit=${1:?expected full commit SHA}
pipeline=${2:?expected pipeline number}
[[ $commit =~ ^[0-9a-f]{40}$ && $pipeline =~ ^[1-9][0-9]*$ ]]
statuses=$(gh api --paginate "repos/eoniclabs/MethodCache/statuses/$commit?per_page=100" --slurp)
jq -e --arg pipeline "$pipeline" '
  [flatten[]
   | select(.context == "ci/woodpecker-pilot/push/methodcache-main"
            or .context == "ci/woodpecker-pilot/manual/methodcache-main")
   | select(.target_url | type == "string")
   | select(.target_url | test("^https://ci\\.eoniclabs\\.com/repos/[0-9]+/pipeline/" + $pipeline + "/[0-9]+$"))]
  | first | .state == "success"
' <<< "$statuses" > /dev/null || {
  echo "Woodpecker pipeline $pipeline has no successful MethodCache release gate for $commit." >&2
  exit 1
}
