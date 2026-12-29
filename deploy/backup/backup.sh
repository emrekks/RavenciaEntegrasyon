#!/bin/sh
set -eu
umask 077

# The backup container mounts the staging volume at /backup. BACKUP_ROOT and
# BACKUP_NOW_EPOCH exist for tests/ops (retention tests against a temporary
# directory and a fixed clock); BACKUP_FUNCTIONS_ONLY=true, when the file is
# sourced, defines the functions and returns before any backup work.
backup_root="${BACKUP_ROOT:-/backup}"


# The picture archive (ProductMediaArchiveService, files volume <tenant>/media-archive/<asset>-<sha256>.<ext>) is not in
# the per-set tar. Its files never change (the name carries the hash of the bytes), so they are kept once, incrementally, in
# a store beside the sets: <backup root>/media-archive/<same relative path>. Every set lists the files that belong to it in
# media-archive.manifest ("<sha256>  <size>  <path>", covered by SHA256SUMS); a store file goes only when no remaining set
# lists it and the files volume no longer holds it. A set written before this (no manifest) still has its pictures, if any,
# inside private-volumes.tar.gz and restores as before.
# The archive part can never fail a backup: every step of it reports a problem on a "MEDIA_ARCHIVE_WARNING:" line (the
# host-side caller turns it into an operator alert, like DISK_GUARD_WARNING) and the database part goes on.
# MEDIA_SOURCE_ROOT and PRIVATE_SOURCE_ROOT are for tests.
private_source="${PRIVATE_SOURCE_ROOT:-/source}"
media_source="${MEDIA_SOURCE_ROOT:-$private_source/files}"
media_store="$backup_root/media-archive"
media_manifest_name="media-archive.manifest"
media_name_pattern='^[0-9a-f]{32}/media-archive/[0-9a-f]{32}-[0-9a-f]{64}[.](jpg|png|gif|webp)$'
# Where the rolling full-hash check of the store stopped last time (outside the store, never pruned).
media_verify_cursor="$backup_root/.media-archive-verify-cursor"

media_warning() { echo "MEDIA_ARCHIVE_WARNING: $*"; }

verify_backup() {
  backup_dir="$1"
  test -s "$backup_dir/manifest.json" || return 1
  test -s "$backup_dir/database.dump" || return 1
  test -s "$backup_dir/private-volumes.tar.gz" || return 1
  (cd "$backup_dir" && sha256sum -c SHA256SUMS >/dev/null && pg_restore --list database.dump >/dev/null) || return 1
  # Reports only: a missing picture never makes the set's database part unusable.
  verify_media_manifest "$backup_dir" || true
  return 0
}

# The private volumes without the picture archive: exactly files/<tenant>/media-archive (anchored, "*" never crosses a
# "/"), so a folder of that name anywhere else (files/<tenant>/imports/.../media-archive, dp-keys/...) stays in the tar.
pack_private_volumes() {
  tar -C "$private_source" -czf "$1" --anchored --no-wildcards-match-slash --exclude='files/*/media-archive' files dp-keys
}

# The archive files on the files volume as <tenant>/media-archive/<file>, sorted; anything else (a temporary file, another
# name) is not an archive file and is left out.
list_media_source() {
  test -d "$media_source" || return 0
  find "$media_source" -mindepth 3 -maxdepth 3 -type f -path '*/media-archive/*' -printf '%P\n' 2>/dev/null | { grep -E "$media_name_pattern" || true; } | LC_ALL=C sort
}

# The SHA-256 a file's name carries: <asset>-<sha256>.<ext>.
media_sha_of() {
  media_name="${1##*/}"
  media_name="${media_name#*-}"
  printf '%s' "${media_name%%.*}"
}

media_sha256() { sha256sum -- "$1" 2>/dev/null | cut -d ' ' -f 1; }

media_size_of() { stat -c %s -- "$1" 2>/dev/null; }

# Copies $1 (a live file) to $2 (its store place) through a temporary name, only when the copy's bytes match the hash $3.
# Returns non-zero (and leaves nothing behind) on any failure.
media_store_copy() {
  media_incoming="$2.incoming-$$"
  if mkdir -p -- "${2%/*}" 2>/dev/null && cp -- "$1" "$media_incoming" 2>/dev/null \
    && test "$(media_sha256 "$media_incoming")" = "$3" && mv -f -- "$media_incoming" "$2" 2>/dev/null; then
    return 0
  fi
  rm -f -- "$media_incoming" 2>/dev/null
  return 1
}

