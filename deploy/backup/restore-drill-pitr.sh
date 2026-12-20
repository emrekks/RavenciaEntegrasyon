#!/usr/bin/env bash
# Point-in-time restore drill (VERITABANI-DAGITIM-8, docs/RUNBOOK-GERI-ALMA.md section 9a): restores the newest base backup
# older than <time> from the WAL archive volume into an isolated container without network, replays the archived WAL up
# to <time>, promotes, and checks the restored data like restore-drill.sh does. With "latest" it takes the newest base backup
# and replays every segment the archive holds (the recovery point is then the last replayed transaction). Production is not
# touched; the archive is mounted read-only and archiving is off in the drill.
#
#   sudo bash deploy/backup/restore-drill.sh --pitr '2026-11-20 14:37:00+03'
#   sudo bash deploy/backup/restore-drill.sh --pitr latest
#
# Needs archive_mode=on (compose.yaml) and at least one `wal-archive.sh basebackup`; the monthly restore drill runs it too.
# RAVENCIA_WAL_ARCHIVE_VOLUME names another volume laid out like the archive (base/<UTC time>/base.tar.gz, wal/<segment>.gz):
# offsite-drill.sh pitr fills a throw-away one from the Google Drive copy and its WAL deltas. The volume is read inside a
# container, so this also runs where its directory is not reachable from the shell (Docker Desktop).
# Prints the time recovery stopped at and how long it took (the recovery time to plan with).
# Test hook: RAVENCIA_PITR_PROOF_SQL, one query run in the restored database whose answer the summary prints as proof=....
set -Eeuo pipefail

# Root already, or a machine without sudo (the owner's computer): docker directly.
if (( EUID == 0 )) || ! command -v sudo >/dev/null 2>&1; then
  sudo() { "$@"; }
fi

target="${1:-}"
[[ -n "$target" ]] || { echo "usage: restore-drill.sh --pitr '<time with offset, e.g. 2026-11-20 14:37:00+03>' | latest" >&2; exit 2; }
target_epoch=""
target_utc=latest
if [[ "$target" != latest ]]; then
  target_epoch="$(date -u -d "$target" +%s 2>/dev/null)" || { echo "Not a time: $target" >&2; exit 2; }
  (( target_epoch <= $(date -u +%s) )) || { echo "The target time is in the future." >&2; exit 2; }
  target_utc="$(date -u -d "@$target_epoch" '+%Y-%m-%d %H:%M:%S+00')"
fi

postgres_image="postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328"
archive_volume="${RAVENCIA_WAL_ARCHIVE_VOLUME:-marketplacehub_pg_wal_archive}"
# A missing volume must fail here: "docker run -v" would create an empty one.
sudo docker volume inspect "$archive_volume" >/dev/null 2>&1 || { echo "The WAL archive volume $archive_volume does not exist." >&2; exit 1; }
# The newest base backup that started before the target (with "latest": the newest one).
base=""
while IFS= read -r candidate; do
  [[ "$candidate" =~ ^([0-9]{4})([0-9]{2})([0-9]{2})T([0-9]{2})([0-9]{2})([0-9]{2})Z$ ]] || continue
  if [[ -z "$target_epoch" ]]; then base="$candidate"; continue; fi
  started="$(date -u -d "${BASH_REMATCH[1]}-${BASH_REMATCH[2]}-${BASH_REMATCH[3]} ${BASH_REMATCH[4]}:${BASH_REMATCH[5]}:${BASH_REMATCH[6]} UTC" +%s)"
  if (( started < target_epoch )); then base="$candidate"; fi
done < <(sudo docker run --rm --network none --entrypoint find -v "$archive_volume:/wal-archive:ro" "$postgres_image" \
  /wal-archive/base -mindepth 1 -maxdepth 1 -type d -printf '%f\n' | sort)
if [[ -z "$base" ]]; then
  if [[ -n "$target_epoch" ]]; then echo "No base backup older than $target_utc in $archive_volume." >&2; else echo "No base backup in $archive_volume." >&2; fi
  exit 1
fi

suffix="$(date -u +%Y%m%dt%H%M%S)"
container="marketplacehub_pitr_${suffix}_db"
data_volume="marketplacehub_pitr_${suffix}_data"
pgdata=/var/lib/postgresql/18/docker
started_at="$(date -u +%s)"
cleanup() {
  sudo docker rm -f "$container" >/dev/null 2>&1 || true
  sudo docker volume rm "$data_volume" >/dev/null 2>&1 || true
}
trap cleanup EXIT
trap 'exit 143' TERM INT

# Without a target recovery replays everything the archive holds, then promotes by itself.
target_settings=""
if [[ -n "$target_epoch" ]]; then
  target_settings="recovery_target_time = '$target_utc'
