#!/usr/bin/env bash
# Live finding, 11 Dec 2026: ravencia-wal-ship.service failed on every run with "tar: wal/<segment>.gz: Cannot stat: Function not
# implemented". On the host (Ubuntu, kernel 7.0, GNU tar 1.35) the seccomp filter systemd builds for RestrictSUIDSGID=yes
# makes tar fail; the other sandbox settings are harmless. So no unit whose ExecStart script runs tar on the host may carry
# RestrictSUIDSGID=yes. The check reads the unit files and their ExecStart scripts (deploy/scripts, deploy/backup).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

echo "unit hardening"

unit_dir="$repository_root/deploy/systemd"
tar_units=0
for unit in "$unit_dir"/*.service; do
  unit_name="${unit##*/}"
  restricted=0
  if grep -qE '^RestrictSUIDSGID=yes' "$unit"; then restricted=1; fi
  while IFS= read -r exec_line; do
    script_name="$(grep -oE '[A-Za-z0-9_@.-]+\.sh' <<<"$exec_line" | head -n 1 || true)"
    [[ -n "$script_name" ]] || continue
    script=""
    for directory in "$repository_root/deploy/scripts" "$repository_root/deploy/backup"; do
      if [[ -f "$directory/$script_name" ]]; then script="$directory/$script_name"; fi
    done
    [[ -n "$script" ]] || continue
    # A tar command on the host: a non-comment line with "tar -<options>".
    code="$(grep -vE '^[[:space:]]*#' "$script" || true)"
    if grep -qE '(^|[^[:alnum:]_.-])tar[[:space:]]+-' <<<"$code"; then
      tar_units=$((tar_units + 1))
      if (( restricted )); then fail "$unit_name runs $script_name (tar on the host) and sets RestrictSUIDSGID=yes"; else pass "$unit_name runs tar through $script_name without RestrictSUIDSGID=yes"; fi
    fi
  done < <(grep -E '^ExecStart=' "$unit")
done
if (( tar_units >= 5 )); then pass "the scan found the units that run tar ($tar_units)"; else fail "the scan found the units that run tar ($tar_units, expected at least 5)"; fi

# The five known ones, by name: a changed ExecStart must not hide them from the scan above.
for name in ravencia-wal-ship ravencia-wal-delta ravencia-wal-basebackup ravencia-secrets-escrow ravencia-offsite-copy; do
  if grep -qE '^RestrictSUIDSGID=yes' "$unit_dir/$name.service"; then fail "$name.service has no RestrictSUIDSGID=yes"; else pass "$name.service has no RestrictSUIDSGID=yes"; fi
  assert_contains "$(grep -E '^# No RestrictSUIDSGID' "$unit_dir/$name.service" || true)" "No RestrictSUIDSGID=yes" "$name.service says why"
done

finish "unit hardening"
