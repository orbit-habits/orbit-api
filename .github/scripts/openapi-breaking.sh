#!/usr/bin/env bash
# Fails when a change removes or renames what an installed phone app reads. Usage: openapi-breaking.sh <base ref>
# .github/openapi-removed-routes.txt names each retired route that no app reads, one oasdiff error per line.
set -euo pipefail
BASE=$1
archive="$RUNNER_TEMP/oasdiff.tar.gz"
curl --proto '=https' --tlsv1.2 -fsSL "https://github.com/oasdiff/oasdiff/releases/download/v${OASDIFF_VERSION}/oasdiff_${OASDIFF_VERSION}_linux_amd64.tar.gz" -o "$archive"
echo "$OASDIFF_SHA256  $archive" | sha256sum --check --strict
mkdir -p "$RUNNER_TEMP/oasdiff"
tar -xzf "$archive" -C "$RUNNER_TEMP/oasdiff" oasdiff
export PATH="$RUNNER_TEMP/oasdiff:$PATH"
plan=$(python3 .github/scripts/openapi_artifacts.py plan --base "$BASE")
git cat-file -e "$BASE:src/Orbit.Api/openapi.json"
comparisons=$(jq -r --arg base "$BASE:src/Orbit.Api/openapi.json" \
  '[{id: "orbit-http-v1-r1", base: $base, revision: "src/Orbit.Api/openapi.json"}] + .include | .[] | [.id, .base, .revision] | @tsv' <<< "$plan")
failed=0
while IFS=$'\t' read -r id base revision; do
  echo "::group::$id: $base against $revision"
  status=0
  oasdiff breaking "$base" "$revision" --allow-external-refs=false --composed=false --fail-on ERR --err-ignore .github/openapi-removed-routes.txt || status=$?
  if [ "$status" -eq 1 ]; then
    oasdiff breaking "$base" "$revision" --allow-external-refs=false --composed=false --err-ignore .github/openapi-removed-routes.txt --format githubactions --template= || true
  fi
  echo "::endgroup::"
  if [ "$status" -ne 0 ]; then
    echo "::error::$id: oasdiff exited $status (1 is a breaking change at level ERR)"
    failed=1
  fi
done <<< "$comparisons"
exit "$failed"
