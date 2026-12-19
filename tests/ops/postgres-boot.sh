#!/usr/bin/env bash
# Boot proof for the production PostgreSQL service (Validate's postgres-boot job; needs Docker and passwordless sudo, as on
# a GitHub runner). If PostgreSQL does not start with the command line in deploy/compose/compose.yaml, the live database
# is down until someone fixes the host by hand, so this starts the service exactly as defined there (the same image digest,
# command, volumes and one-shot volume owner, read from the file by Compose, not copied) and proves:
#   1. a data directory made by an older command line (no archiving, no preloaded library) opens with the new one and keeps
#      its rows: the production transition, a restart of an existing cluster;
#   2. every "-c name=value" of the command is applied from the command line (pg_settings), none waits for a restart, and
#      the values equal the file's; shared_preload_libraries, archive_mode and the other must-haves are present;
#   3. pg_stat_statements loads, and a WAL switch puts a valid gzip file into the archive volume without one failure;
#   4. the repository's own scripts work on that server: wal-archive.sh basebackup and status, then restore-drill.sh --pitr
#      recovers to a moment between two transactions and stops before the later one (the whole point-in-time path).
#   5. the off-site path (OPS-004): wal-archive.sh ship and delta publish as on the host (a stand-in for age), and
#      offsite-drill.sh pitr brings the rows back from the set copy's WAL archive and the deltas alone, with no hole across a
#      new base backup, and refuses a chain with a missing delta.
# Usage: bash tests/ops/postgres-boot.sh      (changes only Compose project "marketplacehub" on the machine: CI only)
set -Eeuo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
cd -- "$repository_root"

compose_file="deploy/compose/compose.yaml"
secrets_dir="deploy/secrets"
work="$(mktemp -d)"
placeholders=()
compose=(docker compose -f "$compose_file")
# POSTGRES_IMAGE_REF (Validate: the GHCR copy of the same digest, .github/scripts/pg-image.sh) replaces the image of every service
# that runs the pinned PostgreSQL image; unset, compose.yaml's own reference is used.
if [[ -n "${POSTGRES_IMAGE_REF:-}" ]]; then
  printf 'services:\n  postgres:\n    image: %s\n  pg-wal-archive-volume:\n    image: %s\n' "$POSTGRES_IMAGE_REF" "$POSTGRES_IMAGE_REF" > "$work/image.yaml"
  compose+=(-f "$work/image.yaml")
fi
archive_dir=/var/lib/postgresql/wal-archive/wal

step() { printf '\n== %s\n' "$*"; }
die() { printf 'postgres-boot: %s\n' "$*" >&2; exit 1; }

