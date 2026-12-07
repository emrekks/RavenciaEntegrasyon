#!/usr/bin/env bash
# Audit OPS-012: Compose's production default for the marketplace write switches is false; the deploy scripts always
# pass production.env's value, or the old default true (with a warning) while production.env lacks the key, so a deploy
# never changes what live does.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "write switch default"

production="$(cat "$repository_root/deploy/compose/compose.production.yaml")"
# shellcheck disable=SC2016
assert_contains "$production" 'FeatureFlags__ExternalWrites: "${MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED:-false}"' "external writes default off"
# shellcheck disable=SC2016
assert_contains "$production" 'FeatureFlags__InvoiceMarketplaceDeliveryWrites: "${MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED:-false}"' "invoice delivery writes default off"
assert_contains "$(cat "$repository_root/deploy/scripts/initialize-deployment.sh")" "MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=false" "a new host's production.env names the switch, off"

# Every script that creates or recreates api/worker passes both switches to Compose.
for script in fast-deploy.sh rollback.sh deploy.sh; do
  text="$(cat "$repository_root/deploy/scripts/$script")"
  # shellcheck disable=SC2016
  assert_contains "$text" '"MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=$external_writes_enabled"' "$script passes the external write switch"
  # shellcheck disable=SC2016
  assert_contains "$text" '"MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=$invoice_marketplace_delivery_writes_enabled"' "$script passes the invoice delivery switch"
  assert_not_contains "$text" "read_env_or MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED" "$script reads it through read_write_switch"
done

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
switch() { # $1 = production.env content, $2 = key
  printf '%s\n' "$1" > "$work/production.env"
  (
    # shellcheck disable=SC2034
    environment_file="$work/production.env"
    # shellcheck disable=SC2034
    repository_root="$work"
    # shellcheck disable=SC2034
    sudo_cmd=()
    # shellcheck source=deploy/scripts/lib.sh
    source "$tests_dir/../../deploy/scripts/lib.sh"
    read_write_switch "$2"
  ) 2>"$work/err"
}
assert_eq "true" "$(switch 'MARKETPLACEHUB_SITE_ADDRESS=https://x' MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED)" "a missing key keeps the old default true"
assert_contains "$(cat "$work/err")" "::warning::deploy/secrets/production.env does not set MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED" "and warns on the Actions run"
assert_eq "false" "$(switch 'MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=false' MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED)" "an explicit false is used"
assert_eq "" "$(cat "$work/err")" "without a warning"
assert_eq "true" "$(switch $'# comment\nMARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=true' MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED)" "an explicit true is used"

finish "write switch default"
