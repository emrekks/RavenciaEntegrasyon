#!/usr/bin/env bash
# The set the Google Drive copy last uploaded is handed to the backup container as BACKUP_PROTECT_SETS (lib.sh
# offsite_last_set and run_verified_backup), so local retention never removes the set the off-site record check compares.
# Everything external is a stub: the compose array, and docker for the read of the worker's upload record.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
source_root="$repository_root"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p -- "$work/bin" "$work/repo/deploy/scripts"
chmod +x -- "$work/bin" 2>/dev/null || true
cat > "$work/repo/deploy/scripts/send-alert.sh" <<'STUB'
#!/usr/bin/env bash
exit 0
STUB
chmod +x -- "$work/repo/deploy/scripts/send-alert.sh"
# The worker's record answer; FAKE_RECORD is what psql prints.
cat > "$work/bin/docker" <<'STUB'
#!/usr/bin/env bash
[[ "$1" == exec ]] || { echo "unexpected docker call: $*" >&2; exit 98; }
printf '%s\n' "${FAKE_RECORD:-}"
STUB
chmod +x -- "$work/bin/docker"

echo "protect the off-site set"

run_backup() { # prints the arguments of the backup run
  (
    # Read by lib.sh.
    # shellcheck disable=SC2034
    repository_root="$work/repo"
    sudo_cmd=()
    # Invoked by lib.sh through the compose array below, never by name.
    # shellcheck disable=SC2329
    fake_compose() {
      case " $* " in
        *" ps -q postgres"*) echo postgres-container ;;
        *" --entrypoint "*) return 0 ;;
        *) echo "$*" > "$work/run-args"; echo "Backup set created at /backup/20261021T100000Z; verified successfully." ;;
      esac
    }
    # shellcheck disable=SC2034
    compose=(fake_compose)
    export PATH="$work/bin:$PATH"
    # shellcheck source=deploy/scripts/lib.sh
    source "$source_root/deploy/scripts/lib.sh"
    run_verified_backup >/dev/null
  )
  cat -- "$work/run-args"
}

args="$(FAKE_RECORD=20261020T091200Z run_backup)"
assert_contains "$args" "BACKUP_PROTECT_SETS=20261020T091200Z" "the set of the upload record is protected in the backup run"
assert_contains "$args" "BACKUP_FORCE=true" "the backup is still forced"

args="$(FAKE_RECORD='some error text' run_backup)"
assert_contains "$args" "BACKUP_PROTECT_SETS= " "an unreadable record protects nothing (and never passes text on)"
args="$(FAKE_RECORD='' run_backup)"
assert_contains "$args" "BACKUP_PROTECT_SETS= " "no record protects nothing"

finish "protect the off-site set"
