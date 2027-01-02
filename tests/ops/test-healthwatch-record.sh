#!/usr/bin/env bash
# deploy/scripts/healthwatch.sh end to end against stubs (docker, curl, systemctl, openssl, sudo) and plain directories:
#   - every run leaves <state dir>/last.txt, the record that stays when no alert channel is configured (send-alert.sh then
#     only says "skipped"), and the read-only "host" request prints it;
#   - the age of the WAL archive published for the off-site copy (offsite-extra/wal/.verified) and of the last Google Drive
#     copy with the WAL it carried (live finding 11 Dec 2026: ravencia-wal-ship failed for a day and nothing said so).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "healthwatch record and off-site ages"

# GNU date and touch (-d) are assumed, as on the server and in CI: say so instead of failing oddly.
gnu_ok=1
date -u -d "-1 hour" +%s >/dev/null 2>&1 || gnu_ok=0
if (( gnu_ok )) && ! touch -d "1 hour ago" "${TMPDIR:-/tmp}/.healthwatch-touch-probe" 2>/dev/null; then gnu_ok=0; fi
rm -f "${TMPDIR:-/tmp}/.healthwatch-touch-probe"
if (( ! gnu_ok )); then echo "  skip needs GNU date and touch -d"; finish "healthwatch record and off-site ages"; exit 0; fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/state" "$work/backup"
# The watch skips the first 10 minutes after a boot (a CI runner has just booted): its uptime source is a file here.
printf '100000.00 0.00\n' > "$work/uptime"
set_name="$(date -u -d '-1 hour' +%Y%m%dT%H%M%SZ)"
mkdir -p "$work/backup/$set_name"
touch "$work/backup/$set_name/.verified"

cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
exec "$@"
EOF
# Probes answer 200 (ORDER_READS / QUEUES set another status); a call to an alert webhook is logged as one line and fails
# while the file alert-down exists.
cat > "$work/bin/curl" <<EOF
#!/usr/bin/env bash
ulimit -S -f hard 2>/dev/null || true
printf '%s\n' "\$*" >> "$work/argv"
# The webhook's URL is in the curl config, not among the arguments.
request="\$*"; previous=""
for arg in "\$@"; do [[ "\$previous" != --config ]] || request+=" \$(cat -- "\$arg")"; previous="\$arg"; done
case "\$request" in
  *hooks.example.invalid*) [[ ! -e "$work/alert-down" ]] || exit 22; printf '%s\n' "\$*" >> "$work/alerts" ;;
  *second.example.invalid*) exit 22 ;;
  *mail.example.invalid*) # the text part, decoded
    awk '/^Content-Type: text\/plain/ { part = 1; next } part == 1 && \$0 == "" { part = 2; next } part == 2 && /^--/ { exit } part == 2' | base64 -d >> "$work/alerts" ;;
  */internal/alert-settings*)
    [[ -z "\${PANEL_DOWN:-}" ]] || { printf '\n000'; exit 7; }
    printf 'sender@example.com\nowner@example.com\nmail-secret\n\n200' ;;
  */health/order-reads*) printf '%s' "\${ORDER_READS:-200}" ;;
  */health/queues*) printf '%s' "\${QUEUES:-200}" ;;
  *) printf 200 ;;
esac
EOF
printf '#!/usr/bin/env bash\nexit 1\n' > "$work/bin/openssl"
cat > "$work/bin/systemctl" <<'EOF'
#!/usr/bin/env bash
printf '%b' "${UNITS_FAILED:-}"
EOF
# CONTAINERS (optional): "<id>=<created>=<health>" words, in the order docker ps prints them, for every service; without it
# one healthy "container-id". WORKER_CONTAINERS (optional), the same for the worker service alone (its copies).
cat > "$work/bin/docker" <<'EOF'
#!/usr/bin/env bash
case "$1" in
  ps)
    list="${CONTAINERS:-}"
    [[ "$*" != *service=worker* || -z "${WORKER_CONTAINERS:-}" ]] || list="$WORKER_CONTAINERS"
    if [[ -z "$list" ]]; then printf 'container-id\n'; exit 0; fi
    for entry in $list; do printf '%s\n' "${entry%%=*}"; done ;;
  inspect)
    if [[ "$*" == *Config.Env* ]]; then printf '%b' "${WORKER_ENV:-}"; exit 0; fi
    all="${CONTAINERS:-} ${WORKER_CONTAINERS:-}"
    if [[ -z "${all// /}" ]]; then printf 'healthy\n'; exit 0; fi
    if [[ "$*" == *'{{.Created}}'* ]]; then
      shift 3
      for id in "$@"; do
        for entry in $all; do
          [[ "${entry%%=*}" != "$id" ]] || { rest="${entry#*=}"; printf '%s %s\n' "${rest%%=*}" "$id"; }
        done
      done
    else
      id="${*: -1}"
      found=0
      for entry in $all; do [[ "${entry%%=*}" != "$id" ]] || { printf '%s\n' "${entry##*=}"; found=1; }; done
      (( found )) || printf 'healthy\n'
    fi ;;
  volume) printf '%s\n' "$BACKUP_ROOT" ;;
  exec)
    sql="${*: -1}"
    case "$sql" in
      *max_connections*) printf '5 100\n' ;;
      *pg_locks*) printf '%s\n' "${LEADERS:-1}" ;;
      *pg_stat_archiver*) printf '%s\n' "${ARCHIVER:-on 60 0 f}" ;;
      *driveQuotaLimit*) printf '%s\n' "${SPACE_STATE:-}" ;;
      *walDeltaStaleSince*) printf '%s\n' "${DELTA_STATE:-}" ;;
      *extra/escrow/%*) printf '%s\n' "${ESCROW_COPY:-}" ;;
      *offsite-backup-state*) printf '%s\n' "$DRIVE_STATE" ;;
    esac ;;