cleanup() {
  local status=$?
  if (( status != 0 )); then
    echo "postgres-boot failed; the end of PostgreSQL's log:" >&2
    "${compose[@]}" logs --no-color --tail 150 postgres >&2 || true
  fi
  "${compose[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true
  if ((${#placeholders[@]})); then rm -f -- "${placeholders[@]}"; fi
  rmdir -- "$secrets_dir" 2>/dev/null || true
  # Step 7 leaves root-owned files (the host side publishes as root): sudo, as step 6 uses it.
  sudo rm -rf -- "$work" 2>/dev/null || rm -rf -- "$work" || true
  exit "$status"
}
trap cleanup EXIT

command -v jq >/dev/null || die "jq is required"
mkdir -p -- "$secrets_dir"
for name in postgres_password.txt app_db_connection.txt credential_key.txt; do
  [[ ! -e "$secrets_dir/$name" ]] || die "refusing to replace an existing $secrets_dir/$name"
  placeholders+=("$secrets_dir/$name")
done
printf '%s' 'postgres-boot-test-only' > "$secrets_dir/postgres_password.txt"
: > "$secrets_dir/app_db_connection.txt"
: > "$secrets_dir/credential_key.txt"

# The runner may have fewer CPUs than the 3.00 the service is limited to (Docker refuses a larger quota than the machine has).
extra=()
cpus="$(nproc)"
if (( cpus < 3 )); then
  printf 'services:\n  postgres:\n    deploy:\n      resources:\n        limits:\n          cpus: "%s.00"\n' "$cpus" > "$work/cpus.yaml"
  extra=(-f "$work/cpus.yaml")
fi

q() { "${compose[@]}" "${extra[@]}" exec -T postgres psql -X -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -Atc "$1"; }
# A value from the Compose file is handed to psql as a variable, never spliced into the SQL text.
qv() { printf '%s\n' "$1" | "${compose[@]}" "${extra[@]}" exec -T postgres psql -X -v ON_ERROR_STOP=1 -v "v=$2" -U marketplacehub -d marketplacehub -Atq; }

# The image starts a temporary server (socket only, listen_addresses empty) to initialise a new data directory and the Docker
# health check already answers there; the real server is the one that listens on all addresses.
wait_ready() {
  for _ in $(seq 1 90); do
    if [[ "$(q "show listen_addresses" 2>/dev/null || true)" == "*" ]]; then return 0; fi
    sleep 2
  done
  die "PostgreSQL did not start listening within 3 minutes"
}

wait_healthy() {
  local id status
  for _ in $(seq 1 90); do
    id="$("${compose[@]}" "${extra[@]}" ps -q postgres)"
    if [[ -n "$id" ]]; then
      status="$(docker inspect -f '{{.State.Health.Status}}' "$id" 2>/dev/null || true)"
      if [[ "$status" == healthy ]]; then return 0; fi
    fi
    sleep 2
  done
  die "PostgreSQL did not become healthy within 3 minutes"
}

step "1. a data directory made by the previous command line (no archiving, nothing preloaded)"
# What production runs today, as an override: only the settings that shape an existing cluster (it is a transition test, not
# a copy of the new command).
printf 'services:\n  postgres:\n    command: [postgres, -c, max_connections=150, -c, log_min_duration_statement=2000]\n' > "$work/previous.yaml"
"${compose[@]}" "${extra[@]}" -f "$work/previous.yaml" up -d postgres
wait_ready
wait_healthy
[[ "$(q 'show archive_mode')" == off ]] || die "the previous command line should not archive"
[[ -z "$(q 'show shared_preload_libraries')" ]] || die "the previous command line should preload nothing"
q 'create table boot_proof_existing (id int primary key, note text)' >/dev/null
q "insert into boot_proof_existing values (1, 'rows made before the new command line')" >/dev/null
id="$("${compose[@]}" "${extra[@]}" ps -q postgres)"
"${compose[@]}" "${extra[@]}" stop postgres
[[ "$(docker inspect -f '{{.State.ExitCode}}' "$id")" == 0 ]] || die "PostgreSQL did not stop cleanly (exit code $(docker inspect -f '{{.State.ExitCode}}' "$id"))"
stopped_log="$(docker logs "$id" 2>&1)"
[[ "$stopped_log" == *"database system is shut down"* ]] || die "no clean shutdown line in the log"

step "2. the same data directory under the command line of $compose_file"
"${compose[@]}" "${extra[@]}" up -d postgres
wait_ready
wait_healthy
[[ "$(q 'select count(*) from boot_proof_existing')" == 1 ]] || die "the existing rows are gone after the new command line"
echo "existing data directory opened, row kept"

step "3. every setting of the command line is applied"
mapfile -t settings < <("${compose[@]}" "${extra[@]}" config --format json | jq -r '.services.postgres.command[] | select(test("^[a-z_]+(\\.[a-z_]+)?="))')
(( ${#settings[@]} >= 15 )) || die "only ${#settings[@]} settings read from the command (expected at least 15)"
seen=" "
for setting in "${settings[@]}"; do
  name="${setting%%=*}"
  value="${setting#*=}"
  seen+="$name "
  row="$(q "select source || ' ' || pending_restart::text from pg_settings where name = '$name'")"
  [[ "$row" == "command line false" ]] || die "$name: expected 'command line false', got '${row:-not a setting}'"
  if [[ "$value" =~ ^[0-9]+$ ]]; then
    # A bare number is in the setting's own unit, which is what pg_settings.setting shows.
    [[ "$(q "select setting from pg_settings where name = '$name'")" == "$value" ]] || die "$name: expected $value"
  else
    same="$(qv "select current_setting('$name') = :'v'" "$value")"
    # 4GB can show as 4096MB, a time as another unit: compare as a size, then as an interval.
    [[ "$same" == t ]] || same="$(qv "select pg_size_bytes(current_setting('$name')) = pg_size_bytes(:'v')" "$value" 2>/dev/null || echo f)"
    [[ "$same" == t ]] || same="$(qv "select current_setting('$name')::interval = (:'v')::interval" "$value" 2>/dev/null || echo f)"
    [[ "$same" == t ]] || die "$name: the server runs '$(q "show $name")', the file says '$value'"
  fi
  echo "ok $name"
done
for required in shared_preload_libraries archive_mode archive_timeout archive_command log_parameter_max_length idle_in_transaction_session_timeout max_wal_size; do
  [[ "$seen" == *" $required "* ]] || die "the command line of $compose_file has no $required"
done
[[ "$(q 'show shared_preload_libraries')" == *pg_stat_statements* ]] || die "pg_stat_statements is not preloaded"
[[ "$(q 'show archive_mode')" == on ]] || die "archive_mode is not on"
[[ "$(q 'show log_parameter_max_length')" == 0 ]] || die "log_parameter_max_length is not 0"
echo "SHOW shared_preload_libraries = $(q 'show shared_preload_libraries'); archive_mode = $(q 'show archive_mode'); archive_timeout = $(q 'show archive_timeout')"

step "4. pg_stat_statements and the archive"
# restore-drill-pitr.sh and the runbook unpack a base backup into this directory.
[[ "$(q 'show data_directory')" == /var/lib/postgresql/18/docker ]] || die "the data directory is $(q 'show data_directory'), not /var/lib/postgresql/18/docker"
# The archive command itself, as the server has it, on a test segment: archived once; the same segment again is success (the
# server retries one after a crash that came before it marked it done); a different file under the same name fails and the
# archived copy stays as it was.
pg_exec() { "${compose[@]}" "${extra[@]}" exec -T -u postgres postgres sh -c "$1"; }
archive_command="$(q 'show archive_command')"
run_archive() { # $1 = file to archive; prints the exit code
  local command="${archive_command//%f/CI_TEST_SEGMENT}" status=0
  command="${command//%p/$1}"
  pg_exec "$command" >/dev/null 2>&1 || status=$?
  printf '%s' "$status"
}
pg_exec 'head -c 200000 /dev/urandom > /tmp/ci-segment-a; head -c 200000 /dev/urandom > /tmp/ci-segment-b'
[[ "$(run_archive /tmp/ci-segment-a)" == 0 ]] || die "the archive command failed on a new segment"
pg_exec "gzip -t $archive_dir/CI_TEST_SEGMENT.gz && ! test -e $archive_dir/CI_TEST_SEGMENT.gz.part" || die "the archived test segment is broken or left a .part"
before_sum="$(pg_exec "sha256sum $archive_dir/CI_TEST_SEGMENT.gz")"
[[ "$(run_archive /tmp/ci-segment-a)" == 0 ]] || die "archiving the same segment twice must succeed (cmp or gzip missing in the image?)"
[[ "$(run_archive /tmp/ci-segment-b)" != 0 ]] || die "a different file under an archived name must fail"
[[ "$(pg_exec "sha256sum $archive_dir/CI_TEST_SEGMENT.gz")" == "$before_sum" ]] || die "the archived copy was overwritten"
pg_exec "rm -f $archive_dir/CI_TEST_SEGMENT.gz* /tmp/ci-segment-a /tmp/ci-segment-b"
echo "archive command: new segment archived, repeat accepted, different content refused"

q 'create extension if not exists pg_stat_statements' >/dev/null
[[ "$(q 'select count(*) > 0 from pg_stat_statements')" == t ]] || die "pg_stat_statements collected nothing"
q "insert into boot_proof_existing values (2, 'before the WAL switch')" >/dev/null
q 'select pg_switch_wal()' >/dev/null
archived=""
for _ in $(seq 1 60); do
  archived="$(q 'select archived_count from pg_stat_archiver')"
  if (( archived >= 1 )); then break; fi
  sleep 1
done
(( archived >= 1 )) || die "no WAL segment was archived within a minute of pg_switch_wal()"
[[ "$(q 'select failed_count from pg_stat_archiver')" == 0 ]] || die "the archiver reports failures"
last="$(q 'select last_archived_wal from pg_stat_archiver')"
"${compose[@]}" "${extra[@]}" exec -T postgres sh -ceu "
  f='$archive_dir/$last.gz'
  test -s \"\$f\"
  gzip -t \"\$f\"
  test \"\$(stat -c %U \"\$f\")\" = postgres
  test -z \"\$(ls '$archive_dir' | grep '\\.part\$' || true)\"
  ls -l '$archive_dir'" || die "the archived file $last.gz is missing, broken or not the postgres user's"
# The same query the health watch asks (deploy/scripts/healthwatch.sh): its answer must fit the pattern it parses.
archiver="$(q "select current_setting('archive_mode'), coalesce(extract(epoch from now() - last_archived_time)::bigint, -1), failed_count,
  coalesce(last_failed_time > coalesce(last_archived_time, '-infinity'), false) from pg_stat_archiver" | tr '|' ' ')"
[[ "$archiver" =~ ^on\ (-?[0-9]+)\ ([0-9]+)\ ([tf])$ ]] || die "the health watch query answers '$archiver'"
echo "archived $archived segment(s), last $last.gz; health watch reads: $archiver"

step "5. base backup, point-in-time recovery between two transactions"
# restore-drill.sh checks these two tables of the application's database in what it restores.
q 'create schema if not exists iam' >/dev/null
q 'create table iam.tenants (id int primary key)' >/dev/null
q 'insert into iam.tenants values (1)' >/dev/null
q 'create table public."__EFMigrationsHistory" ("MigrationId" text primary key, "ProductVersion" text)' >/dev/null
q "insert into public.\"__EFMigrationsHistory\" values ('boot-proof', '0')" >/dev/null
bash deploy/backup/wal-archive.sh basebackup
bash deploy/backup/wal-archive.sh status
q "insert into boot_proof_existing values (3, 'before the target')" >/dev/null
sleep 2
target="$(date '+%Y-%m-%d %H:%M:%S%z')"
sleep 2
q "insert into boot_proof_existing values (4, 'after the target')" >/dev/null
before="$(q 'select archived_count from pg_stat_archiver')"
q 'select pg_switch_wal()' >/dev/null
for _ in $(seq 1 60); do
  now="$(q 'select archived_count from pg_stat_archiver')"
  if (( now > before )); then break; fi
  sleep 1
done
(( now > before )) || die "the segment with the later transaction was not archived"
drill="$(bash deploy/backup/restore-drill.sh --pitr "$target")"
printf '%s\n' "$drill"
[[ "$drill" == *"PITR drill passed:"* ]] || die "the point-in-time drill did not pass"
[[ "$drill" == *"recovery stopping before commit"* ]] || die "recovery did not stop at the target (it replayed past it or ended early)"
[[ "$drill" != *"no transaction replayed"* ]] || die "recovery replayed nothing after the base backup"

step "6. rotation: the third base backup removes the oldest one and the WAL only it needed; an old failed attempt is cleaned"
root="$(sudo docker volume inspect --format '{{.Mountpoint}}' marketplacehub_pg_wal_archive)"
list_bases() { sudo find "$root/base" -mindepth 1 -maxdepth 1 -type d -name '????????T??????Z' -printf '%f\n' | sort; }
oldest_before="$(list_bases | head -n 1)"
[[ -n "$oldest_before" ]] || die "no base backup to rotate"
sudo mkdir "$root/base/.20200101T000000Z.partial"
sudo touch -d '3 hours ago' "$root/base/.20200101T000000Z.partial"
sleep 1
bash deploy/backup/wal-archive.sh basebackup
sleep 1
bash deploy/backup/wal-archive.sh basebackup
mapfile -t bases < <(list_bases)
(( ${#bases[@]} == 2 )) || die "expected 2 base backups after rotation, found ${#bases[@]}: ${bases[*]}"
[[ "${bases[*]}" != *"$oldest_before"* ]] || die "the oldest base backup $oldest_before was not removed"
sudo test ! -e "$root/base/.20200101T000000Z.partial" || die "the old failed attempt was not cleaned up"
start="$(sudo tar -xzOf "$root/base/${bases[0]}/base.tar.gz" backup_label | sed -n 's/^START WAL LOCATION: .* (file \([0-9A-F]\{24\}\))$/\1/p')"
[[ -n "$start" ]] || die "no start segment in the oldest kept base backup"
while IFS= read -r wal_file; do
  [[ "${wal_file:0:24}" > "$start" || "${wal_file:0:24}" == "$start" || "$wal_file" == *.history.gz ]] || die "WAL $wal_file is older than $start and was not removed"
done < <(sudo ls "$root/wal")
sudo test -f "$root/wal/$start.gz" || die "the first WAL segment the oldest base backup needs ($start) is gone"
echo "kept bases: ${bases[*]}; WAL from $start on"

step "7. off-site WAL: the set copy's WAL archive and the 15-minute deltas alone bring the data back (the host lost)"
# The host side as it runs (wal-archive.sh ship and delta, with the worker's switch on) through a stand-in for age that keeps
# the header, then offsite-drill.sh pitr as the owner runs it, reading only what Drive would hold: the set copy and the deltas
# the worker sent. Rows 10-12 reach Drive; row 11 lands in the segment archived just before a new base backup's start, which a
# delta skipped before 19 Dec 2026 (OPS-004: a hole in the chain until the next night's copy); row 13 never left the host.
offsite="$work/offsite"
drive="$work/drive"
mkdir -p "$offsite" "$drive/wal-delta" "$work/setcopy"
printf '#!/usr/bin/env bash\nprintf "age-encryption.org/v1\\n"\ncat\n' > "$work/fake-age-encrypt"
cat > "$work/fake-age" <<'FAKE'
#!/usr/bin/env bash
[[ "$1" == --decrypt && "$2" == --identity && -s "$3" ]] || exit 64
tail -n +2
FAKE
chmod +x "$work/fake-age-encrypt" "$work/fake-age"
printf 'AGE-SECRET-KEY-1POSTGRESBOOTONLY\n' > "$work/identity.txt"
host=(env RAVENCIA_EXTRA_BACKUP_ROOT="$offsite" RAVENCIA_EXTRA_RECIPIENT="age1$(printf 'q%.0s' {1..58})"
  RAVENCIA_EXTRA_ENCRYPT="$work/fake-age-encrypt" RAVENCIA_WAL_DELTA_SWITCH=on RAVENCIA_WAL_DELTA_DROP_GRACE_HOURS=0)
archived_row() { # inserts row $1 and waits until the segment holding it is archived
  local before after
  q "insert into boot_proof_existing values ($1, 'off-site proof')" >/dev/null
  before="$(q 'select archived_count from pg_stat_archiver')"
  q 'select pg_switch_wal()' >/dev/null
  for _ in $(seq 1 60); do
    after="$(q 'select archived_count from pg_stat_archiver')"
    if (( after > before )); then return 0; fi
    sleep 1
  done
  die "the segment with row $1 was not archived"
}
# What the worker sends: every delta the host published, before a later run drops it.
send_deltas() {
  sudo find "$offsite/offsite-extra/wal-delta" -mindepth 1 -maxdepth 1 -name '*.tar.age' -exec cp -t "$drive/wal-delta" {} +
  sudo chown -R "$(id -u):$(id -g)" "$drive"
}
"${host[@]}" bash deploy/backup/wal-archive.sh ship
copy_set="$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p "$work/setcopy/$copy_set/extra/wal"
# Read as root (the host published it), written as the runner: on purpose.
# shellcheck disable=SC2024
sudo cat "$offsite/offsite-extra/wal/wal-archive.tar.age" > "$work/setcopy/$copy_set/extra/wal/wal-archive.tar.age"
printf 'the set itself is not part of this drill\n' > "$work/setcopy/$copy_set/database.dump"
tar -C "$work/setcopy" -cf - "$copy_set" | "$work/fake-age-encrypt" > "$drive/$copy_set.tar.age"
archived_row 10
"${host[@]}" bash deploy/backup/wal-archive.sh delta
send_deltas
archived_row 11
bash deploy/backup/wal-archive.sh basebackup
archived_row 12
"${host[@]}" bash deploy/backup/wal-archive.sh delta
send_deltas
q "insert into boot_proof_existing values (13, 'after the last delta')" >/dev/null
ls -l "$drive/wal-delta"
(( $(find "$drive/wal-delta" -name '*.tar.age' | wc -l) == 2 )) || die "expected the two deltas on the stand-in Drive"
proof_sql="select string_agg(id::text, ',' order by id) from boot_proof_existing where id >= 10"
drill="$(RAVENCIA_OFFSITE_DRILL_AGE="$work/fake-age" RAVENCIA_PITR_PROOF_SQL="$proof_sql" \
  bash deploy/backup/offsite-drill.sh pitr "$drive/$copy_set.tar.age" "$drive/wal-delta" "$work/identity.txt" latest)"
printf '%s\n' "$drill"
[[ "$drill" == *"Off-site PITR drill passed:"* ]] || die "the off-site drill did not pass"
[[ "$drill" == *"deltas=2"* ]] || die "the off-site drill did not use both deltas"
[[ "$drill" == *"proof=10,11,12"* ]] || die "the off-site replay did not end with rows 10, 11 and 12 (row 13 never left the host)"
# Without the first delta the chain has a hole: the drill refuses instead of replaying part of it.
first_delta="$(find "$drive/wal-delta" -name '*.tar.age' -printf '%f\n' | sort | head -n 1)"
mv "$drive/wal-delta/$first_delta" "$work/"
status=0
gap="$(RAVENCIA_OFFSITE_DRILL_AGE="$work/fake-age" bash deploy/backup/offsite-drill.sh pitr "$drive/$copy_set.tar.age" "$drive/wal-delta" "$work/identity.txt" 2>&1)" || status=$?
(( status != 0 )) || die "a chain without its first delta passed the off-site drill"
[[ "$gap" == *"WAL gap"* ]] || die "the missing delta was not reported as a WAL gap: $gap"
sudo rm -rf -- "$offsite"
echo "off-site drill: rows 10-12 back from the set copy and two deltas; a missing delta is refused as a gap"

step "postgres-boot: all proofs passed"
