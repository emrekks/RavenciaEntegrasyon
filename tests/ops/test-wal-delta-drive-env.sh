#!/usr/bin/env bash
# The worker's WAL delta copy to Google Drive (OffsiteWalDeltaWorkerService) is switched by compose's shared environment list
# (compose passes only the variables it names); production.env's value arrives through --env-file and overrides the
# default (on since 21 Dec 2026, OPS-004).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "wal delta drive env"

compose="$repository_root/deploy/compose/compose.production.yaml"
production="$(cat "$compose")"
# shellcheck disable=SC2016
assert_contains "$production" 'OffsiteBackup__WalDelta__Enabled: "${MARKETPLACEHUB_WAL_DELTA_DRIVE:-true}"' "wal delta switch default on"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Backups/OffsiteWalDeltaCopier.cs")" '"OffsiteBackup:WalDelta:Enabled"' "code key matches the compose variable"
# The line sits inside the list api and worker merge (<<: *production_environment), before the api service starts.
list_end="$(grep -n '^  api:' "$compose" | head -n 1 | cut -d: -f1)"
line="$(grep -n 'OffsiteBackup__WalDelta__Enabled' "$compose" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "the line is in the shared environment list"

finish "wal delta drive env"
