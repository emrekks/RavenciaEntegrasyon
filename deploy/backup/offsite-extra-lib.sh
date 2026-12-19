#!/usr/bin/env bash
# Shared by secrets-escrow.sh and wal-archive.sh (VERITABANI-DAGITIM-8 and -9): host-made files that ride along in every
# off-site copy. Each part is published as <backup volume>/offsite-extra/<part>/ with *.age files, SHA256SUMS and a
# .verified marker written last; the worker's OffsiteBackupCopier puts a verified part into the Drive copy as
# <set>/extra/<part>/ and takes only files that are age-encrypted (BackupSetDirectory); wal-delta is the exception: it never
# rides in a set, the worker's OffsiteWalDeltaCopier sends its files to Drive on their own. Nothing plain is ever written there:
# every file is encrypted on the way in, to the owner's age PUBLIC key; the server cannot decrypt it.
#
# Test hooks: RAVENCIA_EXTRA_BACKUP_ROOT (a directory instead of the Docker volume), RAVENCIA_EXTRA_RECIPIENT (instead of
# the lookup), RAVENCIA_EXTRA_ENCRYPT (a command reading plain stdin and writing ciphertext; default: age in the worker),
# RAVENCIA_WAL_DELTA_SWITCH (on/off/unknown instead of the worker's switch).

extra_reader_gid=1654

if ! declare -p sudo_cmd >/dev/null 2>&1; then
  if (( EUID == 0 )); then sudo_cmd=(); else sudo_cmd=(sudo -n); fi
fi

# The first running container of a compose service, found by its labels and never by name: a second worker copy is named
# marketplacehub-worker-2, and any of them can encrypt. With one copy this is the same container as before.
# sed reads the whole list where head would leave after the first line: under pipefail a docker still writing its second
# line into the closed pipe fails the lookup of a container that is there.
extra_service_container() {
  "${sudo_cmd[@]}" docker ps -q --filter status=running --filter label=com.docker.compose.project=marketplacehub --filter "label=com.docker.compose.service=$1" | sed -n 1p
}

# The 15-minute WAL delta stream's one switch, as the running worker has it: OffsiteBackup__WalDelta__Enabled (compose
# MARKETPLACEHUB_WAL_DELTA_DRIVE, OffsiteWalDeltaWorkerService.IsEnabled). The host half (wal-archive.sh delta, the health
# watch) follows the worker's value, so one setting switches both halves and nothing is set on the host. Read the way .NET
# reads it: only "true" (any case, blanks ignored) is on, and OffsiteBackup__Enabled=false switches every off-site copy off.
# Prints "on", "off", or "unknown" when no worker runs or its environment does not name the switch (a release from before
# it): unknown is never taken for off. Test hook: RAVENCIA_WAL_DELTA_SWITCH (printed as it is).
extra_wal_delta_switch() {
  if [[ -n "${RAVENCIA_WAL_DELTA_SWITCH:-}" ]]; then printf '%s' "$RAVENCIA_WAL_DELTA_SWITCH"; return 0; fi
  local worker environment value offsite
  worker="$(extra_service_container worker)" || worker=""
  if [[ -z "$worker" ]]; then printf unknown; return 0; fi
  environment="$("${sudo_cmd[@]}" docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$worker" 2>/dev/null)" || environment=""
  if ! grep -q '^OffsiteBackup__WalDelta__Enabled=' <<<"$environment"; then printf unknown; return 0; fi
  value="$(sed -n 's/^OffsiteBackup__WalDelta__Enabled=//p' <<<"$environment" | tail -n 1 | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')"
  offsite="$(sed -n 's/^OffsiteBackup__Enabled=//p' <<<"$environment" | tail -n 1 | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')"
  if [[ "$value" == true && "$offsite" != false ]]; then printf on; else printf off; fi
}

# The backup volume's directory on the host.
extra_backup_root() {
  if [[ -n "${RAVENCIA_EXTRA_BACKUP_ROOT:-}" ]]; then printf '%s' "$RAVENCIA_EXTRA_BACKUP_ROOT"; return; fi
  "${sudo_cmd[@]}" docker volume inspect --format '{{.Mountpoint}}' marketplacehub_backup_staging
}

