#!/usr/bin/env bash
# The tenant filter shadow switch reaches api, worker and migrate through compose's shared environment list (compose passes only
# the variables it names); production.env's value arrives through --env-file, default on (the code's default is on as well).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "tenant filter shadow env"

compose="$repository_root/deploy/compose/compose.production.yaml"
production="$(cat "$compose")"
# shellcheck disable=SC2016
assert_contains "$production" 'Database__TenantFilterShadow__Enabled: "${MARKETPLACEHUB_TENANT_FILTER_SHADOW:-true}"' "shadow switch default on"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/TenantFilterShadow.cs")" '"Database:TenantFilterShadow:Enabled"' "code key matches the compose variable"
# The line sits inside the list api and worker merge (<<: *production_environment), before the api service starts.
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
line="$(grep -n 'Database__TenantFilterShadow__Enabled' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "the line is in the shared environment list"
# The default and the override as compose substitutes them: the value(s) compose.production.yaml gives the key, expanded by bash
# (${VAR:-default} means the same in both). A second line for the key (an api or worker override) would add a line here.
shadow_value="$(sed -nE 's/^ *Database__TenantFilterShadow__Enabled: "?([^"]*)"?$/\1/p' "$compose")"
resolve() { env -u MARKETPLACEHUB_TENANT_FILTER_SHADOW "$@" bash -c "printf '%s\n' \"$shadow_value\""; }
assert_eq "true" "$(resolve)" "key absent: on"
assert_eq "false" "$(resolve MARKETPLACEHUB_TENANT_FILTER_SHADOW=false)" "MARKETPLACEHUB_TENANT_FILTER_SHADOW=false: off"

# ARC-011 F2: the tenant filter's own switch, in the same shared list, default on since 21 Dec 2026 (the code's default is on as well;
# MARKETPLACEHUB_TENANT_FILTER_ENFORCE=false in production.env is the way back).
# shellcheck disable=SC2016
assert_contains "$production" 'Database__TenantFilter__Enforce: "${MARKETPLACEHUB_TENANT_FILTER_ENFORCE:-true}"' "tenant filter switch default on"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/TenantQueryFilter.cs")" '"Database:TenantFilter:Enforce"' "filter key matches the compose variable"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/TenantQueryFilter.cs")" 'EnforcedByDefault = true;' "the code default is on too"
filter_line="$(grep -n 'Database__TenantFilter__Enforce' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$filter_line" -lt "$list_end" ] && echo yes || echo no)" "the filter line is in the shared environment list"

# ARC-011 F5: the write guard and the scope requirement, in the same list; without a value they refuse, and shadow is the way back.
checks="$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/TenantIsolationChecks.cs")"
for pair in "TenantWriteGuard MARKETPLACEHUB_TENANT_WRITE_GUARD" "TenantScopeRequired MARKETPLACEHUB_TENANT_SCOPE_REQUIRED"; do
  read -r key variable <<<"$pair"
  assert_contains "$checks" "\"Database:$key\"" "$key: the code key matches the compose variable"
  check_line="$(grep -n "Database__$key:" "$compose" | head -n 1 | cut -d: -f1)"
  assert_eq "yes" "$([ "$check_line" -lt "$list_end" ] && echo yes || echo no)" "$key: the line is in the shared environment list"
  check_value="$(sed -nE "s/^ *Database__$key: \"?([^\"]*)\"?\$/\1/p" "$compose")"
  assert_eq "enforce" "$(env -u "$variable" bash -c "printf '%s\n' \"$check_value\"")" "$key: variable absent, refuses"
  assert_eq "shadow" "$(env "$variable=shadow" bash -c "printf '%s\n' \"$check_value\"")" "$key: shadow reaches the containers"
done

# The store directory (StoreClaims): the same words in the same list; without a value a store of another workspace is refused, and shadow is the way back.
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/StoreClaims.cs")" '"Database:TenantStoreClaims"' "TenantStoreClaims: the code key matches the compose variable"
# shellcheck disable=SC2016
assert_contains "$production" 'Database__TenantStoreClaims: "${MARKETPLACEHUB_TENANT_STORE_CLAIMS:-enforce}"' "TenantStoreClaims: variable absent, in force"
claims_line="$(grep -n 'Database__TenantStoreClaims:' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$claims_line" -lt "$list_end" ] && echo yes || echo no)" "TenantStoreClaims: the line is in the shared environment list"

# The workspaces' limits (TenantQuotas): the same words in the same list; without a value they are in force, and shadow is the way back.
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/TenantQuotas.cs")" '"Tenants:Quotas"' "Tenants:Quotas: the code key matches the compose variable"
# shellcheck disable=SC2016
assert_contains "$production" 'Tenants__Quotas: "${MARKETPLACEHUB_TENANT_QUOTAS:-enforce}"' "Tenants:Quotas: variable absent, in force"
quotas_value="$(sed -nE 's/^ *Tenants__Quotas: "?([^"]*)"?$/\1/p' "$compose")"
assert_eq "shadow" "$(env MARKETPLACEHUB_TENANT_QUOTAS=shadow bash -c "printf '%s\n' \"$quotas_value\"")" "Tenants:Quotas: shadow reaches the containers"
quotas_line="$(grep -n 'Tenants__Quotas:' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$quotas_line" -lt "$list_end" ] && echo yes || echo no)" "Tenants:Quotas: the line is in the shared environment list"

finish "tenant filter shadow env"
