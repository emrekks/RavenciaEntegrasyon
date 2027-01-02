#!/usr/bin/env bash
# Shared helpers for the deployment scripts. Source this file; do not execute it.
#
# The caller defines, before sourcing:
#   repository_root    absolute path of the checked-out repository
#   environment_file   deploy/secrets/production.env
#   compose            array: the docker compose command prefix (env, --env-file, -f ...)
# and optionally:
#   sudo_cmd           array: how to escalate (default: sudo -n; the interactive first
#                      installation uses plain sudo so it may prompt once)
#
# The variables above are assigned by the sourcing script:
# shellcheck disable=SC2154

if ! declare -p sudo_cmd >/dev/null 2>&1; then
  if (( EUID == 0 )); then sudo_cmd=(); else sudo_cmd=(sudo -n); fi
fi

# alert_text "<fallback>" <function of alert-texts.sh> <arguments...>: the owner's Turkish text of an alert. It is read in a shell of
# its own and only when an alert is sent: a missing or broken text file never stops a deploy, a rollback or the alert itself,
# which then carries the fallback.
alert_texts_file="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/alert-texts.sh"
alert_text() {
  local fallback="$1" text
  shift
  # shellcheck source=deploy/scripts/alert-texts.sh
  text="$(source "$alert_texts_file" && "$@")" || text=""
  printf '%s' "${text:-$fallback}"
}

# Every production script needs these files; callers may pass extra names.
lib_required_secret_files=(postgres_password.txt app_db_connection.txt credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env)

require_secret_files() {
  local name
  ensure_alert_sync_token
  ensure_apns_key_file
  for name in "${lib_required_secret_files[@]}" "$@"; do
    [[ -s "$repository_root/deploy/secrets/$name" ]] || { echo "Required deployment file is missing or empty: deploy/secrets/$name" >&2; exit 1; }
  done
  resolve_migrate_connection || exit 1
}

# The connection the migrate service logs in with (SEC-001 / VERITABANI-DAGITIM-1, docs/RUNBOOK-GERI-ALMA.md section 7).
# Compose's secret migrate_db_connection is app_db_connection.txt unless MARKETPLACEHUB_MIGRATE_DB_CONNECTION_FILE names
# another file. deploy/secrets/migrate_db_connection.txt (role marketplacehub_owner) exists only after the owner ran
# install-app-db-roles.sh --apply; until then nothing changes: migrate, API and Worker share the superuser's file as
# before. Callers put "${migrate_connection_env[@]}" after `env` in their Compose command.
# API and Worker on the app role without the owner's file would run migrations as a role that may not change the
# schema: refused here, before anything is built or stopped.
# Read by the scripts that source this file:
# shellcheck disable=SC2034
migrate_connection_env=()
resolve_migrate_connection() {
  local file="$repository_root/deploy/secrets/migrate_db_connection.txt" app="$repository_root/deploy/secrets/app_db_connection.txt"
  # shellcheck disable=SC2034
  migrate_connection_env=()
  if [[ -s "$file" ]] || "${sudo_cmd[@]}" test -s "$file" 2>/dev/null; then
    # shellcheck disable=SC2034
    migrate_connection_env=("MARKETPLACEHUB_MIGRATE_DB_CONNECTION_FILE=$file")
    return 0
  fi
  if "${sudo_cmd[@]}" grep -qE '(^|;)Username=marketplacehub_app(;|$)' "$app" 2>/dev/null; then
    echo "deploy/secrets/app_db_connection.txt logs in as marketplacehub_app but deploy/secrets/migrate_db_connection.txt is missing; run deploy/scripts/install-app-db-roles.sh --apply (docs/RUNBOOK-GERI-ALMA.md section 7)." >&2
    return 1
  fi
}

# Replaces a secret file that API or Worker read (root:1654 0640) with what arrives on stdin: a secret is never on a
# command line. "$1" belongs to the inner sh.
# shellcheck disable=SC2016
write_app_secret() {
  "${sudo_cmd[@]}" sh -c 'umask 077 && cat > "$1.new" && chown root:1654 "$1.new" && chmod 0640 "$1.new" && mv -f -- "$1.new" "$1"' sh "$1"
}

# The APNs key of the phone notifications (Compose secret apns_key, installed by install-apns-key.sh) is optional, but
# Compose needs its file: a server without a key gets this word, which the app reads as "no key" (ApnsKey.NotInstalled).
apns_key_not_installed=not-configured
ensure_apns_key_file() {
  local file="$repository_root/deploy/secrets/apns_key.txt"
  if [[ -s "$file" ]] || "${sudo_cmd[@]}" test -s "$file" 2>/dev/null; then return 0; fi
  printf '%s\n' "$apns_key_not_installed" | write_app_secret "$file"
}