esac
EOF
# The journal: "<epoch>|<field>|<message>" lines of the file "journal" (none without it), filtered by --since, --until and the
# asked fields as journalctl does; a failure while "journal-down" exists, no answer in time while "journal-slow" does.
cat > "$work/bin/journalctl" <<EOF
#!/usr/bin/env bash
[[ ! -e "$work/journal-down" ]] || exit 1
[[ ! -e "$work/journal-slow" ]] || sleep 20
[[ -e "$work/journal" ]] || exit 0
since=0 until=99999999999 fields=" "
while ((\$#)); do case "\$1" in --since) since="\${2#@}"; shift ;; --until) until="\${2#@}"; shift ;; *=*) fields+="\$1 " ;; esac; shift; done
while IFS='|' read -r at field message; do
  if (( at >= since && at < until )) && [[ "\$fields" == *" \$field "* ]]; then printf '%s\n' "\$message"; fi
done < "$work/journal"
EOF
chmod +x "$work/bin/"*
# fail2ban: a stub client (so `command -v` finds it and the host's own fail2ban is never touched) and a stub of the --check script
# that answers from F2B_RC / F2B_LINE (the real script has its own test, test-fail2ban-sshd.sh).
printf '#!/usr/bin/env bash\nexit 0\n' > "$work/bin/fail2ban-client"
cat > "$work/f2b-check.sh" <<'STUB'
#!/usr/bin/env bash
[[ "${1:-}" == --check ]] || exit 64
[[ -z "${F2B_LINE:-}" ]] || echo "$F2B_LINE" >&2
exit "${F2B_RC:-0}"
STUB
chmod +x "$work/bin/fail2ban-client"

# NO_DISK=1: no process of the run may write a byte to any file, in memory folders too (a file size limit of 0).
watch() {
  RAVENCIA_FAIL2BAN_CHECK_SCRIPT="$work/f2b-check.sh" PATH="$work/bin:$PATH" BACKUP_ROOT="$work/backup" RAVENCIA_HEALTHWATCH_STATE="$work/state" RAVENCIA_HEALTHWATCH_VOLATILE="${VOLATILE:-$work/volatile}" RAVENCIA_HEALTHWATCH_UPTIME_FILE="${UPTIME_FILE:-$work/uptime}" NO_DISK="${NO_DISK:-}" \
    bash -c '[[ -z "$NO_DISK" ]] || { trap "" XFSZ; ulimit -S -f 0; }; exec bash "$1"' _ "$repository_root/deploy/scripts/healthwatch.sh" 2>&1
}
last() { cat "$work/state/last.txt"; }
fresh_wal() { mkdir -p "$work/backup/offsite-extra/wal"; touch "$work/backup/offsite-extra/wal/.verified"; }
hours=3600
# The pure decision function, called directly below.
# shellcheck source=deploy/scripts/lib.sh
source "$repository_root/deploy/scripts/lib.sh"

# 1. Everything fine: "ok" with the time, and the alert channel state (none here).
fresh_wal
DRIVE_STATE="$((2 * hours)) $((2 * hours))"
export DRIVE_STATE
status=0; output="$(watch)" || status=$?
assert_eq "0" "$status" "a healthy run exits 0 ($output)"
assert_contains "$output" "Healthy." "and says so"
assert_contains "$(last)" " ok (failing runs in a row: 0)" "last.txt says ok"
assert_contains "$(last)" "alert channel: none configured" "and that no alert channel exists"
if [[ "$(head -n 1 "$work/state/last.txt")" =~ ^20[0-9]{2}-[0-9]{2}-[0-9]{2}T[0-9:]{8}Z\ ok ]]; then pass "starting with the UTC time"; else fail "starting with the UTC time ($(head -n 1 "$work/state/last.txt"))"; fi

# 1b. Within 10 minutes of a boot the watch does nothing (and leaves the record as it was).
before="$(cat "$work/state/last.txt")"
printf '138.00 0.00\n' > "$work/uptime-young"
status=0; output="$(UPTIME_FILE="$work/uptime-young" watch)" || status=$?
assert_eq "0" "$status" "a freshly booted host is skipped without a failure"
assert_contains "$output" "still starting" "and says so"
assert_eq "$before" "$(cat "$work/state/last.txt")" "the record is left alone"

# 1c. Two api copies during a full release's rollover (OPS-006): the newest running copy is judged, whatever order docker ps
# prints (here the old one first). The old copy being stopped does not count; the new one still starting does.
status=0; output="$(CONTAINERS="old=2026-12-19T10:00:00Z=unhealthy new=2026-12-19T10:05:00.5Z=healthy" WORKER_CONTAINERS="w1=2026-12-19T10:00:00Z=healthy" watch)" || status=$?
assert_eq "0" "$status" "the new copy healthy, the old one stopping: a healthy run ($output)"
status=0; output="$(CONTAINERS="old=2026-12-19T10:00:00Z=healthy new=2026-12-19T10:05:00.5Z=starting" WORKER_CONTAINERS="w1=2026-12-19T10:00:00Z=healthy" watch)" || status=$?
assert_eq "1" "$status" "the new copy still starting is what the run reports"
assert_contains "$(last)" "- api starting" "last.txt names the new copy's state"
status=0; output="$(watch)" || status=$?

# 1d. Second worker (A7): every worker copy is judged, the count of running copies against MARKETPLACEHUB_WORKER_REPLICAS
# (RAVENCIA_WORKER_REPLICAS overrides production.env here), and exactly one scheduler leader.
status=0; output="$(WORKER_CONTAINERS="w1=2026-12-19T10:00:00Z=healthy w2=2026-12-19T10:00:01Z=healthy" RAVENCIA_WORKER_REPLICAS=2 watch)" || status=$?
assert_eq "0" "$status" "two healthy worker copies of two: a healthy run ($output)"
status=0; output="$(WORKER_CONTAINERS="w1=2026-12-19T10:00:00Z=healthy w2=2026-12-19T10:00:01Z=unhealthy" RAVENCIA_WORKER_REPLICAS=2 watch)" || status=$?
assert_eq "1" "$status" "the second copy unhealthy is a problem though the first is healthy"
assert_contains "$(last)" "- worker unhealthy" "last.txt names it"
status=0; output="$(WORKER_CONTAINERS="w1=2026-12-19T10:00:00Z=healthy" RAVENCIA_WORKER_REPLICAS=2 watch)" || status=$?
assert_eq "1" "$status" "one copy running of two is a problem"
assert_contains "$(last)" "- worker copies running 1 of 2" "last.txt says how many run"
status=0; output="$(LEADERS=0 watch)" || status=$?
assert_eq "1" "$status" "no scheduler leader is a problem"
assert_contains "$(last)" "- scheduler leaders 0 (expected 1)" "last.txt says so"
status=0; output="$(watch)" || status=$?

# 2. A failed ravencia unit is a problem and stays in last.txt.
status=0; output="$(UNITS_FAILED='ravencia-wal-ship.service loaded failed failed Publish the WAL\n' watch)" || status=$?
assert_eq "1" "$status" "a failed unit makes the run unhealthy"
assert_contains "$(last)" "PROBLEMS (failing runs in a row: 1)" "last.txt lists the problems"
assert_contains "$(last)" "- failed systemd unit(s): ravencia-wal-ship.service" "with the unit"
assert_contains "$(last)" "alert channel: none configured" "and that nobody was told"
status=0; output="$(watch)" || status=$?
assert_contains "$(last)" " ok (failing runs in a row: 0)" "the next healthy run overwrites it with ok"

# 3. The WAL archive on the host: older than 13 hours, or never published.
touch -d '14 hours ago' "$work/backup/offsite-extra/wal/.verified"
status=0; output="$(watch)" || status=$?
assert_eq "1" "$status" "a 14-hour-old WAL publication is a problem"
assert_contains "$(last)" "the off-site WAL archive on the host is 14h old (limit 13h" "with its age"
touch -d '12 hours ago' "$work/backup/offsite-extra/wal/.verified"
status=0; output="$(watch)" || status=$?
assert_eq "0" "$status" "a 12-hour-old one is fine ($output)"
rm -f "$work/backup/offsite-extra/wal/.verified"
status=0; output="$(watch)" || status=$?
assert_eq "1" "$status" "a missing publication is a problem"
assert_contains "$(last)" "was never published for the off-site copy" "and says never"
status=0; output="$(RAVENCIA_WAL_OFFSITE_MAX_AGE_HOURS=1 ARCHIVER="off 0 0 f" watch)" || status=$?
assert_eq "0" "$status" "without archive_mode there is nothing to publish ($output)"
fresh_wal
status=0; output="$(RAVENCIA_WAL_OFFSITE_MAX_AGE_HOURS=0 watch)" || status=$?
assert_eq "1" "$status" "the limit is a named variable"

# 4. The Google Drive copy: stale, without WAL, with an old WAL, not set up. One copy a night (21:00 UTC, 18 Dec 2026): just
# before the next one the copy is ~24 h old, ~25 h when it waited an hour for a late set, and its WAL (20:45 UTC) 15 min more.
status=0; output="$(DRIVE_STATE="$((25 * hours + 600)) $((25 * hours + 1500))" watch)" || status=$?
assert_eq "0" "$status" "a copy from last night with its WAL is fine just before tonight's copy ($output)"
status=0; output="$(DRIVE_STATE="$((27 * hours)) $((27 * hours))" watch)" || status=$?
assert_eq "1" "$status" "a 27-hour-old Drive copy (a missed night) is a problem"
assert_contains "$(last)" "the last full backup copy on Google Drive is 27h old (limit 26h)" "reported by its age"
status=0; output="$(DRIVE_STATE="$((2 * hours)) -1" watch)" || status=$?
assert_eq "1" "$status" "a Drive copy without WAL is a problem"
assert_contains "$(last)" "the last Google Drive copy carries no WAL archive" "and says so"
status=0; output="$(DRIVE_STATE="$((2 * hours)) $((27 * hours))" watch)" || status=$?
assert_eq "1" "$status" "a Drive copy with an old WAL is a problem"
assert_contains "$(last)" "the WAL archive in the last Google Drive copy is 27h old" "and says so"
# The record written by a worker version that did not know lastWalShippedAt (the key is absent: "-2", the live false alarm of
# 12 Dec 2026): unknown stays unknown, no problem, only a note. A key that is there but empty ("-1") stays the real fault above.
status=0; output="$(DRIVE_STATE="$((2 * hours)) -2" watch)" || status=$?
assert_eq "0" "$status" "a Drive record without the WAL field is not a problem ($output)"
assert_contains "$output" "Note: Drive copy state predates the WAL field" "the run says so"
assert_contains "$(last)" "note: Drive copy state predates the WAL field" "and last.txt keeps the note"
assert_contains "$(last)" " ok (failing runs in a row: 0)" "next to an ok verdict"
status=0; output="$(DRIVE_STATE="$((27 * hours)) -2" watch)" || status=$?
assert_eq "1" "$status" "a stale copy is still reported when the WAL field is absent"
assert_contains "$(last)" "the last full backup copy on Google Drive is 27h old" "by its age"
assert_eq "" "$(drive_copy_problem 7200 -2 13)" "drive_copy_problem: an absent field is not judged"
assert_contains "$(drive_copy_problem 7200 -1 13)" "carries no WAL archive" "drive_copy_problem: an empty field is the fault"
assert_contains "$(drive_copy_problem 7200 $((15 * hours)) 13)" "15h old" "drive_copy_problem: an old WAL is reported"
status=0; output="$(DRIVE_STATE="" watch)" || status=$?
assert_eq "0" "$status" "no Drive copy set up: nothing to judge ($output)"
status=0; output="$(DRIVE_STATE="-1 -1" watch)" || status=$?
assert_eq "0" "$status" "a Drive that never copied is not judged here ($output)"
status=0; output="$(RAVENCIA_DRIVE_COPY_MAX_AGE_HOURS=1 DRIVE_STATE="$((2 * hours)) $((2 * hours))" watch)" || status=$?
assert_eq "1" "$status" "the Drive limit is a named variable"

# 5. The 15-minute WAL deltas (OPS-004), judged only while the worker's switch is on (read from its environment): archived WAL
# that no delta took for an hour (the stub's volumes all point at the backup root, so its wal/ is the archive), and the stale
# mark the worker keeps for the Drive side, when the worker refreshed it within the hour.
delta_on='OffsiteBackup__WalDelta__Enabled=true\n'
mkdir -p "$work/backup/wal" "$work/backup/offsite-extra/wal-delta"
printf '000000010000000000000005\n' > "$work/backup/offsite-extra/wal-delta/.last-shipped"
touch -d '2 hours ago' "$work/backup/wal/000000010000000000000005.gz" "$work/backup/wal/000000010000000000000006.gz"
status=0; output="$(watch)" || status=$?
assert_eq "0" "$status" "switch unknown (the worker does not name it): the deltas are not judged ($output)"
status=0; output="$(WORKER_ENV='OffsiteBackup__WalDelta__Enabled=false\n' watch)" || status=$?
assert_eq "0" "$status" "switch off: not judged ($output)"
status=0; output="$(WORKER_ENV="$delta_on" watch)" || status=$?
assert_eq "1" "$status" "switch on, a segment after .last-shipped waiting two hours is a problem"
assert_contains "$(last)" "archived WAL has waited 120 min for the 15-minute off-site delta (limit 60 min, ravencia-wal-delta)" "with how long it waited"
touch -d '10 minutes ago' "$work/backup/wal/000000010000000000000006.gz"
status=0; output="$(WORKER_ENV="$delta_on" watch)" || status=$?
assert_eq "0" "$status" "a segment waiting ten minutes is the normal turn ($output)"
status=0; output="$(WORKER_ENV="$delta_on" RAVENCIA_WAL_DELTA_MAX_WAIT_MINUTES=5 watch)" || status=$?
assert_eq "1" "$status" "the limit is a named variable"
rm -f "$work/backup/offsite-extra/wal-delta/.last-shipped"
touch -d '2 hours ago' "$work/backup/wal/000000010000000000000006.gz"
status=0; output="$(WORKER_ENV="$delta_on" watch)" || status=$?
assert_eq "0" "$status" "before the first delta the host side is not judged ($output)"
status=0; output="$(WORKER_ENV="$delta_on" DELTA_STATE='2026-12-19T10:00:00+00:00|300|Google'"'"'a ulaşılamadı.' watch)" || status=$?
assert_eq "1" "$status" "a stale mark the worker refreshed five minutes ago is a problem"
assert_contains "$(last)" "the 15-minute WAL deltas have not reached Google Drive since 2026-12-19T10:00:00+00:00 (Google'a ulaşılamadı.)" "with its time and error"
status=0; output="$(WORKER_ENV="$delta_on" DELTA_STATE='2026-12-19T10:00:00+00:00|7200|' watch)" || status=$?
assert_eq "0" "$status" "a stale mark nobody refreshed for two hours is not judged here ($output)"
status=0; output="$(WORKER_ENV="$delta_on" DELTA_STATE='|-1|' watch)" || status=$?
assert_eq "0" "$status" "no stale mark: fine ($output)"
status=0; output="$(DELTA_STATE='2026-12-19T10:00:00+00:00|300|' watch)" || status=$?
assert_eq "0" "$status" "the stale mark is not judged while the switch is not on ($output)"
assert_eq "" "$(wal_delta_host_problem "" 60)" "wal_delta_host_problem: unknown waiting is not judged"
assert_eq "" "$(wal_delta_host_problem 3599 60)" "wal_delta_host_problem: under the limit"
assert_contains "$(wal_delta_host_problem 3600 60)" "waited 60 min" "wal_delta_host_problem: at the limit"
assert_contains "$(wal_delta_drive_problem 'x' 0 '')" "(no error recorded)" "wal_delta_drive_problem: without an error"
rm -rf "$work/backup/wal" "$work/backup/offsite-extra/wal-delta"
status=0; output="$(watch)" || status=$?

# 5a. Google Drive's free space against the next full copy (the last copy + 10 %), as the worker last read it: judged whatever
# the WAL delta switch, only with a limit and a read of the last 26 hours.
gib=1073741824
status=0; output="$(SPACE_STATE="$((15 * gib))|$((14 * gib))|$((gib * 12 / 10))|3600" watch)" || status=$?
assert_eq "1" "$status" "1 GiB free for a 1.2 GiB copy is a problem"
assert_contains "$(last)" "Google Drive has 1024 MiB free, less than the next full backup copy needs (~1351 MiB" "with both figures"
status=0; output="$(SPACE_STATE="$((15 * gib))|$((13 * gib))|$((gib * 12 / 10))|3600" watch)" || status=$?
assert_eq "0" "$status" "2 GiB free for a 1.2 GiB copy is fine ($output)"
status=0; output="$(SPACE_STATE="|$((14 * gib))|$((gib * 12 / 10))|3600" watch)" || status=$?
assert_eq "0" "$status" "unlimited storage (no limit) is fine ($output)"
status=0; output="$(SPACE_STATE="$((15 * gib))|$((14 * gib))|$((gib * 12 / 10))|$((27 * hours))" watch)" || status=$?
assert_eq "0" "$status" "a read older than 26 hours is not judged ($output)"
status=0; output="$(SPACE_STATE="|||-1" watch)" || status=$?
assert_eq "0" "$status" "never read: not judged ($output)"
assert_eq "" "$(drive_space_problem 1100 0 1000 0)" "drive_space_problem: exactly the reserve free is enough"
assert_contains "$(drive_space_problem 1099 0 1000 0)" "free space on Drive" "drive_space_problem: one byte less is not"
status=0; output="$(watch)" || status=$?

# 5b. The fail2ban sshd jail: a failing --check is a problem line with the script's PROBLEM text; a passing one is silent;
# no fail2ban-client at all is only a note.
status=0; output="$(F2B_RC=0 watch)" || status=$?
assert_eq "0" "$status" "a passing fail2ban check is no problem ($output)"
status=0; output="$(F2B_RC=1 F2B_LINE="PROBLEM: 'fail2ban-client status sshd' gives no Total failed (is the sshd jail running?)." watch)" || status=$?
assert_eq "1" "$status" "a stopped or missing sshd jail makes the run unhealthy"
assert_contains "$(last)" "- fail2ban sshd jail: PROBLEM: 'fail2ban-client status sshd' gives no Total failed" "last.txt carries the jail problem"
status=0; output="$(F2B_RC=1 watch)" || status=$?
assert_contains "$(last)" "install-fail2ban-sshd.sh --check exited 1" "a failure without a PROBLEM line is still named"
mv "$work/bin/fail2ban-client" "$work/bin/fail2ban-client.off"
status=0; output="$(F2B_RC=1 watch)" || status=$?
assert_eq "0" "$status" "without fail2ban the jail is not judged ($output)"
assert_contains "$(last)" "note: fail2ban is not installed" "and the record says so"
mv "$work/bin/fail2ban-client.off" "$work/bin/fail2ban-client"
status=0; output="$(watch)" || status=$?

# 6. The read-only "host" request prints the record; without one it says so.
mkdir -p "$work/ro-bin"
for command_name in df uptime free top docker systemctl journalctl find xargs du; do
  case "$command_name" in
    find|xargs|du) ;;
    *) printf '#!/usr/bin/env bash\nexit 0\n' > "$work/ro-bin/$command_name" ;;
  esac
