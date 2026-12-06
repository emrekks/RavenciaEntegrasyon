#!/usr/bin/env bash
# The picture archive in the backups (deploy/backup/backup.sh, media-archive-restore.sh): stored once and incrementally
# outside the sets, listed per set in media-archive.manifest, restored and checked file by file, never stored damaged, and
# kept exactly as long as a retained set lists it.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
backups="$work/backup"
source_root="$work/files"
stubs="$work/stubs"
mkdir -p -- "$backups" "$source_root" "$stubs"
tenant="0123456789abcdef0123456789abcdef"

# pg_dump and pg_restore stand in for PostgreSQL; tar writes a small file (the real tar's exclusion is a GNU tar option).
cat > "$stubs/pg_dump" <<'STUB'
#!/bin/sh
for arg in "$@"; do case "$arg" in --file=*) printf 'dump' > "${arg#--file=}" ;; esac; done
STUB
cat > "$stubs/tar" <<'STUB'
#!/bin/sh
printf 'files' > "$4"
STUB
printf '#!/bin/sh\nexit 0\n' > "$stubs/pg_restore"
chmod +x "$stubs"/*
printf 'secret' > "$stubs/password"

# A picture as the archive job writes it: <tenant>/media-archive/<asset>-<sha256 of the bytes>.jpg. Prints its path.
add_picture() {
  local content="$1" asset sha path
  asset="$(printf '%s' "$content" | md5sum | cut -d ' ' -f 1)"
  sha="$(printf '%s' "$content" | sha256sum | cut -d ' ' -f 1)"
  path="$tenant/media-archive/$asset-$sha.jpg"
  mkdir -p -- "$source_root/$tenant/media-archive"
  printf '%s' "$content" > "$source_root/$path"
  printf '%s' "$path"
}

run_backup() {
  (
    PATH="$stubs:$PATH" BACKUP_ROOT="$backups" MEDIA_SOURCE_ROOT="$source_root" POSTGRES_PASSWORD_FILE="$stubs/password" BACKUP_FORCE="true" \
      BACKUP_DISK_LIMIT_PERCENT=100 BACKUP_DISK_HARD_LIMIT_PERCENT=100 sh "$repository_root/deploy/backup/backup.sh"
  )
}

# Runs one of backup.sh's functions against the test directories (a subshell: backup.sh uses set -eu and its own globals).
with_backup_functions() {
  (
    # Deliberately scoped to this subshell: backup.sh reads these, the test's own shell must not keep them.
    # shellcheck disable=SC2030
    export BACKUP_ROOT="$backups" BACKUP_FUNCTIONS_ONLY="true" MEDIA_SOURCE_ROOT="$source_root"
    # shellcheck source=deploy/backup/backup.sh
    source "$repository_root/deploy/backup/backup.sh"
    "$@"
  )
}

newest_set() { find "$backups" -mindepth 1 -maxdepth 1 -type d -name '????????T??????Z' -printf '%f\n' | sort | tail -n 1; }

echo "media archive backup"

# --- the first run stores every picture and lists them in the set ---------
first="$(add_picture 'picture one')"
second="$(add_picture 'picture two')"
third="$(add_picture 'picture three')"
# Not archive files: a temporary file and a file of another name are never stored.
printf 'half' > "$source_root/$tenant/media-archive/$(basename "$first").0123.tmp"
mkdir -p -- "$source_root/$tenant"; printf 'upload' > "$source_root/$tenant/upload.pdf"
output="$(run_backup)"
set_one="$(newest_set)"
assert_contains "$output" "Media archive: 3 files" "the first run lists the three pictures"
assert_contains "$output" "3 newly stored" "the first run stores all three"
for path in "$first" "$second" "$third"; do
  if cmp -s "$source_root/$path" "$backups/media-archive/$path"; then pass "stored $path"; else fail "stored $path"; fi
done
assert_eq "3" "$(find "$backups/media-archive" -type f | wc -l | tr -d ' ')" "nothing else is stored"
assert_eq "3" "$(wc -l < "$backups/$set_one/media-archive.manifest" | tr -d ' ')" "the manifest lists three files"
assert_contains "$(cat "$backups/$set_one/SHA256SUMS")" "media-archive.manifest" "the manifest is covered by the set's checksums"
if (cd "$backups/$set_one" && sha256sum -c --quiet SHA256SUMS); then pass "the set's checksums match"; else fail "the set's checksums match"; fi
assert_contains "$(cat "$backups/$set_one/manifest.json")" '"mediaArchive":{"manifest":"media-archive.manifest","files":3' "manifest.json counts the pictures"
line="$(grep -F "$first" "$backups/$set_one/media-archive.manifest")"
assert_eq "$(sha256sum "$source_root/$first" | cut -d ' ' -f 1)  11  $first" "$line" "a manifest line is hash, size and path"

# --- the second run stores nothing again --------------------------------
before="$(find "$backups/media-archive" -type f -printf '%P %T@\n' | sort)"
sleep 1
output="$(run_backup)"
assert_contains "$output" "0 newly stored" "the second run stores nothing"
assert_eq "$before" "$(find "$backups/media-archive" -type f -printf '%P %T@\n' | sort)" "the stored files are not written again"

# --- a new picture is picked up ------------------------------------------
fourth="$(add_picture 'picture four')"
sleep 1
output="$(run_backup)"
set_three="$(newest_set)"
assert_contains "$output" "Media archive: 4 files" "the new picture is listed"
assert_contains "$output" "1 newly stored" "only the new picture is stored"
assert_eq "4" "$(wc -l < "$backups/$set_three/media-archive.manifest" | tr -d ' ')" "the newest set lists four files"

# --- a damaged picture on the files volume is never stored ----------------
fifth="$(add_picture 'picture five')"
printf 'garbled' > "$source_root/$fifth"
# The stored copy of the first picture is good; the files volume's copy is damaged (another size).
printf 'picture one, damaged' > "$source_root/$first"
sleep 1
output="$(run_backup)"
set_four="$(newest_set)"
assert_contains "$output" "MEDIA_ARCHIVE_WARNING: $fifth could not be stored" "a damaged new picture is refused"
if [[ ! -e "$backups/media-archive/$fifth" ]]; then pass "the damaged picture is not stored"; else fail "the damaged picture is not stored"; fi
assert_eq "picture one" "$(cat "$backups/media-archive/$first")" "the good stored copy is never replaced by a damaged one"
assert_contains "$(cat "$backups/$set_four/media-archive.manifest")" "$first" "the set still lists the good stored copy"
assert_not_contains "$(cat "$backups/$set_four/media-archive.manifest")" "$fifth" "the set does not list the refused picture"
printf 'picture one' > "$source_root/$first"
rm -f -- "$source_root/$fifth"

# --- restore: every file checked against the manifest ---------------------
restore="$work/restore"
mkdir -p -- "$restore"
output="$(sh "$repository_root/deploy/backup/media-archive-restore.sh" "$backups/$set_three" "$backups/media-archive" "$restore")"
assert_contains "$output" "files=4 restored=4 already=0 missing=0 corrupt=0 unsafe=0" "a restore brings back every listed picture"
if cmp -s "$source_root/$fourth" "$restore/$fourth"; then pass "a restored picture has its bytes"; else fail "a restored picture has its bytes"; fi
output="$(sh "$repository_root/deploy/backup/media-archive-restore.sh" "$backups/$set_three" "$backups/media-archive" "$restore")"
assert_contains "$output" "restored=0 already=4" "a second restore changes nothing"
# One stored copy damaged (same size), one missing: reported per file, the restore still ends well.
cp -- "$backups/media-archive/$second" "$work/second.keep"
printf 'picture tw0' > "$backups/media-archive/$second"
mv -- "$backups/media-archive/$third" "$work/third.keep"
fresh="$work/restore-fresh"
mkdir -p -- "$fresh"
status=0
output="$(sh "$repository_root/deploy/backup/media-archive-restore.sh" "$backups/$set_three" "$backups/media-archive" "$fresh")" || status=$?
assert_eq "0" "$status" "missing or damaged pictures never fail the restore"
assert_contains "$output" "MEDIA_RESTORE_CORRUPT $second" "a damaged stored copy is reported by name"
assert_contains "$output" "MEDIA_RESTORE_MISSING $third" "a missing stored copy is reported by name"
assert_contains "$output" "restored=2 already=0 missing=1 corrupt=1" "the other pictures are restored"
if [[ ! -e "$fresh/$second" ]]; then pass "a damaged copy is not restored"; else fail "a damaged copy is not restored"; fi
output="$(with_backup_functions verify_media_manifest "$backups/$set_three")"
assert_contains "$output" "MEDIA_ARCHIVE_WARNING: 1 archived pictures of set $set_three are missing or of the wrong size" "the set check names the missing count"
cp -- "$work/second.keep" "$backups/media-archive/$second"
mv -- "$work/third.keep" "$backups/media-archive/$third"

# A manifest line pointing outside the archive layout is never followed.
unsafe_set="$work/unsafe-set"
mkdir -p -- "$unsafe_set"
printf '%s  3  ../../etc/passwd\n' "$(printf 'x' | sha256sum | cut -d ' ' -f 1)" > "$unsafe_set/media-archive.manifest"
output="$(sh "$repository_root/deploy/backup/media-archive-restore.sh" "$unsafe_set" "$backups/media-archive" "$fresh")"
assert_contains "$output" "MEDIA_RESTORE_UNSAFE" "an unsafe manifest line is refused"
assert_contains "$output" "unsafe=1" "and counted"

# --- an older set without a manifest still restores --------------------------
old_set="$backups/20261101T085900Z"
mkdir -p -- "$old_set"
output="$(sh "$repository_root/deploy/backup/media-archive-restore.sh" "$old_set" "$backups/media-archive" "$fresh")"
assert_contains "$output" "has no media-archive.manifest" "an older set has nothing to bring back from the store"
output="$(with_backup_functions verify_media_manifest "$old_set")"
assert_eq "" "$output" "an older set passes the set check without a manifest"
rm -rf -- "$old_set"

# --- retention never removes a file a retained set lists --------------------
# The fourth picture leaves the panel (its file is purged from the files volume).
rm -f -- "$source_root/$fourth"
prune() { with_backup_functions prune_media_store; }
prune >/dev/null
if [[ -f "$backups/media-archive/$fourth" ]]; then pass "a purged picture stays while a retained set lists it"; else fail "a purged picture stays while a retained set lists it"; fi
# A set still being written protects its pictures too.
mkdir -p -- "$backups/.incomplete-20261206T120000Z"
grep -F "$fourth" "$backups/$set_three/media-archive.manifest" > "$backups/.incomplete-20261206T120000Z/media-archive.manifest"
while IFS= read -r name; do
  if grep -qF "$fourth" "$backups/$name/media-archive.manifest"; then rm -rf -- "${backups:?}/$name"; fi
done < <(find "$backups" -mindepth 1 -maxdepth 1 -type d -name '????????T??????Z' -printf '%f\n')
prune >/dev/null
if [[ -f "$backups/media-archive/$fourth" ]]; then pass "a set being written keeps its pictures"; else fail "a set being written keeps its pictures"; fi
rm -rf -- "$backups/.incomplete-20261206T120000Z"
output="$(prune)"
assert_contains "$output" "Removed media archive file no retained set lists: $fourth" "once no set lists it, the purged picture goes"
if [[ ! -e "$backups/media-archive/$fourth" ]]; then pass "the purged picture's store file is gone"; else fail "the purged picture's store file is gone"; fi
for path in "$first" "$second" "$third"; do
  if [[ -f "$backups/media-archive/$path" ]]; then pass "keeps $path (still on the files volume)"; else fail "keeps $path (still on the files volume)"; fi
done

# --- a retained set's picture list that cannot be trusted stops all pruning ---
rm -f -- "$source_root/$third"
newest="$(newest_set)"
printf 'truncated' >> "$backups/$newest/media-archive.manifest"
output="$(prune)"
assert_contains "$output" "MEDIA_ARCHIVE_WARNING: the picture list of set(s) $newest cannot be trusted; nothing removed from the store." "a manifest that no longer matches its checksum stops pruning"
if [[ -f "$backups/media-archive/$third" ]]; then pass "the picture only that set lists is kept"; else fail "the picture only that set lists is kept"; fi
rm -rf -- "${backups:?}/$newest"
printf 'picture three' > "$source_root/$third"

# --- a set that fails its checksums is never reused as "today's verified backup" (review Z2) ---
reuse="$(run_backup)"
reused_set="$(newest_set)"
for today_set in "$backups"/"${reused_set:0:8}"T??????Z; do printf 'changed' >> "$today_set/database.dump"; done
output="$(
  PATH="$stubs:$PATH" BACKUP_ROOT="$backups" MEDIA_SOURCE_ROOT="$source_root" POSTGRES_PASSWORD_FILE="$stubs/password" BACKUP_FORCE="false" \
    BACKUP_DISK_LIMIT_PERCENT=100 BACKUP_DISK_HARD_LIMIT_PERCENT=100 sh "$repository_root/deploy/backup/backup.sh"
)"
assert_not_contains "$output" "today's verified backup reused" "a set whose checksums fail is not reused"
assert_contains "$output" "verified successfully" "a new set is written instead"
assert_contains "$reuse" "verified successfully" "(the set before it was written)"

# --- the archive part never fails the backup (review B2) ---
# cp fails for one picture (a file removed by the hourly sweep between the listing and the copy, a full disk).
sixth="$(add_picture 'picture six')"
cat > "$stubs/cp" <<STUB
#!/bin/sh
case "\$*" in *"$(basename "$sixth")"*) exit 1 ;; esac
exec /usr/bin/cp "\$@"
STUB
chmod +x "$stubs/cp"
sleep 1
status=0
output="$(run_backup)" || status=$?
assert_eq "0" "$status" "a picture that cannot be copied does not fail the backup"
assert_contains "$output" "MEDIA_ARCHIVE_WARNING: $sixth could not be stored" "the failed copy is warned about"
assert_not_contains "$(cat "$backups/$(newest_set)/media-archive.manifest")" "$sixth" "and not listed"
rm -f -- "$stubs/cp"
# Not enough disk for the new pictures: nothing new is copied, the set lists the stored ones, the backup succeeds.
seventh="$(add_picture 'picture seven')"
sleep 1
status=0
output="$(
  PATH="$stubs:$PATH" BACKUP_ROOT="$backups" MEDIA_SOURCE_ROOT="$source_root" POSTGRES_PASSWORD_FILE="$stubs/password" BACKUP_FORCE="true" \
    BACKUP_DISK_LIMIT_PERCENT=0 BACKUP_DISK_HARD_LIMIT_PERCENT=100 sh "$repository_root/deploy/backup/backup.sh"
)" || status=$?
assert_eq "0" "$status" "short disk for pictures does not fail the backup"
assert_contains "$output" "MEDIA_ARCHIVE_WARNING: not enough disk" "short disk is warned about"
if [[ ! -e "$backups/media-archive/$seventh" ]]; then pass "no new picture is copied when the disk is short"; else fail "no new picture is copied when the disk is short"; fi
assert_contains "$(cat "$backups/$(newest_set)/media-archive.manifest")" "$first" "the set still lists the stored pictures"

# --- the rolling full-hash check repairs a same-size damaged store copy (review B5) ---
printf 'picture 0ne' > "$backups/media-archive/$first"
output="$(with_backup_functions verify_media_store_slice)"
assert_contains "$output" "the store copy of $first was damaged and has been replaced from the files volume" "a damaged store copy is repaired from a good live file"
assert_eq "picture one" "$(cat "$backups/media-archive/$first")" "the store copy holds the original bytes again"
printf 'picture 0ne' > "$backups/media-archive/$first"
printf 'picture 0ne' > "$source_root/$first"
output="$(with_backup_functions verify_media_store_slice)"
assert_contains "$output" "the store copy of $first is damaged and the files volume has no good copy" "a copy damaged in both places is reported"
printf 'picture one' > "$backups/media-archive/$first"
printf 'picture one' > "$source_root/$first"
# A slice continues where the last one stopped.
output="$(BACKUP_MEDIA_VERIFY_SLICE=1 with_backup_functions verify_media_store_slice)"
assert_contains "$output" "1 of " "a slice reads at most its size"

# --- the tar leaves out exactly files/<tenant>/media-archive (real GNU tar) ---
volumes="$work/volumes"
mkdir -p -- "$volumes/files/$tenant/media-archive" "$volumes/files/$tenant/imports/2026/media-archive" "$volumes/dp-keys/files/x/media-archive"
printf 'a' > "$volumes/files/$tenant/media-archive/p.jpg"
printf 'b' > "$volumes/files/$tenant/imports/2026/media-archive/q.jpg"
printf 'c' > "$volumes/dp-keys/files/x/media-archive/key.xml"
printf 'd' > "$volumes/files/$tenant/upload.pdf"
PRIVATE_SOURCE_ROOT="$volumes" with_backup_functions pack_private_volumes "$work/volumes.tar.gz"
members="$(tar -tzf "$work/volumes.tar.gz")"
assert_not_contains "$members" "files/$tenant/media-archive/p.jpg" "the picture archive is left out of the tar"
assert_contains "$members" "files/$tenant/imports/2026/media-archive/q.jpg" "a deeper folder of the same name stays in the tar"
assert_contains "$members" "dp-keys/files/x/media-archive/key.xml" "the keys volume is untouched"
assert_contains "$members" "files/$tenant/upload.pdf" "other files stay in the tar"

# --- an unwritable picture list never ends the backup, also under dash (review N3) ---
unwritable="$work/unwritable-manifest"
mkdir -p -- "$unwritable"
if command -v dash >/dev/null 2>&1; then posix_shell="dash"; else posix_shell="sh"; fi
# The single-quoted script is the inner shell's: its "$1" and "$2" are the arguments after "sh".
# shellcheck disable=SC2016
output="$(env BACKUP_ROOT="$backups" BACKUP_FUNCTIONS_ONLY="true" MEDIA_SOURCE_ROOT="$source_root" \
  "$posix_shell" -c '. "$1"; sync_media_archive "$2"; echo "still running"' sh "$repository_root/deploy/backup/backup.sh" "$unwritable" 2>&1)" || true
assert_contains "$output" "the set's picture list could not be written" "an unwritable picture list is warned about"
assert_contains "$output" "still running" "and the shell goes on"

finish "media archive backup"
