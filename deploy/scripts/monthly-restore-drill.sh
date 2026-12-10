#!/usr/bin/env bash
set -Eeuo pipefail

# Monthly restore drill (ravencia-restore-drill.timer): restores the newest
# backup set into isolated, disposable containers with the running application
# image and checks schema, migrations, API and Worker health
# (deploy/backup/restore-drill.sh). Production containers and volumes are not touched.

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
# The systemd units run this as root (NoNewPrivileges, no sudo); by hand it escalates with sudo.
if (( EUID == 0 )); then sudo_cmd=(); else sudo_cmd=(sudo -n); fi
# shellcheck source=/dev/null
source "$script_dir/lib.sh"
require_secret_files

backup_volume="marketplacehub_backup_staging"
postgres_image="$(sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*$/\1/p' "$repository_root/deploy/compose/compose.yaml" | head -n 1)"
[[ -n "$postgres_image" ]] || { echo "The pinned PostgreSQL image could not be read from compose.yaml." >&2; exit 1; }

api_container="$("${sudo_cmd[@]}" docker ps -q \
  --filter label=com.docker.compose.project=marketplacehub \
  --filter label=com.docker.compose.service=api | head -n 1)"
[[ -n "$api_container" ]] || { echo "The API container is not running; its image is the drill's application image." >&2; exit 1; }
app_image_id="$("${sudo_cmd[@]}" docker inspect --format '{{.Image}}' "$api_container")"

# The quoted script runs in the container, where its variables expand.
# shellcheck disable=SC2016
backup_set="$("${sudo_cmd[@]}" docker run --rm --network none -v "$backup_volume:/backup:ro" "$postgres_image" \
  sh -c 'cd /backup && for d in $(ls -1d ????????T??????Z 2>/dev/null | sort -r); do
    if test -f "$d/.verified" || { test "$(printf "%s" "$d" | tr -d TZ)" -lt 20261116000000 && test -f "$d/SHA256SUMS"; }; then echo "$d"; break; fi
  done')"