done
chmod +x "$work/ro-bin/"*
sed -e 's/(( EUID != 0 ))/(( 0 ))/' -e "s#/var/lib/ravencia-healthwatch/last.txt#$work/state/last.txt#" "$repository_root/deploy/scripts/readonly-entrypoint.sh" > "$work/entrypoint.sh"
status=0; output="$(PATH="$work/ro-bin:$PATH" bash "$work/entrypoint.sh" "host 1h" 2>&1)" || status=$?
assert_contains "$output" "== healthwatch (last run)" "host has a healthwatch section"
assert_contains "$output" "alert channel: none configured" "and prints last.txt"

# 7. Alerts through a channel (a webhook; the e-mail path has its own test): one that was not delivered is tried again.
printf 'https://hooks.example.invalid/x\n' > "$work/webhook"
alert_watch() { ORDER_READS="${ORDER_READS:-200}" QUEUES="${QUEUES:-200}" RAVENCIA_ALERT_URL_FILE="$work/webhook" RAVENCIA_ALERT_SMTP_FILE="${SMTP_FILE:-$work/no-smtp}" RAVENCIA_ALERT_SKIP_SYNC=true watch; }
sent() { if [[ -e "$work/alerts" ]]; then grep -c "$1" "$work/alerts" || true; else echo 0; fi; }
rm -rf "$work/state"; mkdir -p "$work/state"
touch "$work/alert-down"
for _ in 1 2; do ORDER_READS=503 alert_watch >/dev/null || true; done
assert_eq "0" "$(sent 'siparişler okunamıyor')" "the order-read alert could not be delivered"
rm -f "$work/alert-down"
ORDER_READS=503 alert_watch >/dev/null || true
assert_eq "1" "$(sent 'Yeni siparişler okunamıyor')" "the next run sends the order-read alert that failed"
ORDER_READS=503 alert_watch >/dev/null || true
assert_eq "1" "$(sent 'Yeni siparişler okunamıyor')" "and once delivered it is not repeated"
touch "$work/alert-down"; alert_watch >/dev/null || true; rm -f "$work/alert-down"
alert_watch >/dev/null || true; alert_watch >/dev/null || true
assert_eq "1" "$(sent 'Düzeldi: yeni siparişler')" "a failed recovery message is sent by the next run, once"
touch "$work/alert-down"
for _ in 1 2; do QUEUES=503 alert_watch >/dev/null || true; done
rm -f "$work/alert-down"
for _ in 1 2; do QUEUES=503 alert_watch >/dev/null || true; done
assert_eq "1" "$(sent 'Arka plan işleri birikti')" "a failed health alert is sent by the next run, then at most hourly"
alert_watch >/dev/null || true
# One of two channels down: somebody was told, so the alert is not repeated on every run.
rm -f "$work/alerts"
printf 'sender@example.com\nowner@example.com\nsecret\n' > "$work/smtp"
for _ in 1 2 3 4; do RAVENCIA_ALERT_SMTP_URL=smtps://second.example.invalid SMTP_FILE="$work/smtp" QUEUES=503 alert_watch >/dev/null || true; done
assert_eq "1" "$(sent 'Arka plan işleri birikti')" "one channel delivered, the other failed: not repeated"

