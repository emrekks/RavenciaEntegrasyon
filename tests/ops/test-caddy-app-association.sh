#!/usr/bin/env bash
# deploy/caddy/Caddyfile.production: /.well-known/apple-app-site-association has its own answer, never the SPA shell, and the Team ID
# comes from the environment only. A text check; Validate asks the built image too (tests/ops/edge-app-association.sh).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "caddy app association"

block="$(sed -n '/^\thandle \/\.well-known\/apple-app-site-association {$/,/^\t}$/p' "$repository_root/deploy/caddy/Caddyfile.production")"
bundle="$(sed -n "s/.*appId: '\([^']*\)'.*/\1/p" "$repository_root/mobile/capacitor.config.ts")"
assert_contains "$block" "\`{\"webcredentials\":{\"apps\":[\"{env.MARKETPLACEHUB_APNS_TEAM_ID}.$bundle\"]}}\` 200" "it names the app of capacitor.config.ts"
assert_contains "$block" 'header @app_team Content-Type "application/json"' "it is JSON"
assert_contains "$block" $'\n\t\trespond 404\n' "without a Team ID it is a 404"
for other in redir rewrite try_files file_server reverse_proxy; do
  assert_not_contains "$block" "$other" "it is not passed on ($other)"
done
caddy="$(sed -n '/^  caddy:/,/^$/p' "$repository_root/deploy/compose/compose.production.yaml")"
# shellcheck disable=SC2016
assert_contains "$caddy" 'MARKETPLACEHUB_APNS_TEAM_ID: "${MARKETPLACEHUB_APNS_TEAM_ID:-}"' "caddy gets the Team ID of production.env"

finish "caddy app association"