# KiB the store would grow by: live archive files it does not hold yet (or holds with another size).
media_pending_kib() {
  media_pending=0
  for media_path in $(list_media_source); do
    media_size="$(media_size_of "$media_source/$media_path")" || continue
    if test "$(media_size_of "$media_store/$media_path" || echo -1)" != "$media_size"; then media_pending=$((media_pending + media_size)); fi
  done
  if test "$media_pending" -gt 0; then echo $(((media_pending + 1023) / 1024)); else echo 0; fi
}

# Copies the archive files the store does not hold yet and writes the set's manifest ($1). A file is stored only when its
# bytes match the hash in its name: a damaged file on the files volume is never stored (the archive job finds it and
# re-reads it from its source), and a good stored copy is never replaced; it is listed instead, so the set still carries the
# picture. A stored copy of the wrong size is itself damaged and is replaced by a live copy that passes the hash. A file
# already stored with the same size is not read again (the rolling check below reads every stored file over time). When
# the disk would pass BACKUP_DISK_LIMIT_PERCENT with the new pictures, none is copied this time (warned): the set lists the
# stored ones. Never fails: a file that vanished or could not be copied is warned about and left out.
sync_media_archive() {
  manifest="$1"
  media_listed=0 media_copied=0 media_refused=0 media_bytes=0
  # "true", not ":": a failed redirection on a special builtin ends a POSIX shell (dash), on a regular one it only fails.
  true > "$manifest" || { media_warning "the set's picture list could not be written; the set lists no pictures."; return 0; }
  media_copy_allowed="true"
  media_need_kib="$(media_pending_kib)"
  if test "$media_need_kib" -gt 0 && test "$(projected_disk_percent "$media_need_kib")" -gt "${BACKUP_DISK_LIMIT_PERCENT:-85}"; then
    media_copy_allowed="false"
    media_warning "not enough disk for ~$((media_need_kib / 1024)) MiB of new pictures (limit ${BACKUP_DISK_LIMIT_PERCENT:-85}%); none copied this time, the set lists the stored ones."
  fi
  for media_path in $(list_media_source); do
    media_file="$media_source/$media_path"
    media_stored="$media_store/$media_path"
    media_sha="$(media_sha_of "$media_path")"
    media_size="$(media_size_of "$media_file")" || continue
    if test "$(media_size_of "$media_stored" || echo -1)" != "$media_size"; then
      if test "$media_copy_allowed" = true && media_store_copy "$media_file" "$media_stored" "$media_sha"; then
        media_copied=$((media_copied + 1))
      else
        if test "$media_copy_allowed" = true; then
          media_refused=$((media_refused + 1))
          media_warning "$media_path could not be stored (its bytes do not match its hash on the files volume, or the copy failed); the archive job repairs a damaged file."
        fi
        # The store may still hold the good copy: then the set lists that one.
        if ! test -f "$media_stored" || test "$(media_sha256 "$media_stored")" != "$media_sha"; then continue; fi
      fi
    fi
    # Listed only when the store holds it now.
    media_size="$(media_size_of "$media_stored")" || continue
    printf '%s  %s  %s\n' "$media_sha" "$media_size" "$media_path" >> "$manifest" || { media_warning "the set's picture list could not be written completely."; break; }
    media_listed=$((media_listed + 1))
    media_bytes=$((media_bytes + media_size))
  done
  echo "Media archive: $media_listed files ($media_bytes bytes) in the set, $media_copied newly stored, $media_refused refused."
  return 0
}