# 7b. The e-mail settings cannot be read (the panel gives no answer, no copy on the host): neither the order-read alert nor the
# health alert is counted as sent, and the first run that can read them sends both.
rm -rf "$work/state" "$work/alerts"; mkdir -p "$work/state"
printf 'sync-token\n' > "$work/sync-token"
mail_watch() {
  RAVENCIA_ALERT_URL_FILE="$work/no-webhook" RAVENCIA_ALERT_SMTP_FILE="${MAIL_COPIES:-$work/host}/alert_smtp.txt" RAVENCIA_ALERT_CACHE_FILE="${MAIL_COPIES:-$work}/cache/alert_smtp.txt" \
    RAVENCIA_ALERT_TOKEN_FILE="$work/sync-token" RAVENCIA_ALERT_SYNC_URL=https://panel.example.invalid/internal/alert-settings \
    RAVENCIA_ALERT_SMTP_URL=smtps://mail.example.invalid ORDER_READS="${ORDER_READS:-503}" QUEUES="${QUEUES:-503}" watch
}
for _ in 1 2; do output="$(PANEL_DOWN=1 mail_watch)" || true; done
assert_contains "$output" "Alert delivery failed: Yeni siparişler okunamıyor" "unread alert settings: the order-read alert failed ($output)"
assert_not_contains "$output" "No alert channel is configured" "and it is not taken for no channel"
assert_eq "0" "$(sent .)" "and nothing went out"
mail_watch >/dev/null || true
assert_eq "1 1" "$(sent '^Yeni siparişler okunamıyor') $(sent '^Arka plan işleri birikti')" "the next run that can read them sends both alerts"
mail_watch >/dev/null || true
assert_eq "1 1" "$(sent '^Yeni siparişler okunamıyor') $(sent '^Arka plan işleri birikti')" "once"

