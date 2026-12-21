#!/usr/bin/env bash
# deploy/backup/offsite-drill.sh pitr (OPS-004): what a lost host leaves on Google Drive (the set copy's WAL archive and the
# 15-minute deltas), assembled and handed to the point-in-time replay, against a stub docker and a stub replay. The
# "encryption" is the age header line in front of a plain tar. What is proven: the WAL archive is taken out of a set copy
# (or given on its own), deltas are laid over it (same bytes only), old deltas and other files are left out, the chain from
# the base backup's first segment must have no gap (across a log file boundary too), every archive's members are checked,
# and nothing decrypted or made is left behind on any path. tests/ops/postgres-boot.sh replays the same against a real
# PostgreSQL in Validate.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
script="$repository_root/deploy/backup/offsite-drill.sh"
echo "off-site PITR drill"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
bin="$work/bin"
volumes="$work/volumes"
mkdir -p "$bin" "$volumes" "$work/tmp" "$work/src" "$work/drive"
export FAKE_VOLUMES="$volumes" FAKE_LOG="$work/docker.log"

# Stub docker: volumes are directories; "run" copies /source into the volume (what the drill's postgres container does).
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
    source="" target=""
    while (($#)); do
      case "$1" in
        -v) case "$2" in *:/source:ro) source="${2%%:/source:ro}" ;; *:/wal-archive) target="$FAKE_VOLUMES/${2%%:/wal-archive}" ;; esac; shift 2 ;;
        *) shift ;;
      esac
    done
    [[ -n "$source" && -d "$target" ]] || exit 2
    cp -R "$source/." "$target/" ;;
  *) exit 2 ;;
esac
STUB
# Stand-in for age: --decrypt --identity <file> drops the header line.
cat > "$bin/fake-age" <<'STUB'
#!/usr/bin/env bash
[[ "$1" == --decrypt && "$2" == --identity && -s "$3" ]] || exit 64
[[ "${FAKE_AGE_FAIL:-}" != 1 ]] || exit 1
tail -n +2
STUB
# Stub replay: what restore-drill-pitr.sh got (target, volume) and which WAL reached the volume.
cat > "$work/pitr-stub.sh" <<'STUB'
#!/usr/bin/env bash
set -eu
volume="$FAKE_VOLUMES/$RAVENCIA_WAL_ARCHIVE_VOLUME"
printf 'pitr %s %s\n' "$1" "$RAVENCIA_WAL_ARCHIVE_VOLUME" >> "$FAKE_LOG"
ls "$volume/wal" > "$FAKE_VOLUMES.wal-list"
[[ "${FAKE_PITR_FAIL:-}" != 1 ]] || { echo "PITR drill: PostgreSQL stopped during recovery." >&2; exit 1; }
echo "PITR drill passed: base=$(ls "$volume/base") target=$1 lastReplayed=2026-12-19T09:52:10Z ageSeconds=42 tenants=1 migrations=1 durationSeconds=3"
STUB
chmod +x "$bin/docker" "$bin/fake-age" "$work/pitr-stub.sh"
export PATH="$bin:$PATH"
printf 'AGE-SECRET-KEY-1TESTONLY\n' > "$work/identity.txt"
printf 'not a key\n' > "$work/not-a-key.txt"

encrypt() { printf 'age-encryption.org/v1\n'; cat; }
seg() { printf '%s%s' 00000001 "$1"; }          # seg 00000000000000FE -> 0000000100000000000000FE (timeline 1)
# A WAL file in $1/wal: content "$3" (default: the name).
wal_file() { mkdir -p "$1/wal"; printf '%s' "${3:-$2}" | gzip -n > "$1/wal/$2.gz"; }

