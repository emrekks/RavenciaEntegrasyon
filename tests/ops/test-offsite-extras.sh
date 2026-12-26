#!/usr/bin/env bash
# deploy/backup/secrets-escrow.sh and wal-archive.sh ship (VERITABANI-DAGITIM-8/-9) against a stub encryptor and a plain
# directory as the backup volume: what gets published in offsite-extra, when the escrow counts as stale, and that a plain
# file is never published.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

echo "off-site extras"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/secrets" "$work/backup" "$work/state" "$work/wal/base/20261116T030000Z" "$work/wal/wal"
# sudo runs the command; owner, group and mode changes are dropped (no group 1654 here, and not every test file system
# takes modes).
cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
case "$1" in
  chgrp|chmod) exit 0 ;;
  install)
    shift; args=()
    while (($#)); do case "$1" in -o|-g|-m) shift 2 ;; *) args+=("$1"); shift ;; esac; done
    exec install "${args[@]}" ;;
esac
exec "$@"
EOF
# A stand-in for age: the real header, then the plain stream (the tests read it back).
cat > "$work/bin/fake-age" <<'EOF'
#!/usr/bin/env bash
printf 'age-encryption.org/v1\n'
cat
EOF
cat > "$work/bin/plain-age" <<'EOF'
#!/usr/bin/env bash
cat
EOF
# Git Bash on Windows has no flock; the server and CI do. wal-archive.sh takes its lock before it ships.
if ! command -v flock >/dev/null; then printf '#!/usr/bin/env bash\nexit 0\n' > "$work/bin/flock"; fi
chmod +x "$work/bin/"*
for name in credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env; do printf 'secret %s\n' "$name" > "$work/secrets/$name"; done

recipient="age1$(printf 'q%.0s' {1..58})"
run() {
  local script="$1"; shift
  PATH="$work/bin:$PATH" RAVENCIA_EXTRA_BACKUP_ROOT="$work/backup" RAVENCIA_EXTRA_RECIPIENT="${RECIPIENT-$recipient}" \
    RAVENCIA_EXTRA_ENCRYPT="${ENCRYPT:-$work/bin/fake-age}" RAVENCIA_ESCROW_SECRETS_DIR="$work/secrets" \
    RAVENCIA_ESCROW_STATE_DIR="$work/state" RAVENCIA_WAL_ARCHIVE_ROOT="$work/wal" RAVENCIA_WAL_LOCK_FILE="$work/wal.lock" \
    bash "$repository_root/deploy/backup/$script" "$@" 2>&1
}
escrow_part="$work/backup/offsite-extra/escrow"

status=0; output="$(run secrets-escrow.sh --check)" || status=$?
assert_eq "3" "$status" "a missing escrow is reported ($output)"
status=0; output="$(run secrets-escrow.sh)" || status=$?
assert_eq "0" "$status" "the escrow is built ($output)"
assert_eq "SHA256SUMS ravencia-secrets.tar.age" "$(find "$escrow_part" -mindepth 1 -maxdepth 1 -not -name '.*' -printf '%f\n' | sort | tr '\n' ' ' | sed 's/ $//')" "only the encrypted file is published"
if [[ -f "$escrow_part/.verified" && -f "$escrow_part/SHA256SUMS" ]]; then pass "with its checksums and marker"; else fail "with its checksums and marker"; fi
if (cd "$escrow_part" && sha256sum -c --quiet SHA256SUMS); then pass "the checksums match"; else fail "the checksums match"; fi
names="$(tail -c +23 "$escrow_part/ravencia-secrets.tar.age" | tar -tf - | sort | tr '\n' ' ')"
assert_eq "credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env " "$names" "the escrow holds the four files a new server needs"
status=0; output="$(run secrets-escrow.sh --check)" || status=$?
assert_eq "0" "$status" "a fresh escrow passes the check ($output)"

printf 'rotated\n' > "$work/secrets/dp_certificate_password.txt"
status=0; output="$(run secrets-escrow.sh --check)" || status=$?
assert_eq "3" "$status" "a changed secret makes the escrow stale"
assert_contains "$output" "older than the current secrets" "and says why"
status=0; output="$(RECIPIENT="age1$(printf 'z%.0s' {1..58})" run secrets-escrow.sh --check)" || status=$?
assert_eq "3" "$status" "a changed age key makes the escrow stale"
status=0; output="$(run secrets-escrow.sh)" || status=$?
assert_eq "0" "$status" "a refresh builds it again"
assert_contains "$(tail -c +23 "$escrow_part/ravencia-secrets.tar.age" | tar -xOf - dp_certificate_password.txt)" "rotated" "with the new secret"

# The phone notifications' APNs key: in the escrow while one is installed; the placeholder of a server without a key counts as none.
escrow_names() { tail -c +23 "$escrow_part/ravencia-secrets.tar.age" | tar -tf - | sort | tr '\n' ' '; }
echo not-configured > "$work/secrets/apns_key.txt"
status=0; output="$(run secrets-escrow.sh --check)" || status=$?
assert_eq "0" "$status" "the placeholder does not make the escrow stale"
for body in first second; do
  printf -- '-----BEGIN PRIVATE KEY-----\n%s\n-----END PRIVATE KEY-----\n' "$body" > "$work/secrets/apns_key.txt"
  status=0; output="$(run secrets-escrow.sh --check)" || status=$?
  assert_eq "3" "$status" "an installed or replaced key makes the escrow stale ($body)"
  run secrets-escrow.sh >/dev/null
  assert_eq "apns_key.txt credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env " "$(escrow_names)" "a refresh takes the key along ($body)"
  assert_contains "$(tail -c +23 "$escrow_part/ravencia-secrets.tar.age" | tar -xOf - apns_key.txt)" "$body" "the installed one ($body)"
  status=0; output="$(run secrets-escrow.sh --check)" || status=$?
  assert_eq "0" "$status" "and is fresh again ($body)"
done
echo not-configured > "$work/secrets/apns_key.txt"
status=0; output="$(run secrets-escrow.sh --check)" || status=$?
assert_eq "3" "$status" "a removed key makes the escrow stale"
run secrets-escrow.sh >/dev/null
assert_eq "credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env " "$(escrow_names)" "a refresh drops the removed key"
rm -f -- "$work/secrets/apns_key.txt"
status=0; output="$(run secrets-escrow.sh --check)" || status=$?
assert_eq "0" "$status" "no key file is the same as the placeholder"

# The health watch's own lines: a stale escrow comes with the command that refreshes it, any other failure without.
watch_block="$(sed -n '/secrets_escrow.enabled"; then/,/^fi$/p' "$repository_root/deploy/scripts/healthwatch.sh")"
watch() {
  # shellcheck disable=SC2016
  bash -c 'sudo_cmd=(); repository_root=x; problems=(); test() { :; }; bash() { echo "$2"; return "$3"; }; eval "${1//--check/"$2" "$3"}"; printf "%s\n" "${problems[@]}"' _ "$watch_block" "$1" "$2"
}
assert_eq "Old. Refresh it: sudo systemctl start ravencia-secrets-escrow.service (secrets-escrow.sh)" "$(watch Old. 3)" "the health watch names the refresh command"
assert_eq "None. (secrets-escrow.sh)" "$(watch None. 1)" "an escrow that cannot be made is reported as it is"
assert_eq "" "$(watch Fresh. 0)" "a fresh escrow is no problem"

status=0; output="$(RECIPIENT="" run secrets-escrow.sh)" || status=$?
assert_eq "1" "$status" "no age key, no escrow"
before="$(cat "$escrow_part/SHA256SUMS")"
printf 'rotated again\n' > "$work/secrets/credential_key.txt"
status=0; output="$(ENCRYPT="$work/bin/plain-age" run secrets-escrow.sh)" || status=$?
assert_eq "1" "$status" "an encryptor that leaves the stream plain is refused"
assert_contains "$output" "not age-encrypted" "and says so"
assert_eq "$before" "$(cat "$escrow_part/SHA256SUMS")" "the published escrow is left as it was"

# WAL: a base backup starting at segment ...05; older segments are not shipped, newer ones and history files are.
mkdir -p "$work/label"
echo 'START WAL LOCATION: 0/5000028 (file 000000010000000000000005)' > "$work/label/backup_label"
tar -C "$work/label" -czf "$work/wal/base/20261116T030000Z/base.tar.gz" backup_label
for segment in 03 04 05 06 07; do printf 'wal %s' "$segment" | gzip > "$work/wal/wal/0000000100000000000000$segment.gz"; done
printf 'backup' | gzip > "$work/wal/wal/000000010000000000000005.00000028.backup.gz"
printf 'history' | gzip > "$work/wal/wal/00000002.history.gz"
status=0; output="$(run wal-archive.sh ship)" || status=$?
assert_eq "0" "$status" "the WAL archive is shipped ($output)"
shipped="$(tail -c +23 "$work/backup/offsite-extra/wal/wal-archive.tar.age" | tar -tf - | grep -v '/$' | sort | tr '\n' ' ')"
assert_eq "base/20261116T030000Z/base.tar.gz wal/000000010000000000000005.00000028.backup.gz wal/000000010000000000000005.gz wal/000000010000000000000006.gz wal/000000010000000000000007.gz wal/00000002.history.gz " "$shipped" "base backup and the WAL from its start on"
# Trimmed (delta stream on): the base backup history file names the stop segment 06; 07 and later ride the deltas.
printf 'START WAL LOCATION: 0/5000028 (file 000000010000000000000005)\nSTOP WAL LOCATION: 0/6000100 (file 000000010000000000000006)\n' | gzip > "$work/wal/wal/000000010000000000000005.00000028.backup.gz"
status=0; output="$(RAVENCIA_WAL_DELTA_SWITCH=on run wal-archive.sh ship)" || status=$?
assert_eq "0" "$status" "the trimmed WAL archive is shipped ($output)"
assert_contains "$output" "000000010000000000000005..000000010000000000000006 (trimmed" "and says it was trimmed"
shipped="$(tail -c +23 "$work/backup/offsite-extra/wal/wal-archive.tar.age" | tar -tf - | grep -v '/$' | sort | tr '\n' ' ')"
assert_eq "base/20261116T030000Z/base.tar.gz wal/000000010000000000000005.00000028.backup.gz wal/000000010000000000000005.gz wal/000000010000000000000006.gz wal/00000002.history.gz " "$shipped" "with delta stream on: base backup and only its own WAL (start..stop), the rest rides the deltas"
# Delta stream off, or no STOP line: all the WAL stays in, as before.
status=0; output="$(RAVENCIA_WAL_DELTA_SWITCH=off run wal-archive.sh ship)" || status=$?
shipped="$(tail -c +23 "$work/backup/offsite-extra/wal/wal-archive.tar.age" | tar -tf - | grep -c 'wal/00000001000000000000000[567].gz')"
assert_eq "3" "$shipped" "with the delta stream off the whole WAL is shipped"
status=0; output="$(RAVENCIA_WAL_DELTA_SWITCH=on RAVENCIA_WAL_SHIP_FULL=1 run wal-archive.sh ship)" || status=$?
shipped="$(tail -c +23 "$work/backup/offsite-extra/wal/wal-archive.tar.age" | tar -tf - | grep -c 'wal/00000001000000000000000[567].gz')"
assert_eq "3" "$shipped" "RAVENCIA_WAL_SHIP_FULL=1 ships the whole WAL"
printf 'backup' | gzip > "$work/wal/wal/000000010000000000000005.00000028.backup.gz"
status=0; output="$(RAVENCIA_WAL_DELTA_SWITCH=on run wal-archive.sh ship)" || status=$?
assert_contains "$output" "No STOP WAL LOCATION found" "no stop line: warned"
shipped="$(tail -c +23 "$work/backup/offsite-extra/wal/wal-archive.tar.age" | tar -tf - | grep -c 'wal/00000001000000000000000[567].gz')"
assert_eq "3" "$shipped" "and all the WAL is kept"

if [[ -f "$escrow_part/.verified" ]]; then pass "the escrow part is untouched by the WAL part"; else fail "the escrow part is untouched by the WAL part"; fi

# The age key read from the panel setting (no RAVENCIA_EXTRA_RECIPIENT, no backup_age_recipient.txt): only the host
# tenant's one key counts; no row, two rows, a malformed key or a failed query give no key, and the callers stop.
mkdir -p "$work/lookup-bin" "$work/no-secrets"
cat > "$work/lookup-bin/docker" <<'EOF'
#!/usr/bin/env bash
case "$1" in
  ps) echo postgres-container ;;
  exec) printf '%s\n' "$*" > "$LOOKUP_SQL_FILE"; [[ "$LOOKUP_STATUS" == 0 ]] || exit "$LOOKUP_STATUS"; printf '%b' "$LOOKUP_ROWS" ;;
