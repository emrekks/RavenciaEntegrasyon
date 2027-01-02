#!/usr/bin/env bash
set -Eeuo pipefail

# Five-minute health watch (ravencia-healthwatch.timer), around the clock:
#   - GET /health/ready and /health/queues through the edge, entered via loopback
#     (the edge answers them only to private source addresses);
#   - every Worker copy's heartbeat health, the number of copies running against MARKETPLACEHUB_WORKER_REPLICAS (default 1)
#     and exactly one scheduler leader (the session holding SchedulerLeadership's advisory lock);
#   - the TLS certificate's remaining days (RAVENCIA_CERT_ALERT_DAYS, default 14; lib.sh tls_certificate_problem);
#   - root disk use (RAVENCIA_DISK_ALERT_PERCENT, default 85), PostgreSQL client
#     connections against max_connections (RAVENCIA_DB_CONNECTION_ALERT_PERCENT,
#     default 80) and the newest backup set's age (RAVENCIA_BACKUP_MAX_AGE_HOURS,
#     default 30);
#   - the fail2ban sshd jail (install-fail2ban-sshd.sh --check; a missing/stopped jail is a problem, no fail2ban a note);
#   - operations the tenant isolation refused (TenantIsolationChecks on "enforce"), from the journal of the api and the worker;
#   - failed ravencia-* systemd units, the age of the WAL archive published for the off-site copy
#     (RAVENCIA_WAL_OFFSITE_MAX_AGE_HOURS, default 13) and of the last Google Drive copy and the WAL it carried
#     (RAVENCIA_DRIVE_COPY_MAX_AGE_HOURS, default 26), and while the worker's WAL delta switch is on, archived WAL that no
#     15-minute delta took (RAVENCIA_WAL_DELTA_MAX_WAIT_MINUTES, default 60) and the deltas' stale mark on the Drive side;
#   - the secrets escrow in the last Google Drive copy, while it is switched on, and the last success of the two monthly jobs
#     (RAVENCIA_MONTHLY_MAX_AGE_DAYS, default 40);
#   - Google Drive's free space, as the worker last read it, against the next full copy (the last copy + 10 %);
#   - every run writes <state dir>/last.txt (time, ok or the problems, whether an alert channel exists): the record
#     that stays when no alert channel is configured, printed by the read-only "host" request;
#   - self-heal: an API container that Docker reports "unhealthy" on two
#     consecutive runs is restarted (at most every 30 minutes, and only while
#     PostgreSQL itself is healthy, since restarting cannot fix a database outage).
# A problem is alerted (send-alert.sh) after two consecutive failing runs, then
# hourly while it lasts, and once more when it clears. An alert that reached no channel is not recorded as sent: the next
# run tries again. When the state directory cannot be written (a full disk), the counters are kept in memory (/run, a
# tmpfs) and the alerts follow the same rules; only when that fails too can nothing be remembered between runs, and a problem
# is alerted without waiting for a second run, in the first five minutes of each hour.

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
# Read by lib.sh (read_env_or):
# shellcheck disable=SC2034
environment_file="$repository_root/deploy/secrets/production.env"
state_dir="${STATE_DIRECTORY:-${RAVENCIA_HEALTHWATCH_STATE:-$HOME/.local/state/ravencia-healthwatch}}"
# A directory that cannot be made is reported below as a state that cannot be written.
mkdir -p -- "$state_dir" 2>/dev/null || true
# Test hook: RAVENCIA_HEALTHWATCH_VOLATILE.
volatile_dir="${RAVENCIA_HEALTHWATCH_VOLATILE:-/run/ravencia-healthwatch}"

# The systemd units run this as root (NoNewPrivileges, no sudo); by hand it escalates with sudo.
if (( EUID == 0 )); then sudo_cmd=(); else sudo_cmd=(sudo -n); fi
# shellcheck source=/dev/null
source "$script_dir/lib.sh"
# extra_wal_delta_switch: the worker's switch for the 15-minute WAL deltas.
# shellcheck source=/dev/null
source "$script_dir/../backup/offsite-extra-lib.sh"

# Test hook: RAVENCIA_HEALTHWATCH_NOW (epoch seconds).
now="${RAVENCIA_HEALTHWATCH_NOW:-$(date -u +%s)}"
# Test hook: RAVENCIA_HEALTHWATCH_UPTIME_FILE (a file in /proc/uptime format; a freshly booted CI runner is "still starting").
uptime_seconds="$(cut -d. -f1 "${RAVENCIA_HEALTHWATCH_UPTIME_FILE:-/proc/uptime}")"
if (( uptime_seconds < 600 )); then
  echo "Host booted ${uptime_seconds}s ago; the stack is still starting."
  exit 0
fi

