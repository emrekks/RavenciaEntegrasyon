#!/usr/bin/env bash
# The shared reference store switches (ARC-010 phase 1: References:SharedStore:Writes and :Verify) reach api and worker through
# compose's shared environment list (compose passes only the variables it names); production.env's value arrives through
# --env-file. Each defaults to empty, which the code reads as its default, off (SharedReferenceStore.IsOn: only "true" is on).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "shared reference env"

compose="$repository_root/deploy/compose/compose.production.yaml"
production="$(cat "$compose")"
# shellcheck disable=SC2016
assert_contains "$production" 'References__SharedStore__Writes: "${MARKETPLACEHUB_SHARED_REFERENCE_WRITES:-}"' "writes switch default empty"
# shellcheck disable=SC2016
assert_contains "$production" 'References__SharedStore__Verify: "${MARKETPLACEHUB_SHARED_REFERENCE_VERIFY:-}"' "verify switch default empty"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/SharedReferenceStore.cs")" '"References:SharedStore:Writes"' "writes code key matches the compose variable"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/SharedReferenceVerifier.cs")" '"References:SharedStore:Verify"' "verify code key matches the compose variable"
# The lines sit inside the list api and worker merge (<<: *production_environment), before the api service starts.
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
for key in References__SharedStore__Writes References__SharedStore__Verify; do
  line="$(grep -n "$key" "$compose" | head -n 1 | cut -d: -f1)"
  assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "$key is in the shared environment list"
done
# Neither switch is in the worker's settings file: the code default (off) decides unless production.env sets it.
settings_file="$repository_root/src/MarketplaceHub.Worker/appsettings.json"
assert_eq "no" "$(grep -q 'SharedStore' "$settings_file" && echo yes || echo no)" "worker settings leave the switches to the code default"