# The WAL archive the 20:45 ship makes: one base backup starting at 0/FE, and the segments 0/FE and 0/FF.
base_stamp=20261218T023000Z
start="$(seg 00000000000000FE)"
mkdir -p "$work/src/archive/base/$base_stamp" "$work/src/label"
echo "START WAL LOCATION: 0/FE000028 (file $start)" > "$work/src/label/backup_label"
tar -C "$work/src/label" -czf "$work/src/archive/base/$base_stamp/base.tar.gz" backup_label
echo manifest > "$work/src/archive/base/$base_stamp/backup_manifest"
wal_file "$work/src/archive" "$start"
wal_file "$work/src/archive" "$(seg 00000000000000FF)"
(cd "$work/src/archive" && tar -cf - base "wal/$start.gz" "wal/$(seg 00000000000000FF).gz") | encrypt > "$work/src/wal-archive.tar.age"
# The set copy that carries it (and a database the drill must not unpack).
set_name=20261218T210012Z
mkdir -p "$work/src/set/$set_name/extra/wal"
cp "$work/src/wal-archive.tar.age" "$work/src/set/$set_name/extra/wal/"
echo dump > "$work/src/set/$set_name/database.dump"
tar -C "$work/src/set" -cf - "$set_name" | encrypt > "$work/drive/$set_name.tar.age"
# A set copy from before the WAL archive rode along.
mkdir -p "$work/src/bare/20261201T210000Z"
echo dump > "$work/src/bare/20261201T210000Z/database.dump"
tar -C "$work/src/bare" -cf - 20261201T210000Z | encrypt > "$work/drive/20261201T210000Z.tar.age"

# The deltas: an old one of the previous chain, then 0/FF-1/00 (0/FF again, the same bytes), then 1/01-1/02; across the log
# file boundary 0/FF -> 1/00. Plus a file Drive's download adds.
make_delta() { # <dir> <time> <first> <last> <segment>... ; built in $work/src/d
  local dir="$1" time="$2" first="$3" last="$4" name
  shift 4
  rm -rf "$work/src/d"
  mkdir -p "$work/src/d"
  for name in "$@"; do wal_file "$work/src/d" "$name"; done
  (cd "$work/src/d" && tar -cf - wal) | encrypt > "$dir/$time-$first-$last.tar.age"
}
deltas="$work/drive/wal-delta"
mkdir -p "$deltas"
make_delta "$deltas" 20261217T204500Z "$(seg 00000000000000F0)" "$(seg 00000000000000F1)" "$(seg 00000000000000F0)" "$(seg 00000000000000F1)"
make_delta "$deltas" 20261218T205200Z "$(seg 00000000000000FF)" "$(seg 0000000100000000)" "$(seg 00000000000000FF)" "$(seg 0000000100000000)"
make_delta "$deltas" 20261219T094000Z "$(seg 0000000100000001)" "$(seg 0000000100000002)" "$(seg 0000000100000001)" "$(seg 0000000100000002)"
echo ignored > "$deltas/desktop.ini"

drill() {
  local status=0
  output="$(TMPDIR="$work/tmp" RAVENCIA_OFFSITE_DRILL_AGE="$bin/fake-age" RAVENCIA_OFFSITE_DRILL_PITR="$work/pitr-stub.sh" \
    bash "$script" pitr "$@" 2>&1)" || status=$?
  drill_status="$status"
}
left_behind() { find "$work/tmp" "$volumes" -mindepth 1 -maxdepth 1 | wc -l | tr -d ' '; }