# A value in memory is newer than the one on the disk: it is written only when the disk refused it, and removed by the next
# write the disk takes.
read_state() {
  if [[ -s "$volatile_dir/$1" ]]; then cat -- "$volatile_dir/$1"
  elif [[ -s "$state_dir/$1" ]]; then cat -- "$state_dir/$1"
  else printf '%s' "${2:-}"; fi
}
# store_state <directory> <name> <value>: through a rename, so a failed write keeps the old value.
store_state() { { printf '%s' "$3" > "$1/.state.new" && mv -fT -- "$1/.state.new" "$1/$2"; } 2>/dev/null; }
# Never ends the run: a full disk must not stop the alert that reports it. For the rest of the run state_ok turns false when
# the disk refused a value, and remembered turns false when memory refused it too.
state_ok=true
remembered=true
write_state() {
  if store_state "$state_dir" "$1" "$2"; then
    rm -f -- "$volatile_dir/$1" 2>/dev/null || true
    return 0
  fi
  state_ok=false
  echo "Could not write $state_dir/$1." >&2
  if mkdir -p -- "$volatile_dir" 2>/dev/null && store_state "$volatile_dir" "$1" "$2"; then return 0; fi
  remembered=false
}
# With nothing remembered only the run in the first five minutes of the hour alerts (the timer runs every five).
alert_without_state_due() { [[ "$remembered" == false ]] && (( now % 3600 < 300 )); }
# Succeeds when at least one channel took the alert (or none is configured, which send-alert.sh reports itself).
alert() {
  local output status=0
  output="$("$script_dir/send-alert.sh" "$1" 2>&1)" || status=$?
  [[ -z "$output" ]] || printf '%s\n' "$output" >&2
  (( status != 0 )) || return 0
  [[ "$output" != *"Alert delivered to "* ]] || return 0
  echo "Alert delivery failed: $1" >&2
  return 1
}

# The permanent record of the last run, for when no alert channel is set up (send-alert.sh then says "skipped" and nothing
# reaches anyone): <state dir>/last.txt = the time, "ok" or "PROBLEMS", the run counter, whether an alert channel exists, and one
# line per problem. The read-only "host" request (readonly-entrypoint.sh) prints it, so /prod-logs shows it every day.
# Written through a rename, so a reader never sees half of it; a full disk keeps the record of the last run that could write
# one. It holds no secret.
write_last() {
  local verdict="$1" runs="$2" record channels="none configured (alerts are NOT delivered, this file and systemctl --failed are the record)" line
  shift 2
  if "${sudo_cmd[@]}" test -s "$repository_root/deploy/secrets/alert_webhook_url.txt" || "${sudo_cmd[@]}" test -s "$repository_root/deploy/secrets/alert_smtp.txt"; then channels="configured"; fi
  record="$(
    printf '%s %s (failing runs in a row: %s)\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$verdict" "$runs"
    printf 'alert channel: %s\n' "$channels"
    for line in "$@"; do printf -- '- %s\n' "$line"; done
    for line in "${notes[@]}"; do printf -- 'note: %s\n' "$line"; done
  )"
  { printf '%s\n' "$record" > "$state_dir/.last.txt.new"; } 2>/dev/null && mv -f -- "$state_dir/.last.txt.new" "$state_dir/last.txt"
}

# The container judged (and restarted) for a service: the newest running one (lib.sh; while a full release runs two api
# copies the new one is the one that stays), else the newest of any state, so a stopped service is still reported.
service_container() {
  local id
  local -a ids=()
  id="$(running_service_container "$1")"
  if [[ -z "$id" ]]; then
    mapfile -t ids < <("${sudo_cmd[@]}" docker ps -aq \
      --filter label=com.docker.compose.project=marketplacehub \
      --filter "label=com.docker.compose.service=$1")
    id="$(newest_container "${ids[@]}")"
  fi
  printf '%s\n' "$id"
}
container_health() {
  local id
  id="$(service_container "$1")"
  [[ -n "$id" ]] || { printf 'missing'; return; }
  "${sudo_cmd[@]}" docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$id"
}

site_address="$(read_env_or MARKETPLACEHUB_SITE_ADDRESS https://panel.ravencia.com 2>/dev/null || echo https://panel.ravencia.com)"
mapfile -t resolve < <(loopback_resolve_args "$site_address")
probe() {
  local path="$1" status
  status="$(curl "${resolve[@]}" --connect-timeout 3 --max-time 10 --silent --output /dev/null --write-out '%{http_code}' "$site_address$path" || true)"
  [[ "$status" == "200" ]] || problems+=("$path HTTP ${status:-000}")
}

problems=()
notes=()
write_state last_run "$now"
[[ "$state_ok" == true ]] || problems+=("the health watch cannot write its state in $state_dir (disk full or read-only)")
probe /health/ready
probe /health/queues
# The edge's TLS certificate close to its end (OPS-017): Caddy renews it 30 days ahead, so fewer than
# RAVENCIA_CERT_ALERT_DAYS (default 14) left means the renewal fails (ACME limit, DNS). Read through loopback.
tls_problem="$(tls_certificate_problem "$site_address" "${RAVENCIA_CERT_ALERT_DAYS:-14}")"
[[ -z "$tls_problem" ]] || problems+=("$tls_problem")

