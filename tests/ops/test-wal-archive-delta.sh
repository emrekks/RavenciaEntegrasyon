#!/usr/bin/env bash
# deploy/backup/wal-archive.sh delta (the 15-minute WAL stream to the off-site folder) against a stub encryptor, stub
# sudo/docker/flock and plain directories as the WAL archive and the backup volume: what a delta holds, that an empty
# interval makes no file, the chain of deltas, the reset on a new base backup, that a half-written publish never carries
# .verified, that nothing but age-encrypted files is written, that a held lock skips the run, that a new base backup leaves no
# hole in the chain (OPS-004), that young deltas outlive a new base backup for a grace period, and that the worker's switch
# decides (off: nothing published and the old folder removed; unknown: the turn is skipped).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

echo "WAL delta"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/backup" "$work/wal/base" "$work/wal/wal" "$work/label" "$work/empty-secrets"
real_flock="$(command -v flock || true)"
# sudo runs the command; owner, group and mode changes are dropped. FAIL_MATCH makes it fail on any argument containing the
# text: a publish that dies half-way.
cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
if [[ -n "${FAIL_MATCH:-}" && ( -z "${FAIL_CMD:-}" || "$1" == "$FAIL_CMD" ) ]]; then
  for argument in "$@"; do [[ "$argument" == *"$FAIL_MATCH"* ]] && exit 1; done
fi
case "$1" in
  chgrp|chmod) exit 0 ;;
  install)
    shift; args=()
    while (($#)); do case "$1" in -o|-g|-m) shift 2 ;; *) args+=("$1"); shift ;; esac; done
    exec install "${args[@]}" ;;
esac
exec "$@"
EOF
cat > "$work/bin/fake-age" <<'EOF'
#!/usr/bin/env bash
printf 'age-encryption.org/v1\n'
cat
EOF
cat > "$work/bin/plain-age" <<'EOF'
#!/usr/bin/env bash
cat
EOF
# A flock that only knows "held" or "free" (the server and CI use the real one, see the last part of this test).
cat > "$work/bin/flock" <<'EOF'
#!/usr/bin/env bash
[[ -z "${FLOCK_HELD:-}" ]]
EOF
# docker: ps lists two worker copies (the first one must encrypt), exec runs age on stdin. The second copy is written a
# moment after the first, in a write of its own: a reader that leaves after one line (head -n 1) breaks the pipe every
# time, and under pipefail that failed the lookup now and then (Validate run 49640601150).
cat > "$work/bin/docker" <<'EOF'
#!/usr/bin/env bash
case "$1" in
  ps)
    printf '%s\n' "$*" > "$DOCKER_PS_FILE"
    if [[ -z "${NO_WORKER:-}" ]]; then printf 'worker-one\n'; sleep 0.3; printf 'worker-two\n'; fi ;;
  exec) printf '%s\n' "$*" > "$DOCKER_EXEC_FILE"; printf 'age-encryption.org/v1\n'; cat ;;
  inspect) printf '%b' "${WORKER_ENV:-}" ;;
esac
EOF
chmod +x "$work/bin/"*

recipient="age1$(printf 'q%.0s' {1..58})"
part="$work/backup/offsite-extra/wal-delta"
segment() { printf 'wal %s' "$1" | gzip > "$work/wal/wal/0000000100000000000000$1.gz"; }
# A base backup whose backup_label starts at segment $2 (hex, two digits).
make_base() {
  mkdir -p "$work/wal/base/$1"
  echo "START WAL LOCATION: 0/${2}000028 (file 0000000100000000000000$2)" > "$work/label/backup_label"
  tar -C "$work/label" -czf "$work/wal/base/$1/base.tar.gz" backup_label
}
delta() {
  PATH="$work/bin:$PATH" RAVENCIA_EXTRA_BACKUP_ROOT="$work/backup" RAVENCIA_EXTRA_RECIPIENT="${RECIPIENT-$recipient}" \
    RAVENCIA_EXTRA_ENCRYPT="${ENCRYPT-$work/bin/fake-age}" RAVENCIA_WAL_ARCHIVE_ROOT="$work/wal" \
    RAVENCIA_WAL_LOCK_FILE="${LOCK_FILE:-$work/lock}" RAVENCIA_WAL_LOCK_WAIT=1 DOCKER_PS_FILE="$work/docker-ps.txt" \
    DOCKER_EXEC_FILE="$work/docker-exec.txt" RAVENCIA_WAL_DELTA_SWITCH="${SWITCH-on}" RAVENCIA_WAL_DELTA_DROP_GRACE_HOURS="${GRACE-0}" \
    bash "$repository_root/deploy/backup/wal-archive.sh" "${1:-delta}" 2>&1
}
age_files() { find "$part" -mindepth 1 -maxdepth 1 -name '*.tar.age' -printf '%f\n' | sort; }
count_files() { age_files | grep -c . || true; }
members() { tail -c +23 "$part/$1" | tar -tf - | grep -v '/$' | sort | tr '\n' ' '; }
newest_file() { age_files | tail -n 1; }