# A slice of the store (BACKUP_MEDIA_VERIFY_SLICE files, default 300, continuing where the last run stopped) is read in
# full: a stored copy whose bytes no longer match its name is replaced from the live file when that one is good, and
# reported when neither is. Every stored file is read within a few days at two sets a day.
verify_media_store_slice() {
  test -d "$media_store" || return 0
  media_slice="${BACKUP_MEDIA_VERIFY_SLICE:-300}"
  media_after="$(cat "$media_verify_cursor" 2>/dev/null || true)"
  media_list="$(mktemp)" || return 0
  find "$media_store" -type f ! -name '*.incoming-*' -printf '%P\n' 2>/dev/null | { grep -E "$media_name_pattern" || true; } | LC_ALL=C sort > "$media_list"
  media_total="$(wc -l < "$media_list")"
  media_checked=0 media_repaired=0 media_bad=0 media_last=""
  # The files after the cursor, then (wrapping) the ones before it.
  for media_path in $(awk -v after="$media_after" '$0 > after' "$media_list") $(awk -v after="$media_after" '$0 <= after' "$media_list"); do
    test "$media_checked" -lt "$media_slice" || break
    media_checked=$((media_checked + 1))
    media_last="$media_path"
    media_sha="$(media_sha_of "$media_path")"
    test "$(media_sha256 "$media_store/$media_path")" = "$media_sha" && continue
    if test -f "$media_source/$media_path" && test "$(media_sha256 "$media_source/$media_path")" = "$media_sha" \
      && media_store_copy "$media_source/$media_path" "$media_store/$media_path" "$media_sha"; then
      media_repaired=$((media_repaired + 1))
      media_warning "the store copy of $media_path was damaged and has been replaced from the files volume."
    else
      media_bad=$((media_bad + 1))
      media_warning "the store copy of $media_path is damaged and the files volume has no good copy; the archive job re-reads it from its source."
    fi
  done
  rm -f -- "$media_list"
  if test -n "$media_last"; then printf '%s\n' "$media_last" > "$media_verify_cursor" 2>/dev/null || true; fi
  echo "Media archive store check: $media_checked of $media_total files read in full, $media_repaired repaired, $media_bad damaged without a good copy."
  return 0
}

# Every file a set's manifest lists is in the store with its size. Never fails the set: a missing picture is reported per
# set (and per file by the restore), the database part of the set is still good.
verify_media_manifest() {
  test -f "$1/$media_manifest_name" || return 0
  media_missing=0
  while read -r _ media_size media_path; do
    test -n "$media_path" || continue
    if test "$(media_size_of "$media_store/$media_path" || echo -1)" != "$media_size"; then
      media_missing=$((media_missing + 1))
    fi
  done < "$1/$media_manifest_name"
  if test "$media_missing" -gt 0; then media_warning "$media_missing archived pictures of set ${1##*/} are missing or of the wrong size in the backup store."; fi
  return 0
}

# A retained set's picture list can be trusted for pruning only when SHA256SUMS covers it and it matches.
media_manifest_trusted() {
  # "<hash>  <name>" (text mode) or "<hash> *<name>" (binary mode).
  (cd "$1" && grep -Eq "^[0-9a-f]{64} [ *]$media_manifest_name\$" SHA256SUMS \
    && grep -E "^[0-9a-f]{64} [ *]$media_manifest_name\$" SHA256SUMS | sha256sum -c --status) 2>/dev/null
}

# Removes store files that no set lists (finished or still being written) and the files volume no longer holds: they
# follow the retention of the sets that list them. If any retained set's list cannot be trusted (unreadable, not matching
# its checksum, a malformed line) nothing is removed: a store file may be the only copy of a picture. Leftover
# ".incoming-" copies of a run that died go after 6 hours.
prune_media_store() {
  test -d "$media_store" || return 0
  media_keep="$(mktemp)" || return 0
  media_untrusted=""
  for media_set in "$backup_root"/????????T??????Z; do
    test -f "$media_set/$media_manifest_name" || continue
    if ! media_manifest_trusted "$media_set" || awk 'NF != 0 && NF != 3 { bad = 1 } END { exit bad ? 0 : 1 }' "$media_set/$media_manifest_name"; then
      media_untrusted="$media_untrusted ${media_set##*/}"
    fi
  done
  if test -n "$media_untrusted"; then
    rm -f -- "$media_keep"
    media_warning "the picture list of set(s)$media_untrusted cannot be trusted; nothing removed from the store."
    return 0
  fi
  {
    list_media_source
    for media_manifest in "$backup_root"/????????T??????Z/"$media_manifest_name" "$backup_root"/.incomplete-*/"$media_manifest_name"; do
      if test -f "$media_manifest"; then awk 'NF == 3 { print $3 }' "$media_manifest"; fi
    done
  } | LC_ALL=C sort -u > "$media_keep" || { rm -f -- "$media_keep"; media_warning "the store's keep list could not be built; nothing removed."; return 0; }
  find "$media_store" -type f ! -name '*.incoming-*' -printf '%P\n' | LC_ALL=C sort | LC_ALL=C comm -23 - "$media_keep" \
    | while IFS= read -r media_path; do
        rm -f -- "$media_store/$media_path"
        echo "Removed media archive file no retained set lists: $media_path"
      done
  rm -f -- "$media_keep"
  find "$media_store" -type f -name '*.incoming-*' -mmin +360 -delete 2>/dev/null || true
  find "$media_store" -mindepth 1 -type d -empty -delete 2>/dev/null || true
  return 0
}

