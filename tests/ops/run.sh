#!/usr/bin/env bash
# Runs the operations script tests (plain bash, no test framework needed):
#   bash tests/ops/run.sh
# Each tests/ops/test-*.sh is a standalone script that exits non-zero on failure.
# Requires GNU coreutils (date -d, tail --pid), git and flock, as on the server.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# The scripts run side by side (OPS_TEST_JOBS, default one per core): each works in its own temporary folder. Their output is
# printed whole, script by script, in the order of their names.
jobs="${OPS_TEST_JOBS:-$(nproc)}"
results="$(mktemp -d)"
trap 'rm -rf -- "$results"' EXIT
export results
# shellcheck disable=SC2016 # expanded by the inner shell
printf '%s\0' "$tests_dir"/test-*.sh | xargs -0 -P "$jobs" -I{} bash -c '
  name="$(basename -- "$1")"
  bash "$1" >"$results/$name.log" 2>&1
  echo "$?" >"$results/$name.status"' _ {}

failed=()
for test_file in "$tests_dir"/test-*.sh; do
  name="${test_file##*/}"
  cat "$results/$name.log"
  # A script without a status never finished: that is a failure too.
  [[ "$(cat "$results/$name.status" 2>/dev/null)" == 0 ]] || failed+=("$name")
done

if ((${#failed[@]})); then
  printf 'Failed: %s\n' "${failed[*]}" >&2
  exit 1
fi
echo "All operations script tests passed."