# For a script that has changed a file of the secrets escrow (secrets-escrow.sh escrow_files: production.env, credential_key.txt,
# dp_certificate.pfx, dp_certificate_password.txt): makes the escrow anew right away. Else health watch reports it as older than the
# secrets, every hour, until the daily timer runs. Nothing to do while the owner has not switched the escrow on, or when it is still
# fresh (the unit checks). Only ever warns: the caller's own work is done. Waits RAVENCIA_ESCROW_WAIT_SECONDS (120) at most; the
# unit goes on after that.
refresh_secrets_escrow() {
  "${sudo_cmd[@]}" test -e "$repository_root/deploy/secrets/secrets_escrow.enabled" 2>/dev/null || return 0
  if timeout "${RAVENCIA_ESCROW_WAIT_SECONDS:-120}" "${sudo_cmd[@]}" systemctl start ravencia-secrets-escrow.service; then
    echo "secrets escrow is up to date"
  else
    echo "WARNING: the secrets escrow was not refreshed; health watch reports it until it is: sudo systemctl start ravencia-secrets-escrow.service, then journalctl -u ravencia-secrets-escrow -n 20." >&2
  fi
}

# The host token of the panel's alert settings sync (alert-settings-sync.sh, API Alerts:HostSyncToken through the
# Compose secret alert_sync_token). Created once, root:1654 0640 like the other secrets the API reads; every script
# that resolves the production Compose file needs it to exist.
ensure_alert_sync_token() {
  local file="$repository_root/deploy/secrets/alert_sync_token.txt" token
  if [[ -s "$file" ]] || "${sudo_cmd[@]}" test -s "$file" 2>/dev/null; then return 0; fi
  token="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
  [[ ${#token} -eq 64 ]] || { echo "Could not generate the alert sync token." >&2; return 1; }
  printf '%s\n' "$token" | write_app_secret "$file"
  echo "Created deploy/secrets/alert_sync_token.txt (alert settings sync)."
}

# Prints the value of an exact key in production.env; fails when the key is absent.
# The awk program is single-quoted on purpose: its $-fields belong to awk, not to the shell.
# shellcheck disable=SC2016
read_env() {
  local key="$1"
  "${sudo_cmd[@]}" awk -F= -v wanted="$key" '$1 == wanted { sub(/^[^=]*=/, ""); print; found=1; exit } END { if (!found) exit 1 }' "$environment_file"
}

# Prints the value of an exact key in production.env, or the fallback when absent.
# shellcheck disable=SC2016
read_env_or() {
  local key="$1" fallback="$2"
  "${sudo_cmd[@]}" awk -F= -v wanted="$key" -v fallback="$fallback" '$1 == wanted { sub(/^[^=]*=/, ""); print; found=1; exit } END { if (!found) print fallback }' "$environment_file"
}

# API and Worker each hold an EF pool, a separate NpgsqlDataSource and a LISTEN
# connection; without a cap they can exhaust PostgreSQL's max_connections.
# The file's 25 is the API's pool. The Worker replaces it with Database:MaxPoolSize
# (55, src/MarketplaceHub.Worker/appsettings.json) and the shared rate limiter's
# data source is capped at 5 in code, so the file itself needs no change:
# 25 + 5 + 55 + 5 + LISTEN/migrate/backup sessions stays under max_connections=150.
warn_on_unbounded_connection_pool() {
  if ! "${sudo_cmd[@]}" grep -qi 'Maximum Pool Size=' "$repository_root/deploy/secrets/app_db_connection.txt"; then
    echo "WARNING: deploy/secrets/app_db_connection.txt has no 'Maximum Pool Size'; append ';Maximum Pool Size=25;Timeout=15;Command Timeout=120' (see docs/CI-CD-DEPLOY.md)." >&2
  fi
}

# Alerts (healthwatch, failed backups, deploy rollbacks) go nowhere without a
# channel; "::warning::" also shows on the GitHub Actions run of a CI deploy.
warn_when_alerts_unconfigured() {
  local name file
  # Either channel is enough: e-mail (alert_smtp.txt) or a chat webhook (alert_webhook_url.txt).
  for name in alert_smtp.txt alert_webhook_url.txt; do
    file="$repository_root/deploy/secrets/$name"
    if [[ -s "$file" ]] || "${sudo_cmd[@]}" test -s "$file" 2>/dev/null; then
      return 0
    fi
  done
  echo "::warning::No alert channel is configured: create deploy/secrets/alert_smtp.txt or alert_webhook_url.txt (docs/CI-CD-DEPLOY.md). Health, backup and rollback alerts are only written to the journal until then." >&2
}

# The marketplace write switches (MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED, MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_
# WRITES_ENABLED; audit OPS-012). Compose's production default is false, so a new or restored host whose production.env
# lacks them starts with writes off. The deploy scripts always pass a value: production.env's own, or, when the key is
# missing, the default true they have always used, so a deploy never changes what live does; that case warns
# ("::warning::" shows on the Actions run) until the owner writes the key into production.env.
read_write_switch() {
  local key="$1" value
  value="$(read_env_or "$key" __unset__)"
  if [[ "$value" == __unset__ ]]; then
    echo "::warning::deploy/secrets/production.env does not set $key; the old default true is used. Write $key=true (or false) into it (docs/CI-CD-DEPLOY.md, audit OPS-012)." >&2
    value=true
  fi
  printf '%s\n' "$value"
}

require_boolean() {
  local name="$1" value="$2"
  [[ "$value" == true || "$value" == false ]] || { echo "$name must be true or false." >&2; exit 1; }
}

# The set the Google Drive copy last uploaded (the worker's upload record of the host tenant, the one offsite-drill.sh record
# reads), or nothing when it cannot be read. Local retention (backup.sh) must never remove it: the monthly record check
# compares that set with its Drive copy, and a day of deploys writes newer sets of the same half day.
offsite_last_set() {
  local postgres_id last_set
  postgres_id="$("${compose[@]}" ps -q postgres 2>/dev/null | head -n 1 || true)"
  [[ -n "$postgres_id" ]] || return 0
  last_set="$("${sudo_cmd[@]}" docker exec -e PGOPTIONS='-c default_transaction_read_only=on' "$postgres_id" \
    psql -X -q -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -Atc "
      SELECT st.\"ValueJson\"::jsonb ->> 'lastSet'
      FROM iam.bootstrap_state b
      JOIN iam.tenants t ON t.\"Id\" = b.\"TenantId\" AND t.\"Status\" = 'ACTIVE'
      JOIN iam.tenant_settings st ON st.\"TenantId\" = b.\"TenantId\" AND st.\"Key\" = 'offsite-backup-state'
      WHERE b.\"Key\" = 'initial-owner';" 2>/dev/null | head -n 1 || true)"
  if [[ "$last_set" =~ ^[0-9]{8}T[0-9]{6}Z$ ]]; then printf '%s\n' "$last_set"; fi
}

# Takes a fresh backup set now and verifies it inside the backup container.
# BACKUP_FORCE=true: a deploy or rollback must not reuse the set taken earlier
# today, otherwise a failed migration could cost a whole day of orders.
run_verified_backup() {
  local backup_output backup_set backup_status=0 disk_warning protected_set
  protected_set="$(offsite_last_set || true)"
  backup_output="$("${compose[@]}" --profile operations run --rm -e BACKUP_FORCE=true -e "BACKUP_PROTECT_SETS=$protected_set" backup)" || backup_status=$?
  printf '%s\n' "$backup_output"
  # backup.sh's disk guard reports a nearly full disk on this line; it becomes an operator alert.
  disk_warning="$(printf '%s\n' "$backup_output" | grep -m 1 '^DISK_GUARD_WARNING:' || true)"
  if [[ -n "$disk_warning" ]]; then
    "$repository_root/deploy/scripts/send-alert.sh" "$(alert_text "${disk_warning#DISK_GUARD_WARNING: }" disk_warning_text "${disk_warning#DISK_GUARD_WARNING: }")" || echo "Disk warning alert could not be sent." >&2
  fi
  # The picture archive's problems (a picture not stored, a damaged store copy, a list that could not be trusted) never fail
  # the backup; they reach the operator the same way, one alert per backup with the count and the first line.
  local media_warnings media_count media_first
  media_warnings="$(printf '%s\n' "$backup_output" | grep '^MEDIA_ARCHIVE_WARNING:' || true)"
  if [[ -n "$media_warnings" ]]; then
    media_count="$(printf '%s\n' "$media_warnings" | wc -l | tr -d ' ')"
    # No pipe into head: with many warnings it closes early, and pipefail would end the caller although the backup was taken.
    media_first="${media_warnings%%$'\n'*}"
    media_first="${media_first#MEDIA_ARCHIVE_WARNING: }"
    "$repository_root/deploy/scripts/send-alert.sh" "$(alert_text "$media_first" media_alert_text "$media_count" "$media_first")" \
      || echo "Media archive alert could not be sent." >&2
  fi
  (( backup_status == 0 )) || { echo "Backup job failed with exit code $backup_status." >&2; return "$backup_status"; }
  backup_set="$(printf '%s\n' "$backup_output" | sed -nE 's#^Backup set created at /backup/([0-9]{8}T[0-9]{6}Z);.*$#\1#p' | tail -n 1)"
  [[ "$backup_set" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || { echo "Backup job did not return a valid backup-set name." >&2; return 1; }
  # The quoted script runs in the backup container, where its variables expand.
  # shellcheck disable=SC2016
  "${compose[@]}" --profile operations run --rm --entrypoint /bin/sh backup -ceu '
    backup_set="$1"
    cd "/backup/$backup_set"
    test -s manifest.json
    test -s database.dump
    test -s private-volumes.tar.gz
    sha256sum -c SHA256SUMS
    pg_restore --list database.dump >/dev/null
  ' sh "$backup_set" || return
  # The set's name, for callers that use it next (fast-deploy.sh's migration rehearsal).
  # shellcheck disable=SC2034
  verified_backup_set="$backup_set"
}

# Polls /health/ready through the edge (entered via loopback) until it answers 200.
wait_for_readiness() {
  local site_address="$1" attempts="${2:-30}" status="000" attempt
  local -a resolve
  mapfile -t resolve < <(loopback_resolve_args "$site_address")
  for ((attempt = 1; attempt <= attempts; attempt++)); do
    if status="$(curl "${resolve[@]}" --connect-timeout 3 --max-time 10 --silent --show-error --fail --output /dev/null --write-out '%{http_code}' "$site_address/health/ready")" && [[ "$status" == "200" ]]; then
      return 0
    fi
    (( attempt == attempts )) || sleep 2
  done
  echo "Readiness did not return HTTP 200 after $attempts attempts; last status was $status." >&2
  return 1
}

# How many worker copies production.env asks for (MARKETPLACEHUB_WORKER_REPLICAS, 1 without the line), 0 when that cannot be read.
# The shell's own value is not asked: the scripts call compose through sudo env, which does not pass it on.
wanted_worker_copies() {
  local wanted
  wanted="$(read_env_or MARKETPLACEHUB_WORKER_REPLICAS 1 2>/dev/null)" || wanted=""
  [[ "$wanted" =~ ^[1-9]$ ]] || wanted=0
  printf '%s\n' "$wanted"
}

# Waits until every worker container reports a healthy heartbeat and there are as many as wanted_worker_copies: a copy that stopped is
# not in compose's list, so the healthy ones alone would hide it. A number that cannot be read asks for no count.
wait_for_worker_health() {
  local attempts="${1:-30}" worker_health="missing" attempt wanted
  local -a worker_ids=()
  wanted="$(wanted_worker_copies)"
  mapfile -t worker_ids < <("${compose[@]}" ps -q worker)
  ((${#worker_ids[@]})) || { echo "Worker container was not created." >&2; return 1; }
  for ((attempt = 1; attempt <= attempts; attempt++)); do
    (( attempt == 1 || ${#worker_ids[@]} >= wanted )) || mapfile -t worker_ids < <("${compose[@]}" ps -q worker)
    worker_health="$(workers_health "${worker_ids[@]}")"
    [[ "$worker_health" == "healthy" ]] && (( ${#worker_ids[@]} >= wanted )) && return 0
    (( attempt == attempts )) || sleep 2
  done
  (( ${#worker_ids[@]} >= wanted )) || { echo "Worker copies running: ${#worker_ids[@]} of $wanted." >&2; return 1; }
  echo "Worker is not healthy: $worker_health" >&2
  return 1
}

# "healthy" when every given worker container is healthy, else the first other state ("starting", "unhealthy", "missing").
workers_health() {
  local id health
  for id in "$@"; do
    health="$("${sudo_cmd[@]}" docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}missing{{end}}' "$id" 2>/dev/null || echo missing)"
    [[ "$health" == "healthy" ]] || { printf '%s\n' "$health"; return 0; }
  done
  printf 'healthy\n'
}

# Confirms the SPA shell and its first JavaScript asset are served by the edge. Like wait_for_readiness it enters the
# edge through loopback (--resolve <host>:<port>:127.0.0.1): the URL, TLS SNI, Host header and certificate check stay
# those of the real site, but the check no longer depends on the host resolving its own name (21 Dec 2026: a DNS
# timeout right after caddy was recreated failed a good release and rolled it back). A freshly recreated caddy may not
# listen yet, so the check retries every RAVENCIA_FRONTEND_RETRY_SECONDS (2) for up to RAVENCIA_FRONTEND_WAIT_SECONDS
# (60) and reports the last problem only when the edge never served the shell and its asset in that time.
# It gives up only after a second attempt: SECONDS counts whole seconds, so a short wait can end about a second early,
# and one slow attempt (or that early end) must not use up the whole wait without a retry.
verify_frontend() {
  local site_address="$1" wait_seconds="${RAVENCIA_FRONTEND_WAIT_SECONDS:-60}" retry_seconds="${RAVENCIA_FRONTEND_RETRY_SECONDS:-2}"
  local html asset_path problem deadline attempt=0
  local -a resolve
  mapfile -t resolve < <(loopback_resolve_args "$site_address")
  deadline=$((SECONDS + wait_seconds))
  while :; do
    attempt=$((attempt + 1))
    if ! html="$(curl "${resolve[@]}" --connect-timeout 3 --max-time 10 --silent --show-error --fail "$site_address/")" \
      || [[ "$html" != *'<div id="root">'* ]]; then
      problem="Frontend root marker was not served."
    else
      asset_path="$(printf '%s' "$html" | grep -oE 'src="/[^"]+\.js"' | head -1 | cut -d'"' -f2 || true)"
      if [[ -z "$asset_path" ]]; then
        problem="Frontend JavaScript asset could not be identified."
      elif ! curl "${resolve[@]}" --connect-timeout 3 --max-time 10 --silent --show-error --fail --output /dev/null "$site_address$asset_path"; then
        problem="Frontend JavaScript asset $asset_path was not served."
      else
        ((attempt == 1)) || echo "Frontend served after $attempt attempts."
        return 0
      fi
    fi
    if ((attempt >= 2 && SECONDS >= deadline)); then
      echo "$problem" >&2
      echo "Frontend check gave up after $attempt attempt(s) in ${wait_seconds}s." >&2
      return 1
    fi
    sleep "$retry_seconds"
  done
}

# Chained with && so the result is also correct where errexit does not apply
# (fast-deploy.sh calls it in an || list to decide on an automatic rollback).
verify_stack() {
  local site_address="$1"
  wait_for_readiness "$site_address" && wait_for_worker_health 30 && verify_frontend "$site_address"
}

# Deployment state shared with ci-entrypoint.sh and rollback.sh:
#   .last-success  full SHA of the last revision whose deploy finished verified
#   .hold          full SHA of a revision that was rolled back; it and its ancestors
#                  are not deployed again automatically until a newer commit lands
#   releases.tsv   one line per deploy/rollback (time, kind, revision, images)
deploy_state_dir="${RAVENCIA_DEPLOY_STATE_DIR:-$HOME/deploy-logs}"
release_log="$deploy_state_dir/releases.tsv"

# take_deploy_lock <seconds to wait> <what did not happen>: one release change at a time. The lock ci-entrypoint.sh holds for a
# whole deploy (and monthly maintenance for its run), kept on descriptor 9 until this script and what it started have ended.
# Call it before HEAD is read: the deploy waited for moves it. What runs inside a deploy has inherited the lock on
# descriptor 9; opening the file again would make it wait for its own parent. Exit 75: the lock was not free in time.
take_deploy_lock() {
  local wait_seconds="$1" undone="$2" deploy_lock="${RAVENCIA_DEPLOY_LOCK:-$deploy_state_dir/.lock}" owner
  if [[ ! /proc/self/fd/9 -ef "$deploy_lock" ]]; then
    # With sudo HOME is root's: another lock file, and a .hold and a release record no deploy reads.
    owner="$(stat -c %U -- "$repository_root")"
    if (( EUID == 0 )) && [[ "$owner" != root && -z "${RAVENCIA_DEPLOY_STATE_DIR:-}" ]]; then
      echo "Run this as $owner, without sudo: the deploy lock and the release records are in that user's ~/deploy-logs. $undone" >&2
      exit 2
    fi
    mkdir -p -- "$(dirname -- "$deploy_lock")"
    exec 9>>"$deploy_lock"
  fi
  if ! flock --nonblock 9; then
    echo "A deploy, a rollback or the monthly maintenance is running; waiting up to ${wait_seconds}s for it to finish (Ctrl+C to give up)."
    flock --wait "$wait_seconds" 9 || { echo "It is still running after ${wait_seconds}s; $undone" >&2; exit 75; }
  fi
}

record_release() {
  local kind="$1" revision="$2" app_image="$3" edge_image="$4"
  mkdir -p -- "$deploy_state_dir"
  printf '%s\t%s\t%s\t%s\t%s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$kind" "$revision" "$app_image" "$edge_image" >> "$release_log"
}

record_last_success() {
  local full_revision="$1"
  mkdir -p -- "$deploy_state_dir"
  printf '%s\n' "$full_revision" > "$deploy_state_dir/.last-success.tmp"
  mv -f -- "$deploy_state_dir/.last-success.tmp" "$deploy_state_dir/.last-success"
}

# Of the given container ids, the one Docker created last (by its creation time, not by the order docker ps prints).
# Docker writes .Created as RFC 3339 in UTC with up to nine fraction digits and drops trailing zeros, so the fraction is
# padded before the text sort. One id is printed as it is.
newest_container() {
  (($#)) || return 0
  if (($# == 1)); then printf '%s\n' "$1"; return 0; fi
  "${sudo_cmd[@]}" docker inspect --format '{{.Created}} {{.Id}}' "$@" \
    | awk '{ n = split($1, part, "."); time = part[1]; fraction = (n > 1 ? part[2] : ""); sub(/Z$/, "", time); sub(/Z$/, "", fraction)
             while (length(fraction) < 9) fraction = fraction "0"
             print time "." fraction " " $2 }' \
    | sort -r | sed -n '1s/^[^ ]* //p'
}

# The running container of a Compose service that a script reads or acts on, found by its labels and never by its name.
# A full release runs a second api copy for a few seconds (OPS-006, api-rollover.sh; it is named marketplacehub-api-<n>):
# the newest running copy is the one that stays. Empty when none runs.
running_service_container() {
  local -a ids=()
  mapfile -t ids < <("${sudo_cmd[@]}" docker ps -q \
    --filter label=com.docker.compose.project=marketplacehub \
    --filter "label=com.docker.compose.service=$1")
  newest_container "${ids[@]}"
}

# Every running container of a Compose service, one id per line (several worker copies, MARKETPLACEHUB_WORKER_REPLICAS).
running_service_containers() {
  "${sudo_cmd[@]}" docker ps -q \
    --filter label=com.docker.compose.project=marketplacehub \
    --filter "label=com.docker.compose.service=$1"
}

# Image the running service container was created from (empty when not running).
running_service_image() {
  local container
  container="$(running_service_container "$1")"
  [[ -n "$container" ]] || return 0
  "${sudo_cmd[@]}" docker inspect --format '{{.Config.Image}}' "$container"
}

# Image ID (sha256:...) the running service container was created from (empty when not running).
running_service_image_id() {
  local container
  container="$(running_service_container "$1")"
  [[ -n "$container" ]] || return 0
  "${sudo_cmd[@]}" docker inspect --format '{{.Image}}' "$container"
}

# 12-character revision of the release that is serving (empty when unknown): caddy runs
# marketplacehub-edge:manual-<rev>, and marketplacehub-app:manual-<rev> is the very image api and worker run. After a
# web-only release (fast-deploy.sh) api and worker keep a container created from an older tag of that same image, so
# the release is taken from caddy and checked by image ID rather than by the containers' tag names.
running_release_revision() {
  local edge api_id worker_id rev tag_id
  edge="$(running_service_image caddy)"
  [[ "$edge" == marketplacehub-edge:manual-* ]] || return 0
  rev="${edge##*:manual-}"
  [[ "$rev" =~ ^[0-9a-f]{12}$ ]] || return 0
  api_id="$(running_service_image_id api)"
  worker_id="$(running_service_image_id worker)"
  [[ -n "$api_id" && "$api_id" == "$worker_id" ]] || return 0
  tag_id="$("${sudo_cmd[@]}" docker image inspect --format '{{.Id}}' "marketplacehub-app:manual-$rev" 2>/dev/null)" || return 0
  [[ "$tag_id" == "$api_id" ]] || return 0
  printf '%s\n' "$rev"
}

# Compose config hash label of the running service container (empty when not running).
running_service_config_hash() {
  local container
  container="$(running_service_container "$1")"
  [[ -n "$container" ]] || return 0
  "${sudo_cmd[@]}" docker inspect --format '{{index .Config.Labels "com.docker.compose.config-hash"}}' "$container"
}

# The app and edge image tags of the last N distinct releases of releases.tsv (time, kind, revision, app image, edge
# image), one per line. Lines with fewer than five fields are ignored and a revision listed twice (a redeploy, a rollback
# back to it) counts once, so neither can take a slot from an older release. fast-deploy.sh keeps them next to the N-1
# pair, so rollback.sh can go back two releases without a rebuild (audit OPS-007: the images are built on this host and
# a registry is not planned). The awk programs are single-quoted on purpose: their $-fields belong to awk.
# shellcheck disable=SC2016
recent_release_images() {
  local count="${1:-3}"
  [[ -s "$release_log" ]] || return 0
  awk -F'\t' 'NF >= 5' "$release_log" | tac | awk -F'\t' '!seen[$3]++' | head -n "$count" | awk -F'\t' '{ print $4; print $5 }'
}

# Removes manual-* app/edge tags except the ones passed as arguments (the new
# release, the one it replaced and the one before, kept for deploy/scripts/rollback.sh).
prune_manual_images_except() {
  local keep=" $* " tag
  while IFS= read -r tag; do
    [[ -n "$tag" ]] || continue
    if [[ "$keep" == *" $tag "* ]]; then
      continue
    fi
    "${sudo_cmd[@]}" docker image rm "$tag" >/dev/null 2>&1 || true
  done < <("${sudo_cmd[@]}" docker image ls --format '{{.Repository}}:{{.Tag}}' | grep -E '^marketplacehub-(app|edge):manual-' || true)
}

# The TLS certificate the edge serves for the site (audit OPS-017): prints one problem line when fewer than <days>
# (default 14) are left, nothing otherwise. Caddy starts renewing when a third of the certificate's life is left (30 days
# of a 90-day certificate, 15 days of a 45-day one), so a certificate this close means the renewal keeps failing. The limit
# is the smaller of <days> and a quarter of the certificate's own life (22 days at 90 days, 11 at 45): with shorter
# certificates a fixed 14 days would leave a day or none between the start of renewal and the alarm. What cannot be read
# (the edge down, an address that is not https, no GNU date) is not a certificate problem and prints nothing:
# /health/ready reports a broken edge. Test hooks: RAVENCIA_TLS_CERT_FILE names a PEM file read instead of the TLS
# handshake on loopback; RAVENCIA_TLS_NOW is the current time in epoch seconds.
tls_certificate_problem() {
  local site_address="$1" limit_days="${2:-14}" authority host port pem dates start_date end_date start_epoch end_epoch now limit_seconds quarter
  [[ "$site_address" == https://* ]] || return 0
  command -v openssl >/dev/null 2>&1 || return 0
  authority="${site_address#https://}"
  authority="${authority%%/*}"
  host="${authority%%:*}"
  port=443
  [[ "$authority" != *:* ]] || port="${authority##*:}"
  if [[ -n "${RAVENCIA_TLS_CERT_FILE:-}" ]]; then
    pem="$(cat -- "$RAVENCIA_TLS_CERT_FILE" 2>/dev/null || true)"
  else
    pem="$(timeout 10 openssl s_client -connect "127.0.0.1:$port" -servername "$host" </dev/null 2>/dev/null || true)"
  fi
  pem="$(printf '%s\n' "$pem" | openssl x509 2>/dev/null)" || return 0
  dates="$(printf '%s\n' "$pem" | openssl x509 -noout -dates 2>/dev/null)" || return 0
  start_date="$(sed -n 's/^notBefore=//p' <<<"$dates")"
  end_date="$(sed -n 's/^notAfter=//p' <<<"$dates")"
  start_epoch="$(date -u -d "$start_date" +%s 2>/dev/null)" || return 0
  end_epoch="$(date -u -d "$end_date" +%s 2>/dev/null)" || return 0
  now="${RAVENCIA_TLS_NOW:-$(date -u +%s)}"
  limit_seconds="$((limit_days * 86400))"
  quarter="$(( (end_epoch - start_epoch) / 4 ))"
  if (( quarter < limit_seconds )); then limit_seconds="$quarter"; fi
  (( end_epoch - now >= limit_seconds )) && return 0
  printf 'TLS certificate of %s ends in %s days (%s, limit %s days), Caddy has not renewed it\n' \
    "$host" "$(( (end_epoch - now) / 86400 ))" "$end_date" "$(( limit_seconds / 86400 ))"
}

# The edge serves /health/ready and /health/queues only to private source
# addresses, so host-side checks enter through loopback instead of public DNS.
loopback_resolve_args() {
  local site_address="$1" authority host port
  authority="${site_address#https://}"
  authority="${authority%%/*}"
  host="${authority%%:*}"
  port=443
  [[ "$authority" != *:* ]] || port="${authority##*:}"
  printf '%s\n' --resolve "$host:$port:127.0.0.1"
}

# The failed ravencia-* systemd units (a backup, WAL ship or delta, escrow or drill that exited non-zero; systemd keeps a
# unit "failed" until its next successful run), one line for the health watch's alert list; nothing when none failed or
# systemd cannot be asked. The watch's own unit is left out: its failure is this alert. The line has no semicolon (the
# alert joins problems with one). Needs sudo_cmd (empty as root).
failed_units_problem() {
  local units
  units="$("${sudo_cmd[@]}" systemctl list-units --state=failed --plain --no-legend --no-pager 'ravencia-*' 2>/dev/null \
    | awk '{ name = ($1 == "●" ? $2 : $1); if (name != "" && name != "ravencia-healthwatch.service") printf "%s ", name }' || true)"
  units="${units% }"
  [[ -n "$units" ]] || return 0
  printf 'failed systemd unit(s): %s (journalctl -u <unit>)' "$units"
}

# The last success of the two monthly jobs, as an epoch in <monthly_state_dir>/<job>.last-success (job: restore-drill, maintenance;
# monthly-maintenance.sh runs without this file and writes its own). A failed unit forgets itself at a reboot and a job that never started
# leaves no failed unit at all, so the health watch judges these. Test hook: RAVENCIA_MONTHLY_STATE.
monthly_state_dir="${RAVENCIA_MONTHLY_STATE:-/var/lib/ravencia-monthly}"
mark_monthly_done() {
  { "${sudo_cmd[@]}" mkdir -p -- "$monthly_state_dir" && date -u +%s | "${sudo_cmd[@]}" tee "$monthly_state_dir/$1.last-success" >/dev/null; } \
    || echo "Could not record the success of $1 in $monthly_state_dir." >&2
}

# The WAL archive the host published for the off-site copy (offsite-extra/wal/.verified, written by wal-archive.sh ship
# twice a day) must not be older than <limit hours> (13: the 12 hours between two ships and an hour of slack). The unit
# ravencia-wal-ship failed on every run from 10 Dec 2026 and nothing showed it. <marker epoch> is the marker's write time,
# empty when it does not exist. Prints one line, nothing when fresh. No semicolons (the alert joins problems with one).
#   wal_offsite_host_problem <marker epoch or empty> <now epoch> <limit hours>
wal_offsite_host_problem() {
  local marker="$1" now="$2" limit="${3:-13}" age
  if [[ -z "$marker" ]]; then
    printf 'the WAL archive was never published for the off-site copy (offsite-extra/wal/.verified missing, wal-archive.sh ship)'
    return 0
  fi
  age=$(( now - marker ))
  (( age >= limit * 3600 )) || return 0
  printf 'the off-site WAL archive on the host is %sh old (limit %sh, ravencia-wal-ship)' "$(( age / 3600 ))" "$limit"
}

# What the worker's Google Drive copy last did (iam.tenant_settings "offsite-backup-state" of the host tenant), as ages in
# seconds, -1 when never: the last full set copy (lastSuccessAt) and the WAL archive that copy carried (lastWalShippedAt).
# Nothing to judge without a copy (Drive not set up). A stale copy is reported alone, else a copy without WAL or with an old
# one (the failure of 10-11 Dec 2026 showed up on the Drive side as "no WAL"). The limit (26) fits one copy a night (21:00
# UTC = 00:00 Istanbul, 18 Dec 2026): 24 hours between copies, the WAL archive's 15 minutes before the copy (20:45 UTC) and
# up to an hour of waiting for a late evening set (20:30 UTC) or of retries.
# The host's own WAL publication above is still twice a day and keeps 13.
# The WAL age is -1 when the field is there but empty (the copy carried no WAL: a real fault), and -2 when the field is not
# in the record at all (the record was written by a worker version that did not know it: unknown, so not judged until the
# next copy rewrites the record; 12 Dec 2026, a false alarm for twelve hours otherwise).
#   drive_copy_problem <copy age s or -1> <wal age s, -1 empty or -2 absent> <limit hours>
drive_copy_problem() {
  local copy_age="$1" wal_age="$2" limit="${3:-26}"
  (( copy_age >= 0 )) || return 0
  if (( copy_age >= limit * 3600 )); then
    printf 'the last full backup copy on Google Drive is %sh old (limit %sh)' "$(( copy_age / 3600 ))" "$limit"
  elif (( wal_age == -2 )); then
    return 0
  elif (( wal_age < 0 )); then
    printf 'the last Google Drive copy carries no WAL archive (extra/wal, ravencia-wal-ship)'
  elif (( wal_age >= limit * 3600 )); then
    printf 'the WAL archive in the last Google Drive copy is %sh old (limit %sh, ravencia-wal-ship)' "$(( wal_age / 3600 ))" "$limit"
  fi
}

# The 15-minute WAL deltas off the host (wal-archive.sh delta, then the worker's OffsiteWalDeltaCopier), judged only while the
# worker's switch is on. Host side: how long the oldest archived segment newer than the deltas' .last-shipped has waited, in
# seconds (0: none waits; nothing printed before the first delta, when the Drive side below judges). It catches a host that
# stopped publishing without its unit failing (no age key any more, a lock held for hours).
#   wal_delta_waiting_seconds <WAL archive root> <offsite-extra/wal-delta folder> <now epoch>
wal_delta_waiting_seconds() {
  local archive="$1" folder="$2" now="$3" last oldest="" stamp name
  last="$("${sudo_cmd[@]}" head -n 1 "$folder/.last-shipped" 2>/dev/null | tr -d '[:space:]')" || last=""
  [[ "$last" =~ ^[0-9A-F]{24}$ ]] || return 0
  while read -r stamp name; do
    [[ "$name" =~ ^[0-9A-F]{24}\.gz$ && "${name:0:24}" > "$last" ]] || continue
    stamp="${stamp%%.*}"
    if [[ -z "$oldest" ]] || (( stamp < oldest )); then oldest="$stamp"; fi
  done < <("${sudo_cmd[@]}" find "$archive/wal" -mindepth 1 -maxdepth 1 -type f -name '*.gz' -printf '%T@ %f\n' 2>/dev/null || true)
  if [[ -z "$oldest" ]]; then printf 0; else printf '%s' "$(( now - oldest ))"; fi
}

#   wal_delta_host_problem <waiting s or empty> <limit minutes>
wal_delta_host_problem() {
  local waiting="$1" limit="${2:-60}"
  [[ "$waiting" =~ ^[0-9]+$ ]] || return 0
  (( waiting >= limit * 60 )) || return 0
  printf 'archived WAL has waited %s min for the 15-minute off-site delta (limit %s min, ravencia-wal-delta)' "$(( waiting / 60 ))" "$limit"
}

# Drive side: the worker marks the deltas stale after 90 minutes without a full turn (walDeltaStaleSince, OffsiteWalDeltaCopier
# CheckFreshnessAsync; the panel's bell shows it too). Only a mark the worker refreshed within the last hour counts: one left
# behind by a worker that stopped checking is not judged here (the worker's own health is).
#   wal_delta_drive_problem <stale since or empty> <seconds since the worker checked, or -1> <last error or empty>
wal_delta_drive_problem() {
  local since="$1" checked="$2" error="$3"
  [[ -n "$since" && "$checked" =~ ^[0-9]+$ ]] || return 0
  (( checked <= 3600 )) || return 0
  printf 'the 15-minute WAL deltas have not reached Google Drive since %s (%s)' "$since" "${error:-no error recorded}"
}

# Google Drive's storage as the last set copy or WAL delta turn read it (offsite-backup-state, about.storageQuota): less free
# than the next full copy needs (the last copy + 10 %, OffsiteBackupRules.SetCopyReserve) is a problem before the nightly
# copy fails on it. Not judged without a read, with unlimited storage (no limit) or with a read older than 26 hours (the set
# copy reads it every night).
#   drive_space_problem <limit bytes or empty> <usage bytes or empty> <last copy bytes or empty> <seconds since the read or -1>
drive_space_problem() {
  local limit="$1" usage="$2" last="$3" age="$4" free reserve
  [[ "$limit" =~ ^[0-9]+$ && "$usage" =~ ^[0-9]+$ && "$last" =~ ^[0-9]+$ && "$age" =~ ^[0-9]+$ ]] || return 0
  (( age <= 26 * 3600 )) || return 0
  free=$(( limit > usage ? limit - usage : 0 ))
  reserve=$(( (last * 11 + 9) / 10 ))
  (( free < reserve )) || return 0
  printf 'Google Drive has %s MiB free, less than the next full backup copy needs (~%s MiB: the last copy + 10%%); free space on Drive or shorten the retention' \
    "$(( free / 1048576 ))" "$(( reserve / 1048576 ))"
}