# The owner's age public key: deploy/secrets/backup_age_recipient.txt when present, else the one the panel's Google Drive
# backup uses (iam.tenant_settings "offsite-backup", Sistem Ayarları › Google Drive Yedeği) of the host tenant only: the
# tenant the server was bootstrapped with, while active (OffsiteBackupSettingsService.HostTenantAsync), never whichever
# tenant saved the setting last. Prints nothing when none.
extra_recipient() {
  local secrets_dir="$1" recipient=""
  if [[ -n "${RAVENCIA_EXTRA_RECIPIENT:-}" ]]; then recipient="$RAVENCIA_EXTRA_RECIPIENT"
  elif "${sudo_cmd[@]}" test -s "$secrets_dir/backup_age_recipient.txt"; then
    recipient="$("${sudo_cmd[@]}" head -n 1 "$secrets_dir/backup_age_recipient.txt" | tr -d '[:space:]')"
  else
    local postgres
    postgres="$(extra_service_container postgres)"
    if [[ -n "$postgres" ]]; then
      recipient="$("${sudo_cmd[@]}" docker exec "$postgres" psql -X -U marketplacehub -d marketplacehub -At -c \
        "select s.\"ValueJson\"::jsonb->>'ageRecipient' from iam.bootstrap_state b join iam.tenants t on t.\"Id\" = b.\"TenantId\" join iam.tenant_settings s on s.\"TenantId\" = b.\"TenantId\" and s.\"Key\" = 'offsite-backup' where b.\"Key\" = 'initial-owner' and t.\"Status\" = 'ACTIVE'" 2>/dev/null || true)"
    fi
  fi
  if [[ "$recipient" =~ ^age1[0-9a-z]{58}$ ]]; then printf '%s' "$recipient"; fi
}

# Encrypts stdin to the recipient on stdout. The app image carries age (AgeCommandEncryptor); the running worker does it,
# so the host needs no age install.
extra_encrypt() {
  local recipient="$1" worker
  if [[ -n "${RAVENCIA_EXTRA_ENCRYPT:-}" ]]; then
    "$RAVENCIA_EXTRA_ENCRYPT" "$recipient"
    return
  fi
  worker="$(extra_service_container worker)"
  [[ -n "$worker" ]] || { echo "The worker container is not running; nothing can be encrypted." >&2; return 1; }
  "${sudo_cmd[@]}" docker exec -i "$worker" age --encrypt --recipient "$recipient"
}

# Refuses a file that is not an age-encrypted *.age file: nothing plain ever goes into offsite-extra.
extra_require_age() {
  local file="$1"
  [[ "$file" == *.age ]] || { echo "Refusing to publish ${file##*/}: only age-encrypted files go off the host." >&2; return 1; }
  [[ "$(head -c 22 -- "$file")" == "age-encryption.org/v1" ]] || { echo "Refusing to publish ${file##*/}: it is not age-encrypted." >&2; return 1; }
}