# 1. The newest set copy and the deltas: the chain 0/FE..1/02 is whole and goes to the replay.
: > "$FAKE_LOG"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
assert_eq 0 "$drill_status" "a whole chain passes ($output)"
assert_contains "$output" "Off-site PITR drill passed: copy=$set_name.tar.age deltas=2 walFrom=$start walTo=$(seg 0000000100000002) newestDelta=20261219T094000Z base=$base_stamp target=latest" "the summary names the chain and the replay"
assert_contains "$output" "1 older delta(s) not needed, 1 other file(s) in the folder ignored" "the old delta and the stray file are left out"
assert_contains "$output" "(3 WAL file(s) added, 1 already there)" "the segment both hold is counted once"
assert_eq "$start.gz $(seg 00000000000000FF).gz $(seg 0000000100000000).gz $(seg 0000000100000001).gz $(seg 0000000100000002).gz" "$(tr '\n' ' ' < "$volumes.wal-list" | sed 's/ $//')" "exactly the chain reached the replay's volume"
assert_contains "$(cat "$FAKE_LOG")" "pitr latest marketplacehub_offsite_pitr_" "the replay ran on the throw-away volume, to the latest WAL"
assert_eq 0 "$(left_behind)" "nothing decrypted and no volume is left behind"

# 2. The WAL archive on its own, and a target time passed through.
: > "$FAKE_LOG"
drill "$work/src/wal-archive.tar.age" "$deltas" "$work/identity.txt" '2026-12-19 12:00:00+03'
assert_eq 0 "$drill_status" "the wal-archive.tar.age itself is taken too ($output)"
assert_contains "$(cat "$FAKE_LOG")" "pitr 2026-12-19 12:00:00+03 " "the target time reaches the replay"

# 3. A missing delta is a gap: refused before anything is replayed.
mkdir -p "$work/held"
mv "$deltas/20261218T205200Z-"* "$work/held/"
: > "$FAKE_LOG"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a missing delta fails the drill"
assert_contains "$output" "WAL gap, segment $(seg 0000000100000000) is missing after $(seg 00000000000000FF), so 2 later segment(s) cannot be replayed" "and names the hole"
assert_contains "$output" "everything after it comes from the Drive folder wal-delta" "and tells that the deltas carry what follows the base backup"
assert_not_contains "$(cat "$FAKE_LOG")" "pitr " "nothing was replayed"
assert_eq 0 "$(left_behind)" "and nothing is left behind"
mv "$work/held/"* "$deltas/"

# 4. Two different files under one segment name.
make_delta "$work/held" 20261219T100000Z "$(seg 0000000100000002)" "$(seg 0000000100000002)" "$(seg 0000000100000002)"
printf 'other bytes' | gzip -n > "$work/src/d/wal/$(seg 0000000100000002).gz"
(cd "$work/src/d" && tar -cf - wal) | encrypt > "$deltas/20261219T100000Z-$(seg 0000000100000002)-$(seg 0000000100000002).tar.age"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a segment with other bytes fails the drill"
assert_contains "$output" "$(seg 0000000100000002).gz differs between delta" "and says which"
rm -f "$deltas/20261219T100000Z-"* "$work/held/"*

# 5. Members: a path outside wal/, and a delta whose name promises segments it does not hold.
mkdir -p "$work/src/bad/notwal"
printf 'x' > "$work/src/bad/notwal/x.gz"
(cd "$work/src/bad" && tar -cf - notwal) | encrypt > "$deltas/20261219T101500Z-$(seg 0000000100000003)-$(seg 0000000100000003).tar.age"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a member outside wal/ fails the drill"
assert_contains "$output" "holds an unexpected path: 'notwal/" "and names it"
rm -f "$deltas/20261219T101500Z-"*
make_delta "$deltas" 20261219T101500Z "$(seg 0000000100000003)" "$(seg 0000000100000004)" "$(seg 0000000100000003)"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a delta without the segments its name gives fails"
assert_contains "$output" "does not hold the segments its name gives" "and says so"
rm -f "$deltas/20261219T101500Z-"*
# A symbolic link member (where ln -s makes one: Linux, CI).
mkdir -p "$work/src/link/wal"
if ln -s /etc/passwd "$work/src/link/wal/$(seg 0000000100000003).gz" 2>/dev/null && [[ -L "$work/src/link/wal/$(seg 0000000100000003).gz" ]]; then
  (cd "$work/src/link" && tar -cf - wal) | encrypt > "$deltas/20261219T101500Z-$(seg 0000000100000003)-$(seg 0000000100000003).tar.age"
  drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
  assert_eq 1 "$drill_status" "a link member fails the drill"
  assert_contains "$output" "not a regular file or directory" "and says so"
  rm -f "$deltas/20261219T101500Z-"*
