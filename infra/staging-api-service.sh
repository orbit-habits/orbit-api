#!/usr/bin/env bash
set -euo pipefail

action="$1"
: "${RENDER_API_KEY:?}" "${TF_VAR_staging_api_service_id:?}"
service_url="https://api.render.com/v1/services/${TF_VAR_staging_api_service_id}"

# WHY: suspend and resume answer HTTP 202 and GET /v1/services/{id} reports .suspended as "suspended" or "not_suspended":
# https://api-docs.render.com/reference/suspend-service-1 and https://api-docs.render.com/reference/retrieve-service
request_state_change() {
  local verb="$1" response http reason
  response="$(mktemp)"
  http="$(curl --silent --show-error --max-time 30 --output "$response" --write-out '%{http_code}' \
    --request POST --header "Authorization: Bearer ${RENDER_API_KEY}" "${service_url}/${verb}")"
  if [[ "$http" != 202 ]]; then
    reason="$(jq --raw-output '.message // empty | gsub("[\r\n]+"; " ")' "$response" 2>/dev/null || true)"
    rm -f -- "$response"
    echo "Render ${verb} request for ${TF_VAR_staging_api_service_id} answered HTTP ${http}: ${reason:-no message}" >&2
    exit 1
  fi
  rm -f -- "$response"
}

# WHY: the name is the one that infra/staging.tf gives to render_web_service.staging_api. A mismatch means the ID points at another service.
staging_service_name="orbit-api-staging"

read_service() {
  curl --fail --silent --max-time 30 --header "Authorization: Bearer ${RENDER_API_KEY}" "$service_url" 2>/dev/null \
    | jq --exit-status --raw-output --arg id "$TF_VAR_staging_api_service_id" "select(.id == \$id) | $1" 2>/dev/null || true
}

assert_staging_service() {
  local attempt name=''
  for ((attempt=1; attempt<=${STAGING_SERVICE_ATTEMPTS:-36}; attempt++)); do
    name="$(read_service '.name | select(type == "string")')"
    if [[ -n "$name" ]]; then break; fi
    sleep "${STAGING_SERVICE_INTERVAL:-5}"
  done
  if [[ "$name" != "$staging_service_name" ]]; then
    echo "Render service ${TF_VAR_staging_api_service_id} is named ${name:-unreadable}, not ${staging_service_name}: refusing to suspend it" >&2
    exit 1
  fi
}

wait_for_state() {
  local want="$1" attempt state=''
  for ((attempt=1; attempt<=${STAGING_SERVICE_ATTEMPTS:-36}; attempt++)); do
    state="$(read_service '.suspended | select(type == "string")')"
    if [[ "$state" == "$want" ]]; then echo "Staging API service ${TF_VAR_staging_api_service_id} reports ${want}"; return 0; fi
    sleep "${STAGING_SERVICE_INTERVAL:-5}"
  done
  echo "Staging API service ${TF_VAR_staging_api_service_id} reports ${state:-no state}, not ${want}" >&2
  exit 1
}

case "$action" in
  suspend) assert_staging_service; request_state_change suspend; echo 'requested=true' >> "$GITHUB_OUTPUT"; wait_for_state suspended ;;
  resume) request_state_change resume; wait_for_state not_suspended; echo 'resumed=true' >> "$GITHUB_OUTPUT" ;;
  live) wait_for_state not_suspended ;;
  settle)
    : "${STAGING_APPLY_MARKER:?}"
    if [[ -e "$STAGING_APPLY_MARKER" ]]; then
      echo "Staging API service ${TF_VAR_staging_api_service_id} stays suspended after the database replacement started. Resume it after recovery: curl --request POST --header \"Authorization: Bearer \$RENDER_API_KEY\" ${service_url}/resume" | tee -a "$GITHUB_STEP_SUMMARY"
    else
      request_state_change resume; wait_for_state not_suspended
      echo "Staging API service ${TF_VAR_staging_api_service_id} resumed on the old database because the replacement never started" | tee -a "$GITHUB_STEP_SUMMARY"
    fi ;;
  *) echo "Unknown staging API service action: ${action}" >&2; exit 2 ;;
esac