recovery_target_action = 'promote'"
fi
sudo docker volume create "$data_volume" >/dev/null
# The base backup, the recovery target and a restore_command that reads the gzip-compressed archive.
sudo docker run --rm --network none -v "$data_volume:/var/lib/postgresql" -v "$archive_volume:/wal-archive:ro" \
  "$postgres_image" sh -ceu "
    mkdir -p '$pgdata'
    tar -xzf '/wal-archive/base/$base/base.tar.gz' -C '$pgdata'
    cat >> '$pgdata/postgresql.auto.conf' <<'CONF'
restore_command = 'gunzip -c /wal-archive/wal/%f.gz > %p'
$target_settings
CONF
    touch '$pgdata/recovery.signal'
    chown -R postgres:postgres /var/lib/postgresql
    chmod 0700 '$pgdata'"
echo "PITR drill: base backup $base restored; replaying WAL to $target_utc."

# hot_standby=off: with it on, recovery refuses to start with fewer connections than the backed-up server had (150: "recovery
# aborted because of insufficient parameter settings"); the drill only needs the database after the promotion.
sudo docker run -d --name "$container" --network none -v "$data_volume:/var/lib/postgresql" -v "$archive_volume:/wal-archive:ro" \
  "$postgres_image" postgres -c archive_mode=off -c hot_standby=off -c max_connections=20 >/dev/null
for _ in $(seq 1 1800); do
  if [[ "$(sudo docker exec "$container" psql -X -U marketplacehub -d marketplacehub -Atc 'select pg_is_in_recovery()' 2>/dev/null || true)" == f ]]; then break; fi
  if [[ "$(sudo docker inspect -f '{{.State.Running}}' "$container")" != true ]]; then
    sudo docker logs --tail 40 "$container" >&2
    echo "PITR drill: PostgreSQL stopped during recovery." >&2
    exit 1
  fi
  sleep 1
done
[[ "$(sudo docker exec "$container" psql -X -U marketplacehub -d marketplacehub -Atc 'select pg_is_in_recovery()')" == f ]] \
  || { echo "PITR drill: recovery did not finish within 30 minutes." >&2; exit 1; }

tenants="$(sudo docker exec "$container" psql -X -U marketplacehub -d marketplacehub -Atc 'select count(*) from iam.tenants')"
migrations="$(sudo docker exec "$container" psql -X -U marketplacehub -d marketplacehub -Atc 'select count(*) from public."__EFMigrationsHistory"')"
[[ "$tenants" =~ ^[1-9][0-9]*$ && "$migrations" =~ ^[1-9][0-9]*$ ]] || { echo "PITR drill: restored database is empty." >&2; exit 1; }
stopped=""
if [[ -n "$target_epoch" ]]; then
  stopped="$(sudo docker logs "$container" 2>&1 | grep -oE 'recovery stopping before [^,]*, time [0-9: +-]+' | tail -n 1 || true)"
  stopped="${stopped:-(target after the last archived transaction)}"
fi
# The last transaction replayed (it stays readable after the promotion): never after the target, and how far before it
# recovery stopped is the data a restore to that time would lose. With "latest" its age is what the archive was behind.
replayed_epoch="$(sudo docker exec "$container" psql -X -U marketplacehub -d marketplacehub -Atc \
  "select coalesce(extract(epoch from pg_last_xact_replay_timestamp())::bigint::text, '')")"
if [[ "$replayed_epoch" =~ ^[0-9]+$ ]]; then
  replayed="lastReplayed=$(date -u -d "@$replayed_epoch" '+%Y-%m-%dT%H:%M:%SZ')"
  if [[ -n "$target_epoch" ]]; then
    (( replayed_epoch <= target_epoch )) || { echo "PITR drill: recovery replayed a transaction after the target ($(date -u -d "@$replayed_epoch" '+%Y-%m-%d %H:%M:%S+00'))." >&2; exit 1; }
    replayed="$replayed gapToTargetSeconds=$(( target_epoch - replayed_epoch ))"
  else
    replayed="$replayed ageSeconds=$(( $(date -u +%s) - replayed_epoch ))"
  fi
else
  replayed="lastReplayed=(no transaction replayed after the base backup)"
fi
proof=""
if [[ -n "${RAVENCIA_PITR_PROOF_SQL:-}" ]]; then
  proof=" proof=$(sudo docker exec "$container" psql -X -U marketplacehub -d marketplacehub -Atc "$RAVENCIA_PITR_PROOF_SQL" | tr '\n' ' ' | sed 's/ $//')"
fi
printf 'PITR drill passed: base=%s target=%s %s%s tenants=%s migrations=%s durationSeconds=%s%s\n' \
  "$base" "$target_utc" "${stopped:+$stopped }" "$replayed" "$tenants" "$migrations" "$(( $(date -u +%s) - started_at ))" "$proof"
