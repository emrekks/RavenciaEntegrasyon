#!/usr/bin/env bash
# MSBuild reads Directory.Build.props top down: RestoreLockedMode depends on ContinuousIntegrationBuild, so it must come after it,
# or a restore in CI without --locked-mode (the backup-chain job's dotnet test) could rewrite a lock file without a word.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "ci locked restore"
order="$(grep -oE '<(ContinuousIntegrationBuild|RestoreLockedMode) ' "$tests_dir/../../Directory.Build.props" | tr -d '<\n')"
assert_eq "ContinuousIntegrationBuild RestoreLockedMode " "$order" "ContinuousIntegrationBuild is set before RestoreLockedMode reads it"
finish "ci locked restore"
