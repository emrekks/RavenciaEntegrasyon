#!/usr/bin/env bash
# deploy/backup/offsite-drill.sh: the scheduled record check and the owner's restore drill of a Drive copy, with a stub
# docker (no Docker, no keys, no network). The "encryption" is the age header line in front of a plain tar.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
script="$repository_root/deploy/backup/offsite-drill.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
backups="$work/backups"
volumes="$work/volumes"
bin="$work/bin"
mkdir -p "$backups" "$volumes" "$bin"
export FAKE_VOLUMES="$volumes" FAKE_LOG="$work/docker.log"

# Stub docker: age decrypts by dropping the header line; volumes are directories; the copy into the drill volume is a cp.
cat > "$bin/docker" <<'STUB'
#!/usr/bin/env bash
set -eu
printf '%s\n' "$*" >> "$FAKE_LOG"
case "$1" in
  ps) exit 0 ;;
  volume)
    case "$2" in
      inspect) [[ -d "$FAKE_VOLUMES/$3" ]] ;;
      create) mkdir -p "$FAKE_VOLUMES/$3" ;;
      rm) rm -rf -- "${FAKE_VOLUMES:?}/${4:-$3}" ;;
      *) exit 2 ;;
    esac ;;
  run)
    if [[ "$*" == *"--entrypoint age"* ]]; then
      [[ "${FAKE_AGE_FAIL:-}" != 1 ]] || exit 1
      tail -n +2
      exit 0
    fi
    source="" target=""
    while (($#)); do
      case "$1" in
        -v) case "$2" in *:/source:ro) source="${2%%:/source:ro}" ;; *:/backup) target="$FAKE_VOLUMES/${2%%:/backup}" ;; esac; shift 2 ;;
        cp) cp -R "$source/${3#/source/}" "$target/"; exit 0 ;;
        *) shift ;;
      esac
    done
    exit 2 ;;
  *) exit 2 ;;
esac
STUB
# Stub restore-drill.sh: records what it got and checks the set reached the drill volume.
cat > "$work/restore-stub.sh" <<'STUB'
#!/usr/bin/env bash
set -eu
printf 'restore %s\n' "$*" >> "$FAKE_LOG"
test -s "$FAKE_VOLUMES/$4/$1/database.dump"
[[ "${FAKE_RESTORE_FAIL:-}" != 1 ]]
STUB
chmod +x "$bin/docker" "$work/restore-stub.sh"
export PATH="$bin:$PATH"

make_set() {
  local dir="$backups/$1"
  mkdir -p "$dir"
  echo '{}' > "$dir/manifest.json"
  echo "dump $1" > "$dir/database.dump"
  echo "files $1" > "$dir/private-volumes.tar.gz"
  (cd "$dir" && sha256sum manifest.json database.dump private-volumes.tar.gz > SHA256SUMS)
}
set_name=20261125T213011Z
make_set "$set_name"
now=1795643509
record_for() { printf 'true|%s|%s|%s|%s|0||26|%s' "$((now - 3600))" "$set_name" "$1" "$2" "$now"; }

run_record() {
  local status=0
  output="$(RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT="$backups" RAVENCIA_OFFSITE_DRILL_RECORD="$1" bash "$script" record 2>&1)" || status=$?
  record_status="$status"
}

run_record "$(record_for 136958808 0123456789abcdef0123456789abcdef)"
assert_eq 0 "$record_status" "record: a recent, checked copy passes"
assert_contains "$output" "Off-site record check passed: set=$set_name" "record: names the set"
assert_contains "$output" "NOT tested: download from Drive and decryption" "record: says what it could not test"

