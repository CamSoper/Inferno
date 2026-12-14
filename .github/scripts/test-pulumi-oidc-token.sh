#!/usr/bin/env bash
# Offline tests for pulumi-oidc-token.sh: a stub curl on PATH plays GitHub's
# OIDC endpoint and Pulumi's token exchange.
# Run: bash .github/scripts/test-pulumi-oidc-token.sh   (CI runs it before the deploy)
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
script="$here/pulumi-oidc-token.sh"
fails=0
tmps=()
trap 'rm -rf "${tmps[@]}"' EXIT

# EXCHANGE=ok|refuse|down picks Pulumi's answer; the GitHub side always answers.
run() {
  T=$(mktemp -d); tmps+=("$T"); mkdir -p "$T/bin"
  cat > "$T/bin/curl" <<'STUB'
#!/usr/bin/env bash
case "$*" in
  *api.pulumi.com/api/oauth/token*)
    case "$EXCHANGE" in
      ok) echo '{"access_token":"pul-oidc-token"}' ;;
      refuse) echo '{"error":"invalid_request","error_description":"no policy matched"}' ;;
      down) exit 7 ;;
    esac ;;
  *) echo '{"value":"gh-id-token"}' ;;
esac
STUB
  chmod +x "$T/bin/curl"
  : > "$T/env"
  rc=0
  PATH="$T/bin:$PATH" GITHUB_ENV="$T/env" ACTIONS_ID_TOKEN_REQUEST_URL=https://gh.example/oidc \
    ACTIONS_ID_TOKEN_REQUEST_TOKEN=req "$@" bash "$script" > "$T/out" 2>&1 || rc=$?
}

check() { if eval "$2"; then echo "ok - $1"; else echo "not ok - $1"; cat "$T/out"; fails=$((fails + 1)); fi; }

run env EXCHANGE=ok FALLBACK_TOKEN=old
check "exchange ok: exports the OIDC token, not the fallback" '[ $rc = 0 ] && grep -qx "PULUMI_ACCESS_TOKEN=pul-oidc-token" "$T/env"'

run env EXCHANGE=refuse FALLBACK_TOKEN=old
check "refused with a fallback: uses it and warns" '[ $rc = 0 ] && grep -qx "PULUMI_ACCESS_TOKEN=old" "$T/env" && grep -q "::warning::" "$T/out"'

run env EXCHANGE=refuse FALLBACK_TOKEN=
check "refused, no fallback: fails, exports nothing" '[ $rc != 0 ] && [ ! -s "$T/env" ] && grep -q "no policy matched" "$T/out"'

run env EXCHANGE=down
check "Pulumi unreachable, no fallback: fails" '[ $rc != 0 ] && [ ! -s "$T/env" ]'

run env EXCHANGE=ok ACTIONS_ID_TOKEN_REQUEST_URL= FALLBACK_TOKEN=
check "no id-token permission: fails clearly" '[ $rc != 0 ] && grep -q "id-token: write" "$T/out"'

run env EXCHANGE=ok FALLBACK_TOKEN=
check "the token only ever reaches the log masked" '! grep -v "::add-mask::" "$T/out" | grep -q "pul-oidc-token\|gh-id-token"'

[ "$fails" = 0 ] && echo "all passed" || { echo "$fails failed"; exit 1; }