# 1. No base backup yet: the run is skipped quietly (basebackup and ship are the ones that alert).
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "no base backup: not a failure ($output)"
assert_contains "$output" "no base backup yet" "and says why"
assert_no_dir "$part" "nothing is made"

# 2. First delta: base starts at 05; 03/04 are older, the .backup file is not WAL; history files ride along.
make_base 20261116T030000Z 05
for n in 03 04 05 06 07; do segment "$n"; done
printf 'backup' | gzip > "$work/wal/wal/000000010000000000000005.00000028.backup.gz"
printf 'history' | gzip > "$work/wal/wal/00000002.history.gz"
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "the first delta is made ($output)"
first_file="$(newest_file)"
if [[ "$first_file" =~ ^[0-9]{8}T[0-9]{6}Z-000000010000000000000005-000000010000000000000007\.tar\.age$ ]]; then pass "named <UTC time>-<first>-<last>.tar.age ($first_file)"; else fail "named <UTC time>-<first>-<last>.tar.age ($first_file)"; fi
assert_eq "wal/000000010000000000000005.gz wal/000000010000000000000006.gz wal/000000010000000000000007.gz wal/00000002.history.gz " "$(members "$first_file")" "segments from the base's start on and the history file, no .backup file"
assert_eq "000000010000000000000007" "$(cat "$part/.last-shipped")" ".last-shipped is the last segment"
assert_eq "00000002.history.gz" "$(cat "$part/.shipped-history")" "the shipped history file is remembered"
if [[ -f "$part/.verified" ]] && (cd "$part" && sha256sum -c --quiet SHA256SUMS); then pass "SHA256SUMS matches and .verified is there"; else fail "SHA256SUMS matches and .verified is there"; fi
assert_eq "1" "$(wc -l < "$part/SHA256SUMS" | tr -d ' ')" "SHA256SUMS lists the one file"

# 3. Nothing new: no file.
verified_before="$(cat "$part/.verified")"
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "an empty interval is not a failure ($output)"
assert_contains "$output" "nothing new" "it says so"
assert_eq "1" "$(count_files)" "and makes no file"
assert_eq "$verified_before" "$(cat "$part/.verified")" "nor touches the marker"

# 4. Two deltas in a row: the second holds only the new segments.
for n in 08 09; do segment "$n"; done
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "the second delta is made ($output)"
assert_eq "2" "$(count_files)" "two files now"
second_file="$(newest_file)"
assert_eq "wal/000000010000000000000008.gz wal/000000010000000000000009.gz " "$(members "$second_file")" "the second holds only the new segments (no history file again)"
assert_eq "000000010000000000000009" "$(cat "$part/.last-shipped")" ".last-shipped moved on"
assert_eq "2" "$(wc -l < "$part/SHA256SUMS" | tr -d ' ')" "SHA256SUMS lists both"
if (cd "$part" && sha256sum -c --quiet SHA256SUMS); then pass "and both match"; else fail "and both match"; fi

# 5. A new base backup (start 0B): the deltas that end before it go (grace 0 here), and the stream goes on from the last
# shipped segment: 0A, archived after the last delta but before the new base's start, is shipped too. Until tonight's Drive
# copy carries the new base, a restore after a host loss starts from last night's copy and needs 0A (OPS-004: it was skipped).
make_base 20261117T030000Z 0B
for n in 0A 0B 0C; do segment "$n"; done
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "the run after a new base backup works ($output)"
assert_eq "1" "$(count_files)" "the old deltas are removed, one new file is left"
third_file="$(newest_file)"
assert_eq "wal/00000001000000000000000A.gz wal/00000001000000000000000B.gz wal/00000001000000000000000C.gz " "$(members "$third_file")" "the new delta goes on from the last shipped segment, no hole before the new base's start"
assert_eq "00000001000000000000000C" "$(cat "$part/.last-shipped")" ".last-shipped moved on"
assert_eq "1" "$(wc -l < "$part/SHA256SUMS" | tr -d ' ')" "SHA256SUMS lists only what is left"
if (cd "$part" && sha256sum -c --quiet SHA256SUMS); then pass "and it matches"; else fail "and it matches"; fi