run_record "false|$((now - 3600))|$set_name|1|0123456789abcdef0123456789abcdef|0||1|$now"
assert_eq 1 "$record_status" "record: Drive copy switched off fails"
run_record "true|$((now - 40 * 3600))|$set_name|1|0123456789abcdef0123456789abcdef|0||1|$now"
assert_eq 1 "$record_status" "record: a copy older than 36 hours fails"
assert_contains "$output" "40 hours old" "record: says how old"
run_record "true|$((now - 25 * 3600))|$set_name|1|0123456789abcdef0123456789abcdef|0||1|$now"
assert_eq 0 "$record_status" "record: last night's copy (one a day, 21:00 UTC) passes the next evening"
run_record "true|$((now - 3600))|$set_name|1|0123456789abcdef0123456789abcdef|3||1|$now"
assert_eq 1 "$record_status" "record: three failing runs (the app's alert threshold) fail"
run_record "true|$((now - 3600))|$set_name|1|0123456789abcdef0123456789abcdef|2||1|$now"
assert_eq 0 "$record_status" "record: fewer failing runs than the app's alert threshold pass"
app_threshold="$(sed -nE 's/^ *public const int AlertAfterFailures = ([0-9]+);.*/\1/p' "$repository_root/src/MarketplaceHub.Application/OffsiteBackupContracts.cs")"
script_threshold="$(sed -nE 's/^alert_after_failures=([0-9]+)$/\1/p' "$script")"
assert_eq "yes" "$([[ "$app_threshold" =~ ^[0-9]+$ ]] && echo yes || echo no)" "record: the app's AlertAfterFailures is found"
assert_eq "$app_threshold" "$script_threshold" "record: the failure threshold is the app's AlertAfterFailures"
run_record "true|$((now - 3600))|$set_name|1|0123456789abcdef0123456789abcdef|0|2026-11-20T10:00:00Z|1|$now"
assert_eq 1 "$record_status" "record: an invalid authorization fails"
run_record "true||||||||$now"
assert_eq 1 "$record_status" "record: no successful copy fails"
run_record "true|$((now - 3600))|20261101T000000Z|1|0123456789abcdef0123456789abcdef|0||1|$now"
assert_eq 1 "$record_status" "record: a set missing locally fails"
run_record "true|$((now - 3600))|$set_name||0123456789abcdef0123456789abcdef|0||1|$now"
assert_eq 1 "$record_status" "record: a record without a size fails"
echo "tampered" >> "$backups/$set_name/database.dump"
run_record "$(record_for 1 0123456789abcdef0123456789abcdef)"
assert_eq 1 "$record_status" "record: local checksum mismatch fails"
rm -rf -- "${backups:?}/$set_name"
make_set "$set_name"
status=0
output="$(RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT="$backups" bash "$script" record 2>&1)" || status=$?
assert_eq 1 "$status" "record: an unreadable record (no database) fails"

# The owner's restore drill. The copy: age header + tar of "<set>/...".
copies="$work/copies"
mkdir -p "$copies"
make_copy() {
  local name="$1" source_root="$2"
  { printf 'age-encryption.org/v1\n'; tar -C "$source_root" -cf - "$set_name"; } > "$copies/$name"
}
make_copy "$set_name.tar.age" "$backups"
identity="$work/key.txt"
printf '# test\nAGE-SECRET-KEY-1TESTONLY\n' > "$identity"
size="$(stat -c %s "$copies/$set_name.tar.age")"
md5="$(md5sum "$copies/$set_name.tar.age" | cut -d' ' -f1)"

run_restore() {
  local copy="$1" record="${2:-}" status=0
  : > "$FAKE_LOG"
  output="$(RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT="$backups" RAVENCIA_OFFSITE_DRILL_RECORD="$record" RAVENCIA_OFFSITE_DRILL_APP_IMAGE="sha256:$(printf '%064d' 1)" \
    RAVENCIA_OFFSITE_DRILL_RESTORE="$work/restore-stub.sh" TMPDIR="$work/tmp" bash "$script" restore "$copy" "$identity" 2>&1)" || status=$?
  restore_status="$status"
}
mkdir -p "$work/tmp"
leftovers() { find "$work/tmp" "$volumes" -mindepth 1 | wc -l | tr -d ' '; }

run_restore "$copies/$set_name.tar.age" "$(record_for "$size" "$md5")"
assert_eq 0 "$restore_status" "restore: a good copy passes"
assert_contains "$output" "size and MD5 match the worker's upload record" "restore: compared with the record"
assert_contains "$output" "SHA256SUMS identical" "restore: compared with the local set"
assert_contains "$output" "Off-site restore drill passed: set=$set_name" "restore: reports the pass"
assert_contains "$(cat "$FAKE_LOG")" "restore $set_name sha256:" "restore: restore-drill.sh ran on the set"
assert_contains "$(cat "$FAKE_LOG")" "marketplacehub_offsite_drill_20261125t213011z" "restore: into the throw-away volume"
assert_contains "$(cat "$FAKE_LOG")" "$identity:/run/age-identity:ro" "restore: the key is mounted read-only"
assert_eq 0 "$(leftovers)" "restore: nothing left behind after a pass"
assert_not_contains "$output" "TESTONLY" "restore: the key never reaches the output"

run_restore "$copies/$set_name.tar.age" "$(record_for 1 "$md5")"
assert_eq 1 "$restore_status" "restore: a size that differs from the record fails"
assert_eq 0 "$(leftovers)" "restore: nothing left after a record mismatch"