# 8. The state cannot be written (every write answers ENOSPC, as on a full disk): the counters are kept in memory, so the
# alerts follow the usual rules at any minute of the hour, and a failed one is tried again by the next run.
full_disk() { rm -rf "$work/state" "$work/volatile" "$work/alerts"; mkdir -p "$work/state"; ln -s /dev/full "$work/state/.state.new"; }
hour="$(( $(date +%s) / 3600 * 3600 ))"
at() { RAVENCIA_HEALTHWATCH_NOW="$((hour + $1 * 60 + 30))" alert_watch; } # <minutes after the hour>
full_disk
printf 'the last record\n' > "$work/state/last.txt"; ln -s /dev/full "$work/state/.last.txt.new"
QUEUES=503 at 20 >/dev/null || true
assert_eq "0" "$(sent 'Arka plan işleri birikti')" "a full disk: the first failing run does not alert yet"
assert_eq "the last record" "$(head -c 200 "$work/state/last.txt" | tr -d '\0')" "and the last written record is kept, not emptied"
rm -f "$work/state/.last.txt.new"
touch "$work/alert-down"; QUEUES=503 at 25 >/dev/null || true; rm -f "$work/alert-down"
output="$(QUEUES=503 at 30)" || true
assert_eq "1" "$(sent 'Arka plan işleri birikti')" "the alert that could not go is sent by the next run, inside the hour ($output)"
assert_eq "1" "$(sent 'kendi kaydını yazamıyor')" "and names the full disk"
for minute in 35 55 65 85; do QUEUES=503 at "$minute" >/dev/null || true; done
assert_eq "1" "$(sent 'Arka plan işleri birikti')" "then at most hourly"
QUEUES=503 at 95 >/dev/null || true
assert_eq "2" "$(sent 'Arka plan işleri birikti')" "and again after an hour"
rm -f "$work/state/.state.new"
at 100 >/dev/null || true
assert_eq "1" "$(sent 'Düzeldi: sunucu denetiminde')" "with space again the recovery is told"
assert_eq "" "$(find "$work/volatile" -type f)" "and the values in memory gave way to the ones on the disk"
at 105 >/dev/null || true
assert_eq "1" "$(sent 'Düzeldi: sunucu denetiminde')" "once"
full_disk
for minute in 20 25 30; do ORDER_READS=503 at "$minute" >/dev/null || true; done
assert_eq "1" "$(sent 'Yeni siparişler okunamıyor')" "a full disk: the order-read alert goes once, after two runs"
full_disk
for minute in 20 25 30 35; do output="$(CONTAINERS="a=2026-12-19T10:00:00Z=unhealthy" at "$minute")" || true; done
assert_not_contains "$output" "Restarting the unhealthy API" "a full disk: the API is not restarted"