esac
EOF
chmod +x "$work/lookup-bin/docker"
other="age1$(printf 'x%.0s' {1..58})"
# The lookup runs in its own bash process: no subshell of this script changes PATH or the library's variables.
cat > "$work/lookup.sh" <<'EOF'
#!/usr/bin/env bash
set -Eeuo pipefail
unset RAVENCIA_EXTRA_RECIPIENT
sudo_cmd=()
source "$1"
extra_recipient "$2"
EOF
lookup() {
  PATH="$work/lookup-bin:$work/bin:$PATH" LOOKUP_ROWS="$1" LOOKUP_STATUS="${2:-0}" LOOKUP_SQL_FILE="$work/lookup.sql" \
    bash "$work/lookup.sh" "$repository_root/deploy/backup/offsite-extra-lib.sh" "$work/no-secrets"
}
assert_eq "$recipient" "$(lookup "$recipient\n")" "the host tenant's key is read from the panel setting"
assert_contains "$(cat "$work/lookup.sql")" "b.\"Key\" = 'initial-owner' and t.\"Status\" = 'ACTIVE'" "only the host tenant's setting is asked for"
assert_eq "" "$(lookup "")" "no setting row gives no key"
assert_eq "" "$(lookup "$recipient\n$other\n")" "two rows give no key"
assert_eq "" "$(lookup "age1short\n")" "a malformed key gives no key"
assert_eq "" "$(lookup "$recipient\n" 1)" "a failed query gives no key"
# From here on the scripts' docker is the stub (run puts $work/bin first on PATH).
cp "$work/lookup-bin/docker" "$work/bin/docker"
status=0; output="$(LOOKUP_ROWS="" LOOKUP_STATUS=0 LOOKUP_SQL_FILE="$work/lookup.sql" RECIPIENT="" run secrets-escrow.sh)" || status=$?
assert_eq "1" "$status" "with no key the escrow stops with an error ($output)"
status=0; output="$(LOOKUP_ROWS="" LOOKUP_STATUS=0 LOOKUP_SQL_FILE="$work/lookup.sql" RECIPIENT="" run wal-archive.sh ship)" || status=$?
assert_eq "1" "$status" "with no key the WAL archive is not shipped ($output)"

finish "off-site extras"
