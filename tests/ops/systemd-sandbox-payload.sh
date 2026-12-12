#!/usr/bin/env bash
# The host commands the ravencia-* units' scripts rely on, run on harmless temporary files. Fed to a transient systemd unit
# that carries one unit's sandbox settings (systemd-sandbox-smoke.sh), so a setting that makes one of them fail (the live
# finding of 11 Dec 2026: RestrictSUIDSGID=yes made tar answer "Cannot stat: Function not implemented") fails here first.
# Prints "SMOKE_FAIL: <step>" for every step that fails and exits 1; "SMOKE_SKIP: <tool>" for a tool this host lacks.
# Read-only for the host: everything happens under a mktemp directory (and $STATE_DIRECTORY when systemd gave one).
set -u

failed=0
dir="$(mktemp -d)" || { echo "SMOKE_FAIL: mktemp"; exit 1; }
trap 'rm -rf -- "$dir"' EXIT
mkdir -p "$dir/src/sub" "$dir/out" || { echo "SMOKE_FAIL: mkdir"; exit 1; }
printf 'segment' | gzip > "$dir/src/a.gz" || { echo "SMOKE_FAIL: gzip"; failed=1; }
printf 'secret' > "$dir/src/b.txt"
printf 'nested' > "$dir/src/sub/c.txt"

# step <name> <command...>: runs it quietly; a failure prints the name and the command's own message.
step() {
  local name="$1" message
  shift
  if ! message="$("$@" 2>&1 >/dev/null)"; then
    echo "SMOKE_FAIL: $name: ${message:-no message}"
    failed=1
  fi
}
have() { command -v "$1" >/dev/null 2>&1 || { echo "SMOKE_SKIP: $1"; return 1; }; }

# tar: the scripts create archives from files on the host (wal-archive.sh, secrets-escrow.sh, offsite-copy.sh), read one
# (start_segment) and extract one (restore drills).
tar_create() { tar -C "$dir/src" -cf - -- a.gz b.txt sub > "$dir/out/x.tar"; }
tar_create_gz() { tar -C "$dir/src" -czf "$dir/out/x.tgz" . ; }
tar_list() { tar -tf "$dir/out/x.tar"; }
tar_read_member() { tar -xzOf "$dir/out/x.tgz" ./b.txt; }
tar_extract() { mkdir -p "$dir/out/ex" && tar -xf "$dir/out/x.tar" -C "$dir/out/ex" && [[ -s "$dir/out/ex/sub/c.txt" ]]; }
tar_extract_gz() { mkdir -p "$dir/out/exz" && tar -xzf "$dir/out/x.tgz" -C "$dir/out/exz" && [[ -s "$dir/out/exz/a.gz" ]]; }
if have tar; then
  step "tar create (stdout, members from a directory)" tar_create
  step "tar create gzip" tar_create_gz
  step "tar list" tar_list
  step "tar read one member (-xzOf)" tar_read_member
  step "tar extract" tar_extract
  step "tar extract gzip" tar_extract_gz
fi

# cp, install, chmod, mv, ln, rm: publishing and the root-owned script copy.
step "cp -R" cp -R -- "$dir/src" "$dir/out/copy"
step "cp -p" cp -p -- "$dir/src/b.txt" "$dir/out/b-preserved.txt"
step "install -m (file)" install -m 0640 -- "$dir/src/b.txt" "$dir/out/installed.txt"
step "install -d -m" install -d -m 0750 -- "$dir/out/installed-dir"
step "chmod" chmod 0640 -- "$dir/out/installed.txt"
step "chmod (directory)" chmod 0750 -- "$dir/out/installed-dir"
step "mv" mv -- "$dir/out/installed.txt" "$dir/out/moved.txt"
step "ln -s" ln -s -- "$dir/src/b.txt" "$dir/out/link"
step "rm -rf" rm -rf -- "$dir/out/copy"

# sha256sum, gzip, find, stat, sort: checksums of what was written, listings of the archive directories.
sha_write() { (cd "$dir/src" && sha256sum -- a.gz b.txt > "$dir/out/SUMS"); }
sha_check() { (cd "$dir/src" && sha256sum -c --quiet "$dir/out/SUMS"); }
find_list() { [[ "$(find "$dir/src" -mindepth 1 -maxdepth 1 -type f -name "*.gz" -printf "%f\n" | sort)" == *a.gz* ]]; }
find_age() { [[ -n "$(find "$dir/src/b.txt" -maxdepth 0 -printf "%T@")" ]]; }
find_delete() { touch "$dir/out/.x.incoming" && find "$dir/out" -maxdepth 1 -name ".*.incoming" -delete && [[ ! -e "$dir/out/.x.incoming" ]]; }
flock_try() { exec 9>>"$dir/out/lock" && flock -n 9; }
step "sha256sum" sha_write
step "sha256sum -c" sha_check
step "gzip -t" gzip -t "$dir/src/a.gz"
step "gunzip -c" gunzip -c "$dir/src/a.gz"
step "find -printf" find_list
step "find -printf %T@ (a file's age)" find_age
step "find -delete" find_delete
step "stat" stat -c %Y -- "$dir/src/b.txt"
step "date -u" date -u +%Y-%m-%dT%H:%M:%SZ

# flock: the one-job-at-a-time locks (wal-archive.sh, offsite-copy.sh, deploy lock).
if have flock; then
  step "flock -n (fd 9)" flock_try
fi

# age, when the host has it (the worker container does the encrypting; the host copy only exists for the off-site copy).
if have age && have age-keygen; then
  age_roundtrip() {
    age-keygen -o "$dir/out/key.txt" >/dev/null 2>&1 || return 1
    recipient="$(age-keygen -y "$dir/out/key.txt")"
    age --encrypt --recipient "$recipient" < "$dir/src/b.txt" > "$dir/out/b.age" || return 1
    [[ "$(head -c 22 "$dir/out/b.age")" == "age-encryption.org/v1" ]]
  }
  step "age encrypt" age_roundtrip
fi

# The unit's own state directory (the health watch's last.txt, failure counters): written through a rename as healthwatch.sh does.
if [[ -n "${STATE_DIRECTORY:-}" ]]; then
  state_write() { printf 'probe\n' > "$STATE_DIRECTORY/.probe.new" && mv -f -- "$STATE_DIRECTORY/.probe.new" "$STATE_DIRECTORY/probe" && rm -f -- "$STATE_DIRECTORY/probe"; }
  step "state directory write ($STATE_DIRECTORY)" state_write
fi

if (( failed )); then exit 1; fi
echo "SMOKE_OK"
