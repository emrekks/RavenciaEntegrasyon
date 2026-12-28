#!/usr/bin/env bash
# A new tenant can be opened from the panel only after the switch is set on the server: compose passes it to the api, off without a value.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "tenant opening env"

compose="$repository_root/deploy/compose/compose.production.yaml"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/PlatformTenantOwnerService.cs")" '"Platform:TenantOpeningEnabled"' "opening key matches the compose variable"
# shellcheck disable=SC2016
assert_contains "$(cat "$compose")" 'Platform__TenantOpeningEnabled: "${MARKETPLACEHUB_TENANT_OPENING:-false}"' "opening a tenant is off without a value"
# Inside the list the api merges (<<: *production_environment), before the api service starts.
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
line="$(grep -n 'Platform__TenantOpeningEnabled' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "the line is in the shared environment list"

finish "tenant opening env"
