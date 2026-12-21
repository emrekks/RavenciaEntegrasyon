#!/usr/bin/env bash
# The shared reference store switches (ARC-010: References:SharedStore:Writes, :Verify and :Reads) reach api and worker through
# compose's shared environment list (compose passes only the variables it names); production.env's value arrives through
# --env-file. Each defaults to empty, which the code reads as its default (all three on: Writes and Verify since 19 Dec 2026, Reads since 20 Dec;
# SharedReferenceStore.IsOn: a readable "true" or "false" decides, anything else is the default).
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
# shellcheck disable=SC2016
assert_contains "$production" 'References__SharedStore__Reads: "${MARKETPLACEHUB_SHARED_REFERENCE_READS:-}"' "reads switch default empty"
# shellcheck disable=SC2016
assert_contains "$production" 'References__SharedStore__ConnectionWrites: "${MARKETPLACEHUB_SHARED_REFERENCE_CONNECTION_WRITES:-}"' "connection writes switch default empty"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/SharedReferenceStore.cs")" '"References:SharedStore:Writes"' "writes code key matches the compose variable"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/SharedReferenceVerifier.cs")" '"References:SharedStore:Verify"' "verify code key matches the compose variable"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/SharedReferenceReads.cs")" '"References:SharedStore:Reads"' "reads code key matches the compose variable"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/SharedReferenceStore.cs")" '"References:SharedStore:ConnectionWrites"' "connection writes code key matches the compose variable"
# The lines sit inside the list api and worker merge (<<: *production_environment), before the api service starts.
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
for key in References__SharedStore__Writes References__SharedStore__Verify References__SharedStore__Reads References__SharedStore__ConnectionWrites; do
  line="$(grep -n "$key" "$compose" | head -n 1 | cut -d: -f1)"
  assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "$key is in the shared environment list"
done
# No switch is in the api's or the worker's settings file: the code default decides unless production.env sets it.
for settings_file in "$repository_root/src/MarketplaceHub.Worker/appsettings.json" "$repository_root/src/MarketplaceHub.Api/appsettings.json"; do
  assert_eq "no" "$(grep -q 'SharedStore' "$settings_file" && echo yes || echo no)" "$(basename -- "$(dirname -- "$settings_file")") settings leave the switches to the code default"
done