else
  echo "  skip link member (ln -s makes no link here; CI runs it)"
fi

# 6. A delta that is not age-encrypted, a set copy without a WAL archive, a failing decryption.
printf 'plain' > "$deltas/20261219T101500Z-$(seg 0000000100000003)-$(seg 0000000100000003).tar.age"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a plain delta fails the drill"
assert_contains "$output" "is not an age file" "and says so"
rm -f "$deltas/20261219T101500Z-"*
drill "$work/drive/20261201T210000Z.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a set copy without the WAL archive fails"
assert_contains "$output" "carries no WAL archive" "and says why"
status=0; output="$(FAKE_AGE_FAIL=1 TMPDIR="$work/tmp" RAVENCIA_OFFSITE_DRILL_AGE="$bin/fake-age" RAVENCIA_OFFSITE_DRILL_PITR="$work/pitr-stub.sh" \
  bash "$script" pitr "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt" 2>&1)" || status=$?
assert_eq 1 "$status" "a failing decryption fails the drill"
assert_contains "$output" "wrong key or a damaged copy" "and says what it may be"
assert_eq 0 "$(left_behind)" "nothing is left behind after the failures"

# 7. The first segment the base backup needs is missing everywhere.
mkdir -p "$work/src/nofirst/base"
cp -R "$work/src/archive/base/$base_stamp" "$work/src/nofirst/base/"
wal_file "$work/src/nofirst" "$(seg 00000000000000FF)"
(cd "$work/src/nofirst" && tar -cf - base wal) | encrypt > "$work/src/nofirst-wal-archive.tar.age"
mkdir -p "$work/src/nofirst-dir"
cp "$work/src/nofirst-wal-archive.tar.age" "$work/src/nofirst-dir/wal-archive.tar.age"
drill "$work/src/nofirst-dir/wal-archive.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "without the base backup's first segment the drill fails"
assert_contains "$output" "the first WAL segment the base backup needs ($start)" "and names it"

# 8. The replay fails: the drill fails, and the volume goes.
FAKE_PITR_FAIL=1 drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a failing replay fails the drill"
assert_contains "$output" "the replay did not pass" "and says so"
assert_eq 0 "$(left_behind)" "the throw-away volume is removed"

# 9. Arguments.
drill "$work/drive/$set_name.tar.age" "$deltas"
assert_eq 2 "$drill_status" "too few arguments: usage"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/not-a-key.txt"
assert_eq 1 "$drill_status" "an identity file without a private key is refused"
drill "$work/drive/$set_name.tar.age" "$deltas" "$work/identity.txt" 'yesterday-ish'
assert_eq 2 "$drill_status" "a target that is not a time is refused"
drill "$work/drive/$set_name.tar.age" "$work/no-such-folder" "$work/identity.txt"
assert_eq 1 "$drill_status" "a missing delta folder is refused"
assert_contains "$output" "WAL delta folder" "and named"
cp "$work/drive/$set_name.tar.age" "$work/src/copy.tar.age"
drill "$work/src/copy.tar.age" "$deltas" "$work/identity.txt"
assert_eq 1 "$drill_status" "a copy not named as on Drive is refused"

# 10. next_segment across the log file boundary, as the chain check uses it.
eval "$(sed -n '/^next_segment() {/,/^}/p' "$script")"
assert_eq "000000010000000100000000" "$(next_segment 0000000100000000000000FF)" "next_segment: 0/FF -> 1/00"
assert_eq "00000002000000AB0000001E" "$(next_segment 00000002000000AB0000001D)" "next_segment: inside a log file, timeline kept"

finish "off-site PITR drill"
