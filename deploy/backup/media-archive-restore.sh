#!/bin/sh
# Brings the picture archive of one backup set back into a files directory and checks every file against the set's
# manifest (backup.sh: media-archive.manifest, "<sha256>  <size>  <tenant>/media-archive/<file>").
#
#   sh deploy/backup/media-archive-restore.sh SET_DIR STORE_DIR FILES_DIR
#
#   SET_DIR    the set (<backup root>/<UTC stamp>), or a set decrypted from a Drive copy
#   STORE_DIR  the store the set's files are in: <backup root>/media-archive on the server, or the folder the Drive
#              copies ("media-archive__<tenant>__<file>.age") were decrypted into, laid out as <tenant>/media-archive/<file>
#   FILES_DIR  the files volume being restored (Storage:Root), e.g. /restore/files
#
# A file that is missing from the store or does not match its size and hash is reported on its own line
# (MEDIA_RESTORE_MISSING / MEDIA_RESTORE_CORRUPT) and left out; it never stops the restore of the database or of the other
# files, and the archive job re-reads such a picture from its source later. An older set without a manifest carries its
# pictures (if any) inside private-volumes.tar.gz: nothing to do here. Re-running is safe: a file already in place with
# the right hash is left alone. The last line sums it up and the exit code is 0 unless the arguments are wrong.
set -eu

test "$#" -eq 3 || { echo "usage: media-archive-restore.sh SET_DIR STORE_DIR FILES_DIR" >&2; exit 2; }
set_dir="$1"
store_dir="$2"
files_dir="$3"
test -d "$set_dir" || { echo "Set directory does not exist: $set_dir" >&2; exit 2; }
test -d "$files_dir" || { echo "Files directory does not exist: $files_dir" >&2; exit 2; }
manifest="$set_dir/media-archive.manifest"
if ! test -f "$manifest"; then
  echo "Media archive restore: ${set_dir##*/} has no media-archive.manifest (an older set: its pictures are inside private-volumes.tar.gz); nothing to do."
  exit 0
fi

pattern='^[0-9a-f]{64}  [0-9]+  [0-9a-f]{32}/media-archive/[0-9a-f]{32}-[0-9a-f]{64}[.](jpg|png|gif|webp)$'
total=0 restored=0 already=0 missing=0 corrupt=0 unsafe=0
while IFS= read -r line; do
  test -n "$line" || continue
  total=$((total + 1))
  # Only well-formed lines with a path inside the archive layout: nothing can be written outside FILES_DIR.
  if ! printf '%s\n' "$line" | grep -Eq "$pattern"; then
    echo "MEDIA_RESTORE_UNSAFE $line"
    unsafe=$((unsafe + 1))
    continue
  fi
  sha="${line%% *}"
  rest="${line#*  }"
  size="${rest%%  *}"
  path="${rest#*  }"
  stored="$store_dir/$path"
  target="$files_dir/$path"
  if ! test -f "$stored"; then
    echo "MEDIA_RESTORE_MISSING $path"
    missing=$((missing + 1))
    continue
  fi
  if test "$(stat -c %s -- "$stored")" != "$size" || test "$(sha256sum -- "$stored" | cut -d ' ' -f 1)" != "$sha"; then
    echo "MEDIA_RESTORE_CORRUPT $path"
    corrupt=$((corrupt + 1))
    continue
  fi
  if test -f "$target" && test "$(sha256sum -- "$target" | cut -d ' ' -f 1)" = "$sha"; then
    already=$((already + 1))
    continue
  fi
  mkdir -p -- "${target%/*}"
  cp -- "$stored" "$target.restoring-$$"
  mv -f -- "$target.restoring-$$" "$target"
  restored=$((restored + 1))
done < "$manifest"

echo "Media archive restore: set=${set_dir##*/} files=$total restored=$restored already=$already missing=$missing corrupt=$corrupt unsafe=$unsafe"
