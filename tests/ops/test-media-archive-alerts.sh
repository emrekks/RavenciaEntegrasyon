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
assert_eq "1" "$(wc -l < "$work/alerts" | tr -d ' ')" "one alert per backup"
assert_contains "$(cat "$work/alerts")" "Picture archive backup: 2 warning(s); first: 0123/media-archive/a.jpg could not be stored." "the alert counts the warnings and names the first"

rm -f -- "$work/alerts"
printf '%s\n' "Backup set created at /backup/20261206T085900Z; verified successfully." > "$backup_output_file"
run_with_backup_output >/dev/null
if [[ ! -e "$work/alerts" ]]; then pass "no alert without a warning"; else fail "no alert without a warning"; fi

finish "media archive alerts"