[[ "$backup_set" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || { echo "No backup set was found in $backup_volume." >&2; exit 1; }

echo "Restore drill: backup set $backup_set, application image $app_image_id."
# The drill copies the root-owned secrets and drives Docker, so it runs under sudo.
drill_status=0
drill_log="$(mktemp)"
trap 'rm -f -- "$drill_log"' EXIT
"${sudo_cmd[@]}" bash "$repository_root/deploy/backup/restore-drill.sh" \
  "$backup_set" "$app_image_id" "$repository_root/deploy/secrets" "$backup_volume" 2>&1 | tee "$drill_log" || drill_status="${PIPESTATUS[0]}"
# Missing or corrupt archived pictures do not fail the drill (the database part is what it proves) but reach the operator.
media_warning="$(grep -m 1 '^MEDIA_ARCHIVE_WARNING:' "$drill_log" || true)"
if [[ -n "$media_warning" ]]; then
  "$repository_root/deploy/scripts/send-alert.sh" "${media_warning#MEDIA_ARCHIVE_WARNING: }" || echo "Media archive alert could not be sent." >&2
fi

# The Google Drive copy (scan report E-1): the upload record and the set it holds, without a key. Its report line says
# what it could not test here (download and decryption: the owner's manual "offsite-drill.sh restore").
offsite_status=0
offsite_log="$(mktemp)"
trap 'rm -f -- "$drill_log" "$offsite_log"' EXIT
"${sudo_cmd[@]}" bash "$repository_root/deploy/backup/offsite-drill.sh" record 2>&1 | tee "$offsite_log" || offsite_status="${PIPESTATUS[0]}"

# The point-in-time drill (VERITABANI-DAGITIM-8, docs/RUNBOOK-GERI-ALMA.md section 9a), only while the WAL archive runs: recovery
# from the newest base backup to half an hour ago out of the archive volume alone. The daily sets cannot show that the archived
# WAL and a base backup replay into a database that opens; this does, every month.
pitr_status=0
pitr_log="$(mktemp)"
trap 'rm -f -- "$drill_log" "$offsite_log" "$pitr_log"' EXIT
archive_mode=""
postgres_container="$("${sudo_cmd[@]}" docker ps -q --filter label=com.docker.compose.project=marketplacehub \
  --filter label=com.docker.compose.service=postgres | head -n 1)"
if [[ -n "$postgres_container" ]]; then
  archive_mode="$("${sudo_cmd[@]}" docker exec "$postgres_container" psql -X -U marketplacehub -d marketplacehub -Atc 'show archive_mode' 2>/dev/null || true)"
fi
if [[ "$archive_mode" == on ]]; then
  # The drill needs a base backup that started before its target (half an hour ago). On the day the archive is switched on
  # the first base backup may be younger than that: the step is skipped, not failed. With NO base backup at all while
  # archiving is on, nothing could be recovered: that is a real failure.
  pitr_target_epoch="$(date -d '-30 min' +%s)"
  archive_root="$("${sudo_cmd[@]}" docker volume inspect --format '{{.Mountpoint}}' marketplacehub_pg_wal_archive 2>/dev/null || true)"
  oldest_base=""
  if [[ -n "$archive_root" ]]; then
    oldest_base="$("${sudo_cmd[@]}" find "$archive_root/base" -mindepth 1 -maxdepth 1 -type d -name '????????T??????Z' -printf '%f\n' 2>/dev/null | sort | head -n 1 || true)"
  fi
  if [[ ! "$oldest_base" =~ ^([0-9]{4})([0-9]{2})([0-9]{2})T([0-9]{2})([0-9]{2})([0-9]{2})Z$ ]]; then
    echo "Point-in-time drill FAILED: archive_mode is on but the WAL archive holds no base backup (wal-archive.sh basebackup; docs/RUNBOOK-GERI-ALMA.md section 9a)." >&2
    pitr_status=1
  elif (( $(date -u -d "${BASH_REMATCH[1]}-${BASH_REMATCH[2]}-${BASH_REMATCH[3]} ${BASH_REMATCH[4]}:${BASH_REMATCH[5]}:${BASH_REMATCH[6]} UTC" +%s) >= pitr_target_epoch )); then
    echo "Point-in-time drill skipped: the oldest base backup ($oldest_base) is younger than the drill's target (30 minutes ago); the next monthly drill covers it."
  else
    "${sudo_cmd[@]}" bash "$repository_root/deploy/backup/restore-drill.sh" --pitr "$(date -d '-30 min' '+%F %T%z')" 2>&1 | tee "$pitr_log" || pitr_status="${PIPESTATUS[0]}"
  fi
else
  echo "Point-in-time drill skipped: archive_mode is ${archive_mode:-unknown}."
fi

if (( drill_status != 0 )); then
  echo "Restore drill failed (exit $drill_status)." >&2
  exit "$drill_status"
fi
if (( offsite_status != 0 )); then
  echo "Off-site copy check failed (exit $offsite_status)." >&2
  exit "$offsite_status"
fi
if (( pitr_status != 0 )); then
  echo "Point-in-time drill failed (exit $pitr_status)." >&2
  exit "$pitr_status"
fi

# A passed drill is reported too (audit OPS-018/K4): a month without this message means the drill did not run. A failure
# is reported by the unit's OnFailure=. The Drive download and decryption stay the owner's manual step.
drill_line="$(grep -m 1 '^Restore drill passed:' "$drill_log" || true)"
offsite_line="$(grep -m 1 '^Off-site record check passed:' "$offsite_log" || true)"
pitr_line="$(grep -m 1 '^PITR drill passed:' "$pitr_log" || true)"
report="Monthly restore drill passed. ${drill_line:-Restore drill passed.} ${offsite_line%% NOT tested*}${pitr_line:+ $pitr_line.}"
"$script_dir/send-alert.sh" "$report Not part of this scheduled check: the download from Drive and its decryption (the owner's offsite-drill.sh restore)." \
  || echo "Restore drill report could not be sent." >&2
