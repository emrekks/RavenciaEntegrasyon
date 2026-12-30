#!/usr/bin/env bash
# The switch of the Hepsiburada catalog quota's sharing (HepsiburadaAddress) reaches api and worker through compose's shared environment list
# (compose passes only the variables it names); without a value in production.env it is on.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "hepsiburada catalog sharing env"

compose="$repository_root/deploy/compose/compose.production.yaml"
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
line="$(grep -n 'Hepsiburada__CatalogSharing' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "the line is in the shared environment list"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Adapters/Hepsiburada/HepsiburadaOptions.cs")" 'public string CatalogSharing { get; init; } = "off";' "code key matches the compose variable, off without a setting"
# The value(s) compose gives the key, expanded by bash (${VAR:-default} means the same in both); a second line for the key would add a line.
value="$(sed -nE 's/^ *Hepsiburada__CatalogSharing: "?([^"]*)"?$/\1/p' "$compose")"
resolve() { env -u MARKETPLACEHUB_HEPSIBURADA_CATALOG_SHARING "$@" bash -c "printf '%s\n' \"$value\""; }
assert_eq "on" "$(resolve)" "variable absent: on"
assert_eq "off" "$(resolve MARKETPLACEHUB_HEPSIBURADA_CATALOG_SHARING=off)" "off reaches the containers"

finish "hepsiburada catalog sharing env"