export FAKE_AGE_FAIL=1
run_restore "$copies/$set_name.tar.age"
unset FAKE_AGE_FAIL
assert_eq 1 "$restore_status" "restore: a failed decryption fails"
assert_contains "$output" "wrong key or a damaged copy" "restore: says why"
assert_eq 0 "$(leftovers)" "restore: nothing left after a failed decryption"

export FAKE_RESTORE_FAIL=1
run_restore "$copies/$set_name.tar.age"
unset FAKE_RESTORE_FAIL
assert_eq 1 "$restore_status" "restore: a failed restore fails"
assert_eq 0 "$(leftovers)" "restore: the drill volume goes after a failed restore"

printf 'not age\n' > "$copies/20261124T000000Z.tar.age"
run_restore "$copies/20261124T000000Z.tar.age"
assert_eq 1 "$restore_status" "restore: a file without the age header fails"

cp "$copies/$set_name.tar.age" "$copies/backup.tar.age"
run_restore "$copies/backup.tar.age"
assert_eq 1 "$restore_status" "restore: a copy not named <set>.tar.age fails"

# A copy whose files do not match its SHA256SUMS.
bad_root="$work/bad"
mkdir -p "$bad_root"
cp -R "$backups/$set_name" "$bad_root/"
echo "changed" >> "$bad_root/$set_name/database.dump"
make_copy "$set_name.tar.age" "$bad_root"
mkdir -p "$copies/bad"
mv "$copies/$set_name.tar.age" "$copies/bad/$set_name.tar.age"
run_restore "$copies/bad/$set_name.tar.age"
assert_eq 1 "$restore_status" "restore: a checksum mismatch in the copy fails"
assert_contains "$output" "do not match its SHA256SUMS" "restore: says which check failed"
assert_eq 0 "$(leftovers)" "restore: nothing left after a checksum mismatch"

# A copy with a path outside "<set>/".
evil_root="$work/evil"
mkdir -p "$evil_root/$set_name" "$evil_root/other"
echo x > "$evil_root/other/file"
{ printf 'age-encryption.org/v1\n'; tar -C "$evil_root" -cf - "$set_name" other; } > "$copies/evil.tmp"
mkdir -p "$copies/evil"
mv "$copies/evil.tmp" "$copies/evil/$set_name.tar.age"
run_restore "$copies/evil/$set_name.tar.age"
assert_eq 1 "$restore_status" "restore: a path outside the set fails"
assert_contains "$output" "unexpected path: 'other/" "restore: names the path"