# 8a. The same full disk with e-mail alone, whose settings only the panel has: no temporary folder, no copy on the host. The
# alerts go out, at most hourly, and the recovery is told once there is space again.
full_disk
: > "$work/argv"
mail_at() { TMPDIR="$work/no-such-dir" MAIL_COPIES=/dev/full RAVENCIA_HEALTHWATCH_NOW="$((hour + $1 * 60 + 30))" mail_watch; }
for minute in 20 25 30 35 80; do output="$(mail_at "$minute")" || true; done
assert_eq "1 1" "$(sent '^Yeni siparişler okunamıyor') $(sent 'Arka plan işleri birikti')" "a full disk: both e-mails go out, once in the hour ($output)"
assert_eq "1" "$(sent '^- Sunucu denetimi kendi kaydını yazamıyor')" "and the full disk is named"
rm -f "$work/state/.state.new"
for minute in 85 90; do ORDER_READS=200 QUEUES=200 mail_at "$minute" >/dev/null || true; done
assert_eq "1 1" "$(sent '^Düzeldi: yeni siparişler') $(sent '^Düzeldi: sunucu denetiminde')" "with space again each recovery is told once"
assert_not_contains "$(cat "$work/argv")" "mail-secret" "the password was on no command line"
assert_not_contains "$(cat "$work/argv")" "sync-token" "nor was the panel's token"

