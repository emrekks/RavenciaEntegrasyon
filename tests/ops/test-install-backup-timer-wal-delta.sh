#!/usr/bin/env bash
# deploy/scripts/install-backup-timer.sh and the WAL delta flag: without deploy/secrets/wal_delta.enabled the delta units are
# neither installed nor enabled (every deploy runs this script, so nothing may change on the host); with it they are. A copy of
# the script runs in a temporary repository tree with a sudo that only logs what it is asked to do.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

echo "install-backup-timer.sh, WAL delta flag"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/repo/deploy/scripts" "$work/repo/deploy/secrets" "$work/staging"
cp "$repository_root/deploy/scripts/install-backup-timer.sh" "$work/repo/deploy/scripts/"
cp -R "$repository_root/deploy/systemd" "$work/repo/deploy/systemd"
log="$work/sudo.log"
# sudo: "test" answers for real, mktemp hands out a directory, tee swallows its input, everything else is only logged.
cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
case "$1" in
  test) exec "$@" ;;
  mktemp) printf '%s\n' "$STAGING"; exit 0 ;;
  tee) cat > /dev/null ;;
esac
printf '%s\n' "$*" >> "$SUDO_LOG"
EOF
chmod +x "$work/bin/sudo"

install_run() {
  : > "$log"
  PATH="$work/bin:$PATH" SUDO_LOG="$log" STAGING="$work/staging" bash "$work/repo/deploy/scripts/install-backup-timer.sh" 2>&1
}

status=0; output="$(install_run)" || status=$?
assert_eq "0" "$status" "the installer runs without the flag ($output)"
assert_not_contains "$(cat "$log")" "ravencia-wal-delta" "without the flag no delta unit is installed or enabled"
assert_contains "$(cat "$log")" "ravencia-wal-ship.timer" "the other WAL timers are unaffected"

touch "$work/repo/deploy/secrets/wal_delta.enabled"
status=0; output="$(install_run)" || status=$?
assert_eq "0" "$status" "the installer runs with the flag ($output)"
assert_contains "$(cat "$log")" "install -m 0644 $work/repo/deploy/scripts/../systemd/ravencia-wal-delta.service /etc/systemd/system/ravencia-wal-delta.service" "with the flag the service unit is installed"
assert_contains "$(cat "$log")" "install -m 0644 $work/repo/deploy/scripts/../systemd/ravencia-wal-delta.timer /etc/systemd/system/ravencia-wal-delta.timer" "and the timer unit"
enable_line="$(grep 'systemctl enable --now' "$log" | grep -v deploy-guard || true)"
assert_contains "$enable_line" "ravencia-wal-delta.timer" "and the timer is enabled"

# A changed unit file reaches the host: every run installs (overwrites) the unit files, then reloads systemd, then enables
# the timers; the root-owned script copy is replaced as a whole before that (fix of ravencia-wal-ship, 11 Dec 2026).
ship_install="$(grep -n 'ravencia-wal-ship.service /etc/systemd/system/ravencia-wal-ship.service' "$log" | head -n 1 | cut -d: -f1)"
reload="$(grep -n 'systemctl daemon-reload' "$log" | head -n 1 | cut -d: -f1)"
enable="$(grep -n 'systemctl enable --now ravencia-backup.timer' "$log" | head -n 1 | cut -d: -f1)"
if [[ -n "$ship_install" && -n "$reload" && -n "$enable" ]] && (( ship_install < reload && reload < enable )); then pass "unit files are installed, then daemon-reload, then the timers are enabled"; else fail "unit files are installed, then daemon-reload, then the timers are enabled ($ship_install $reload $enable)"; fi
assert_contains "$(cat "$log")" "install -m 0644 $work/repo/deploy/scripts/../systemd/ravencia-wal-ship.service /etc/systemd/system/ravencia-wal-ship.service" "an existing unit file is overwritten (install, not install-if-missing)"
assert_contains "$(cat "$log")" "mv -- $work/staging /usr/local/lib/ravencia" "the root-owned script copy is replaced as a whole"

finish "install-backup-timer.sh, WAL delta flag"
