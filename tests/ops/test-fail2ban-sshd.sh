#!/usr/bin/env bash
# deploy/scripts/install-fail2ban-sshd.sh: the sshd jail's journalmatch must include _COMM=sshd-session (OpenSSH 9.8+ logs from
# that process; the Debian default only listens to _COMM=sshd, so the jail counted no failed login at all until it was fixed by
# hand on 11 Dec 2026). Runs against stubs: sudo writes under a scratch root and logs; fail2ban-client, systemctl and journalctl
# answer from the environment.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

script="$repository_root/deploy/scripts/install-fail2ban-sshd.sh"
echo "fail2ban sshd jail"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/root"
cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
printf 'sudo %s\n' "$*" >> "$STUB_LOG"
case "$1" in
  test) test "$2" "$STUB_ROOT$3" ;;
  cat) cat "$STUB_ROOT$2" ;;
  cp) shift; [[ "$1" == -p ]] && shift; cp "$STUB_ROOT$1" "$STUB_ROOT$2" ;;
  install) mkdir -p "$STUB_ROOT${*: -1}" ;;
  tee) mkdir -p "$(dirname "$STUB_ROOT$2")"; cat > "$STUB_ROOT$2" ;;
  rm) shift; [[ "$1" == -f ]] && shift; for path in "$@"; do rm -f "$STUB_ROOT$path"; done ;;
  *) "$@" ;;
esac
EOF
cat > "$work/bin/fail2ban-client" <<'EOF'
#!/usr/bin/env bash
printf 'fail2ban-client %s\n' "$*" >> "$STUB_LOG"
case "$*" in
  "-t") exit "${STUB_TEST_RC:-0}" ;;
  "get sshd journalmatch") if [[ -n "${STUB_JOURNALMATCH:-}" ]]; then echo "$STUB_JOURNALMATCH"; else grep journalmatch "$STUB_ROOT/etc/fail2ban/jail.d/sshd.local" || true; fi ;;
  "status sshd") printf '|- Filter\n|  |- Currently failed:\t0\n|  `- Total failed:\t%s\n' "${STUB_TOTAL:-0}" ;;
esac
EOF
cat > "$work/bin/systemctl" <<'EOF'
#!/usr/bin/env bash
printf 'systemctl %s\n' "$*" >> "$STUB_LOG"
[[ "$1" == show ]] && echo "Thu 2026-12-11 00:50:00 UTC"
exit 0
EOF
cat > "$work/bin/journalctl" <<'EOF'
#!/usr/bin/env bash
printf 'journalctl %s\n' "$*" >> "$STUB_LOG"
n="${STUB_FAILURES:-0}"
for ((i = 0; i < n; i++)); do echo "Failed password for invalid user test from 192.0.2.$i port 22 ssh2"; done
# Like the real journalctl --grep: exit 1 when nothing matched.
(( n > 0 ))
EOF
chmod +x "$work/bin/"*

jail="$work/root/etc/fail2ban/jail.d/sshd.local"
run() {
  : > "$work/log"
  PATH="$work/bin:$PATH" STUB_LOG="$work/log" STUB_ROOT="$work/root" bash "$script" "$@" >"$work/out" 2>&1
}
expect_status() { # <expected> <name> <args...>
  local expected="$1" name="$2" status=0
  shift 2
  run "$@" || status=$?
  assert_eq "$expected" "$status" "$name (exit code)"
}
log_line_number() { grep -n -F -- "$1" "$work/log" | head -n 1 | cut -d: -f1; }

echo "apply on a host without the file"
expect_status 0 "the first run succeeds"
assert_eq "[sshd]
enabled = true
backend = systemd
journalmatch = _SYSTEMD_UNIT=ssh.service + _COMM=sshd + _COMM=sshd-session" "$(cat "$jail")" "the file holds the sshd section with the journalmatch"
test_line="$(log_line_number 'fail2ban-client -t')"
reload_line="$(log_line_number 'fail2ban-client reload')"
if [[ -n "$test_line" && -n "$reload_line" && "$test_line" -lt "$reload_line" ]]; then pass "the configuration is tested before the reload"; else fail "the configuration is tested before the reload (test line '$test_line', reload line '$reload_line')"; fi
assert_contains "$(cat "$work/log")" "systemctl enable --now fail2ban" "the service is enabled and started"

echo "apply again: nothing to change"
expect_status 0 "the second run succeeds"
assert_contains "$(cat "$work/out")" "already has the sshd-session journalmatch" "it says so"
assert_not_contains "$(cat "$work/log")" "fail2ban-client reload" "no reload when nothing changed"
assert_not_contains "$(cat "$work/log")" "tee" "nothing is written when nothing changed"

echo "an existing file with its own settings and the old match"
cat > "$jail" <<'EOF'
[DEFAULT]
bantime = 1h