# The worker's off-site copy reads the store as the app's group, like the sets (share_with_reader).
share_media_store() {
  reader_gid="${BACKUP_READER_GID:-}"
  if test -z "$reader_gid" || ! test -d "$media_store"; then return 0; fi
  case "$reader_gid" in *[!0-9]*) return 0 ;; esac
  if find "$media_store" -type d -exec chgrp "$reader_gid" {} + -exec chmod 0750 {} + \
    && find "$media_store" -type f ! -name '*.incoming-*' -exec chgrp "$reader_gid" {} + -exec chmod 0640 {} +; then
    echo "Media archive store readable by group $reader_gid (off-site copy)."
  else
    media_warning "could not hand the store to group $reader_gid; the off-site copy will skip its pictures."
  fi
  return 0
}


# Retention (a set is ~0.3-0.5 GB on 12 Nov 2026; the Hostinger root disk is 193 GB):
#   - the newest BACKUP_KEEP_RECENT sets (default 5) of the last 72 hours, so the
#     latest pre-deploy sets stay restorable (every deploy writes one; a busy day
#     of deploys must not fill the disk);
#   - for BACKUP_KEEP_DAILY days (default 7) the newest set of each half day: the
#     timer writes two sets a day, 11:59 and 23:30 Istanbul (08:59 / 20:30 UTC),
#     one before and one after 12:00 UTC;
#   - the newest set of each ISO week, older than the daily window, for
#     BACKUP_KEEP_WEEKLY weeks (default 4);
#   - the newest set of each calendar month, older than the daily window, for
#     BACKUP_KEEP_MONTHLY months (default 6). It holds its place from the day it leaves the
#     daily window: were it taken from the weekly window's end only, the four-week limit would
#     have removed it before it got that old;
#   - always the newest set, whatever its age.
#   - never a set named in BACKUP_PROTECT_SETS (space separated; the deploy scripts pass the set the Google Drive copy last
#     uploaded, from the worker's upload record): the off-site record check compares that set with its Drive copy, and a
#     busy day of deploys writes newer sets of the same half day that would otherwise replace it. It holds no retention slot.
# Everything else is removed. Names that are not UTC timestamps are never touched.
# Only complete sets count (backup_set_complete): a set is written under a
# ".incomplete-<stamp>" name and renamed to its timestamp only after its own check
# passed, so retention, the disk guard, healthwatch and the restore drill never take
# a half-written set for the newest one. A timestamp-named set without the marker
# (left by an older run) holds no retention slot and is removed after a day;
# ".incomplete-*" leftovers of a run that died are removed after 6 hours.
# Disk guard (before a new set is written): if the filesystem holding /backup
# would pass BACKUP_DISK_LIMIT_PERCENT (default 85) once a set the size of the
# newest one is added, the oldest weekly sets are removed first, then the monthly
# ones (the newest set of their month); if it is still above, a "DISK_GUARD_WARNING:" line is printed (the host-side caller turns it
# into an operator alert). Above BACKUP_DISK_HARD_LIMIT_PERCENT (default 95) the
# backup is refused, so a dump can never fill the disk under PostgreSQL.

retention_cutoffs() {
  keep_daily="${BACKUP_KEEP_DAILY:-7}"
  keep_weekly="${BACKUP_KEEP_WEEKLY:-4}"
  keep_monthly="${BACKUP_KEEP_MONTHLY:-6}"
  keep_recent="${BACKUP_KEEP_RECENT:-5}"
  now="${BACKUP_NOW_EPOCH:-$(date -u +%s)}"
  recent_cutoff="$((now - 259200))"
  daily_cutoff="$((now - keep_daily * 86400))"
  weekly_cutoff="$((now - (keep_daily + keep_weekly * 7 + 7) * 86400))"
  monthly_cutoff="$((weekly_cutoff - keep_monthly * 31 * 86400))"
}