# 8b. Memory cannot be written either: the alert still goes, once an hour.
full_disk
export VOLATILE=/dev/full/volatile
output="$(RAVENCIA_HEALTHWATCH_NOW="$((hour + 30))" QUEUES=503 alert_watch)" || true
assert_eq "1" "$(sent 'Arka plan işleri birikti')" "a full disk does not stop the health alert ($output)"
assert_eq "1" "$(sent 'kendi kaydını yazamıyor')" "and the alert names the full disk"
for minute in 5 30 55; do RAVENCIA_HEALTHWATCH_NOW="$((hour + minute * 60 + 30))" QUEUES=503 alert_watch >/dev/null || true; done
assert_eq "1" "$(sent 'Arka plan işleri birikti')" "the later runs of the hour do not repeat it"
# 8c. The strict form of 8b: no process of the run may write one byte to any file. Git Bash has no such limit: CI shows it.
if (trap '' XFSZ; ulimit -S -f 0 && ! printf x > "$work/probe") 2>/dev/null; then
  rm -rf "$work/state" "$work/alerts" "$work/host" "$work/cache"; mkdir -p "$work/state"
  for minute in 0 5 30 55; do output="$(NO_DISK=1 RAVENCIA_HEALTHWATCH_NOW="$((hour + minute * 60 + 30))" mail_watch)" || true; done
  assert_eq "1 1" "$(sent '^Yeni siparişler okunamıyor') $(sent 'Arka plan işleri birikti')" "no byte to a file: both e-mails go out, once in the hour ($output)"
  assert_eq "" "$(find "$work/state" "$work/host" "$work/cache" -type f -size +0 2>/dev/null)" "no byte to a file: nothing was written"
else
  echo "  SKIPPED: no file size limit here (Git Bash); the strict form of the full disk is shown by CI."
fi
unset VOLATILE
rm -rf "$work/state"; mkdir -p "$work/state"
printf 'x' > "$work/state/last.txt"

rm -f "$work/state/last.txt"
output="$(PATH="$work/ro-bin:$PATH" bash "$work/entrypoint.sh" "host 1h" 2>&1)" || true
assert_contains "$output" "no record yet" "without a record it says so"

# 9. Operations the tenant isolation refused: told at once, then at most hourly with the ones that came meanwhile; only the refusals count,
# each once, of the api and of every worker copy; a journal that cannot be read is a note, after an hour a problem.
rm -rf "$work/state" "$work/volatile"; mkdir -p "$work/state"; rm -f "$work/alert-down" "$work/alerts"
at="$(date +%s)"
isolation_watch() { RAVENCIA_HEALTHWATCH_NOW="$1" RAVENCIA_JOURNAL_TIMEOUT=1 alert_watch; }
entry() { printf '%s|%s|%s\n' "$1" "$2" "$3" >> "$work/journal"; }
api=COM_DOCKER_COMPOSE_SERVICE=api
# As RenderedCompactJsonFormatter writes them.
counted='{"@t":"2026-12-29T08:00:00.0000000Z","@m":"Tenant isolation (counting only): \"UnscopedQuery\", asked by \"Order@A.B\"","@i":"1","@l":"Information"}'
refused='{"@t":"2026-12-29T08:00:00.0000000Z","@m":"Tenant isolation: UnscopedQuery refused, asked by \"Order@A.B\"","@i":"2","@l":"Error"}'
entry "$(( at - 60 ))" "$api" "$counted"; entry "$(( at - 60 ))" CONTAINER_NAME=marketplacehub-caddy-1 "$refused"
status=0; output="$(isolation_watch "$at")" || status=$?
assert_eq "0 0" "$status $(sent 'Kiracı ayrımı')" "a counted path is no refusal ($output)"
entry "$(( at + 10 ))" "$api" "$refused"; entry "$(( at + 20 ))" CONTAINER_NAME=marketplacehub-worker-2 "$refused"
entry "$(( at + 301 ))" CONTAINER_NAME=marketplacehub-worker-1 "$refused"
status=0; output="$(isolation_watch "$(( at + 300 ))")" || status=$?
assert_eq "0" "$status" "a refusal is an incident of its own, not a problem of the server ($output)"
assert_eq "1" "$(sent 'Kiracı ayrımı bir işlemi durdurdu (günlükte 2 kayıt)')" "the refusals of the api and a worker copy are told at once"
assert_contains "$(last)" "note: tenant isolation refused, 2 journal line(s)" "and noted in last.txt"
isolation_watch "$(( at + 600 ))" >/dev/null || true
assert_eq "1" "$(sent 'Kiracı ayrımı')" "within the hour the next one waits"
isolation_watch "$(( at + 3900 ))" >/dev/null || true
assert_eq "1" "$(sent 'Kiracı ayrımı bir işlemi durdurdu (günlükte 1 kayıt)')" "and is told after it, the first ones not again"
isolation_watch "$(( at + 9000 ))" >/dev/null || true
assert_eq "2" "$(sent 'Kiracı ayrımı')" "once"
entry "$(( at + 9100 ))" "$api" "$refused"; touch "$work/alert-down"
isolation_watch "$(( at + 9300 ))" >/dev/null 2>&1 || true
rm -f "$work/alert-down"
isolation_watch "$(( at + 9600 ))" >/dev/null || true
assert_eq "3" "$(sent 'Kiracı ayrımı')" "an alert that reached nobody is told by the next run"
entry "$(( at + 9700 ))" "$api" "$refused"; touch "$work/journal-slow"
status=0; output="$(isolation_watch "$(( at + 9900 ))")" || status=$?
assert_contains "$(last)" "note: the journal could not be read" "a journal that does not answer in time is noted"
assert_eq "0 $(( at + 9600 ))" "$status $(cat "$work/state/tenant_refusals_since")" "the run goes on, and the next one reads from the same moment"
rm -f "$work/journal-slow"; touch "$work/journal-down"
isolation_watch "$(( at + 13200 ))" >/dev/null || true
assert_contains "$(last)" "- tenant isolation refusals not read from the journal for 60 min" "after an hour it is a problem"
rm -f "$work/journal-down"
isolation_watch "$(( at + 200000 ))" >/dev/null || true
assert_eq "4" "$(sent 'Kiracı ayrımı bir')" "however long the stop, what it left unread is told"