# A stalled new-order read on an active store (/health/order-reads 503, OPS-010) is its own incident: one alert once it
# has failed two runs in a row and one when it clears, never the hourly repeat below, so one store's long outage does not
# keep the main check failing and a real queue jam (/health/queues) still stands out. Any other answer (the API down,
# a release without the endpoint) is left to the checks above. The panel shows the store in İşlem Takibi > Sorunlar.
order_reads_status="$(curl "${resolve[@]}" --connect-timeout 3 --max-time 10 --silent --output /dev/null --write-out '%{http_code}' "$site_address/health/order-reads" || true)"
if [[ "$order_reads_status" == "503" ]]; then
  order_reads_runs="$(( $(read_state order_reads_failing_runs 0) + 1 ))"
  write_state order_reads_failing_runs "$order_reads_runs"
  if { { (( order_reads_runs >= 2 )) && [[ "$remembered" == true ]]; } || alert_without_state_due; } \
    && [[ "$(read_state order_reads_alerted false)" != true ]]; then
    if alert "Yeni siparişler okunamıyor. En az bir mağazada yaklaşık $(( order_reads_runs * 5 )) dakikadır yeni sipariş okuması tamamlanmıyor. Hangi mağaza olduğunu panelde İşlem Takibi › Sorunlar bölümündeki Duran Sipariş Okuması kaydında görürsün; mağazanın bağlantısını oradan denetle."; then
      write_state order_reads_alerted true
    fi
  fi
elif [[ "$order_reads_status" == "200" ]]; then
  # With nothing remembered the recovery would be told again on every run: it is told once a value can be kept again.
  if [[ "$(read_state order_reads_alerted false)" == true && "$remembered" == true ]] \
    && alert "Düzeldi: yeni siparişler yeniden okunuyor. Etkin mağazaların hepsinde sipariş okuması tamamlanıyor; bir şey yapman gerekmiyor."; then
    write_state order_reads_alerted false
  fi
  write_state order_reads_failing_runs 0
