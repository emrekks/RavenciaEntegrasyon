#!/usr/bin/env bash
# Interim point-in-time recovery (VERITABANI-DAGITIM-8, docs/RUNBOOK-GERI-ALMA.md section 9a) until the owner picks an
# off-site object store for WAL-G. Works only while compose.yaml has archive_mode=on (it is part of the postgres command):
# PostgreSQL then copies every finished WAL segment, gzip-compressed, into the volume marketplacehub_pg_wal_archive
# (wal/), at the latest every archive_timeout (5 minutes).
#
#   sudo bash deploy/backup/wal-archive.sh basebackup   physical base backup into base/<UTC time>/ (pg_basebackup, tar.gz),
#                                                       keeps the newest KEEP_BASE (2) and the WAL they need
#   sudo bash deploy/backup/wal-archive.sh ship         newest base backup + the WAL after it, age-encrypted, published as
#                                                       offsite-extra/wal/wal-archive.tar.age: the worker's Google Drive
#                                                       copy takes it along (offsite-extra-lib.sh)
#   sudo bash deploy/backup/wal-archive.sh delta        every 15 minutes: the WAL segments (and timeline .history files) that
#                                                       reached the archive since the last delta, age-encrypted, appended as
#                                                       offsite-extra/wal-delta/<UTC time>-<first>-<last>.tar.age
#   sudo bash deploy/backup/wal-archive.sh status       archiver counters, base backups and sizes
#
# On the host the recovery point is the last archived segment (at most 5 minutes old): restore-drill.sh --pitr <time>
# recovers into an isolated container. Off the host it is the last Drive copy (once a night, 21:30 UTC), and with the delta timer the
# last 15-minute delta the worker copied to Drive. Timers (install-backup-timer.sh): ravencia-wal-basebackup.timer daily,
# ravencia-wal-ship.timer twice a day (the 20:45 one rides the Drive copy), ravencia-wal-delta.timer every 15 minutes (only once the owner switched
# it on with deploy/secrets/wal_delta.enabled).
#
# The delta rules (contract with the worker's copier): a delta holds the segments newer than wal-delta/.last-shipped and not
# older than the start segment of the newest base backup, plus the timeline history files not yet listed in
# wal-delta/.shipped-history; with no new segment no file is made. SHA256SUMS lists every *.age file, .verified is written
# last. When a new base backup is the newest, the deltas that end before its start segment are deleted (the base backup and
# the deltas after it are what a restore uses). Only age-encrypted bytes are ever written into offsite-extra.
#
# basebackup, ship and delta share one lock (flock): basebackup and ship wait for it, delta skips its turn when it is held
# (a base backup removes old WAL while it runs) and says so in the journal.
# Test hooks: RAVENCIA_WAL_ARCHIVE_ROOT (a directory instead of the volume), RAVENCIA_WAL_LOCK_FILE and those of
# offsite-extra-lib.sh.
set -Eeuo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
# shellcheck source=deploy/backup/offsite-extra-lib.sh
source "$script_dir/offsite-extra-lib.sh"

keep_base="${KEEP_BASE:-2}"
container_root=/var/lib/postgresql/wal-archive
lock_file="${RAVENCIA_WAL_LOCK_FILE:-/run/lock/ravencia-wal-archive.lock}"
lock_wait="${RAVENCIA_WAL_LOCK_WAIT:-1800}"

# One WAL job at a time. "wait": basebackup and ship queue behind a running job (and carry on without the lock only when the
# lock file cannot be opened at all, e.g. an unprivileged run). "skip": delta leaves the turn to the job that holds it.
wal_lock() {
  command -v flock >/dev/null || { echo "flock is not installed." >&2; exit 1; }
  if ! { exec 9>>"$lock_file"; } 2>/dev/null; then
    [[ "$1" == wait ]] || { echo "Cannot open the lock file $lock_file." >&2; exit 1; }
    echo "Cannot open the lock file $lock_file; running without it." >&2
    return 0
  fi
  if [[ "$1" == skip ]]; then
    flock -n 9 || { echo "WAL delta skipped: another WAL archive job holds the lock ($lock_file)."; exit 0; }
  else
    flock -w "$lock_wait" 9 || { echo "Another WAL archive job still holds the lock after ${lock_wait}s." >&2; exit 1; }
  fi
}