# A copy with a symbolic link inside the set.
link_root="$work/link"
mkdir -p "$link_root"
cp -R "$backups/$set_name" "$link_root/"
link_made=false
if ln -s /etc/passwd "$link_root/$set_name/passwd-link" 2>/dev/null; then link_made=true; fi
mkdir -p "$copies/link"
{ printf 'age-encryption.org/v1
'; tar -C "$link_root" -cf - "$set_name"; } > "$copies/link/$set_name.tar.age"
if [[ "$link_made" == true ]] && grep -q "^l" <<<"$(tar -tvf <(tail -n +2 "$copies/link/$set_name.tar.age"))"; then
  run_restore "$copies/link/$set_name.tar.age"
  assert_eq 1 "$restore_status" "restore: a symbolic link in the copy fails"
  assert_contains "$output" "not a regular file or directory" "restore: says why"
  assert_eq 0 "$(leftovers)" "restore: nothing left after a symbolic link"
else
  pass "symbolic link case skipped (this file system stores no symbolic links: Windows)"
fi

printf 'no key here\n' > "$work/not-a-key.txt"
status=0
output="$(bash "$script" restore "$copies/evil/$set_name.tar.age" "$work/not-a-key.txt" 2>&1)" || status=$?
assert_eq 1 "$status" "restore: an identity without a private key is refused"

# A copy with a hard link inside the set.
hard_root="$work/hard"
mkdir -p "$hard_root"
cp -R "$backups/$set_name" "$hard_root/"
ln "$hard_root/$set_name/manifest.json" "$hard_root/$set_name/manifest-link"
mkdir -p "$copies/hard"
{ printf 'age-encryption.org/v1\n'; tar -C "$hard_root" -cf - "$set_name"; } > "$copies/hard/$set_name.tar.age"
run_restore "$copies/hard/$set_name.tar.age"
assert_eq 1 "$restore_status" "restore: a hard link in the copy fails"
assert_contains "$output" "not a regular file or directory" "restore: says why for a hard link"
assert_eq 0 "$(leftovers)" "restore: nothing left after a hard link"

# The minutes of the deploy that brought the picture archive: the new backup.sh lists media-archive.manifest in
# SHA256SUMS, the old worker sent the set without that file. The copy still passes; every other file is checked.
window_backups="$work/window-backups"
mkdir -p "$window_backups"
cp -R "$backups/$set_name" "$window_backups/"
printf '' > "$window_backups/$set_name/media-archive.manifest"
# What the new backup.sh writes while the archive is switched off: an empty picture list.
printf '{"createdAt":"%s","mediaArchive":{"manifest":"media-archive.manifest","files":0,"bytes":0}}\n' "$set_name" > "$window_backups/$set_name/manifest.json"
(cd "$window_backups/$set_name" && sha256sum manifest.json database.dump private-volumes.tar.gz media-archive.manifest > SHA256SUMS)
window_copy="$work/window-copy"
mkdir -p "$window_copy" "$copies/window"
cp -R "$window_backups/$set_name" "$window_copy/"
rm -f "$window_copy/$set_name/media-archive.manifest"
{ printf 'age-encryption.org/v1\n'; tar -C "$window_copy" -cf - "$set_name"; } > "$copies/window/$set_name.tar.age"
: > "$FAKE_LOG"
status=0
output="$(RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT="$window_backups" RAVENCIA_OFFSITE_DRILL_RECORD="" RAVENCIA_OFFSITE_DRILL_APP_IMAGE="sha256:$(printf '%064d' 1)" \
  RAVENCIA_OFFSITE_DRILL_RESTORE="$work/restore-stub.sh" TMPDIR="$work/tmp" bash "$script" restore "$copies/window/$set_name.tar.age" "$identity" 2>&1)" || status=$?
assert_eq 0 "$status" "restore: a copy sent without the picture list during the deploy passes"
assert_contains "$output" "sent without the set's picture list" "restore: says the picture list is missing"
# A picture list that is there but altered still fails.
printf 'x' > "$window_copy/$set_name/media-archive.manifest"
{ printf 'age-encryption.org/v1\n'; tar -C "$window_copy" -cf - "$set_name"; } > "$copies/window/$set_name.tar.age"
status=0
output="$(RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT="$window_backups" RAVENCIA_OFFSITE_DRILL_RECORD="" RAVENCIA_OFFSITE_DRILL_APP_IMAGE="sha256:$(printf '%064d' 1)" \
  RAVENCIA_OFFSITE_DRILL_RESTORE="$work/restore-stub.sh" TMPDIR="$work/tmp" bash "$script" restore "$copies/window/$set_name.tar.age" "$identity" 2>&1)" || status=$?
assert_eq 1 "$status" "restore: an altered picture list still fails"
# A set that lists pictures ("files":3) and comes without its list is not a deploy-window copy: it fails.
listing_backups="$work/listing-backups"
mkdir -p "$listing_backups" "$copies/listing"
cp -R "$window_backups/$set_name" "$listing_backups/"
printf '{"createdAt":"%s","mediaArchive":{"manifest":"media-archive.manifest","files":3,"bytes":30}}\n' "$set_name" > "$listing_backups/$set_name/manifest.json"
(cd "$listing_backups/$set_name" && sha256sum manifest.json database.dump private-volumes.tar.gz media-archive.manifest > SHA256SUMS)
listing_copy="$work/listing-copy"
mkdir -p "$listing_copy"
cp -R "$listing_backups/$set_name" "$listing_copy/"
rm -f "$listing_copy/$set_name/media-archive.manifest"
{ printf 'age-encryption.org/v1\n'; tar -C "$listing_copy" -cf - "$set_name"; } > "$copies/listing/$set_name.tar.age"
status=0
output="$(RAVENCIA_OFFSITE_DRILL_BACKUP_ROOT="$listing_backups" RAVENCIA_OFFSITE_DRILL_RECORD="" RAVENCIA_OFFSITE_DRILL_APP_IMAGE="sha256:$(printf '%064d' 1)" \
  RAVENCIA_OFFSITE_DRILL_RESTORE="$work/restore-stub.sh" TMPDIR="$work/tmp" bash "$script" restore "$copies/listing/$set_name.tar.age" "$identity" 2>&1)" || status=$?
assert_eq 1 "$status" "restore: a set with pictures that comes without its picture list fails"

finish "offsite drill"