# 10. The two monthly jobs: 40 days without a success is told once by e-mail or webhook and stays as a note; it is never a problem line, which
# would repeat every hour until the next first Sunday. Before the first recorded success the days count from the first look.
rm -rf "$work/state" "$work/volatile" "$work/monthly" "$work/alerts" "$work/journal"; mkdir -p "$work/state" "$work/monthly"
export RAVENCIA_MONTHLY_STATE="$work/monthly"
day=86400
# The day moves, so the WAL publication and the newest set (both of today) may be as old as they like here.
monthly_watch() { RAVENCIA_WAL_OFFSITE_MAX_AGE_HOURS=99999 RAVENCIA_BACKUP_MAX_AGE_HOURS=99999 RAVENCIA_HEALTHWATCH_NOW="$(( at + $1 * day ))" alert_watch; }
status=0; output="$(monthly_watch 0)" || status=$?
assert_eq "0 0" "$status $(sent 'Aylık')" "the first look after the release raises no alarm ($output)"
echo "$(( at + 2 * day ))" > "$work/monthly/maintenance.last-success"
status=0; output="$(monthly_watch 39)" || status=$?
assert_eq "0 0" "$status $(sent 'Aylık')" "39 days are within two first Sundays ($output)"
status=0; output="$(monthly_watch 41)" || status=$?
assert_eq "0" "$status" "a missed drill is an incident of its own, not a problem of the server ($output)"
assert_eq "1 0" "$(sent 'Aylık yedek denemesi 41 gündür başarıyla bitmedi') $(sent 'Aylık sunucu bakımı')" "the drill without a success is told, the maintenance with one is not"
assert_contains "$(last)" "note: the monthly restore-drill has not succeeded for 41 days" "and noted in last.txt"
monthly_watch 42 >/dev/null || true
assert_eq "1 1" "$(sent 'Aylık yedek denemesi') $(sent 'Aylık sunucu bakımı 40 gündür yapılmadı')" "once; the maintenance follows on its own day"
echo "$(( at + 43 * day ))" > "$work/monthly/restore-drill.last-success"
monthly_watch 44 >/dev/null || true
assert_not_contains "$(last)" "restore-drill has not succeeded" "a success clears the note"
monthly_watch 84 >/dev/null || true
assert_eq "2" "$(sent 'Aylık yedek denemesi 41 gündür başarıyla bitmedi')" "the next miss is a new incident"
unset RAVENCIA_MONTHLY_STATE

# 11. The escrow in the last Google Drive copy, while it is switched on (the flag file, so a copy of the scripts with secrets of its own).
watched="$work/watched/deploy"
mkdir -p "$watched/secrets" "$work/backup/offsite-extra/escrow"
cp -R "$repository_root/deploy/scripts" "$repository_root/deploy/backup" "$watched/"
printf '#!/usr/bin/env bash\necho "Secrets escrow is fresh."\n' > "$watched/backup/secrets-escrow.sh"
touch -d "3 hours ago" "$work/backup/offsite-extra/escrow/.verified"
escrow_watch() { ESCROW_COPY="$1" RAVENCIA_FAIL2BAN_CHECK_SCRIPT="$work/f2b-check.sh" PATH="$work/bin:$PATH" BACKUP_ROOT="$work/backup" RAVENCIA_HEALTHWATCH_STATE="$work/state" \
  RAVENCIA_HEALTHWATCH_VOLATILE="$work/volatile" RAVENCIA_HEALTHWATCH_UPTIME_FILE="$work/uptime" bash "$watched/scripts/healthwatch.sh" 2>&1; }
just_now="$(date +%s)"
status=0; output="$(escrow_watch "$just_now f")" || status=$?
assert_eq "0" "$status" "the escrow switched off: a copy without one is fine ($output)"
touch "$watched/secrets/secrets_escrow.enabled"
status=0; output="$(escrow_watch "$just_now t")" || status=$?
assert_eq "0" "$status" "a copy that carries the escrow is fine ($output)"
status=0; output="$(escrow_watch "$just_now f")" || status=$?
assert_eq "1" "$status" "a copy without the escrow published three hours before is a problem"
assert_contains "$(last)" "- the last Google Drive copy carries no secrets escrow" "and says so"
status=0; output="$(escrow_watch "$(( just_now - 7200 )) f")" || status=$?
assert_eq "0" "$status" "a copy that had begun before the escrow was published is not judged ($output)"
status=0; output="$(escrow_watch "")" || status=$?
assert_eq "0" "$status" "a record without the parts is not judged ($output)"

finish "healthwatch record and off-site ages"