archive_root() {
  if [[ -n "${RAVENCIA_WAL_ARCHIVE_ROOT:-}" ]]; then printf '%s' "$RAVENCIA_WAL_ARCHIVE_ROOT"; return; fi
  "${sudo_cmd[@]}" docker volume inspect --format '{{.Mountpoint}}' marketplacehub_pg_wal_archive
}

# Base backups, oldest first (directories named by UTC time; a ".partial" one is still being written).
base_backups() {
  "${sudo_cmd[@]}" find "$1/base" -mindepth 1 -maxdepth 1 -type d -name '????????T??????Z' -printf '%f\n' 2>/dev/null | sort
}

# The first WAL segment a base backup needs, from its backup_label.
start_segment() {
  "${sudo_cmd[@]}" tar -xzOf "$1/base/$2/base.tar.gz" backup_label | sed -n 's/^START WAL LOCATION: .* (file \([0-9A-F]\{24\}\))$/\1/p'
}

# WAL files a recovery from the base backup needs: every segment from its start on, and every timeline history file.
needed_wal() {
  local root="$1" start="$2" name
  while IFS= read -r name; do
    if [[ "$name" == *.history.gz ]] || [[ "${name:0:24}" > "$start" ]] || [[ "${name:0:24}" == "$start" ]]; then
      printf 'wal/%s\n' "$name"
    fi
  done < <("${sudo_cmd[@]}" find "$root/wal" -mindepth 1 -maxdepth 1 -type f -name '*.gz' -printf '%f\n' | sort)
}

