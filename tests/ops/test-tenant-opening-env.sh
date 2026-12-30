#!/usr/bin/env bash
# A new tenant can be opened, and a closed one deleted for good, while its switch is on: compose passes it to the api and the worker, on
# without a value; the code's own default is off.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "tenant opening env"

compose="$repository_root/deploy/compose/compose.production.yaml"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/PlatformTenantOwnerService.cs")" '"Platform:TenantOpeningEnabled"' "opening key matches the compose variable"
# shellcheck disable=SC2016
assert_contains "$(cat "$compose")" 'Platform__TenantOpeningEnabled: "${MARKETPLACEHUB_TENANT_OPENING:-true}"' "opening a tenant is on without a value"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/TenantDeletionService.cs")" '"Platform:TenantDeletionEnabled"' "deletion key matches the compose variable"
# shellcheck disable=SC2016
assert_contains "$(cat "$compose")" 'Platform__TenantDeletionEnabled: "${MARKETPLACEHUB_TENANT_DELETION:-true}"' "deleting a tenant is on without a value"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/SupportSessionService.cs")" '"Platform:SupportSessionEnabled"' "support session key matches the compose variable"
# shellcheck disable=SC2016
assert_contains "$(cat "$compose")" 'Platform__SupportSessionEnabled: "${MARKETPLACEHUB_SUPPORT_SESSION:-false}"' "looking at a firm's panel is off without a value"
# Inside the list the api merges (<<: *production_environment), before the api service starts.
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
for key in Platform__TenantOpeningEnabled Platform__TenantDeletionEnabled Platform__SupportSessionEnabled; do
  line="$(grep -n "$key" "$compose" | head -n 1 | cut -d: -f1)"
  assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "$key is in the shared environment list"
done

finish "tenant opening env"
