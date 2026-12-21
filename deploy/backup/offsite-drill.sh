#!/usr/bin/env bash
# Drill for the encrypted Google Drive copy of the backups (scan report E-1). The worker uploads each copy with the owner's
# Google authorization, which lives encrypted in the database and is usable only by the app; the copy is encrypted to the
# owner's age PUBLIC key and the PRIVATE key is never on this server. So the drill has two halves:
#
#   offsite-drill.sh record
#       Scheduled, part of the monthly restore drill (monthly-restore-drill.sh), needs no key. Reads the upload record the
#       worker keeps (iam.tenant_settings "offsite-backup-state" of the host tenant, read-only) and fails unless the Drive
#       copy is switched on, its last upload is recent, nothing is failing, the authorization is valid, and the set it
#       sent still exists here and passes its checksums. It does NOT download or decrypt the copy and says so.
#
#   offsite-drill.sh restore COPY.tar.age AGE_IDENTITY_FILE
#       The owner's monthly manual step (docs/RUNBOOK-GERI-ALMA.md, "Drive kopyası tatbikatı"), on the server or on any
#       machine with Docker and this repository. COPY.tar.age is the newest copy downloaded from Drive; the identity file
#       holds the owner's age private key for this run only (put it on tmpfs, e.g. /dev/shm, and delete it afterwards: the
#       script only reads it, through a read-only bind mount, and never copies or stores it). Checks the age header and,
#       where the record is readable, the size and MD5 the worker recorded; decrypts inside the application image, checks
#       the archive's paths, unpacks it, verifies SHA256SUMS, compares them with this server's copy of the same set when
#       it still exists, and restores the set into throw-away containers with deploy/backup/restore-drill.sh (schemas,
#       migrations, API and Worker health). Everything it made (the decrypted files, the temporary volume, the drill's
#       containers) is removed on every path.
#
#   offsite-drill.sh pitr COPY.tar.age WAL_DELTA_DIR AGE_IDENTITY_FILE [TIME|latest]
#       The off-site WAL drill (OPS-004, docs/RUNBOOK-GERI-ALMA.md section 9a "Sunucu dışı WAL tatbikatı"): what a lost host
#       leaves on Google Drive, replayed. COPY.tar.age is the newest set copy from Drive (it carries extra/wal/wal-archive.tar.age:
#       the newest base backup and, since 21 Dec 2026, only the WAL that base backup needs to be consistent (wal-archive.sh ship trims the rest; before that the WAL up to 20:45 UTC too); that file itself is taken too), WAL_DELTA_DIR the
#       Drive folder "wal-delta" downloaded (the 15-minute deltas; other files in it are ignored). Every file is decrypted with
#       the owner's key as in restore, every archive's paths are checked, the deltas are laid over the archive (a segment two
#       files hold must be the same bytes; deltas that end before the base backup are not needed and skipped), the chain from
#       the base backup's first segment must have no gap, and the result is replayed into throw-away containers with
#       restore-drill-pitr.sh: to TIME, or ("latest", the default) as far as the WAL goes. The last replayed transaction it
#       prints is the recovery point a host loss at the moment of the download would have kept. The decrypted files and the
#       throw-away volumes are removed on every path.
#
# Exit 0 only when every check passed; any failure exits non-zero (the restore-drill unit's OnFailure alert fires).
# Test hooks: RAVENCIA_OFFSITE_DRILL_RECORD (a record line instead of the database query), RAVENCIA_OFFSITE_DRILL_NOW
# (epoch seconds), RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT (a directory instead of the backup volume),
# RAVENCIA_OFFSITE_DRILL_APP_IMAGE, RAVENCIA_OFFSITE_DRILL_RESTORE (the restore script to run), RAVENCIA_OFFSITE_DRILL_AGE (an
# age command run here instead of the application image's) and RAVENCIA_OFFSITE_DRILL_PITR (the point-in-time script to run).
set -Eeuo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
backup_volume="marketplacehub_backup_staging"
postgres_image="postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328"
# One upload a night (21:00 UTC = 00:00 Istanbul since 18 Dec 2026): last night's copy is at most ~25 hours old here, so 36
# hours means the last nightly copy was missed (a day without an off-site copy). Kept apart from the healthwatch limit (26 h).
max_age_hours="${RAVENCIA_OFFSITE_MAX_AGE_HOURS:-36}"
set_pattern='^[0-9]{8}T[0-9]{6}Z$'
# Failed runs in a row before the record check fails: the same number at which the app alerts the owner
# (OffsiteBackupRules.AlertAfterFailures in src/MarketplaceHub.Application/OffsiteBackupContracts.cs; this copy has no
# source tree, so tests/ops/test-offsite-drill.sh checks the two stay equal). One failed run is retried within minutes.
alert_after_failures=3

