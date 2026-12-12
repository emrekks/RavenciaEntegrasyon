#!/usr/bin/env bash
# Live finding, 11 Dec 2026: ravencia-wal-ship.service failed on every run with "tar: wal/<segment>.gz: Cannot stat: Function not
# implemented". The seccomp filter systemd builds for RestrictSUIDSGID=yes answers ENOSYS to the host tar's stat and open calls
# (the CI sandbox smoke test, systemd-sandbox-smoke.sh, reproduced it on a GitHub runner too: "tar: sub/c.txt: Cannot open:
# Function not implemented"). So no ravencia unit sets it; the units stay protected by NoNewPrivileges=yes and the other
# settings. The check reads the unit files.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

echo "unit hardening"

units=0
for unit in "$repository_root"/deploy/systemd/ravencia-*.service; do
  units=$((units + 1))
  unit_name="${unit##*/}"
  # Any spelling systemd reads as true: yes, true, on, 1.
  if grep -qiE '^[[:space:]]*RestrictSUIDSGID[[:space:]]*=[[:space:]]*(yes|true|on|1)([[:space:]]|$)' "$unit"; then
    fail "$unit_name sets RestrictSUIDSGID"
  else
    pass "$unit_name does not set RestrictSUIDSGID"
  fi
done
if (( units >= 10 )); then pass "the scan found the ravencia units ($units)"; else fail "the scan found the ravencia units ($units, expected at least 10)"; fi

# The units that matter most for the finding keep their reason next to where the setting would be.
for name in ravencia-wal-ship ravencia-wal-delta ravencia-wal-basebackup ravencia-secrets-escrow ravencia-offsite-copy ravencia-healthwatch ravencia-restore-drill; do
  assert_contains "$(grep -E '^# No RestrictSUIDSGID' "$repository_root/deploy/systemd/$name.service" || true)" "No RestrictSUIDSGID=yes" "$name.service says why"
done

finish "unit hardening"