fi
# Every worker copy (A7, MARKETPLACEHUB_WORKER_REPLICAS, default 1) runs and is healthy: fewer running copies than set is a
# problem of its own, so a second copy that stopped is not hidden behind a healthy first one.
worker_replicas="${RAVENCIA_WORKER_REPLICAS:-$(read_env_or MARKETPLACEHUB_WORKER_REPLICAS 1 2>/dev/null || echo 1)}"
[[ "$worker_replicas" =~ ^[1-9]$ ]] || worker_replicas=1
mapfile -t worker_ids < <(running_service_containers worker)
if ((${#worker_ids[@]} == 0)); then
  worker_health="$(container_health worker)"
  problems+=("worker $worker_health")
else
  worker_health="$(workers_health "${worker_ids[@]}")"
  [[ "$worker_health" == "healthy" ]] || problems+=("worker $worker_health")
  ((${#worker_ids[@]} >= worker_replicas)) || problems+=("worker copies running ${#worker_ids[@]} of $worker_replicas")
fi
api_health="$(container_health api)"
[[ "$api_health" == "healthy" ]] || problems+=("api $api_health")

# Capacity checks: they alert before the disk, PostgreSQL's connection slots or
# the backup schedule actually break something.
disk_limit="${RAVENCIA_DISK_ALERT_PERCENT:-85}"
disk_percent="$(df --output=pcent / | tail -n 1 | tr -dc '0-9')"
if [[ -n "$disk_percent" ]] && (( disk_percent >= disk_limit )); then
  problems+=("root disk ${disk_percent}% used (limit ${disk_limit}%)")
fi

connection_limit_percent="${RAVENCIA_DB_CONNECTION_ALERT_PERCENT:-80}"
wal_archive_on=0
# The 15-minute WAL delta stream's switch as the running worker has it (offsite-extra-lib.sh): on, off or unknown.
wal_delta_switch="$(extra_wal_delta_switch)" || wal_delta_switch=unknown
postgres_id="$(service_container postgres)"
if [[ -n "$postgres_id" ]]; then
  # "<client connections> <max_connections>"; empty when PostgreSQL does not answer
  # (that outage already shows up as /health/ready failing).
  connection_usage="$("${sudo_cmd[@]}" docker exec "$postgres_id" psql -U marketplacehub -d marketplacehub -AtF ' ' -c \
    "select count(*) filter (where backend_type = 'client backend'), current_setting('max_connections') from pg_stat_activity" 2>/dev/null || true)"
  if [[ "$connection_usage" =~ ^([0-9]+)\ ([0-9]+)$ ]]; then
    connections="${BASH_REMATCH[1]}"
    max_connections="${BASH_REMATCH[2]}"
    if (( max_connections > 0 && connections * 100 >= max_connections * connection_limit_percent )); then
      problems+=("PostgreSQL connections ${connections}/${max_connections} (limit ${connection_limit_percent}%)")
    fi
  fi
  # One scheduler leader (SchedulerLeadership.LockKey "RVSCHEDU" = 5933021107547620437): with the worker running exactly one
  # session holds the lock. 0 is a scheduler that runs nowhere (every worker refused, or none running); more than one cannot
  # happen with one key, so it would mean a broken check. Empty when PostgreSQL does not answer (left to the checks above).
  if ((${#worker_ids[@]} > 0)); then
    leaders="$("${sudo_cmd[@]}" docker exec "$postgres_id" psql -U marketplacehub -d marketplacehub -At -c \
      "select count(*) from pg_locks where locktype = 'advisory' and granted and objsubid = 1 and ((classid::bigint << 32) | objid::bigint) = 5933021107547620437" 2>/dev/null || true)"
    if [[ "$leaders" =~ ^[0-9]+$ ]] && (( leaders != 1 )); then
      problems+=("scheduler leaders $leaders (expected 1)")
    fi
  fi
  # WAL archive (VERITABANI-DAGITIM-8; only once archive_mode is on, docs/RUNBOOK-GERI-ALMA.md section 9a): a failing
  # archive_command keeps WAL on the data disk until it fills, and the recovery point stops moving.
  # "<archive_mode> <seconds since the last archived segment or -1> <failed_count> <failed after the last success>"
  archiver="$("${sudo_cmd[@]}" docker exec "$postgres_id" psql -U marketplacehub -d marketplacehub -AtF ' ' -c \
    "select current_setting('archive_mode'), coalesce(extract(epoch from now() - last_archived_time)::bigint, -1), failed_count,
            coalesce(last_failed_time > coalesce(last_archived_time, '-infinity'), false) from pg_stat_archiver" 2>/dev/null || true)"
  wal_max_age_minutes="${RAVENCIA_WAL_ARCHIVE_MAX_AGE_MINUTES:-20}"
  if [[ "$archiver" =~ ^on\ (-?[0-9]+)\ ([0-9]+)\ ([tf])$ ]]; then
    wal_archive_on=1
    archived_ago="${BASH_REMATCH[1]}"
    if [[ "${BASH_REMATCH[3]}" == t ]]; then
      problems+=("WAL archiving is failing (${BASH_REMATCH[2]} failures; wal-archive.sh status)")
    elif (( archived_ago < 0 || archived_ago >= wal_max_age_minutes * 60 )); then
      problems+=("no WAL segment archived for $(( archived_ago < 0 ? -1 : archived_ago / 60 )) min (limit ${wal_max_age_minutes} min)")
    fi
  fi
  # The worker's Google Drive copy (the host tenant's "offsite-backup-state", the one the Drive backup page shows): the last
  # full set copy and the WAL archive it carried, as ages in seconds ("-1" when never). No row, no Drive copy set up: nothing
  # to judge. The limit (RAVENCIA_DRIVE_COPY_MAX_AGE_HOURS, 26) fits one copy a night (21:00 UTC = 00:00 Istanbul, 18 Dec
  # 2026): 24 hours between copies, the 15 minutes the WAL archive it carries (20:45 UTC) predates the copy, and up to an hour
  # of waiting for a late evening set (20:30 UTC) or of retries.
  drive_state="$("${sudo_cmd[@]}" docker exec "$postgres_id" psql -X -U marketplacehub -d marketplacehub -AtF ' ' -c \
    "select coalesce(extract(epoch from now() - (s.\"ValueJson\"::jsonb->>'lastSuccessAt')::timestamptz)::bigint, -1),
            case when s.\"ValueJson\"::jsonb ? 'lastWalShippedAt'
                 then coalesce(extract(epoch from now() - (s.\"ValueJson\"::jsonb->>'lastWalShippedAt')::timestamptz)::bigint, -1)
                 else -2 end
     from iam.bootstrap_state b join iam.tenants t on t.\"Id\" = b.\"TenantId\"
     join iam.tenant_settings s on s.\"TenantId\" = b.\"TenantId\" and s.\"Key\" = 'offsite-backup-state'
     where b.\"Key\" = 'initial-owner' and t.\"Status\" = 'ACTIVE'" 2>/dev/null || true)"
  if [[ "$drive_state" =~ ^(-?[0-9]+)\ (-?[0-9]+)$ ]]; then
    # Without archive_mode there is no WAL to expect in the copy: its age is then not judged.
    drive_copy_age="${BASH_REMATCH[1]}"
    drive_wal_age="$(( wal_archive_on ? BASH_REMATCH[2] : 0 ))"
    drive_problem="$(drive_copy_problem "$drive_copy_age" "$drive_wal_age" "${RAVENCIA_DRIVE_COPY_MAX_AGE_HOURS:-26}")"
    [[ -z "$drive_problem" ]] || problems+=("$drive_problem")
    # "lastWalShippedAt" is not in the record at all (written by a worker version before the field existed): unknown stays
    # unknown, no problem, only a note until the next copy rewrites the record (never "carries no WAL" for a missing key).
    if (( drive_copy_age >= 0 && drive_wal_age == -2 )); then
      notes+=("Drive copy state predates the WAL field: its WAL age is not judged until the next copy")
      echo "Note: ${notes[-1]}"
    fi
  fi
  # Google Drive's free space against the next full copy (the last copy + 10 %), as the worker last read it (every nightly copy
  # and every WAL delta turn with something to send): the nightly copy must not fail on a full Drive unannounced.
  space_state="$("${sudo_cmd[@]}" docker exec "$postgres_id" psql -X -U marketplacehub -d marketplacehub -At -F '|' -c \
    "select coalesce(s.\"ValueJson\"::jsonb->>'driveQuotaLimit', ''), coalesce(s.\"ValueJson\"::jsonb->>'driveQuotaUsage', ''),
            coalesce(s.\"ValueJson\"::jsonb->>'lastSize', ''),
            coalesce(extract(epoch from now() - (s.\"ValueJson\"::jsonb->>'driveQuotaCheckedAt')::timestamptz)::bigint, -1)
     from iam.bootstrap_state b join iam.tenants t on t.\"Id\" = b.\"TenantId\"
     join iam.tenant_settings s on s.\"TenantId\" = b.\"TenantId\" and s.\"Key\" = 'offsite-backup-state'
     where b.\"Key\" = 'initial-owner' and t.\"Status\" = 'ACTIVE'" 2>/dev/null | head -n 1 || true)"
  IFS='|' read -r space_limit space_usage space_last space_age <<<"$space_state" || true
  space_problem="$(drive_space_problem "${space_limit:-}" "${space_usage:-}" "${space_last:-}" "${space_age:-}")"
  [[ -z "$space_problem" ]] || problems+=("$space_problem")
  # The 15-minute WAL deltas on Drive, while the worker's switch is on: the stale mark the worker keeps (no full turn for 90
  # minutes; the bell shows it in the panel, this sends it through the alert channel).
  if [[ "$wal_delta_switch" == on ]]; then
    delta_state="$("${sudo_cmd[@]}" docker exec "$postgres_id" psql -X -U marketplacehub -d marketplacehub -At -F '|' -c \
      "select coalesce(s.\"ValueJson\"::jsonb->>'walDeltaStaleSince', ''),
              coalesce(extract(epoch from now() - (s.\"ValueJson\"::jsonb->>'walDeltaStaleCheckedAt')::timestamptz)::bigint, -1),
              left(replace(coalesce(s.\"ValueJson\"::jsonb->>'walDeltaLastError', ''), '|', '/'), 200)
       from iam.bootstrap_state b join iam.tenants t on t.\"Id\" = b.\"TenantId\"
       join iam.tenant_settings s on s.\"TenantId\" = b.\"TenantId\" and s.\"Key\" = 'offsite-backup-state'
       where b.\"Key\" = 'initial-owner' and t.\"Status\" = 'ACTIVE'" 2>/dev/null | head -n 1 || true)"
    IFS='|' read -r delta_since delta_checked delta_error <<<"$delta_state" || true
    delta_drive_problem="$(wal_delta_drive_problem "${delta_since:-}" "${delta_checked:-}" "${delta_error:-}")"
    [[ -z "$delta_drive_problem" ]] || problems+=("$delta_drive_problem")
  fi
fi

# A ravencia-* systemd unit that failed (backup, WAL ship/delta, escrow, drill, alert delivery): ravencia-wal-ship failed
# on every run from 10 Dec 2026 without anything noticing, because OnFailure only sends through a channel that was not
# configured. The unit stays "failed" until its next success, so this alert lasts until the cause is fixed.
failed_units="$(failed_units_problem)"
[[ -z "$failed_units" ]] || problems+=("$failed_units")

# The fail2ban sshd jail (install-fail2ban-sshd.sh --check, read-only): a jail that is stopped, missing or that sees none of the
# failed logins is a problem line in last.txt. fail2ban not installed at all is only a note (unknown stays unknown: a host without
# it, a CI runner, is not judged). RAVENCIA_FAIL2BAN_CHECK_SCRIPT is a test hook.
if command -v fail2ban-client >/dev/null 2>&1; then
  f2b_status=0
  f2b_output="$("${sudo_cmd[@]}" bash "${RAVENCIA_FAIL2BAN_CHECK_SCRIPT:-$script_dir/install-fail2ban-sshd.sh}" --check 2>&1)" || f2b_status=$?
  if (( f2b_status != 0 )); then
    f2b_problem="$(grep -m1 '^PROBLEM:' <<<"$f2b_output" || true)"
    problems+=("fail2ban sshd jail: ${f2b_problem:-install-fail2ban-sshd.sh --check exited $f2b_status}")
  fi
else
  notes+=("fail2ban is not installed: the sshd jail is not judged")
  echo "Note: ${notes[-1]}"
fi

# Secrets escrow (VERITABANI-DAGITIM-9), once the owner switched it on: the escrow in the off-site copies must not be
# older than the secrets it stands for (a renewed certificate, a new credential key, a changed age key).
if "${sudo_cmd[@]}" test -e "$repository_root/deploy/secrets/secrets_escrow.enabled"; then
  escrow_status=0
  escrow_output="$("${sudo_cmd[@]}" bash "$repository_root/deploy/backup/secrets-escrow.sh" --check 2>&1)" || escrow_status=$?
  escrow_hint=""
  # 3 is stale or missing, most often after a hand edit of production.env: the operator's next step is the refresh. The line keeps
  # its "(secrets-escrow.sh)" ending, which alert-texts.sh translates by.
  (( escrow_status != 3 )) || escrow_hint=" Refresh it: sudo systemctl start ravencia-secrets-escrow.service"
  if (( escrow_status != 0 )); then problems+=("${escrow_output##*$'\n'}$escrow_hint (secrets-escrow.sh)"); fi
fi

# The two monthly jobs (ravencia-restore-drill, ravencia-maintenance) that have not succeeded for RAVENCIA_MONTHLY_MAX_AGE_DAYS (40: two
# first Sundays are at most 35 days apart): the host was down in that hour, or a failure was forgotten at a reboot. Counted from the last
# success (lib.sh mark_monthly_done), or from the first look while there is none. Like the order reads above an incident of its own, told
# once: its next turn may be weeks away, and an hourly repeat would bury the other alerts. Until then it stays as a note in last.txt.
for monthly_job in restore-drill maintenance; do
  monthly_since="$(read_state "monthly_${monthly_job}_since")"
  [[ "$monthly_since" =~ ^[0-9]+$ ]] || monthly_since="$now"
  write_state "monthly_${monthly_job}_since" "$monthly_since"
  # shellcheck disable=SC2154 # monthly_state_dir: lib.sh
  monthly_done="$("${sudo_cmd[@]}" cat -- "$monthly_state_dir/$monthly_job.last-success" 2>/dev/null || true)"
  if [[ "$monthly_done" =~ ^[0-9]+$ ]] && (( monthly_done > monthly_since )); then monthly_since="$monthly_done"; fi
  monthly_days="$(( (now - monthly_since) / 86400 ))"
  if (( monthly_days >= ${RAVENCIA_MONTHLY_MAX_AGE_DAYS:-40} )); then
    notes+=("the monthly $monthly_job has not succeeded for $monthly_days days (journalctl -u ravencia-$monthly_job)")
    echo "Note: ${notes[-1]}"
    if { [[ "$remembered" == true && "$(read_state "monthly_${monthly_job}_alerted" false)" != true ]] || alert_without_state_due; } \
      && alert "$(alert_text "${notes[-1]}" monthly_overdue_text "$monthly_job" "$monthly_days")"; then
      write_state "monthly_${monthly_job}_alerted" true
    fi
  elif [[ "$(read_state "monthly_${monthly_job}_alerted" false)" == true ]]; then
    write_state "monthly_${monthly_job}_alerted" false
  fi
done

# Newest backup set in the staging volume (11:59 and 23:30 Istanbul and before
# every deploy). 30 hours leaves room for one missed run; after a stop the backup
# timer's Persistent=true catch-up runs within the first minutes after boot.
backup_max_age_hours="${RAVENCIA_BACKUP_MAX_AGE_HOURS:-30}"
backup_mountpoint="$("${sudo_cmd[@]}" docker volume inspect --format '{{.Mountpoint}}' marketplacehub_backup_staging 2>/dev/null || true)"
if [[ -n "$backup_mountpoint" ]]; then
  # Only a complete set counts (backup.sh backup_set_complete): its .verified marker, or SHA256SUMS on a set
  # written before the marker existed. A half-written set must not make the backup look fresh.
  newest_backup=""
  while IFS= read -r candidate; do
    [[ "$candidate" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || continue
    if "${sudo_cmd[@]}" test -f "$backup_mountpoint/$candidate/.verified" \
      || { (( 10#${candidate//[TZ]/} < 20261116000000 )) && "${sudo_cmd[@]}" test -f "$backup_mountpoint/$candidate/SHA256SUMS"; }; then
      newest_backup="$candidate"
      break
    fi
  done < <("${sudo_cmd[@]}" find "$backup_mountpoint" -mindepth 1 -maxdepth 1 -type d -name '????????T??????Z' -printf '%f\n' 2>/dev/null | sort -r || true)
  if [[ "$newest_backup" =~ ^([0-9]{4})([0-9]{2})([0-9]{2})T([0-9]{2})([0-9]{2})([0-9]{2})Z$ ]]; then
    backup_epoch="$(date -u -d "${BASH_REMATCH[1]}-${BASH_REMATCH[2]}-${BASH_REMATCH[3]} ${BASH_REMATCH[4]}:${BASH_REMATCH[5]}:${BASH_REMATCH[6]} UTC" +%s 2>/dev/null)" || backup_epoch="$now"
    backup_age_hours="$(( (now - backup_epoch) / 3600 ))"
    if (( backup_age_hours >= backup_max_age_hours )); then
      problems+=("newest backup $newest_backup is ${backup_age_hours}h old (limit ${backup_max_age_hours}h)")
    fi
  else
    problems+=("no backup set found in marketplacehub_backup_staging")
  fi
  # The escrow in the last Google Drive copy, while it is switched on: a part the worker cannot read is left out of a copy that counts as
  # successful. Judged only for a copy finished RAVENCIA_ESCROW_COPY_GRACE_MINUTES (150: a copy may run two hours) after the escrow was
  # published, and only when the worker recorded which parts it sent (lastParts).
  escrow_marker="$("${sudo_cmd[@]}" find "$backup_mountpoint/offsite-extra/escrow/.verified" -maxdepth 0 -printf '%T@' 2>/dev/null || true)"
  escrow_marker="${escrow_marker%%.*}"
  if "${sudo_cmd[@]}" test -e "$repository_root/deploy/secrets/secrets_escrow.enabled" && [[ -n "$postgres_id" && "$escrow_marker" =~ ^[0-9]+$ ]]; then
    escrow_copy="$("${sudo_cmd[@]}" docker exec "$postgres_id" psql -X -U marketplacehub -d marketplacehub -AtF ' ' -c \
      "select extract(epoch from (s.\"ValueJson\"::jsonb->>'lastSuccessAt')::timestamptz)::bigint,
              exists (select 1 from jsonb_object_keys(s.\"ValueJson\"::jsonb->'lastParts') part where part like 'extra/escrow/%')
       from iam.bootstrap_state b join iam.tenants t on t.\"Id\" = b.\"TenantId\"
       join iam.tenant_settings s on s.\"TenantId\" = b.\"TenantId\" and s.\"Key\" = 'offsite-backup-state'
       where b.\"Key\" = 'initial-owner' and t.\"Status\" = 'ACTIVE' and jsonb_typeof(s.\"ValueJson\"::jsonb->'lastParts') = 'object'" 2>/dev/null || true)"
    if [[ "$escrow_copy" =~ ^([0-9]+)\ f$ ]] && (( BASH_REMATCH[1] - escrow_marker >= ${RAVENCIA_ESCROW_COPY_GRACE_MINUTES:-150} * 60 )); then
      problems+=("the last Google Drive copy carries no secrets escrow (extra/escrow, ravencia-secrets-escrow)")
    fi
  fi
  # The WAL archive published for the off-site copy (wal-archive.sh ship, 08:45 and 20:45 UTC): its .verified marker is
  # written last, so its write time is the last successful ship. Read with find (as the backup sets above are), not stat.
  if (( wal_archive_on )); then
    wal_marker="$("${sudo_cmd[@]}" find "$backup_mountpoint/offsite-extra/wal/.verified" -maxdepth 0 -printf '%T@' 2>/dev/null || true)"
    wal_marker="${wal_marker%%.*}"
    wal_problem="$(wal_offsite_host_problem "$wal_marker" "$now" "${RAVENCIA_WAL_OFFSITE_MAX_AGE_HOURS:-13}")"
    [[ -z "$wal_problem" ]] || problems+=("$wal_problem")
    # The 15-minute WAL deltas on the host, while the worker's switch is on: archived WAL that no delta took for an hour
    # (RAVENCIA_WAL_DELTA_MAX_WAIT_MINUTES), although the delta unit itself did not fail.
    if [[ "$wal_delta_switch" == on ]]; then
      wal_archive_root="$("${sudo_cmd[@]}" docker volume inspect --format '{{.Mountpoint}}' marketplacehub_pg_wal_archive 2>/dev/null || true)"
      if [[ -n "$wal_archive_root" ]]; then
        delta_waiting="$(wal_delta_waiting_seconds "$wal_archive_root" "$backup_mountpoint/offsite-extra/wal-delta" "$now")"
        delta_host_problem="$(wal_delta_host_problem "$delta_waiting" "${RAVENCIA_WAL_DELTA_MAX_WAIT_MINUTES:-60}")"
        [[ -z "$delta_host_problem" ]] || problems+=("$delta_host_problem")
      fi
    fi
  fi
fi

# Self-heal the API (Docker's restart policy does not act on "unhealthy").
if [[ "$api_health" == "unhealthy" ]]; then
  api_unhealthy_runs="$(( $(read_state api_unhealthy_runs 0) + 1 ))"
  write_state api_unhealthy_runs "$api_unhealthy_runs"
  last_restart="$(read_state api_last_restart 0)"
  postgres_health="$(container_health postgres)"
  # Never on a full disk (state_ok): Docker may not be able to start the stopped container again.
  if (( api_unhealthy_runs >= 2 && now - last_restart >= 1800 )) && [[ "$state_ok" == true ]]; then
    if [[ "$postgres_health" == "healthy" ]]; then
      echo "Restarting the unhealthy API container."
      "${sudo_cmd[@]}" docker restart --time 30 "$(service_container api)" >/dev/null
      write_state api_last_restart "$now"
      write_state api_unhealthy_runs 0
      alert "Panel kendiliğinden yeniden başlatıldı. Üst üste iki denetimde sağlıklı çalışmadığı için sunucu paneli yeniden başlattı. Birkaç dakika sonra paneli açıp çalıştığına bak; bu uyarı yinelenirse docs/RUNBOOK-GERI-ALMA.md belgesindeki adımları izle." || true
    else
      echo "API is unhealthy but PostgreSQL is $postgres_health; not restarting the API."
    fi
  fi
else
  write_state api_unhealthy_runs 0
fi

# A save or a query the tenant isolation refused (TenantIsolationChecks with a switch on "enforce": an Error line "Tenant isolation: …
# refused, asked by …"). One refusal means an operation of the panel did not happen, so it alerts at once, at most hourly while they go
# on, and tells no recovery (nobody can tell that it will not come back). Read from the journal, which keeps the containers a deploy
# replaced, from where the last read ended to this run's start: the api by its Compose service field, the worker's copies by name (only
# the api's entries carry the field, compose.production.yaml). A journal that cannot be read in half a minute is a note, and after an
# hour a problem, never "none". The last check, so a slow journal delays none of the others.
refusals_since="$(read_state tenant_refusals_since "$(( now - 300 ))")"
[[ "$refusals_since" =~ ^[0-9]+$ ]] && (( refusals_since <= now )) || refusals_since="$(( now - 300 ))"
if refused_now="$("${sudo_cmd[@]}" timeout "${RAVENCIA_JOURNAL_TIMEOUT:-30}" journalctl --no-pager --quiet --output cat --since "@$refusals_since" --until "@$now" \
    CONTAINER_NAME=marketplacehub-worker-{1..9} + COM_DOCKER_COMPOSE_SERVICE=api 2>/dev/null \
  | { grep -cE 'Tenant isolation: .{1,60} refused, asked by' || [[ $? == 1 ]]; })"; then
  refusals="$(( $(read_state tenant_refusals_untold 0) + refused_now ))"
  # The count first, then the moment: a run that ends in between tells a refusal twice, never not at all.
  write_state tenant_refusals_untold "$refusals"
  write_state tenant_refusals_since "$now"
  if (( refusals > 0 )); then
    notes+=("tenant isolation refused, $refusals journal line(s) not alerted before (prod-logs journal api / journal worker name the paths)")
    echo "Note: ${notes[-1]}"
    if { (( now - $(read_state tenant_refusals_alerted_at 0) >= 3600 )) && [[ "$remembered" == true ]]; } || alert_without_state_due; then
      if alert "Kiracı ayrımı bir işlemi durdurdu (günlükte $refusals kayıt). Panel bu işlemi yapmadı, çünkü kaydın hangi firmaya ait olduğu tutmuyordu; verilerin karışmadı ama işlem tamamlanmadı. Ravencia projesine \"kiracı ayrımı bir işlemi durdurdu\" yaz: nedeni günlükten bulunur, gerekirse denetim yeniden yalnız sayar duruma alınır."; then
        write_state tenant_refusals_alerted_at "$now"
        write_state tenant_refusals_untold 0
      fi
    fi
  fi
elif (( now - refusals_since >= 3600 )); then
  problems+=("tenant isolation refusals not read from the journal for $(( (now - refusals_since) / 60 )) min")
else
  notes+=("the journal could not be read: refusals of the tenant isolation are not judged")
  echo "Note: ${notes[-1]}"
fi

failing_runs="$(read_state failing_runs 0)"
last_alert="$(read_state last_alert 0)"
if ((${#problems[@]})); then
  summary="$(printf '%s; ' "${problems[@]}")"
  summary="${summary%; }"
  failing_runs=$((failing_runs + 1))
  write_state failing_runs "$failing_runs"
  echo "Unhealthy (run $failing_runs): $summary"
  write_last PROBLEMS "$failing_runs" "${problems[@]}" || echo "Could not write $state_dir/last.txt." >&2
  if { (( failing_runs >= 2 && now - last_alert >= 3600 )) && [[ "$remembered" == true ]]; } || alert_without_state_due; then
    if alert "$(alert_text "Sunucu denetimi sorun buldu: $summary" health_alert_text "$(( failing_runs * 5 ))" "${problems[@]}")"; then
      write_state last_alert "$now"
      write_state alerted true
    fi
  fi
  exit 1
fi

if [[ "$(read_state alerted false)" == true ]] \
  && alert "Düzeldi: sunucu denetiminde artık sorun yok. Panel, arka plan işleri, güvenlik sertifikası, disk, veritabanı ve yedekler yeniden normal; bir şey yapman gerekmiyor."; then
  write_state alerted false
fi
write_state failing_runs 0
write_state last_alert 0
write_last ok 0 || echo "Could not write $state_dir/last.txt." >&2
echo "Healthy."