# True when no newer complete set of the same calendar month exists: this set is its month's copy.
backup_set_newest_of_month() {
  month_prefix="$(printf '%s' "${1##*/}" | cut -c1-6)"
  for month_path in $(list_backup_sets -r); do
    case "${month_path##*/}" in "$month_prefix"*) ;; *) continue ;; esac
    if test "$month_path" = "$1"; then return 0; fi
    if test -n "$(backup_set_epoch "${month_path##*/}")" && backup_set_complete "$month_path"; then return 1; fi
  done
  return 0
}

# True for a set named in BACKUP_PROTECT_SETS.
backup_set_protected() {
  case " ${BACKUP_PROTECT_SETS:-} " in
    *" $1 "*) return 0 ;;
  esac
  return 1
}

# Prints the epoch of a YYYYMMDDTHHMMSSZ set name; prints nothing for other names.
backup_set_epoch() {
  case "$1" in
    ????????T??????Z) ;;
    *) return 0 ;;
  esac
  case "$1" in
    *[!0-9TZ]*) return 0 ;;
  esac
  date -u -d "$(printf '%s' "$1" | cut -c1-4)-$(printf '%s' "$1" | cut -c5-6)-$(printf '%s' "$1" | cut -c7-8) $(printf '%s' "$1" | cut -c10-11):$(printf '%s' "$1" | cut -c12-13):$(printf '%s' "$1" | cut -c14-15) UTC" +%s 2>/dev/null || true
}

# Sets named before this (written before backup.sh marked verified sets, 13 Nov 2026, and before the rename
# above) count as complete when their SHA256SUMS exists: the old script wrote it only after the dump and the
# file archive had finished.
legacy_set_cutoff=20261116000000

# True for a set directory whose own check passed (.verified), or an older set with its SHA256SUMS.
backup_set_complete() {
  test -f "$1/.verified" && return 0
  test -f "$1/SHA256SUMS" || return 1
  complete_digits="$(printf '%s' "${1##*/}" | tr -d 'TZ')"
  case "$complete_digits" in
    ''|*[!0-9]*) return 1 ;;
  esac
  test "$complete_digits" -lt "$legacy_set_cutoff"
}

# Removes the working directories of runs that died before their set was complete.
remove_stale_incomplete_sets() {
  find "$backup_root" -mindepth 1 -maxdepth 1 -type d -name '.incomplete-*' -mmin +360 -print 2>/dev/null \
    | while IFS= read -r stale; do
        rm -rf -- "$stale"
        echo "Removed incomplete backup directory: ${stale##*/}"
      done
}

# Lists the set directories, oldest first ("-r": newest first).
# The names contain no whitespace (checked by backup_set_epoch), so word splitting is safe.
list_backup_sets() {
  printf '%s\n' "$backup_root"/????????T??????Z | sort "$@"
}

prune_expired_backups() {
  retention_cutoffs
  seen_half_days=" "
  seen_weeks=" "
  seen_months=" "
  weeks_kept=0
  months_kept=0
  recent_kept=0
  newest_kept="false"

  for path in $(list_backup_sets -r); do
    test -d "$path" || continue
    name="${path##*/}"
    backup_time="$(backup_set_epoch "$name")"
    test -n "$backup_time" || continue
    if backup_set_protected "$name"; then continue; fi
    if ! backup_set_complete "$path"; then
      # Never a slot holder; a day of grace in case a run of an older script is still writing it.
      if test "$backup_time" -lt "$((now - 86400))"; then
        rm -rf -- "${backup_root:?}/$name"
        echo "Removed unverified backup set: $name"
      fi
      continue
    fi
    # 20261021AM / 20261021PM: before or after 12:00 UTC.
    if test "$(printf '%s' "$name" | cut -c10-11)" -lt 12; then half_day_key="$(printf '%s' "$name" | cut -c1-8)AM"; else half_day_key="$(printf '%s' "$name" | cut -c1-8)PM"; fi
    week_key="$(date -u -d "@$backup_time" +%G%V)"
    month_key="$(printf '%s' "$name" | cut -c1-6)"

    keep="false"
    if test "$newest_kept" = false; then
      keep="true"
      test "$backup_time" -lt "$recent_cutoff" || recent_kept="$((recent_kept + 1))"
    elif test "$backup_time" -ge "$recent_cutoff" && test "$recent_kept" -lt "$keep_recent"; then
      keep="true"
      recent_kept="$((recent_kept + 1))"
    elif test "$backup_time" -ge "$daily_cutoff"; then
      case "$seen_half_days" in
        *" $half_day_key "*) ;;
        *) keep="true" ;;
      esac
    else
      # One set can be both its week's and its month's copy, so both rules look at it.
      if test "$backup_time" -ge "$weekly_cutoff" && test "$weeks_kept" -lt "$keep_weekly"; then
        case "$seen_weeks" in
          *" $week_key "*) ;;
          *) keep="true"; weeks_kept="$((weeks_kept + 1))" ;;
        esac
      fi
      if test "$backup_time" -ge "$monthly_cutoff" && test "$months_kept" -lt "$keep_monthly"; then
        case "$seen_months" in
          *" $month_key "*) ;;
          *) keep="true"; months_kept="$((months_kept + 1))" ;;
        esac
      fi
    fi

    if test "$keep" = true; then
      newest_kept="true"
      seen_half_days="$seen_half_days$half_day_key "
      seen_weeks="$seen_weeks$week_key "
      seen_months="$seen_months$month_key "
    else
      rm -rf -- "${backup_root:?}/$name"
      echo "Removed expired backup set: $name"
    fi
  done
}

