#!/usr/bin/env bash
# deploy/caddy/Caddyfile(.production), text checks (no caddy binary needed; `caddy adapt` in Dockerfile.production checks
# the syntax when the edge image is built):
#   - every reverse_proxy to the API waits for a restarting API instead of answering 502 at once (VERITABANI-DAGITIM-4);
#   - it names api:8080, which reaches every api copy a release runs side by side, without a passive health check, and
#     the old Caddy of a release exits 2 s after SIGTERM (OPS-006, deploy/scripts/api-rollover.sh);
#   - the two files allow the same image hosts in the Content-Security-Policy (WEB-ALTYAPI-8);
#   - the access log leaves out public document links, webhooks and secret request headers, and logs the public product pictures;
#   - the default logger, which writes the error log of a 502, drops the same request secrets. Validate asks the built image as well
#     (tests/ops/edge-log-secrets.sh).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

echo "caddy proxy and CSP"

# One line per reverse_proxy directive: "<line>|<settings of its block, space separated>"; "<line>|NO-BLOCK" when the
# directive has no block of its own.
proxy_blocks() {
  awk '
    !inside && /^[[:space:]]*reverse_proxy[[:space:]]/ {
      if ($0 !~ /\{[[:space:]]*$/) { print NR "|NO-BLOCK"; next }
      inside = 1; start = NR; settings = ""; match($0, /^[[:space:]]*/); indent = substr($0, 1, RLENGTH); next
    }
    inside && $0 == indent "}" { print start "|" settings; inside = 0; next }
    inside { line = $0; gsub(/^[[:space:]]+|[[:space:]]+$/, "", line); settings = settings " " line }
  ' "$1"
}

img_sources() {
  grep -o "img-src [^;]*" "$1" | tr ' ' '\n' | tail -n +2 | sort -u | tr '\n' ' '
}

for name in Caddyfile Caddyfile.production; do
  file="$repository_root/deploy/caddy/$name"
  blocks="$(proxy_blocks "$file")"
  assert_eq "2" "$(grep -c . <<<"$blocks")" "$name: two reverse_proxy blocks (auth and backend)"
  while IFS='|' read -r line settings; do
    assert_contains "$settings" "lb_try_duration 45s" "$name:$line reverse_proxy waits up to 45 s for a restarting API"
    assert_contains "$settings" "lb_try_interval 500ms" "$name:$line reverse_proxy retries every 500 ms"
    # OPS-006: a passive health check would mark the one api of every other moment down after a single failed request
    # and hold all requests back for fail_duration; dynamic upstreams are not needed (api:8080 reaches every copy).
    assert_not_contains "$settings" "fail_duration" "$name:$line reverse_proxy has no passive health check"
    assert_not_contains "$settings" "dynamic" "$name:$line reverse_proxy needs no dynamic upstreams"
  done <<<"$blocks"
  # The owner's release notes: the API is asked first, before the file server. What the built image answers: edge-owner-notes.sh.
  owner_notes="$(awk '/^[[:space:]]*handle \/owner\/\* \{$/ { inside = 1; match($0, /^[[:space:]]*/); indent = substr($0, 1, RLENGTH); next } inside && $0 == indent "}" { exit } inside { gsub(/^[[:space:]]+/, ""); print }' "$file")"
  assert_eq 'forward_auth api:8080 {|uri /api/v1/release-notes/owner|lb_try_duration 45s|lb_try_interval 500ms|}|root * /srv|header Cache-Control "no-store"|file_server' \
    "$(paste -sd'|' <<<"$owner_notes")" "$name: the owner's release notes are served only after the API let the session through"
  assert_eq "2" "$(grep -cE '^[[:space:]]*reverse_proxy api:8080 \{$' "$file")" "$name: both reverse_proxy blocks name api:8080"
  # The global options block (the file's first block): the old Caddy of a release exits 2 s after SIGTERM.
  global_options="$(awk 'NR == 1 && $0 != "{" { exit } { print } /^\}$/ { exit }' "$file")"
  assert_eq "1" "$(grep -cE '^[[:space:]]*grace_period 2s$' <<<"$global_options")" "$name: grace_period 2s in the global options"
  assert_eq "1" "$(grep -c "img-src " "$file")" "$name: one img-src list"
  # The access log: public document links (tokens in the path) and webhooks are skipped; of /api/v1/public/* only the
  # product pictures marketplaces fetch (an id, no token) are logged (13 Dec 2026).
  documents="$(awk '/^[[:space:]]*@public_documents[[:space:]]*\{/ { inside = 1; next } inside && /^[[:space:]]*\}/ { exit } inside { gsub(/^[[:space:]]+|[[:space:]]+$/, ""); print }' "$file")"
  assert_eq "path /api/v1/public/*|not path /api/v1/public/product-media/*" "$(paste -sd'|' <<<"$documents")" "$name: every public path but the product pictures is left out of the access log"
  assert_eq "1" "$(grep -cE '^[[:space:]]*log_skip @public_documents$' "$file")" "$name: public documents are skipped"
  assert_eq "1" "$(grep -cE '^[[:space:]]*log_skip @webhook$' "$file")" "$name: webhooks are skipped"
  # Caddy logs request headers; only Cookie and Authorization are hidden by itself. The host token is the header
  # alert-settings-sync.sh sends to the API (AlertEmailEndpoints.HostTokenHeader).
  site="$(tail -n "+$(($(wc -l <<<"$global_options") + 1))" "$file")"
  for header in X-Csrf-Token Idempotency-Key X-Idempotency-Key X-Ravencia-Host-Token; do
    assert_eq "1" "$(grep -cE "^[[:space:]]*request>headers>$header delete\$" <<<"$site")" "$name: the access log drops $header"
  done
  # The site's log block does not cover http.log.error.*: those lines go through the default logger of the global options.
  default_log="$(awk '/^[[:space:]]+log \{$/ { inside = 1; match($0, /^[[:space:]]*/); indent = substr($0, 1, RLENGTH); next } inside && $0 == indent "}" { exit } inside { gsub(/^[[:space:]]+/, ""); print }' <<<"$global_options")"
  # shellcheck disable=SC2016
  expected_default_log='format filter {|wrap json|fields {|request>headers>X-Csrf-Token delete|request>headers>Idempotency-Key delete|request>headers>X-Idempotency-Key delete|request>headers>X-Ravencia-Host-Token delete|request>uri multi_regexp {|regexp `(?i)(/api/v1/(?:hooks/[^/?#]+|public/(?:manual-)?invoice-documents)/)[^/?#]+` `$1***`|regexp `\?.*$` `?redacted`|}|}|}'
  assert_eq "$expected_default_log" \
    "$(paste -sd'|' <<<"$default_log")" "$name: the error log drops what the access log drops and changes nothing else"
done

production_images="$(img_sources "$repository_root/deploy/caddy/Caddyfile.production")"
local_images="$(img_sources "$repository_root/deploy/caddy/Caddyfile")"
assert_eq "$production_images" "$local_images" "both Caddyfiles allow the same image sources"
for img_source in "'self'" "data:" "blob:"; do
  assert_contains "$production_images" "$img_source " "img-src keeps $img_source"
done
assert_not_contains "$production_images" "*" "img-src has no wildcard host"
assert_not_contains "$production_images" "https: " "img-src does not allow every https host"

finish "caddy proxy and CSP"