usage() {
  echo "usage: offsite-drill.sh record" >&2
  echo "       offsite-drill.sh restore COPY.tar.age AGE_IDENTITY_FILE" >&2
  echo "       offsite-drill.sh pitr COPY.tar.age WAL_DELTA_DIR AGE_IDENTITY_FILE [TIME|latest]" >&2
  exit 2
}

compose_container() {
  docker ps -q --filter label=com.docker.compose.project=marketplacehub --filter "label=com.docker.compose.service=$1" | sed -n 1p
}

# One line: enabled|lastSuccessEpoch|lastSet|lastSize|lastMd5|consecutiveFailures|authInvalidAt|remoteCopies|nowEpoch
# for the host tenant (the one the worker copies for). Read-only session; prints nothing when it cannot be read.
read_record() {
  local postgres_container
  if [[ -n "${RAVENCIA_OFFSITE_DRILL_RECORD:-}" ]]; then
    printf '%s\n' "$RAVENCIA_OFFSITE_DRILL_RECORD"
    return 0
  fi
  postgres_container="$(compose_container postgres)"
  if [[ -z "$postgres_container" ]]; then
    return 0
  fi
  docker exec -e PGOPTIONS='-c default_transaction_read_only=on' "$postgres_container" \
    psql -X -q -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -Atc "
      SELECT concat(coalesce(c.\"ValueJson\"::jsonb ->> 'enabled', 'false'), '|',
        coalesce(floor(extract(epoch FROM (st.\"ValueJson\"::jsonb ->> 'lastSuccessAt')::timestamptz))::bigint::text, ''), '|',
        coalesce(st.\"ValueJson\"::jsonb ->> 'lastSet', ''), '|', coalesce(st.\"ValueJson\"::jsonb ->> 'lastSize', ''), '|',
        coalesce(st.\"ValueJson\"::jsonb ->> 'lastMd5', ''), '|', coalesce(st.\"ValueJson\"::jsonb ->> 'consecutiveFailures', '0'), '|',
        coalesce(st.\"ValueJson\"::jsonb ->> 'authInvalidAt', ''), '|', coalesce(st.\"ValueJson\"::jsonb ->> 'remoteCopies', ''), '|',
        floor(extract(epoch FROM now()))::bigint)
      FROM iam.bootstrap_state b
      JOIN iam.tenants t ON t.\"Id\" = b.\"TenantId\" AND t.\"Status\" = 'ACTIVE'
      LEFT JOIN iam.tenant_settings c ON c.\"TenantId\" = b.\"TenantId\" AND c.\"Key\" = 'offsite-backup'
      LEFT JOIN iam.tenant_settings st ON st.\"TenantId\" = b.\"TenantId\" AND st.\"Key\" = 'offsite-backup-state'
      WHERE b.\"Key\" = 'initial-owner';" 2>/dev/null || true
}

backup_root() {
  if [[ -n "${RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT:-}" ]]; then
    printf '%s\n' "$RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT"
    return 0
  fi
  docker volume inspect --format '{{.Mountpoint}}' "$backup_volume" 2>/dev/null || true
}

run_record() {
  local record enabled success_epoch last_set last_size last_md5 failures auth_invalid copies now_epoch root age_seconds
  record="$(read_record | head -n 1)"
  [[ -n "$record" ]] || { echo "Off-site record check FAILED: the Drive copy's upload record could not be read (database or host tenant missing)." >&2; exit 1; }
  IFS='|' read -r enabled success_epoch last_set last_size last_md5 failures auth_invalid copies now_epoch <<<"$record"
  now_epoch="${RAVENCIA_OFFSITE_DRILL_NOW:-$now_epoch}"
  if [[ "$enabled" != true ]]; then
    echo "Off-site record check FAILED: the Google Drive copy is switched off (Sistem Ayarları › Google Drive Yedeği); no off-site copy is being made." >&2
    exit 1
  fi
  if [[ -n "$auth_invalid" ]]; then
    echo "Off-site record check FAILED: the Google authorization is invalid since $auth_invalid; reconnect it in the panel." >&2
    exit 1
  fi
  if [[ ! "$failures" =~ ^[0-9]+$ ]] || (( failures >= alert_after_failures )); then
    echo "Off-site record check FAILED: the last $failures Drive copy runs failed (see the panel's Google Drive Yedeği card)." >&2
    exit 1
  fi
  if [[ ! "$success_epoch" =~ ^[0-9]+$ || ! "$now_epoch" =~ ^[0-9]+$ ]]; then
    echo "Off-site record check FAILED: no successful Drive copy is recorded." >&2
    exit 1
  fi
  age_seconds=$(( now_epoch - success_epoch ))
  if (( age_seconds > max_age_hours * 3600 )); then
    echo "Off-site record check FAILED: the last successful Drive copy is $(( age_seconds / 3600 )) hours old (limit ${max_age_hours})." >&2
    exit 1
  fi
  if [[ ! "$last_set" =~ $set_pattern ]]; then
    echo "Off-site record check FAILED: the recorded set name '$last_set' is not a backup set." >&2
    exit 1
  fi
  if [[ ! "$last_size" =~ ^[1-9][0-9]*$ || ! "$last_md5" =~ ^[0-9a-f]{32}$ ]]; then
    echo "Off-site record check FAILED: the record of $last_set has no size or MD5 from Drive (size '$last_size')." >&2
    exit 1
  fi
  root="$(backup_root)"
  if [[ -z "$root" || ! -d "$root/$last_set" ]]; then
    echo "Off-site record check FAILED: the set the last copy holds ($last_set) is not in the local backup volume." >&2
    exit 1
  fi
  if ! (cd "$root/$last_set" && sha256sum --check --quiet SHA256SUMS >/dev/null 2>&1); then
    echo "Off-site record check FAILED: the local files of $last_set no longer match their SHA256SUMS." >&2
    exit 1
  fi
  printf 'Off-site record check passed: set=%s sizeBytes=%s md5=%s copiedHoursAgo=%s driveCopies=%s localChecksums=ok. NOT tested: download from Drive and decryption (this host has neither the Google authorization nor the age private key); the owner runs "offsite-drill.sh restore" monthly (docs/RUNBOOK-GERI-ALMA.md).\n' \
    "$last_set" "$last_size" "$last_md5" "$(( age_seconds / 3600 ))" "${copies:-?}"
}

work_dir=""
drill_volume=""
cleanup() {
  if [[ -n "$drill_volume" ]]; then docker volume rm -f "$drill_volume" >/dev/null 2>&1 || true; fi
  if [[ -n "$work_dir" ]]; then rm -rf -- "$work_dir"; fi
}

run_restore() {
  local copy="$1" identity="$2" copy_name set_name header record last_set last_size last_md5
  local size md5 app_image api_container root member restore_script file
  [[ -s "$copy" ]] || { echo "Copy file '$copy' is missing or empty." >&2; exit 1; }
  [[ -s "$identity" ]] || { echo "Age identity file '$identity' is missing or empty." >&2; exit 1; }
  if ! grep -q '^AGE-SECRET-KEY-' "$identity"; then
    echo "Age identity file holds no age private key (AGE-SECRET-KEY-...)." >&2
    exit 1
  fi
  copy="$(cd -- "$(dirname -- "$copy")" && pwd -P)/${copy##*/}"
  identity="$(cd -- "$(dirname -- "$identity")" && pwd -P)/${identity##*/}"
  copy_name="${copy##*/}"
  set_name="${copy_name%.tar.age}"
  [[ "$copy_name" == "$set_name.tar.age" && "$set_name" =~ $set_pattern ]] \
    || { echo "Copy file must be named <set>.tar.age as on Drive (e.g. 20261125T213011Z.tar.age), got '$copy_name'." >&2; exit 1; }

  header="$(head -c 22 -- "$copy")"
  [[ "$header" == "age-encryption.org/v1" ]] || { echo "$copy_name is not an age file (first line '$header')." >&2; exit 1; }
  echo "Off-site restore drill: $copy_name has an age v1 header."

  size="$(stat -c %s -- "$copy")"
  md5="$(md5sum -- "$copy" | cut -d' ' -f1)"
  record="$(read_record | head -n 1)"
  if [[ -n "$record" ]]; then
    IFS='|' read -r _ _ last_set last_size last_md5 _ _ _ _ <<<"$record"
    if [[ "$last_set" == "$set_name" ]]; then
      if [[ "$last_size" != "$size" || "$last_md5" != "$md5" ]]; then
        echo "$copy_name does not match the worker's upload record (size $size, md5 $md5; recorded $last_size, $last_md5)." >&2
        exit 1
      fi
      echo "Off-site restore drill: size and MD5 match the worker's upload record ($size bytes)."
    else
      echo "Off-site restore drill: the record names set ${last_set:-none}, not $set_name; size and MD5 not compared."
    fi
  else
    echo "Off-site restore drill: no upload record readable here; size and MD5 not compared."
  fi

  if [[ -n "${RAVENCIA_OFFSITE_DRILL_APP_IMAGE:-}" ]]; then
    app_image="$RAVENCIA_OFFSITE_DRILL_APP_IMAGE"
  else
    api_container="$(compose_container api)"
    [[ -n "$api_container" ]] || { echo "The API container is not running; its image (which carries age) decrypts the copy. Set RAVENCIA_OFFSITE_DRILL_APP_IMAGE elsewhere." >&2; exit 1; }
    app_image="$(docker inspect --format '{{.Image}}' "$api_container")"
  fi

  trap cleanup EXIT
  trap 'exit 143' TERM INT
  umask 077
  work_dir="$(mktemp -d)"
  mkdir -p "$work_dir/extract"
  # The private key reaches only this container, read-only and without a network; it is never copied.
  docker run --rm -i --network none --user 0:0 --entrypoint age -v "$identity:/run/age-identity:ro" "$app_image" \
    --decrypt --identity /run/age-identity < "$copy" > "$work_dir/set.tar" \
    || { echo "Decrypting $copy_name failed: wrong key or a damaged copy." >&2; exit 1; }
  [[ -s "$work_dir/set.tar" ]] || { echo "Decrypting $copy_name produced nothing." >&2; exit 1; }
  echo "Off-site restore drill: decrypted."

  # Only regular files and directories ("-" and "d" in the listing): no symlink, hard link, device or FIFO.
  if ! tar -tvf "$work_dir/set.tar" > "$work_dir/types"; then
    echo "The decrypted archive is not a readable tar." >&2
    exit 1
  fi
  if grep -qv '^[-d]' "$work_dir/types"; then
    echo "The archive holds a member that is not a regular file or directory: '$(grep -v '^[-d]' "$work_dir/types" | head -n 1)'." >&2
    exit 1
  fi
  # Every member must sit under "<set>/": no absolute path, no "..".
  tar -tf "$work_dir/set.tar" > "$work_dir/members" || { echo "The decrypted archive is not a readable tar." >&2; exit 1; }
  while IFS= read -r member; do
    if [[ "$member" != "$set_name/"* || "$member" == *..* ]]; then
      echo "The archive holds an unexpected path: '$member'." >&2
      exit 1
    fi
  done < "$work_dir/members"
  tar --no-same-owner -xf "$work_dir/set.tar" -C "$work_dir/extract"
  rm -f -- "$work_dir/set.tar"
  for file in manifest.json database.dump private-volumes.tar.gz SHA256SUMS; do
    [[ -s "$work_dir/extract/$set_name/$file" ]] || { echo "The copy of $set_name has no $file." >&2; exit 1; }
  done
  # A copy sent by a worker from before the picture archive (the minutes of the deploy that brought it, with the archive
  # switched off) has the set's SHA256SUMS, which lists media-archive.manifest, without that file. Only such a set, whose
  # manifest.json says its picture list is empty ("files":0), is accepted: everything else is checked and the missing list
  # is said. A set that lists pictures and comes without its list fails as before.
  sums_file="$work_dir/extract/$set_name/SHA256SUMS"
  if grep -Eq '^[0-9a-f]{64} [ *]media-archive\.manifest$' "$sums_file" && [[ ! -e "$work_dir/extract/$set_name/media-archive.manifest" ]] \
    && grep -Eq '"mediaArchive":\{[^}]*"files":0[,}]' "$work_dir/extract/$set_name/manifest.json"; then
    grep -Ev '^[0-9a-f]{64} [ *]media-archive\.manifest$' "$sums_file" > "$work_dir/sums-without-picture-list"
    sums_file="$work_dir/sums-without-picture-list"
    echo "Off-site restore drill: this copy was sent without the set's picture list (a worker from before the picture archive); its other files are checked."
  fi
  (cd "$work_dir/extract/$set_name" && sha256sum --check --quiet "$sums_file") \
    || { echo "The files in the copy of $set_name do not match its SHA256SUMS." >&2; exit 1; }
  echo "Off-site restore drill: unpacked, SHA256SUMS verified."

  root="$(backup_root)"
  if [[ -n "$root" && -s "$root/$set_name/SHA256SUMS" ]]; then
    cmp -s "$root/$set_name/SHA256SUMS" "$work_dir/extract/$set_name/SHA256SUMS" \
      || { echo "The copy's SHA256SUMS differ from this server's set $set_name." >&2; exit 1; }
    echo "Off-site restore drill: the copy holds exactly this server's set $set_name (SHA256SUMS identical)."
  else
    echo "Off-site restore drill: this machine has no local set $set_name to compare with; the restore below decides."
  fi

  drill_volume="marketplacehub_offsite_drill_$(printf '%s' "$set_name" | tr '[:upper:]' '[:lower:]')"
  if docker volume inspect "$drill_volume" >/dev/null 2>&1; then
    drill_volume=""
    echo "Volume marketplacehub_offsite_drill_* for $set_name already exists; another drill may be running." >&2
    exit 1
  fi
  docker volume create "$drill_volume" >/dev/null
  # The postgres image restore-drill.sh uses also copies the set into the throw-away volume.
  docker run --rm --network none -v "$work_dir/extract:/source:ro" -v "$drill_volume:/backup" "$postgres_image" \
    cp -R "/source/$set_name" /backup/
  rm -rf -- "$work_dir/extract"

  restore_script="${RAVENCIA_OFFSITE_DRILL_RESTORE:-$script_dir/restore-drill.sh}"
  bash "$restore_script" "$set_name" "$app_image" "$repository_root/deploy/secrets" "$drill_volume"
  echo "Off-site restore drill passed: set=$set_name sizeBytes=$size md5=$md5 decrypted=yes checksums=ok restore=ok."
}

# --- pitr: the WAL a lost host leaves on Drive, replayed ----------------------------------------------------------------

delta_name_pattern='^([0-9]{8}T[0-9]{6}Z)-([0-9A-F]{24})-([0-9A-F]{24})\.tar\.age$'
# The WAL file names the archive and the deltas hold: segments, timeline history files, and what PostgreSQL archives beside
# them (a backup history file, a partial segment after a promotion).
wal_name_pattern='([0-9A-F]{24}(\.partial|\.[0-9A-F]{8}\.backup)?|[0-9A-F]{8}\.history)\.gz'
identity=""
app_image=""

# The decryption of file $1 on stdout, with the owner's key: inside the application image, without a network and with the key
# mounted read-only (as restore does), or with RAVENCIA_OFFSITE_DRILL_AGE.
decrypt_stream() {
  if [[ -n "${RAVENCIA_OFFSITE_DRILL_AGE:-}" ]]; then
    "$RAVENCIA_OFFSITE_DRILL_AGE" --decrypt --identity "$identity" < "$1"
  else
    docker run --rm -i --network none --user 0:0 --entrypoint age -v "$identity:/run/age-identity:ro" "$app_image" \
      --decrypt --identity /run/age-identity < "$1"
  fi
}

require_age() {
  [[ "$(head -c 22 -- "$1")" == "age-encryption.org/v1" ]] || { echo "${1##*/} is not an age file." >&2; return 1; }
}

# A decrypted tar ($1, named $3 in messages) holds only regular files and directories (no link, device or FIFO), and every
# member matches the extended regular expression $2 without "..".
check_tar() {
  local tar_file="$1" pattern="$2" label="$3" member
  tar -tvf "$tar_file" > "$work_dir/types" 2>/dev/null || { echo "$label is not a readable tar." >&2; return 1; }
  if grep -qv '^[-d]' "$work_dir/types"; then
    echo "$label holds a member that is not a regular file or directory: '$(grep -v '^[-d]' "$work_dir/types" | head -n 1)'." >&2
    return 1
  fi
  tar -tf "$tar_file" > "$work_dir/members" || { echo "$label is not a readable tar." >&2; return 1; }
  while IFS= read -r member; do
    if [[ ! "$member" =~ $pattern || "$member" == *..* ]]; then
      echo "$label holds an unexpected path: '$member'." >&2
      return 1
    fi
  done < "$work_dir/members"
}

# The WAL segment after $1 (16 MB segments, PostgreSQL's default and this server's: 256 to a log file).
next_segment() {
  local log=$((16#${1:8:8})) seg=$((16#${1:16:8}))
  if (( seg == 255 )); then log=$((log + 1)); seg=0; else seg=$((seg + 1)); fi
  printf '%s%08X%08X' "${1:0:8}" "$log" "$seg"
}

run_pitr() {
  local copy="$1" delta_dir="$2" target="${4:-latest}" copy_name set_name="" archive_file member api_container
  local bases base_stamp start name made first last file used=0 skipped=0 added=0 same=0 ignored newest=""
  local seg expected last_seg="" gap="" later=0 other=0 pitr_script line
  identity="$3"
  [[ -s "$copy" ]] || { echo "Copy file '$copy' is missing or empty." >&2; exit 1; }
  [[ -d "$delta_dir" ]] || { echo "WAL delta folder '$delta_dir' does not exist (the Drive folder wal-delta, downloaded and unpacked)." >&2; exit 1; }
  [[ -s "$identity" ]] || { echo "Age identity file '$identity' is missing or empty." >&2; exit 1; }
  grep -q '^AGE-SECRET-KEY-' "$identity" || { echo "Age identity file holds no age private key (AGE-SECRET-KEY-...)." >&2; exit 1; }
  if [[ "$target" != latest ]] && ! date -u -d "$target" +%s >/dev/null 2>&1; then
    echo "Not a time: $target (a time with its offset, e.g. '2026-12-19 14:37:00+03', or latest)." >&2
    exit 2
  fi
  copy="$(cd -- "$(dirname -- "$copy")" && pwd -P)/${copy##*/}"
  identity="$(cd -- "$(dirname -- "$identity")" && pwd -P)/${identity##*/}"
  delta_dir="$(cd -- "$delta_dir" && pwd -P)"
  copy_name="${copy##*/}"
  if [[ "$copy_name" =~ ^([0-9]{8}T[0-9]{6}Z)\.tar\.age$ ]]; then
    set_name="${BASH_REMATCH[1]}"
  elif [[ "$copy_name" != wal-archive.tar.age ]]; then
    echo "The copy must be a set copy named <set>.tar.age as on Drive (e.g. 20261219T203011Z.tar.age) or the wal-archive.tar.age taken out of one, got '$copy_name'." >&2
    exit 1
  fi
  require_age "$copy" || exit 1
  if [[ -z "${RAVENCIA_OFFSITE_DRILL_AGE:-}" ]]; then
    if [[ -n "${RAVENCIA_OFFSITE_DRILL_APP_IMAGE:-}" ]]; then
      app_image="$RAVENCIA_OFFSITE_DRILL_APP_IMAGE"
    else
      api_container="$(compose_container api)"
      [[ -n "$api_container" ]] || { echo "The API container is not running; its image (which carries age) decrypts the files. Set RAVENCIA_OFFSITE_DRILL_APP_IMAGE elsewhere." >&2; exit 1; }
      app_image="$(docker inspect --format '{{.Image}}' "$api_container")"
    fi
  fi

  trap cleanup EXIT
  trap 'exit 143' TERM INT
  umask 077
  work_dir="$(mktemp -d)"
  mkdir -p "$work_dir/archive" "$work_dir/pick"
  archive_file="$copy"
  if [[ -n "$set_name" ]]; then
    # Only the WAL archive is taken out of the set copy, straight from the decrypted stream: the set's database never lands here.
    member="$set_name/extra/wal/wal-archive.tar.age"
    # A failed decryption is told apart from a copy without the member (tar would only say "Not found" for an empty stream).
    if ! { decrypt_stream "$copy" || echo failed > "$work_dir/decrypt-failed"; } \
      | tar --no-same-owner -xf - -C "$work_dir/pick" -- "$member" 2>"$work_dir/tar-error" || [[ -e "$work_dir/decrypt-failed" ]]; then
      if [[ -e "$work_dir/decrypt-failed" ]]; then
        echo "Decrypting $copy_name failed: wrong key or a damaged copy." >&2
      elif grep -q 'Not found in archive' "$work_dir/tar-error"; then
        echo "The set copy $copy_name carries no WAL archive ($member): a copy sent before the WAL archive rode along, or the ship before it failed (ravencia-wal-ship)." >&2
      else
        echo "Decrypting $copy_name or taking the WAL archive out of it failed: wrong key or a damaged copy ($(head -n 1 "$work_dir/tar-error"))." >&2
      fi
      exit 1
    fi
    archive_file="$work_dir/pick/$member"
    [[ -f "$archive_file" && ! -L "$archive_file" ]] || { echo "The WAL archive in $copy_name is not a regular file." >&2; exit 1; }
    require_age "$archive_file" || exit 1
    echo "Off-site PITR drill: the WAL archive taken out of the set copy $copy_name."
  fi
  decrypt_stream "$archive_file" > "$work_dir/wal-archive.tar" || { echo "Decrypting the WAL archive failed: wrong key or a damaged file." >&2; exit 1; }
  rm -rf -- "$work_dir/pick"
  check_tar "$work_dir/wal-archive.tar" "^(base/|base/[0-9]{8}T[0-9]{6}Z/([A-Za-z0-9._-]+)?|wal/|wal/$wal_name_pattern)\$" "The WAL archive" || exit 1
  tar --no-same-owner -xf "$work_dir/wal-archive.tar" -C "$work_dir/archive"
  rm -f -- "$work_dir/wal-archive.tar"
  mapfile -t bases < <(find "$work_dir/archive/base" -mindepth 1 -maxdepth 1 -type d -printf '%f\n' 2>/dev/null | sort)
  (( ${#bases[@]} == 1 )) || { echo "The WAL archive must hold exactly one base backup; it holds ${#bases[@]}." >&2; exit 1; }
  base_stamp="${bases[0]}"
  [[ -s "$work_dir/archive/base/$base_stamp/base.tar.gz" ]] || { echo "The base backup $base_stamp has no base.tar.gz." >&2; exit 1; }
  start="$(tar -xzOf "$work_dir/archive/base/$base_stamp/base.tar.gz" backup_label 2>/dev/null | sed -n 's/^START WAL LOCATION: .* (file \([0-9A-F]\{24\}\))$/\1/p')" || start=""
  [[ "$start" =~ ^[0-9A-F]{24}$ ]] || { echo "No START WAL LOCATION in the base backup $base_stamp." >&2; exit 1; }
  mkdir -p "$work_dir/archive/wal"
  echo "Off-site PITR drill: base backup $base_stamp (WAL from $start), $(find "$work_dir/archive/wal" -maxdepth 1 -type f | wc -l | tr -d ' ') WAL file(s) in the archive."

  # The deltas, in name (time) order, laid over the archive. One that ends before the base backup's first segment belongs to an
  # older base backup's chain (Drive keeps it until a newer set copy is there) and is not needed.
  ignored="$(find "$delta_dir" -mindepth 1 -maxdepth 1 -type f -printf '%f\n' | grep -cvE "$delta_name_pattern" || true)"
  [[ "$ignored" != 0 ]] || ignored=""
  while IFS= read -r name; do
    [[ "$name" =~ $delta_name_pattern ]] || continue
    made="${BASH_REMATCH[1]}"
    first="${BASH_REMATCH[2]}"
    last="${BASH_REMATCH[3]}"
    if [[ "$last" < "$start" ]]; then skipped=$((skipped + 1)); continue; fi
    [[ ! "$first" > "$last" ]] || { echo "Delta $name names its segments in the wrong order." >&2; exit 1; }
    require_age "$delta_dir/$name" || exit 1
    decrypt_stream "$delta_dir/$name" > "$work_dir/delta.tar" || { echo "Decrypting delta $name failed: wrong key or a damaged file." >&2; exit 1; }
    check_tar "$work_dir/delta.tar" "^(wal/|wal/$wal_name_pattern)\$" "Delta $name" || exit 1
    rm -rf -- "$work_dir/delta"
    mkdir "$work_dir/delta"
    tar --no-same-owner -xf "$work_dir/delta.tar" -C "$work_dir/delta"
    rm -f -- "$work_dir/delta.tar"
    if [[ ! -f "$work_dir/delta/wal/$first.gz" || ! -f "$work_dir/delta/wal/$last.gz" ]]; then
      echo "Delta $name does not hold the segments its name gives ($first, $last)." >&2
      exit 1
    fi
    for file in "$work_dir/delta/wal/"*; do
      [[ -e "$file" ]] || continue
      if [[ -e "$work_dir/archive/wal/${file##*/}" ]]; then
        cmp -s -- "$file" "$work_dir/archive/wal/${file##*/}" \
          || { echo "${file##*/} differs between delta $name and the archive or an earlier delta: two different files under one name." >&2; exit 1; }
        same=$((same + 1))
      else
        mv -- "$file" "$work_dir/archive/wal/"
        added=$((added + 1))
      fi
    done
    used=$((used + 1))
    newest="$made"
  done < <(find "$delta_dir" -mindepth 1 -maxdepth 1 -type f -printf '%f\n' | sort)
  rm -rf -- "$work_dir/delta"
  echo "Off-site PITR drill: $used delta(s) laid over the archive ($added WAL file(s) added, $same already there), $skipped older delta(s) not needed${ignored:+, $ignored other file(s) in the folder ignored}."
  if (( used == 0 )); then
    echo "Off-site PITR drill: no delta after the base backup; recovery ends with the WAL the set copy carries, which since 21 Dec 2026 is only the base backup's own WAL (its stop point). Without the Drive folder wal-delta there is no point-in-time recovery beyond the base backup."
  fi

  # The chain from the base backup's first segment on its timeline must have no hole: recovery would stop quietly at the first
  # missing segment, and everything after it would be lost without a word.
  expected="$start"
  while IFS= read -r seg; do
    if [[ "${seg:0:8}" != "${start:0:8}" ]]; then other=$((other + 1)); continue; fi
    if [[ "$seg" < "$start" ]]; then continue; fi
    if [[ -n "$gap" ]]; then later=$((later + 1)); continue; fi
    if [[ "$seg" == "$expected" ]]; then
      last_seg="$seg"
      expected="$(next_segment "$seg")"
    else
      gap="$expected"
      later=1
    fi
  done < <(find "$work_dir/archive/wal" -maxdepth 1 -type f -name '*.gz' -printf '%f\n' | sed -n 's/^\([0-9A-F]\{24\}\)\.gz$/\1/p' | sort)
  [[ -n "$last_seg" ]] || { echo "Off-site PITR drill FAILED: the first WAL segment the base backup needs ($start) is in neither the WAL archive nor a delta." >&2; exit 1; }
  if [[ -n "$gap" ]]; then
    echo "Off-site PITR drill FAILED: WAL gap, segment $gap is missing after $last_seg, so $later later segment(s) cannot be replayed. The set copy carries only the base backup and its own WAL; everything after it comes from the Drive folder wal-delta: download EVERY file of it (and the newest set copy) and run again." >&2
    exit 1
  fi
  echo "Off-site PITR drill: WAL chain $start..$last_seg has no gap$( (( other == 0 )) || printf ' (%s segment(s) of another timeline: PostgreSQL follows its history file)' "$other")."

  # Into a throw-away volume owned by the database user, for restore-drill-pitr.sh; the decrypted files leave this machine's disk.
  drill_volume="marketplacehub_offsite_pitr_$(date -u +%Y%m%dt%H%M%S)"
  if docker volume inspect "$drill_volume" >/dev/null 2>&1; then
    drill_volume=""
    echo "A volume marketplacehub_offsite_pitr_* of this second already exists; another drill may be running." >&2
    exit 1
  fi
  docker volume create "$drill_volume" >/dev/null
  docker run --rm --network none -v "$work_dir/archive:/source:ro" -v "$drill_volume:/wal-archive" "$postgres_image" \
    sh -ceu 'cp -R /source/. /wal-archive/ && chown -R postgres:postgres /wal-archive && chmod -R go-rwx /wal-archive'
  rm -rf -- "$work_dir/archive"

  pitr_script="${RAVENCIA_OFFSITE_DRILL_PITR:-$script_dir/restore-drill-pitr.sh}"
  RAVENCIA_WAL_ARCHIVE_VOLUME="$drill_volume" bash "$pitr_script" "$target" | tee "$work_dir/pitr.log" \
    || { echo "Off-site PITR drill FAILED: the replay did not pass (see above)." >&2; exit 1; }
  line="$(grep '^PITR drill passed:' "$work_dir/pitr.log" | tail -n 1 || true)"
  [[ -n "$line" ]] || { echo "Off-site PITR drill FAILED: the replay printed no result line." >&2; exit 1; }
  echo "Off-site PITR drill passed: copy=$copy_name deltas=$used walFrom=$start walTo=$last_seg newestDelta=${newest:-none} ${line#PITR drill passed: }"
}

case "${1:-}" in
  record)
    [[ $# -eq 1 ]] || usage
    run_record
    ;;
  restore)
    [[ $# -eq 3 ]] || usage
    run_restore "$2" "$3"
    ;;
  pitr)
    [[ $# -eq 4 || $# -eq 5 ]] || usage
    run_pitr "$2" "$3" "$4" "${5:-latest}"
    ;;
  *)
    usage
    ;;
esac