# Projected use (%) of the filesystem holding /backup after adding $1 KiB,
# computed like df's Use% (used / (used + available), reserved blocks excluded).
projected_disk_percent() {
  df -Pk "$backup_root" | awk -v extra="$1" 'NR == 2 { total = $3 + $4; if (total <= 0) { print 0 } else { printf "%d\n", (($3 + extra) * 100 + total - 1) / total } }'
}

guard_disk_space() {
  limit="${BACKUP_DISK_LIMIT_PERCENT:-85}"
  hard_limit="${BACKUP_DISK_HARD_LIMIT_PERCENT:-95}"
  retention_cutoffs
  newest=""
  for path in $(list_backup_sets -r); do
    if test -d "$path" && test -n "$(backup_set_epoch "${path##*/}")" && backup_set_complete "$path"; then newest="$path"; break; fi
  done
  estimate_kib=0
  if test -n "$newest"; then estimate_kib="$(du -sk "$newest" | cut -f1)"; fi
  projected="$(projected_disk_percent "$estimate_kib")"

  # Only sets older than the daily window and the last 72 hours are given up for
  # space; daily and recent sets stay. Weekly sets go first (oldest first), the
  # monthly ones (the newest set of their month) only when that was not enough:
  # they are the only copies of their months.
  for guard_pass in weekly monthly; do
    test "$projected" -gt "$limit" || break
    for path in $(list_backup_sets); do
      test -d "$path" || continue
      test "$path" != "$newest" || continue
      backup_time="$(backup_set_epoch "${path##*/}")"
      test -n "$backup_time" || continue
      if backup_set_protected "${path##*/}"; then continue; fi
      if test "$backup_time" -ge "$daily_cutoff" || test "$backup_time" -ge "$recent_cutoff"; then continue; fi
      if test "$guard_pass" = weekly && backup_set_newest_of_month "$path"; then continue; fi
      rm -rf -- "$path"
      projected="$(projected_disk_percent "$estimate_kib")"
      echo "Disk guard removed $guard_pass backup set ${path##*/}; projected disk use now ${projected}%."
      test "$projected" -gt "$limit" || break
    done
  done

  if test "$projected" -gt "$limit"; then
    echo "DISK_GUARD_WARNING: backup disk would reach ${projected}% (limit ${limit}%) with a ~$((estimate_kib / 1024)) MiB set after removing every weekly and monthly set; free space or lower retention."
  fi
  if test "$projected" -gt "$hard_limit"; then
    echo "Backup refused: the disk would reach ${projected}% (hard limit ${hard_limit}%)." >&2
    exit 1
  fi
}

# The marker the off-site copy looks for (BackupSetDirectory.VerifiedMarker): written only after verify_backup passed,
# with the set's own check-sum line in it.
mark_verified() {
  (cd "$1" && sha256sum SHA256SUMS > .verified)
}

# The worker's off-site copy (Sistem Ayarları › Google Drive Yedeği) reads the set as the app's group
# (BACKUP_READER_GID, uid/gid 1654 in the app image) through a read-only mount: the volume root and the new set
# become that group's, read-only for it. The worker already holds the database credentials and the private volumes,
# so this exposes nothing new to it. A failure here never fails the backup; that set is only not copied off-site.
share_with_reader() {
  reader_gid="${BACKUP_READER_GID:-}"
  test -n "$reader_gid" || return 0
  case "$reader_gid" in *[!0-9]*) echo "BACKUP_READER_GID must be numeric; set not shared."; return 0 ;; esac
  # "$1"/* leaves the dot-named marker out; it is named on its own.
  if chgrp "$reader_gid" "$backup_root" "$1" "$1"/* "$1/.verified" && chmod 0750 "$backup_root" "$1" && chmod 0640 "$1"/* "$1/.verified"; then
    echo "Backup set $1 readable by group $reader_gid (off-site copy)."
  else
    echo "Could not hand backup set $1 to group $reader_gid; the off-site copy will skip it."
  fi
}

if test "${BACKUP_FUNCTIONS_ONLY:-false}" = "true"; then
  # Only reached when sourced by the tests; "return" ends the sourcing.
  return 0
fi

test -r "${POSTGRES_PASSWORD_FILE:?missing POSTGRES_PASSWORD_FILE}"
PGPASSWORD="$(cat "$POSTGRES_PASSWORD_FILE")"
export PGPASSWORD

today="$(date -u +%Y%m%d)"
# Deploys, rollbacks and the nightly timer pass BACKUP_FORCE=true; only an ad-hoc
# run may reuse today's verified set.
if test "${BACKUP_FORCE:-false}" != "true"; then
  today_backup=""
  for candidate in "$backup_root/$today"T??????Z; do
    test -d "$candidate" || continue
    if verify_backup "$candidate"; then today_backup="$candidate"; fi
  done

  if test -n "$today_backup"; then
    prune_expired_backups
    echo "Backup set created at $today_backup; today's verified backup reused."
    exit 0
  fi
fi

# Apply retention before writing, then make sure the new set fits.
remove_stale_incomplete_sets
prune_expired_backups
guard_disk_space

# The set is written under a name retention and every reader skip, and gets its timestamp name only once complete
# and verified; a failure on the way removes the working directory (trap) instead of leaving a half set behind.
if ! mkdir "$backup_root/.write-probe-$$"; then
  echo "$backup_root cannot be written: no backup was taken." >&2
  exit 1
fi
rmdir "$backup_root/.write-probe-$$"
stamp="$(date -u +%Y%m%dT%H%M%SZ)"
target="$backup_root/$stamp"
staging="$backup_root/.incomplete-$stamp"
while test -e "$target" || ! mkdir "$staging" 2>/dev/null; do
  sleep 1
  stamp="$(date -u +%Y%m%dT%H%M%SZ)"
  target="$backup_root/$stamp"
  staging="$backup_root/.incomplete-$stamp"
done
trap 'rm -rf -- "$staging"' EXIT
pg_dump --format=custom --file="$staging/database.dump"
# The picture archive goes to the store once (incrementally) and is listed in the set's manifest, not packed again. Called
# in a "||" list: errexit is off inside, so nothing in the archive part can end the backup (each step warns instead).
media_listed=0 media_bytes=0
verify_media_store_slice || media_warning "the store check stopped early."
sync_media_archive "$staging/$media_manifest_name" || media_warning "the picture list stopped early."
test -f "$staging/$media_manifest_name" || true > "$staging/$media_manifest_name"
pack_private_volumes "$staging/private-volumes.tar.gz"
printf '{"createdAt":"%s","postgresMajor":18,"filesIncluded":true,"dataProtectionKeysIncluded":true,"mediaArchive":{"manifest":"%s","files":%s,"bytes":%s}}\n' \
  "$stamp" "$media_manifest_name" "$media_listed" "$media_bytes" > "$staging/manifest.json"
# The manifests are covered by the checksums too, so nothing in the set travels unchecked. Names are relative: the
# directory is renamed after this.
(cd "$staging" && sha256sum database.dump private-volumes.tar.gz manifest.json "$media_manifest_name" > SHA256SUMS)
verify_backup "$staging"
# Only a set whose own check passed carries the marker; the off-site copy (BackupSetDirectory) sends no other set.
mark_verified "$staging"
mv -T -- "$staging" "$target"
share_with_reader "$target"
prune_expired_backups
prune_media_store || media_warning "pruning the store stopped early; nothing more was removed."
share_media_store || media_warning "the store could not be shared with the off-site copy."
echo "Backup set created at $target; verified successfully."
