#!/usr/bin/env bash
# The picture archive's backup warnings reach the operator through the same alert path as DISK_GUARD_WARNING
# (deploy/scripts/lib.sh run_verified_backup), and never fail the backup.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
source_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
# lib.sh calls "$repository_root/deploy/scripts/send-alert.sh": a stand-in records the message.
mkdir -p -- "$work/repo/deploy/scripts"
cat > "$work/repo/deploy/scripts/send-alert.sh" <<STUB
#!/usr/bin/env bash
printf '%s\n' "\$1" >> "$work/alerts"
STUB
chmod +x "$work/repo/deploy/scripts/send-alert.sh"

echo "media archive alerts"

# What the backup container prints is read from this file by the compose stand-in.
backup_output_file="$work/backup-output"

run_with_backup_output() {
  (
    # Read by lib.sh.
    # shellcheck disable=SC2034
    repository_root="$work/repo"
    sudo_cmd=()
    # Invoked by lib.sh through the compose array below, never by name.
    # shellcheck disable=SC2329
    fake_compose() {
      # The backup run prints the backup's output; the verification run succeeds.
      if [[ " $* " == *" --entrypoint "* ]]; then return 0; fi
      cat -- "$backup_output_file"
    }
    # shellcheck disable=SC2034
    compose=(fake_compose)
    # shellcheck source=deploy/scripts/lib.sh
    source "$source_root/deploy/scripts/lib.sh"
    run_verified_backup
  )
}

rm -f -- "$work/alerts"
status=0
printf '%s\n' \
  "MEDIA_ARCHIVE_WARNING: 0123/media-archive/a.jpg could not be stored." \
  "MEDIA_ARCHIVE_WARNING: the store copy of b.jpg is damaged and the files volume has no good copy." \
  "Backup set created at /backup/20261206T085900Z; verified successfully." > "$backup_output_file"
run_with_backup_output >/dev/null || status=$?
assert_eq "0" "$status" "picture warnings do not fail the backup"
assert_eq "1" "$(grep -c 'Ürün görsellerinin yedeğinde sorun var' "$work/alerts")" "one alert per backup"
assert_contains "$(cat "$work/alerts")" "Toplam 2 uyarı çıktı, ilki: 0123/media-archive/a.jpg görseli yedeklenemedi" "the alert counts the warnings and names the first"

rm -f -- "$work/alerts"
printf '%s\n' "Backup set created at /backup/20261206T085900Z; verified successfully." > "$backup_output_file"
run_with_backup_output >/dev/null
if [[ ! -e "$work/alerts" ]]; then pass "no alert without a warning"; else fail "no alert without a warning"; fi

# Thousands of warnings, more than a pipe holds (64 KB): reading the first one must not end the backup's caller, which runs with
# errexit and pipefail. So the shell here has errexit too, and its status is not taken with "||", which would switch errexit off.
rm -f -- "$work/alerts"
{
  for (( i = 1; i <= 2000; i++ )); do
    echo "MEDIA_ARCHIVE_WARNING: 0123/media-archive/$(printf '%032d' "$i").jpg could not be stored (its bytes do not match its hash on the files volume, or the copy failed)."
  done
  echo "Backup set created at /backup/20261206T085900Z; verified successfully."
} > "$backup_output_file"
if (( $(wc -c < "$backup_output_file") > 131072 )); then pass "the warnings are more than a pipe holds"; else fail "the warnings are more than a pipe holds"; fi
set +e
( set -Eeuo pipefail; run_with_backup_output ) >/dev/null
status=$?
set -e
assert_eq "0" "$status" "thousands of warnings do not fail the backup"
assert_eq "1" "$(grep -c 'Ürün görsellerinin yedeğinde sorun var' "$work/alerts")" "thousands of warnings: one alert"
assert_contains "$(cat "$work/alerts")" "Toplam 2000 uyarı çıktı, ilki: 0123/media-archive/00000000000000000000000000000001.jpg görseli yedeklenemedi" "thousands of warnings: counted, the first one named"

# The disk guard's warning goes the same way.
printf '%s\n' "DISK_GUARD_WARNING: backup disk would reach 91% (limit 85%) with a ~480 MiB set after removing every weekly and monthly set; free space or lower retention." \
  "Backup set created at /backup/20261206T085900Z; verified successfully." > "$backup_output_file"
run_with_backup_output >/dev/null
assert_contains "$(cat "$work/alerts")" "Yaklaşık 480 MB tutan yeni yedekle birlikte diskin %91 kadarı dolacak (uyarı sınırı %85)" "a nearly full disk: its alert has the figures"

finish "media archive alerts"
