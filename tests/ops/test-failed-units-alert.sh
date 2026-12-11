#!/usr/bin/env bash
# The health watch (deploy/scripts/healthwatch.sh) reports failed ravencia-* systemd units through lib.sh
# failed_units_problem: ravencia-wal-ship failed on every run from 10 Dec 2026 and nothing noticed it. systemctl is a stub
# that prints what "systemctl list-units --state=failed" prints.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "failed units alert"

# shellcheck disable=SC2016 # literal text of healthwatch.sh
assert_contains "$(cat "$repository_root/deploy/scripts/healthwatch.sh")" 'failed_units="$(failed_units_problem)"' "healthwatch.sh asks for the failed units"
# shellcheck disable=SC2016 # literal text of healthwatch.sh
assert_contains "$(cat "$repository_root/deploy/scripts/healthwatch.sh")" 'problems+=("$failed_units")' "a failed unit joins the alert's problem list"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cat > "$work/bin/systemctl" <<'EOF'
#!/usr/bin/env bash
[[ -z "${SYSTEMCTL_FAILS:-}" ]] || exit 1
printf '%b' "${SYSTEMCTL_OUTPUT:-}"
EOF
chmod +x "$work/bin/systemctl"

# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"
sudo_cmd=()
problem() { PATH="$work/bin:$PATH" SYSTEMCTL_OUTPUT="$1" SYSTEMCTL_FAILS="${2:-}" failed_units_problem; }

assert_eq "" "$(problem "")" "no failed unit gives no problem"
ship="ravencia-wal-ship.service loaded failed failed Publish the newest base backup and its WAL\n"
assert_eq "failed systemd unit(s): ravencia-wal-ship.service (journalctl -u <unit>)" "$(problem "$ship")" "a failed WAL ship is reported by name"
both="$ship● ravencia-alert@ravencia-backup.service.service loaded failed failed Send a Ravencia operator alert\n"
assert_contains "$(problem "$both")" "ravencia-wal-ship.service ravencia-alert@ravencia-backup.service.service" "several units are listed, also with the bullet systemd prints without --plain"
assert_eq "" "$(problem "ravencia-healthwatch.service loaded failed failed Check Ravencia readiness\n")" "the watch's own failed unit is not reported (its failure is the alert)"
assert_eq "" "$(problem "$ship" 1)" "a systemctl that cannot answer is not a problem"
assert_not_contains "$(problem "$both")" ";" "the problem text has no semicolon (the alert joins problems with one)"

finish "failed units alert"
