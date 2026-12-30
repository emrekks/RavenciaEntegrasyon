#!/usr/bin/env bash
# The Hepsiburada catalog pacing's switch reaches api and worker through compose's shared environment list (compose passes
# only the variables it names); without a value in production.env they go out evenly, and burst is the way back.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "hepsiburada catalog pacing env"

compose="$repository_root/deploy/compose/compose.production.yaml"
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
line="$(grep -n 'Hepsiburada__CatalogPacing' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "the line is in the shared environment list"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Adapters/Hepsiburada/HepsiburadaOptions.cs")" 'public string CatalogPacing { get; init; } = "burst";' "code key matches the compose variable, burst by default"
# The value(s) compose gives the key, expanded by bash (${VAR:-default} means the same in both); a second line for the key would add a line.
value="$(sed -nE 's/^ *Hepsiburada__CatalogPacing: "?([^"]*)"?$/\1/p' "$compose")"
resolve() { env -u MARKETPLACEHUB_HEPSIBURADA_CATALOG_PACING "$@" bash -c "printf '%s\n' \"$value\""; }
assert_eq "even" "$(resolve)" "variable absent: evenly spaced"
assert_eq "burst" "$(resolve MARKETPLACEHUB_HEPSIBURADA_CATALOG_PACING=burst)" "burst reaches the containers"

finish "hepsiburada catalog pacing env"