case "${1:-}" in
  basebackup)
    wal_lock wait
    postgres="$(extra_service_container postgres)"
    [[ -n "$postgres" ]] || { echo "PostgreSQL is not running." >&2; exit 1; }
    [[ "$("${sudo_cmd[@]}" docker exec "$postgres" psql -X -U marketplacehub -d marketplacehub -Atc 'show archive_mode')" == on ]] \
      || { echo "archive_mode is off: the WAL archive is not running (docs/RUNBOOK-GERI-ALMA.md section 9a)." >&2; exit 1; }
    stamp="$(date -u +%Y%m%dT%H%M%SZ)"
    # As the postgres user, so the files belong to the database server like the WAL it archives. Without -X the backup
    # waits until its last segment is archived; the archive is what makes it consistent.
    # A failed earlier attempt leaves a half-written ".<time>.partial" directory: the ones over an hour old (no run takes that
    # long) are removed first, so they do not fill the volume.
    "${sudo_cmd[@]}" docker exec -u postgres "$postgres" sh -ceu "
      mkdir -p '$container_root/base'
      find '$container_root/base' -mindepth 1 -maxdepth 1 -type d -name '.????????T??????Z.partial' -mmin +60 -exec rm -rf {} +
      rm -rf '$container_root/base/.$stamp.partial'
      pg_basebackup -U marketplacehub -D '$container_root/base/.$stamp.partial' -Ft -z -X none --checkpoint=fast
      mv '$container_root/base/.$stamp.partial' '$container_root/base/$stamp'"
    root="$(archive_root)"
    mapfile -t bases < <(base_backups "$root")
    while (( ${#bases[@]} > keep_base )); do
      "${sudo_cmd[@]}" rm -rf -- "${root:?}/base/${bases[0]}"
      echo "Removed old base backup ${bases[0]}."
      bases=("${bases[@]:1}")
    done
    oldest_start="$(start_segment "$root" "${bases[0]}")"
    [[ -n "$oldest_start" ]] || { echo "No START WAL LOCATION in base backup ${bases[0]}; WAL kept." >&2; exit 1; }
    "${sudo_cmd[@]}" docker exec -u postgres "$postgres" pg_archivecleanup -b -x .gz "$container_root/wal" "$oldest_start"
    echo "Base backup $stamp done; WAL before $oldest_start (oldest kept base ${bases[0]}) removed."
    ;;
  ship)
    wal_lock wait
    root="$(archive_root)"
    mapfile -t bases < <(base_backups "$root")
    (( ${#bases[@]} )) || { echo "No base backup yet (wal-archive.sh basebackup)." >&2; exit 1; }
    newest="${bases[${#bases[@]}-1]}"
    start="$(start_segment "$root" "$newest")"
    [[ -n "$start" ]] || { echo "No START WAL LOCATION in base backup $newest." >&2; exit 1; }
    recipient="$(extra_recipient "$repository_root/deploy/secrets")"
    [[ -n "$recipient" ]] || { echo "No age public key (panel: Sistem Ayarları › Google Drive Yedeği); nothing shipped." >&2; exit 1; }
    mapfile -t wal < <(needed_wal "$root" "$start")
    staged="$(mktemp -d)"
    trap 'rm -rf -- "$staged"' EXIT
    "${sudo_cmd[@]}" tar -C "$root" -cf - -- "base/$newest" "${wal[@]}" | extra_encrypt "$recipient" > "$staged/wal-archive.tar.age"
    [[ -s "$staged/wal-archive.tar.age" ]] || { echo "Encryption produced nothing." >&2; exit 1; }
    extra_publish "$(extra_backup_root)" wal "$staged"
    echo "WAL archive shipped: base $newest and ${#wal[@]} WAL file(s) from $start, in offsite-extra/wal for the next Drive copy."
    ;;
  delta)
    wal_lock skip
    root="$(archive_root)"
    mapfile -t bases < <(base_backups "$root")
    if (( ${#bases[@]} == 0 )); then echo "WAL delta skipped: no base backup yet (wal-archive.sh basebackup)."; exit 0; fi
    newest="${bases[${#bases[@]}-1]}"
    start="$(start_segment "$root" "$newest")"
    [[ -n "$start" ]] || { echo "No START WAL LOCATION in base backup $newest." >&2; exit 1; }
    recipient="$(extra_recipient "$repository_root/deploy/secrets")"
    if [[ -z "$recipient" ]]; then echo "WAL delta skipped: no age public key (panel: Sistem Ayarları › Google Drive Yedeği)."; exit 0; fi
    delta_root="$(extra_backup_root)"
    delta_dir="$delta_root/offsite-extra/wal-delta"
    last=""
    if "${sudo_cmd[@]}" test -s "$delta_dir/.last-shipped"; then
      last="$("${sudo_cmd[@]}" head -n 1 "$delta_dir/.last-shipped" | tr -d '[:space:]')"
      [[ "$last" =~ ^[0-9A-F]{24}$ ]] || last=""
    fi
    mapfile -t shipped_history < <("${sudo_cmd[@]}" cat -- "$delta_dir/.shipped-history" 2>/dev/null || true)
    mapfile -t names < <("${sudo_cmd[@]}" find "$root/wal" -mindepth 1 -maxdepth 1 -type f -name '*.gz' -printf '%f\n' | sort)
    all_segments=()
    new_history=()
    for name in "${names[@]}"; do
      if [[ "$name" =~ ^[0-9A-F]{24}\.gz$ ]]; then
        all_segments+=("${name:0:24}")
      elif [[ "$name" =~ ^[0-9A-F]{8}\.history\.gz$ ]]; then
        [[ " ${shipped_history[*]} " == *" $name "* ]] || new_history+=("$name")
      fi
    done
    # A cluster rebuilt from scratch (RUNBOOK-GERI-ALMA.md, "Yeni küme, eski arşiv") restarts at segment 1: nothing would ever
    # be newer than the old .last-shipped, so the stream starts over.
    if [[ -n "$last" ]] && (( ${#all_segments[@]} )) && [[ "$last" > "${all_segments[${#all_segments[@]}-1]}" ]]; then
      echo "Last shipped segment $last is newer than the newest archived one: the archive was reset, starting over."
      last=""
    fi
    segments=()
    for name in "${all_segments[@]}"; do
      if [[ "$name" > "$start" || "$name" == "$start" ]] && [[ -z "$last" || "$name" > "$last" ]]; then segments+=("wal/$name.gz"); fi
    done
    # Deltas that end before the newest base backup's start segment are not needed by a restore from it any more.
    drops=()
    while IFS= read -r name; do
      if [[ "$name" =~ ^[0-9]{8}T[0-9]{6}Z-[0-9A-F]{24}-([0-9A-F]{24})\.tar\.age$ ]] && [[ "${BASH_REMATCH[1]}" < "$start" ]]; then drops+=("$name"); fi
    done < <("${sudo_cmd[@]}" find "$delta_dir" -mindepth 1 -maxdepth 1 -type f -name '*.tar.age' -printf '%f\n' 2>/dev/null | sort || true)
    # An earlier run that died before writing .verified leaves a part the worker ignores: write the marker again.
    repair=0
    if ! "${sudo_cmd[@]}" test -e "$delta_dir/.verified" && [[ -n "$("${sudo_cmd[@]}" find "$delta_dir" -mindepth 1 -maxdepth 1 -name '*.tar.age' 2>/dev/null | head -n 1)" ]]; then repair=1; fi
    if (( ${#segments[@]} == 0 && ${#drops[@]} == 0 && repair == 0 )); then
      echo "WAL delta: nothing new since ${last:-base backup $newest}; no file made."
      exit 0
    fi
    # At deploy time the worker is being replaced: this turn is skipped and the next one ships what waited (the segments stay in
    # the archive and .last-shipped did not move). Real failures (encryption, disk) still fail the run and alert.
    if (( ${#segments[@]} )) && [[ -z "${RAVENCIA_EXTRA_ENCRYPT:-}" && -z "$(extra_service_container worker)" ]]; then
      echo "WAL delta skipped: worker not running (${#segments[@]} segment(s) wait for the next turn)."
      exit 0
    fi
    staged="$(mktemp -d)"
    # Half-published ".<file>.incoming" leftovers of a failed run go on the way out as well as at the start of the next run.
    trap 'rm -rf -- "$staged"; "${sudo_cmd[@]}" find "$delta_dir" -mindepth 1 -maxdepth 1 -name ".*.incoming" -delete 2>/dev/null || true' EXIT
    mkdir "$staged/files" "$staged/state"
    delta_file=""
    first=""
    final=""
    if (( ${#segments[@]} )); then
      members=("${segments[@]}")
      for name in "${new_history[@]}"; do members+=("wal/$name"); done
      first="${segments[0]#wal/}"
      first="${first:0:24}"
      final="${segments[${#segments[@]}-1]#wal/}"
      final="${final:0:24}"
      delta_file="$(date -u +%Y%m%dT%H%M%SZ)-$first-$final.tar.age"
      "${sudo_cmd[@]}" tar -C "$root" -cf - -- "${members[@]}" | extra_encrypt "$recipient" > "$staged/files/$delta_file"
      [[ -s "$staged/files/$delta_file" ]] || { echo "Encryption produced nothing." >&2; exit 1; }
      printf '%s\n' "$final" > "$staged/state/.last-shipped"
      if (( ${#new_history[@]} )); then
        printf '%s\n' "${shipped_history[@]}" "${new_history[@]}" | sed '/^$/d' | sort -u > "$staged/state/.shipped-history"
      fi
    fi
    extra_publish_increment "$delta_root" wal-delta "$staged/files" "$staged/state" -- "${drops[@]}"
    echo "WAL delta published: ${delta_file:-no new file} (${#segments[@]} segment(s) ${first:+$first..$final}, ${#new_history[@]} history file(s)); ${#drops[@]} old delta(s) removed."
    ;;
  status)
    postgres="$(extra_service_container postgres)"
    if [[ -n "$postgres" ]]; then
      "${sudo_cmd[@]}" docker exec "$postgres" psql -X -U marketplacehub -d marketplacehub -c \
        "select current_setting('archive_mode') archive_mode, archived_count, last_archived_wal, last_archived_time, failed_count, last_failed_time from pg_stat_archiver"
    fi
    root="$(archive_root 2>/dev/null || true)"
    if [[ -n "$root" ]]; then
      echo "Base backups: $(base_backups "$root" | tr '\n' ' ')"
      "${sudo_cmd[@]}" du -sh "$root/base" "$root/wal" 2>/dev/null || true
    fi
    ;;
  *)
    echo "usage: wal-archive.sh basebackup | ship | delta | status" >&2
    exit 2
    ;;
esac