# Publishes a staged part directory (holding only *.age files) as offsite-extra/<part>, replacing the previous one in
# one rename. The worker reads it as group 1654.
extra_publish() {
  local root="$1" part="$2" staged="$3" file
  for file in "$staged"/*; do extra_require_age "$file" || return 1; done
  (cd -- "$staged" && sha256sum -- *.age > SHA256SUMS)
  "${sudo_cmd[@]}" install -d -m 0750 -g "$extra_reader_gid" -- "$root/offsite-extra"
  local target="$root/offsite-extra/$part" incoming="$root/offsite-extra/.$part.incoming-$$"
  "${sudo_cmd[@]}" rm -rf -- "$incoming"
  "${sudo_cmd[@]}" cp -R -- "$staged" "$incoming"
  # The marker goes in last, once every file is complete and readable by the worker.
  date -u +%Y-%m-%dT%H:%M:%SZ | "${sudo_cmd[@]}" tee "$incoming/.verified" >/dev/null
  "${sudo_cmd[@]}" chgrp -R "$extra_reader_gid" -- "$incoming"
  "${sudo_cmd[@]}" chmod 0750 -- "$incoming"
  "${sudo_cmd[@]}" find "$incoming" -type f -exec chmod 0640 {} +
  "${sudo_cmd[@]}" rm -rf -- "$target.old"
  if "${sudo_cmd[@]}" test -e "$target"; then "${sudo_cmd[@]}" mv -- "$target" "$target.old"; fi
  "${sudo_cmd[@]}" mv -- "$incoming" "$target"
  "${sudo_cmd[@]}" rm -rf -- "$target.old"
}

# Adds files to a part that grows (offsite-extra/wal-delta, wal-archive.sh delta) instead of replacing it: the part keeps
# its earlier *.age files, so every run adds one more. The new age files come from <staged>, small state files
# (".last-shipped") from <state>, and the files named after "--" are deleted. The worker's copier must never see a
# half-written part: .verified is removed first and written last, SHA256SUMS lists every *.age file the part holds
# (earlier lines are kept, a file without a line gets one), and a new file appears under its final name only when complete.
#   extra_publish_increment <root> <part> <staged> <state> [-- <file to delete>...]
extra_publish_increment() {
  local root="$1" part="$2" staged="$3" state="$4" file name line hash sums count=0
  shift 4
  [[ "${1:-}" != -- ]] || shift
  for file in "$staged"/*; do
    [[ -e "$file" ]] || continue
    extra_require_age "$file" || return 1
  done
  local dir="$root/offsite-extra/$part"
  "${sudo_cmd[@]}" install -d -m 0750 -g "$extra_reader_gid" -- "$root/offsite-extra"
  "${sudo_cmd[@]}" install -d -m 0750 -g "$extra_reader_gid" -- "$dir"
  "${sudo_cmd[@]}" rm -f -- "$dir/.verified"
  # Leftovers of an earlier run that died half-way ("<file>.incoming").
  "${sudo_cmd[@]}" find "$dir" -mindepth 1 -maxdepth 1 -name '.*.incoming' -delete
  for name in "$@"; do "${sudo_cmd[@]}" rm -f -- "$dir/$name"; done
  for file in "$staged"/*; do
    [[ -e "$file" ]] || continue
    name="${file##*/}"
    "${sudo_cmd[@]}" cp -- "$file" "$dir/.$name.incoming"
    "${sudo_cmd[@]}" chgrp "$extra_reader_gid" -- "$dir/.$name.incoming"
    "${sudo_cmd[@]}" chmod 0640 -- "$dir/.$name.incoming"
    "${sudo_cmd[@]}" mv -- "$dir/.$name.incoming" "$dir/$name"
  done
  sums="$(mktemp)"
  declare -A known=()
  while IFS= read -r line; do
    name="${line:66}"
    if (( ${#line} > 66 )) && "${sudo_cmd[@]}" test -f "$dir/$name"; then known["$name"]="$line"; fi
  done < <("${sudo_cmd[@]}" cat -- "$dir/SHA256SUMS" 2>/dev/null || true)
  while IFS= read -r name; do
    [[ -n "$name" ]] || continue
    if [[ -z "${known[$name]:-}" ]]; then
      hash="$("${sudo_cmd[@]}" sha256sum -- "$dir/$name" | cut -d ' ' -f 1)"
      known["$name"]="$hash  $name"
    fi
    printf '%s\n' "${known[$name]}" >> "$sums"
    count=$((count + 1))
  done < <("${sudo_cmd[@]}" find "$dir" -mindepth 1 -maxdepth 1 -type f -name '*.age' -printf '%f\n' | sort)
  if (( count == 0 )); then
    "${sudo_cmd[@]}" rm -f -- "$dir/SHA256SUMS"
    rm -f -- "$sums"
    return 0
  fi
  "${sudo_cmd[@]}" install -m 0640 -g "$extra_reader_gid" -- "$sums" "$dir/.SHA256SUMS.incoming"
  "${sudo_cmd[@]}" mv -- "$dir/.SHA256SUMS.incoming" "$dir/SHA256SUMS"
  rm -f -- "$sums"
  for file in "$state"/.[!.]*; do
    [[ -e "$file" ]] || continue
    name="${file##*/}"
    "${sudo_cmd[@]}" install -m 0640 -g "$extra_reader_gid" -- "$file" "$dir/$name.incoming"
    "${sudo_cmd[@]}" mv -- "$dir/$name.incoming" "$dir/$name"
  done
  # The marker goes in last, once every file is complete and readable by the worker.
  date -u +%Y-%m-%dT%H:%M:%SZ | "${sudo_cmd[@]}" tee "$dir/.verified" >/dev/null
}