# 6. A publish that dies half-way never leaves .verified; the next run repairs it.
for n in 0D 0E; do segment "$n"; done
status=0; output="$(FAIL_MATCH=".last-shipped.incoming" delta)" || status=$?
if (( status != 0 )); then pass "a half-written publish fails the run"; else fail "a half-written publish fails the run ($output)"; fi
if [[ ! -e "$part/.verified" ]]; then pass "and leaves no .verified"; else fail "and leaves no .verified"; fi
assert_eq "00000001000000000000000C" "$(cat "$part/.last-shipped")" "nor moves .last-shipped"
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "the next run succeeds ($output)"
if [[ -f "$part/.verified" ]]; then pass "and writes .verified last"; else fail "and writes .verified last"; fi
assert_eq "00000001000000000000000E" "$(cat "$part/.last-shipped")" "with .last-shipped moved on"
if (cd "$part" && sha256sum -c --quiet SHA256SUMS) && [[ "$(wc -l < "$part/SHA256SUMS" | tr -d ' ')" == "$(count_files)" ]]; then pass "SHA256SUMS covers every file the part holds"; else fail "SHA256SUMS covers every file the part holds"; fi
# A run that died after the files but before the marker, with nothing new to ship: the marker is written again.
rm -f "$part/.verified"
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "a missing marker alone is repaired ($output)"
if [[ -f "$part/.verified" ]]; then pass "the marker is back"; else fail "the marker is back"; fi

