#!/usr/bin/env bash
# The full restore drill (deploy/backup/restore-drill.sh, what the monthly one runs) tries the restored keys on the restored data: a panel
# without its keys starts and answers "healthy" all the same. An empty key ring, keys that open nothing and a key that live has and the
# backup lacks fail it; a value live cannot open either, and an image that does not know "secrets check", do not.
# Docker is a stub that answers what each case says; the command itself is StoredSecretsCheckPostgreSqlTests'.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "restore drill: the restored keys"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/secrets"
for name in postgres_password credential_key dp_certificate_password; do printf 'not-to-be-printed' > "$work/secrets/$name.txt"; done
printf 'x' > "$work/secrets/dp_certificate.pfx"
printf 'Host=postgres;Username=marketplacehub;Password=not-to-be-printed' > "$work/secrets/app_db_connection.txt"
printf '#!/usr/bin/env bash\nexec "$@"\n' > "$work/bin/sudo"
cat > "$work/bin/docker" <<'EOF_STUB'
#!/usr/bin/env bash
# KEYS: key files in the restored ring; BACKUP_LINE, LIVE_LINE: the answer with the restored and with the live ring; LIVE_RING=no: no such volume.
all="$*"
echo "$all" >> "$DOCKER_LOG"
case "$all" in
  "volume inspect marketplacehub_backup_staging") exit 0 ;;
  "volume inspect marketplacehub_dp_keys") [[ "$LIVE_RING" != no ]] ;;
  "volume inspect "*|"network inspect "*|"container inspect "*) exit 1 ;;
  *"information_schema.schemata"*) echo 3 ;;
  *"select format('orders="*) echo "orders=7 products=8 invoices=9" ;;
  *"select count(*)"*) echo 1 ;;
  *"find /restore/dp-keys"*) echo "$KEYS" ;;
  *"secrets check") if [[ "$all" == *marketplacehub_dp_keys:*:ro* ]]; then echo "$LIVE_LINE"; else echo "a library's own line"; echo "$BACKUP_LINE"; fi ;;
  *) exit 0 ;;
esac
EOF_STUB
chmod +x "$work/bin/sudo" "$work/bin/docker"

line() { printf 'Secrets check: readable=%s total=%s storeKeys=%s/%s webhooks=0/0 authenticators=0/0 invoiceRecipientKeys=0/0' "$1" "$2" "$1" "$2"; }
drill() { # <keys> <answer with the restored ring> <answer with the live ring> [no: no live ring]; sets status and output
  status=0
  : > "$work/docker.log"
  output="$(PATH="$work/bin:$PATH" DOCKER_LOG="$work/docker.log" KEYS="$1" BACKUP_LINE="$2" LIVE_LINE="$3" LIVE_RING="${4:-yes}" \
    bash "$repository_root/deploy/backup/restore-drill.sh" 20270103T085900Z "sha256:$(printf '0%.0s' {1..64})" "$work/secrets" 2>&1)" || status=$?
}

drill 2 "$(line 5 5)" ""
assert_eq 0 "$status" "every value opens: the drill passes"
assert_contains "$output" "secrets=5/5 roles=" "and the passed line says how many"
assert_contains "$output" "Restore drill rows: orders=7 products=8 invoices=9" "the restored rows are counted for the comparison with live"
assert_not_contains "$(cat "$work/docker.log")" "marketplacehub_dp_keys" "the live key ring is not touched"
assert_not_contains "$output" "not-to-be-printed" "no secret is printed"

drill 0 "$(line 5 5)" ""
assert_eq 1 "$status" "an empty key ring fails the drill"
assert_contains "$output" "the backup holds no Data Protection key" "and says so"

drill 2 "$(line 0 5)" "$(line 5 5)"
assert_eq 1 "$status" "keys that open nothing fail the drill"

drill 2 "$(line 4 5)" "$(line 5 5)"
assert_eq 1 "$status" "a key that live has and the backup lacks fails the drill"
assert_contains "$output" "the backup lacks a key" "and says so"
assert_contains "$(cat "$work/docker.log")" "marketplacehub_dp_keys:/var/lib/marketplacehub-live-keys:ro" "the live key ring is mounted read-only"

drill 2 "$(line 4 5)" "$(line 4 5)"
assert_eq 0 "$status" "a value that live cannot open either is no fault of the backup"
assert_contains "$output" "secrets=4/5 roles=" "and the passed line shows it"

drill 2 "$(line 4 5)" "" no
assert_eq 1 "$status" "unreadable values without a live ring to compare with fail the drill"

drill 2 "Unknown command: secrets." ""
assert_eq 0 "$status" "an image without the command does not fail the drill"
assert_contains "$output" "secrets=unchecked roles=" "and the passed line says it was not checked"

drill 2 "$(line 0 0)" ""
assert_eq 0 "$status" "nothing encrypted yet: nothing to check"

finish "restore drill: the restored keys"
