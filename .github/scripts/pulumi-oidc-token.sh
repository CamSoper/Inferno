#!/usr/bin/env bash
# Trade this job's GitHub OIDC token for a short-lived Pulumi access token and
# export it as PULUMI_ACCESS_TOKEN for the job's later steps.
#
# Pulumi Cloud only grants one if the run matches an issuer policy pinned to
# this repo and the deploy workflow run from a v* tag (see the README's "Deploy
# credentials"). A workflow added on a branch, or run from a branch, is refused.
# The job needs `permissions: id-token: write`. PULUMI_TOKEN_TTL (seconds,
# default 7200) should just cover the job's timeout: the token is Cam's whole
# Pulumi identity while it lives.
#
# Migration only: while the old PULUMI_ACCESS_TOKEN repo secret still exists,
# a refused exchange falls back to it (passed in as FALLBACK_TOKEN) with a
# warning, so deploys keep working until the Pulumi policy is set up. Once the
# OIDC path has deployed once, delete the repo secret; FALLBACK_TOKEN is then
# empty and a refused exchange fails the job.
set -euo pipefail

ORG=${PULUMI_ORG:-CamSoper-org}
USER_SCOPE=${PULUMI_USER:-CamSoper}
AUD="urn:pulumi:org:$ORG"

fallback() {
  if [ -n "${FALLBACK_TOKEN:-}" ]; then
    msg="Pulumi OIDC exchange failed ($1); used the stored PULUMI_ACCESS_TOKEN secret instead. Set up the OIDC policy (README, \"Deploy credentials\"), then delete that secret."
    echo "::warning::$msg"
    echo "⚠️ $msg" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
    echo "::add-mask::$FALLBACK_TOKEN"
    echo "PULUMI_ACCESS_TOKEN=$FALLBACK_TOKEN" >> "$GITHUB_ENV"
    exit 0
  fi
  echo "::error::Pulumi OIDC exchange failed: $1"
  exit 1
}

[ -n "${ACTIONS_ID_TOKEN_REQUEST_URL:-}" ] || fallback "no OIDC request URL (is id-token: write set on the job?)"

ID_TOKEN=$(curl -sSf --retry 3 --max-time 30 \
  -H "Authorization: bearer $ACTIONS_ID_TOKEN_REQUEST_TOKEN" \
  --get --data-urlencode "audience=$AUD" "$ACTIONS_ID_TOKEN_REQUEST_URL" | jq -r '.value // empty') \
  || fallback "GitHub didn't issue an OIDC token"
[ -n "$ID_TOKEN" ] || fallback "GitHub returned an empty OIDC token"
echo "::add-mask::$ID_TOKEN"

BODY=$(jq -n --arg aud "$AUD" --arg tok "$ID_TOKEN" --arg scope "user:$USER_SCOPE" \
  --arg ttl "${PULUMI_TOKEN_TTL:-7200}" '{
  audience: $aud,
  grant_type: "urn:ietf:params:oauth:grant-type:token-exchange",
  subject_token_type: "urn:ietf:params:oauth:token-type:id_token",
  requested_token_type: "urn:pulumi:token-type:access_token:personal",
  scope: $scope, subject_token: $tok, expiration: ($ttl | tonumber) }')
RESP=$(curl -sS --retry 3 --max-time 30 -X POST https://api.pulumi.com/api/oauth/token \
  -H 'Content-Type: application/json' --data @- <<<"$BODY") || fallback "couldn't reach api.pulumi.com"
TOKEN=$(jq -r '.access_token // empty' <<<"$RESP" 2>/dev/null || true)
if [ -z "$TOKEN" ]; then
  fallback "refused: $(jq -c '{error, error_description}' <<<"$RESP" 2>/dev/null || head -c 300 <<<"$RESP")"
fi
echo "::add-mask::$TOKEN"
echo "PULUMI_ACCESS_TOKEN=$TOKEN" >> "$GITHUB_ENV"
echo "Got a Pulumi token by OIDC."