# 7. An encryptor that leaves the stream plain is refused; nothing plain lands in offsite-extra.
before="$(age_files | tr '\n' ' ')"
segment 0F
status=0; output="$(ENCRYPT="$work/bin/plain-age" delta)" || status=$?
assert_eq "1" "$status" "a plain stream is refused"
assert_contains "$output" "not age-encrypted" "and says so"
assert_eq "$before" "$(age_files | tr '\n' ' ')" "no file was added"
assert_eq "00000001000000000000000E" "$(cat "$part/.last-shipped")" "and .last-shipped did not move"
stray="$(find "$work/backup/offsite-extra" -type f -not -name '*.tar.age' -not -name 'SHA256SUMS' -not -name '.*' | tr '\n' ' ')"
assert_eq "" "$stray" "nothing but age files and their checksums is in the part"
for file in "$part"/*.tar.age; do
  if [[ "$(head -c 22 "$file")" == "age-encryption.org/v1" ]]; then pass "${file##*/} starts with the age header"; else fail "${file##*/} starts with the age header"; fi
done

# 8. The encrypting container is found by its compose label: the first running worker, whatever its name.
rm -f "$work/docker-ps.txt" "$work/docker-exec.txt"
status=0; output="$(ENCRYPT="" delta)" || status=$?
assert_eq "0" "$status" "encrypting through the worker works ($output)"
assert_contains "$(cat "$work/docker-ps.txt")" "label=com.docker.compose.service=worker" "the container is looked up by the compose service label"
assert_contains "$(cat "$work/docker-ps.txt")" "status=running" "among the running ones"
assert_contains "$(cat "$work/docker-exec.txt")" "exec -i worker-one age --encrypt --recipient $recipient" "and the first one encrypts"
assert_eq "00000001000000000000000F" "$(cat "$part/.last-shipped")" "the segment was shipped"

# 9. No age key: skipped, nothing shipped.
segment 10
before="$(age_files | tr '\n' ' ')"
status=0; output="$(RECIPIENT="" delta)" || status=$?
assert_eq "0" "$status" "no age key is not a delta failure ($output)"
assert_contains "$output" "no age public key" "it says so"
assert_eq "$before" "$(age_files | tr '\n' ' ')" "and ships nothing"

# 10. The lock: a held lock makes the delta skip its turn (and a ship or base backup wait, then fail).
status=0; output="$(FLOCK_HELD=1 delta)" || status=$?
assert_eq "0" "$status" "a held lock skips the delta without failing ($output)"
assert_contains "$output" "another WAL archive job holds the lock" "and says so"
assert_eq "$before" "$(age_files | tr '\n' ' ')" "nothing is shipped meanwhile"
status=0; output="$(FLOCK_HELD=1 delta ship)" || status=$?
assert_eq "1" "$status" "ship waits for the lock and gives up"
assert_contains "$output" "still holds the lock" "with the reason"
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "with the lock free the delta ships ($output)"
assert_eq "000000010000000000000010" "$(cat "$part/.last-shipped")" "the segment that waited"

# 11. An archive that starts over (rebuilt cluster): .last-shipped is newer than anything archived.
echo 0000000100000000000000FF > "$part/.last-shipped"
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "a reset archive is handled ($output)"
assert_contains "$output" "archive was reset" "and reported"
assert_eq "000000010000000000000010" "$(cat "$part/.last-shipped")" "the stream starts over from the base's start"

# 12. No running worker (deploy time): the turn is skipped without a failure and without moving .last-shipped.
segment 11
before="$(age_files | tr '\n' ' ')"
status=0; output="$(NO_WORKER=1 ENCRYPT="" delta)" || status=$?
assert_eq "0" "$status" "no running worker is not a failure ($output)"
assert_contains "$output" "worker not running" "it says so"
assert_eq "$before" "$(age_files | tr '\n' ' ')" "nothing is shipped"
assert_eq "000000010000000000000010" "$(cat "$part/.last-shipped")" "and .last-shipped did not move"

# 13. Leftovers of a failed publish: removed on the way out, and by the next run when something else killed it.
status=0; output="$(FAIL_CMD=mv FAIL_MATCH=".last-shipped.incoming" delta)" || status=$?
if (( status != 0 )); then pass "a publish that fails on the last rename fails the run"; else fail "a publish that fails on the last rename fails the run ($output)"; fi
assert_eq "" "$(find "$part" -name '.*.incoming' | tr '\n' ' ')" "no .incoming leftover stays after a failed run"
touch "$part/.old-run.tar.age.incoming" "$part/.SHA256SUMS.incoming"
status=0; output="$(delta)" || status=$?
assert_eq "0" "$status" "the next run succeeds ($output)"
assert_eq "" "$(find "$part" -name '.*.incoming' | tr '\n' ' ')" "and clears the leftovers of a run that was killed"
assert_eq "000000010000000000000011" "$(cat "$part/.last-shipped")" "the segment was shipped"

# 14. A lock file that cannot be opened: basebackup and ship carry on without it (the old behaviour) with a warning, delta stops.
segment 12
bad_lock="$work/no-such-directory/lock"
status=0; output="$(LOCK_FILE="$bad_lock" delta ship)" || status=$?
assert_eq "0" "$status" "ship still works without a lock file ($output)"
assert_contains "$output" "running without it" "with a warning"
assert_contains "$output" "WAL archive shipped" "and ships"
status=0; output="$(LOCK_FILE="$bad_lock" delta)" || status=$?
assert_eq "1" "$status" "delta refuses to run without its lock"
assert_contains "$output" "Cannot open the lock file" "and says why"

# 15. The grace: after a new base backup (start 20) the deltas that end before it stay while they are younger than
# RAVENCIA_WAL_DELTA_DROP_GRACE_HOURS (default 6; their names carry this minute), so a worker turn that failed can still send
# them; past the grace they go.
make_base 20261119T030000Z 20
for n in 13 14 15 16 17 18 19 1A 1B 1C 1D 1E 1F 20 21; do segment "$n"; done
before_count="$(count_files)"
status=0; output="$(GRACE=6 delta)" || status=$?
assert_eq "0" "$status" "a delta after a new base backup works within the grace ($output)"
assert_eq "$((before_count + 1))" "$(count_files)" "the young old deltas stay, one new file is added"
assert_contains "$output" "0 old delta(s) removed" "nothing was removed"
assert_eq "000000010000000000000012" "$(members "$(newest_file)" | cut -d' ' -f1 | sed 's|wal/||; s|\.gz||')" "the new delta starts right after the last shipped segment (12)"
status=0; output="$(GRACE=0 delta)" || status=$?
assert_eq "0" "$status" "the next run past the grace works ($output)"
assert_eq "1" "$(count_files)" "the deltas that end before the new base's start are gone"
if (cd "$part" && sha256sum -c --quiet SHA256SUMS) && [[ "$(wc -l < "$part/SHA256SUMS" | tr -d ' ')" == 1 ]]; then pass "SHA256SUMS lists only what is left"; else fail "SHA256SUMS lists only what is left"; fi

# 16. The worker's switch, read from the running worker's environment (SWITCH="" uses the real lookup through the docker stub).
switch_of() { PATH="$work/bin:$PATH" DOCKER_PS_FILE="$work/docker-ps.txt" WORKER_ENV="$1" NO_WORKER="${2:-}" bash -c 'source "$1"; extra_wal_delta_switch' _ "$repository_root/deploy/backup/offsite-extra-lib.sh"; }
assert_eq "on" "$(switch_of 'PATH=/usr/bin\nOffsiteBackup__WalDelta__Enabled=true\n')" "true on the worker: on"
assert_eq "on" "$(switch_of 'OffsiteBackup__WalDelta__Enabled= True \n')" "read like .NET: any case, blanks ignored"
assert_eq "off" "$(switch_of 'OffsiteBackup__WalDelta__Enabled=false\n')" "false: off"
assert_eq "off" "$(switch_of 'OffsiteBackup__WalDelta__Enabled=\n')" "empty: off, as the worker reads it"
assert_eq "off" "$(switch_of 'OffsiteBackup__WalDelta__Enabled=true\nOffsiteBackup__Enabled=false\n')" "every off-site copy switched off: off"
assert_eq "unknown" "$(switch_of 'PATH=/usr/bin\n')" "a worker that does not name the switch: unknown, never off"
assert_eq "unknown" "$(switch_of 'OffsiteBackup__WalDelta__Enabled=true\n' 1)" "no running worker: unknown"
assert_contains "$(cat "$work/docker-ps.txt")" "label=com.docker.compose.service=worker" "the worker is found by its compose label"

# 17. Unknown: the turn is skipped, nothing is published or removed.
segment 22
before="$(age_files | tr '\n' ' ')"
status=0; output="$(SWITCH="" WORKER_ENV='PATH=/usr/bin\n' delta)" || status=$?
assert_eq "0" "$status" "an unknown switch is not a failure ($output)"
assert_contains "$output" "whether the stream is on is unknown" "it says so"
assert_eq "$before" "$(age_files | tr '\n' ' ')" "and nothing changes"
status=0; output="$(SWITCH="" WORKER_ENV='OffsiteBackup__WalDelta__Enabled=true\n' delta)" || status=$?
assert_eq "0" "$status" "the switch read from the worker publishes ($output)"
assert_eq "000000010000000000000022" "$(cat "$part/.last-shipped")" "the waiting segment is shipped"

# 18. Off: nothing is published and the host's old delta folder goes (the copies on Drive stay); off again with no folder
# is a quiet no-op.
segment 23
status=0; output="$(SWITCH="" WORKER_ENV='OffsiteBackup__WalDelta__Enabled=false\n' delta)" || status=$?
assert_eq "0" "$status" "off is not a failure ($output)"
assert_contains "$output" "old delta folder offsite-extra/wal-delta was removed" "it says what it removed"
assert_no_dir "$part" "the host's delta folder is gone"
status=0; output="$(SWITCH=off delta)" || status=$?
assert_eq "0" "$status" "off without a folder is not a failure ($output)"
assert_contains "$output" "nothing published" "and publishes nothing"
assert_no_dir "$part" "no folder is made"
status=0; output="$(FLOCK_HELD=1 SWITCH=off delta)" || status=$?
assert_eq "0" "$status" "off with a held lock and no folder never waits for the lock ($output)"

# Real flock (the server and CI have it; Git Bash on Windows does not): a lock held by another process skips the run.
if [[ -n "$real_flock" ]]; then
  mkdir -p "$work/realbin"
  for tool in "$work/bin/"*; do [[ "${tool##*/}" == flock ]] || cp "$tool" "$work/realbin/"; done
  ( "$real_flock" "$work/real.lock" sleep 4 ) &
  holder=$!
  sleep 1
  status=0
  output="$(PATH="$work/realbin:$PATH" RAVENCIA_EXTRA_BACKUP_ROOT="$work/backup" RAVENCIA_EXTRA_RECIPIENT="$recipient" \
    RAVENCIA_EXTRA_ENCRYPT="$work/bin/fake-age" RAVENCIA_WAL_ARCHIVE_ROOT="$work/wal" RAVENCIA_WAL_LOCK_FILE="$work/real.lock" RAVENCIA_WAL_DELTA_SWITCH=on \
    bash "$repository_root/deploy/backup/wal-archive.sh" delta 2>&1)" || status=$?
  assert_eq "0" "$status" "with the real flock, a held lock skips the run ($output)"
  assert_contains "$output" "another WAL archive job holds the lock" "and says so"
  wait "$holder" || true
else
  echo "  skip real flock (not installed here; CI runs it)"
fi

finish "WAL delta"