[sshd]
enabled = true
maxretry = 3
journalmatch = _SYSTEMD_UNIT=ssh.service + _COMM=sshd
bantime = 6h

[recidive]
enabled = false
journalmatch = keep-this-one
EOF
expect_status 0 "the run succeeds"
content="$(cat "$jail")"
assert_contains "$content" "journalmatch = _SYSTEMD_UNIT=ssh.service + _COMM=sshd + _COMM=sshd-session" "the journalmatch line is the new one"
assert_not_contains "$content" "_COMM=sshd
" "the old match is gone"
assert_contains "$content" "maxretry = 3" "the other [sshd] settings are kept"
assert_contains "$content" "bantime = 6h" "bantime stays"
assert_contains "$content" "journalmatch = keep-this-one" "another section's journalmatch is not touched"
assert_eq "1" "$(grep -c '^journalmatch = _SYSTEMD' "$jail")" "exactly one managed line"
backups="$(find "$work/root/etc/fail2ban/jail.d" -name 'sshd.local.bak-*' | wc -l | tr -d ' ')"
assert_eq "1" "$backups" "the old file was copied to a .bak first"
assert_contains "$(cat "$work/log")" "fail2ban-client reload" "the reload follows the change"

echo "a configuration the test refuses is put back"
cat > "$jail" <<'EOF'
[sshd]
enabled = true
journalmatch = _COMM=sshd
EOF
status=0
: > "$work/log"
PATH="$work/bin:$PATH" STUB_LOG="$work/log" STUB_ROOT="$work/root" STUB_TEST_RC=1 bash "$script" >"$work/out" 2>&1 || status=$?
assert_eq "1" "$status" "a refused configuration fails (exit code)"
assert_contains "$(cat "$jail")" "journalmatch = _COMM=sshd" "the previous file is back"
assert_not_contains "$(cat "$jail")" "sshd-session" "the refused line is gone"
assert_not_contains "$(cat "$work/log")" "fail2ban-client reload" "fail2ban is not reloaded"

echo "a file without an [sshd] section gets one"
printf '[DEFAULT]\nbantime = 2h\n' > "$jail"
expect_status 0 "the run succeeds"
assert_contains "$(cat "$jail")" "bantime = 2h" "the existing line stays"
assert_contains "$(cat "$jail")" "[sshd]" "the sshd section is added"

echo "--check"
run > /dev/null  # a good file
STUB_TOTAL=5 STUB_FAILURES=3 expect_status 0 "a jail that counts is healthy" --check
assert_contains "$(cat "$work/out")" "OK: Total failed is 5" "it reports the counter"
assert_not_contains "$(cat "$work/log")" "tee" "--check writes nothing"
assert_not_contains "$(cat "$work/log")" "reload" "--check reloads nothing"
STUB_TOTAL=0 STUB_FAILURES=0 expect_status 0 "a quiet host (no failures, counter 0) is healthy" --check
STUB_TOTAL=0 STUB_FAILURES=7 expect_status 1 "failures in the journal but Total failed 0 is a problem" --check
assert_contains "$(cat "$work/out")" "7 failed-login line(s)" "the journal count is named"
assert_contains "$(cat "$work/out")" "matches nothing" "the cause is named"
assert_contains "$(cat "$work/log")" "--since Thu 2026-12-11 00:50:00 UTC" "the journal is read since fail2ban started"
STUB_JOURNALMATCH="_SYSTEMD_UNIT=ssh.service + _COMM=sshd" STUB_TOTAL=4 STUB_FAILURES=2 expect_status 1 "a jail without sshd-session in its match is a problem" --check
assert_contains "$(cat "$work/out")" "no _COMM=sshd-session" "the missing match is named"

# A jail that does not exist: fail2ban-client status fails and the script must still say why (no silent exit under errexit).
cat > "$work/bin/fail2ban-client-nojail" <<'STUB'
#!/usr/bin/env bash
case "$*" in
  "get sshd journalmatch") echo "_SYSTEMD_UNIT=ssh.service + _COMM=sshd + _COMM=sshd-session" ;;
  "status sshd") echo "Sorry but the jail 'sshd' does not exist" >&2; exit 255 ;;
esac
STUB
cp "$work/bin/fail2ban-client" "$work/bin/fail2ban-client.real"
cp "$work/bin/fail2ban-client-nojail" "$work/bin/fail2ban-client"
expect_status 1 "a missing jail is a problem" --check
assert_contains "$(cat "$work/out")" "gives no Total failed" "and the explanatory line is printed"
cp "$work/bin/fail2ban-client.real" "$work/bin/fail2ban-client"

echo "usage"
expect_status 2 "an unknown option is a usage error" --nope

finish "test-fail2ban-sshd"
