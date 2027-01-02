#!/usr/bin/env bash
# Audit OPS-018 and roadmap K4: the monthly maintenance window and the monthly restore drill tell the operator when they
# SUCCEED too (send-alert.sh), so a month without the message is itself the signal. A failure keeps its own path (the
# unit's OnFailure=) and sends no success report. Every external command is a stub; send-alert.sh only records its message.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
# Where both jobs note their last success for the health watch.
export RAVENCIA_MONTHLY_STATE="$work/monthly"
success_noted() { [[ "$(cat "$RAVENCIA_MONTHLY_STATE/$1.last-success" 2>/dev/null)" =~ ^[0-9]{10}$ ]] && echo yes || echo no; }
bin="$work/bin"
mkdir -p -- "$bin"
chmod +x -- "$bin" 2>/dev/null || true

# ---- Monthly maintenance ----------------------------------------------------------------------------------------
echo "monthly maintenance report"
maint="$work/maintenance"
mkdir -p -- "$maint/deploy/scripts"
cp -- "$repository_root/deploy/scripts/monthly-maintenance.sh" "$repository_root/deploy/scripts/alert-texts.sh" "$maint/deploy/scripts/"
cat > "$maint/deploy/scripts/send-alert.sh" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$1" >> "$ALERT_LOG"
STUB
cat > "$bin/apt-get" <<'STUB'
#!/usr/bin/env bash
echo "apt-get $*" >> "$CALLS_LOG"
[[ " $* " != *" full-upgrade "* || -z "${FAKE_UPGRADE_FAILS:-}" ]] || exit 100
STUB
cat > "$bin/apt-mark" <<'STUB'
#!/usr/bin/env bash
echo "apt-mark $*" >> "$CALLS_LOG"
STUB
cat > "$bin/dpkg-query" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "docker-ce 5:29.1.0-1" "containerd.io 2.2.0-1" "docker-compose-plugin 5.3.1-1" "linux-image-virtual 6.14.0.37.35"
STUB
cat > "$bin/systemctl" <<'STUB'
#!/usr/bin/env bash
echo "systemctl $*" >> "$CALLS_LOG"
STUB
chmod +x "$bin"/* "$maint/deploy/scripts/send-alert.sh"

run_maintenance() { # env assignments via the caller; prints the exit code
  local status=0
  : > "$work/alerts"
  : > "$work/calls"
  PATH="$bin:$PATH" ALERT_LOG="$work/alerts" CALLS_LOG="$work/calls" RAVENCIA_MAINTENANCE_SKIP_ROOT_CHECK=test \
    RAVENCIA_REBOOT_REQUIRED_FILE="$work/reboot-required" RAVENCIA_DEPLOY_LOCK="$work/no-lock" \
    bash "$maint/deploy/scripts/monthly-maintenance.sh" >"$work/maintenance.out" 2>&1 || status=$?
  printf '%s' "$status"
}

rm -f -- "$work/reboot-required"
assert_eq "0" "$(run_maintenance)" "no reboot needed: the window finishes"
alerts="$(cat "$work/alerts")"
assert_contains "$alerts" "Aylık sunucu bakımı bitti." "no reboot: the operator is told it finished"
assert_contains "$alerts" "yeniden başlatma gerekmedi" "no reboot: the report says so"
assert_contains "$alerts" "linux-image-virtual 6.14.0.37.35" "the report names the kernel image"
assert_contains "$alerts" "docker-ce 5:29.1.0-1" "the report names Docker Engine"
assert_not_contains "$(cat "$work/calls")" "systemctl reboot" "no reboot is started"
assert_eq "yes" "$(success_noted maintenance)" "the success is noted for the health watch"

: > "$work/reboot-required"
assert_eq "0" "$(run_maintenance)" "reboot needed: the window finishes"
assert_contains "$(cat "$work/alerts")" "sunucu şimdi yeniden başlıyor" "reboot: the report is sent before the restart"
assert_contains "$(cat "$work/calls")" "systemctl reboot --no-block" "reboot: the host is restarted"

# A note that cannot be written (a file stands where its folder should be) stops neither the report nor the restart.
rm -rf -- "$RAVENCIA_MONTHLY_STATE"; : > "$RAVENCIA_MONTHLY_STATE"
assert_eq "0" "$(run_maintenance)" "the success cannot be noted: the window still finishes"
assert_contains "$(cat "$work/alerts")" "sunucu şimdi yeniden başlıyor" "the success cannot be noted: the report goes out"
assert_contains "$(cat "$work/calls")" "systemctl reboot --no-block" "the success cannot be noted: the host is restarted"
rm -f -- "$RAVENCIA_MONTHLY_STATE"

assert_eq "0" "$(RAVENCIA_MAINTENANCE_REBOOT=never run_maintenance)" "reboot policy never: the window finishes"
assert_contains "$(cat "$work/alerts")" "RAVENCIA_MAINTENANCE_REBOOT=never" "reboot policy never: the report says the host was not restarted"
assert_not_contains "$(cat "$work/calls")" "systemctl reboot" "reboot policy never: no restart"

rm -rf -- "$RAVENCIA_MONTHLY_STATE"
assert_eq "100" "$(FAKE_UPGRADE_FAILS=1 run_maintenance)" "a failed upgrade fails the unit"
assert_eq "no" "$(success_noted maintenance)" "a failed upgrade is not noted as a success"
assert_eq "" "$(cat "$work/alerts")" "a failed upgrade sends no success report (OnFailure= alerts)"

# ---- Monthly restore drill --------------------------------------------------------------------------------------
echo "monthly restore drill report"
drill="$work/drill"
mkdir -p -- "$drill/deploy/scripts" "$drill/deploy/backup" "$drill/deploy/compose" "$drill/deploy/secrets"
cp -- "$repository_root/deploy/scripts/monthly-restore-drill.sh" "$repository_root/deploy/scripts/lib.sh" "$repository_root/deploy/scripts/alert-texts.sh" "$drill/deploy/scripts/"
cp -- "$maint/deploy/scripts/send-alert.sh" "$drill/deploy/scripts/send-alert.sh"
printf '    image: postgres:18.7@sha256:%064d\n' 1 > "$drill/deploy/compose/compose.yaml"
for name in postgres_password.txt app_db_connection.txt credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env alert_sync_token.txt apns_key.txt; do
  echo x > "$drill/deploy/secrets/$name"
done
cat > "$drill/deploy/backup/restore-drill.sh" <<'STUB'
#!/usr/bin/env bash
if [[ "${1:-}" == --pitr ]]; then
  [[ -z "${FAKE_PITR_FAILS:-}" ]] || { echo "PITR drill: PostgreSQL stopped during recovery." >&2; exit 1; }
  echo "PITR drill passed: base=20261210T023000Z target=$2 tenants=1 migrations=223 durationSeconds=95"
  exit 0
fi
echo "Restore drill: isolated resources created."
[[ -z "${FAKE_DRILL_FAILS:-}" ]] || { echo "Restore drill: migration validation failed." >&2; exit 1; }
echo "Restore drill rows: ${FAKE_RESTORED_ROWS:-orders=950 products=100 invoices=40}"
echo "Restore drill passed: backup=$1 schemas=3 migrations=223 tenants=1 api=healthy worker=healthy secrets=${FAKE_SECRETS:-21/21} durationSeconds=72"
STUB
cat > "$drill/deploy/backup/offsite-drill.sh" <<'STUB'
#!/usr/bin/env bash
[[ -z "${FAKE_OFFSITE_FAILS:-}" ]] || { echo "Off-site record check FAILED: the Google Drive copy is switched off." >&2; exit 1; }
echo "Off-site record check passed: set=20261206T161244Z sizeBytes=1 md5=2 copiedHoursAgo=3 driveCopies=18 localChecksums=ok. NOT tested: download from Drive and decryption (this host has neither key)."
STUB
cat > "$bin/sudo" <<'STUB'
#!/usr/bin/env bash
[[ "${1:-}" != -n ]] || shift
exec "$@"
STUB
cat > "$bin/docker" <<'STUB'
#!/usr/bin/env bash
case "$1" in
  ps) echo cid-api ;;
  inspect) echo sha256:0000000000000000000000000000000000000000000000000000000000000002 ;;
  run) echo 20261206T161244Z ;;
  exec)
    if [[ "$*" == *uuid_extract_timestamp* ]]; then
      printf '%s\n' "$*" > "$LIVE_QUERY_LOG"
      [[ -z "${FAKE_LIVE_ROWS_FAIL:-}" ]] || exit 1
      echo "${FAKE_LIVE_ROWS:-orders=1000 products=100 invoices=40}"
    else echo "${FAKE_ARCHIVE_MODE:-off}"; fi ;;
  volume) echo "${FAKE_ARCHIVE_ROOT:-}" ;;
  *) echo "unexpected docker call: $*" >&2; exit 98 ;;
esac
STUB
chmod +x "$bin"/* "$drill/deploy/scripts/send-alert.sh" "$drill/deploy/backup/"*.sh

run_drill() {
  local status=0
  : > "$work/alerts"
  PATH="$bin:$PATH" ALERT_LOG="$work/alerts" LIVE_QUERY_LOG="$work/live-query" bash "$drill/deploy/scripts/monthly-restore-drill.sh" >"$work/drill.out" 2>&1 || status=$?
  printf '%s' "$status"
}

assert_eq "0" "$(run_drill)" "a passing drill and Drive record finish"
alerts="$(cat "$work/alerts")"
assert_contains "$alerts" "Aylık yedek denemesi başarılı." "the passed drill is reported"
assert_contains "$alerts" "en yeni yedek (06.12.2026 19:12) ayrı bir ortama geri yüklendi" "the report names the restored set by its Istanbul time"
assert_contains "$alerts" "Google Drive'a giden kopyanın kaydı da doğru, son kopya 3 saat önce gitmiş" "the report carries the Drive record check"
assert_contains "$alerts" "Drive'da 18 kopya var" "the report keeps the Drive copy count"
assert_not_contains "$alerts" "passed" "the report carries no raw line"
assert_contains "$alerts" "offsite-drill.sh restore" "the report still says what the scheduled check does not cover"

assert_contains "$alerts" "Mağaza anahtarları ve öteki şifreli kayıtlar da yedekteki anahtarla açıldı." "the report says that the encrypted values open"
assert_eq "yes" "$(success_noted restore-drill)" "the passed drill is noted for the health watch"

# The restored rows against live: read-only, and only what live had an hour before the set (19:12 Istanbul) was taken.
assert_contains "$(cat "$work/live-query")" "default_transaction_read_only=on" "live is asked read-only"
assert_contains "$(cat "$work/live-query")" "timestamptz '2026-12-06 16:12:44+00' - interval '1 hour'" "live is counted up to the set's own time"
rm -rf -- "$RAVENCIA_MONTHLY_STATE"
assert_eq "1" "$(FAKE_RESTORED_ROWS="orders=0 products=100 invoices=40" run_drill)" "a set without live's orders fails the unit"
assert_contains "$(cat "$work/drill.out")" "the set holds 0 orders, live had 1000 before it was taken" "and says what is missing"
assert_eq "" "$(cat "$work/alerts")" "a set without live's orders sends no success report"
assert_eq "no" "$(success_noted restore-drill)" "and is not noted as a success"
assert_eq "0" "$(FAKE_RESTORED_ROWS="orders=1200 products=300 invoices=40" run_drill)" "rows deleted on live since the set are no fault"
assert_eq "0" "$(FAKE_LIVE_ROWS_FAIL=1 run_drill)" "live rows that cannot be read do not fail the drill"
assert_contains "$(cat "$work/drill.out")" "the restored rows were NOT compared with live" "but it says so"
assert_eq "0" "$(FAKE_SECRETS=20/21 run_drill)" "values that live cannot open either do not fail the drill"
assert_contains "$(cat "$work/alerts")" "Şifreli 21 kayıttan 20 tanesi açıldı; kalanı canlı panelde de açılmıyor" "the report names how many"
assert_eq "0" "$(FAKE_SECRETS=unchecked run_drill)" "encrypted values that could not be tried do not fail the drill"
assert_contains "$(cat "$work/alerts")" "şifreli kayıtların açıldığı bu kez denetlenemedi" "the report says so"

assert_eq "1" "$(FAKE_DRILL_FAILS=1 run_drill)" "a failing drill fails the unit"
assert_eq "" "$(cat "$work/alerts")" "a failing drill sends no success report"
assert_eq "1" "$(FAKE_OFFSITE_FAILS=1 run_drill)" "a failing Drive record check fails the unit"
assert_eq "" "$(cat "$work/alerts")" "a failing Drive record check sends no success report"

# The point-in-time drill (VERITABANI-DAGITIM-8) runs only while the WAL archive does (archive_mode on) and is part of the report.
assert_eq "0" "$(run_drill)" "archive_mode off: the drill finishes"
assert_contains "$(cat "$work/drill.out")" "Point-in-time drill skipped: archive_mode is off" "archive_mode off: the point-in-time drill is skipped"
assert_not_contains "$(cat "$work/alerts")" "ara yedekten" "archive_mode off: the report has no point-in-time line"
archive_root="$work/archive"
mkdir -p -- "$archive_root/base/$(date -u -d '-3 hours' +%Y%m%dT%H%M%SZ)"
export FAKE_ARCHIVE_ROOT="$archive_root"
assert_eq "0" "$(FAKE_ARCHIVE_MODE=on run_drill)" "archive_mode on: the drill and the point-in-time drill finish"
assert_contains "$(cat "$work/alerts")" "Veritabanı ara yedekten yarım saat öncesine de geri getirilebildi." "archive_mode on: the report carries the point-in-time line"
assert_eq "1" "$(FAKE_ARCHIVE_MODE=on FAKE_PITR_FAILS=1 run_drill)" "a failing point-in-time drill fails the unit"
assert_eq "" "$(cat "$work/alerts")" "a failing point-in-time drill sends no success report"

# The day the archive is switched on the first base backup is younger than the drill's target: skipped, not failed. With no base
# backup at all while archiving is on, it fails (nothing could be recovered).
rm -rf -- "$archive_root/base"
mkdir -p -- "$archive_root/base/$(date -u -d '-5 minutes' +%Y%m%dT%H%M%SZ)"
assert_eq "0" "$(FAKE_ARCHIVE_MODE=on run_drill)" "a base backup younger than the target: the drill finishes"
assert_contains "$(cat "$work/drill.out")" "Point-in-time drill skipped: the oldest base backup" "a base backup younger than the target: the step is skipped"
assert_not_contains "$(cat "$work/alerts")" "ara yedekten" "a skipped step is not reported as passed"
rm -rf -- "$archive_root/base"
mkdir -p -- "$archive_root/base"
assert_eq "1" "$(FAKE_ARCHIVE_MODE=on run_drill)" "archive on and no base backup at all fails the unit"
assert_contains "$(cat "$work/drill.out")" "holds no base backup" "no base backup: the failure says why"
assert_eq "" "$(cat "$work/alerts")" "no base backup: no success report"
unset FAKE_ARCHIVE_ROOT

finish "monthly reports"
