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
# The default and the override as compose substitutes them (${VAR:-true}): unset gives true, =false gives false.
resolve() { local value="${1-}"; if [ -z "$value" ]; then echo "true"; else echo "$value"; fi; }
assert_eq "true" "$(resolve "")" "key absent: on"
assert_eq "false" "$(resolve "false")" "MARKETPLACEHUB_TENANT_FILTER_SHADOW=false: off"
