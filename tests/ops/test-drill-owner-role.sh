#!/usr/bin/env bash
# The deploy's migration rehearsal (deploy/backup/restore-drill.sh --migration-only) must run the way live does since
# 10 December: the dump is restored, deploy/scripts/install-app-db-roles.sh sets the roles up in the isolated database,
# and the migration runs as marketplacehub_owner, not as the superuser. A migration that only the superuser may run then
# fails in the rehearsal, before production is touched, instead of in production.
#
# Real PostgreSQL, no Docker: throwaway clusters in a temporary folder on a random port bound to 127.0.0.1 (binaries from
# PG_BIN, PATH, /usr/lib/postgresql or C:/Program Files/PostgreSQL; the machine's own service and port 5433 are never
# touched). tests/ops/drill-roles-docker-stub.sh stands in for Docker; the drill and the role script are the real ones.
# Without PostgreSQL binaries the test is skipped locally and fails in CI (GITHUB_ACTIONS), where they are present.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "migration rehearsal with the live role layout"

bin="${PG_BIN:-}"
if [[ -z "$bin" ]] && command -v initdb >/dev/null 2>&1; then bin="$(dirname -- "$(command -v initdb)")"; fi
if [[ -z "$bin" ]]; then
  for candidate in /usr/lib/postgresql/*/bin /c/Program\ Files/PostgreSQL/*/bin; do
    if [[ -x "$candidate/initdb" || -x "$candidate/initdb.exe" ]]; then bin="$candidate"; fi
  done
fi
if [[ -z "$bin" ]]; then
  if [[ -n "${GITHUB_ACTIONS:-}" ]]; then fail "PostgreSQL binaries are missing on this runner"; assert_not_contains "$(cat "$repository_root/deploy/backup/restore-drill.sh")" 'escrow.tar"' "the decrypted escrow is never written as a file"

finish "migration rehearsal with the live role layout"; fi
  echo "  skip no PostgreSQL binaries found (set PG_BIN); runs in CI"
  exit 0
fi

native() { if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }
work="$(mktemp -d)"
clusters=()
cleanup() {
  local data
  for data in "${clusters[@]}"; do "$bin/pg_ctl" -D "$(native "$data")" -m immediate -w stop >/dev/null 2>&1 || true; done
  rm -rf -- "$work"
}
trap cleanup EXIT

super_password="drillsuper$RANDOM$RANDOM"
export PGPASSWORD="$super_password"
printf '%s' "$super_password" > "$work/pg-password"
socket_option=()
[[ "$OSTYPE" != linux* ]] || socket_option=(-c "unix_socket_directories=$work")

port=""
count=0
start_cluster() { # a fresh cluster with the marketplacehub superuser and database; sets port and data
  count=$((count + 1))
  data="$work/cluster$count"
  "$bin/initdb" -D "$(native "$data")" -U marketplacehub --auth=scram-sha-256 --pwfile="$(native "$work/pg-password")" \
    --encoding=UTF8 --locale=C --no-sync >/dev/null
  for _ in 1 2 3 4 5; do
    port=$((20000 + (RANDOM % 20000)))
    if "$bin/pg_ctl" -D "$(native "$data")" -l "$(native "$work/server$count.log")" -w -t 60 \
         -o "-p $port -c listen_addresses=127.0.0.1 -c fsync=off ${socket_option[*]}" start >/dev/null 2>&1; then
      clusters+=("$data")
      "$bin/createdb" -h 127.0.0.1 -p "$port" -U marketplacehub marketplacehub
      return 0
    fi
  done
  fail "a PostgreSQL cluster could not be started"; finish "migration rehearsal with the live role layout"; exit 1
}
sql() { "$bin/psql" -X -q -At -h 127.0.0.1 -p "$port" -U marketplacehub -d marketplacehub -v ON_ERROR_STOP=1 "$@"; }

# What live looks like at the moment of the backup: the application roles own the schemas and tables, the app role has row access.
start_cluster
live_data="$data"
sql -c "
  CREATE ROLE marketplacehub_owner LOGIN; CREATE ROLE marketplacehub_app LOGIN; CREATE ROLE ravencia_ro LOGIN;
  CREATE SCHEMA iam; CREATE SCHEMA integration; CREATE SCHEMA ops;
  CREATE TABLE iam.tenants (id int PRIMARY KEY, name text);
  INSERT INTO iam.tenants VALUES (1, 'drill');
  CREATE TABLE integration.jobs (id int PRIMARY KEY);
  CREATE TABLE ops.audit_logs (id int PRIMARY KEY);
  CREATE TYPE ops.status AS ENUM ('a');
  CREATE TABLE public.\"__EFMigrationsHistory\" (\"MigrationId\" text PRIMARY KEY, \"ProductVersion\" text NOT NULL);
  INSERT INTO public.\"__EFMigrationsHistory\" VALUES ('20261001000000_Init', '10.0.0');
  ALTER SCHEMA iam OWNER TO marketplacehub_owner; ALTER SCHEMA integration OWNER TO marketplacehub_owner; ALTER SCHEMA ops OWNER TO marketplacehub_owner;
  ALTER TABLE iam.tenants OWNER TO marketplacehub_owner; ALTER TABLE integration.jobs OWNER TO marketplacehub_owner;
  ALTER TABLE ops.audit_logs OWNER TO marketplacehub_owner; ALTER TABLE public.\"__EFMigrationsHistory\" OWNER TO marketplacehub_owner;
  GRANT USAGE ON SCHEMA iam, integration, ops TO marketplacehub_app;
  GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA iam, integration, ops TO marketplacehub_app;
  ALTER DEFAULT PRIVILEGES FOR ROLE marketplacehub_owner GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO marketplacehub_app;"
dump="$work/database.dump"
"$bin/pg_dump" --format=custom -h 127.0.0.1 -p "$port" -U marketplacehub -f "$(native "$dump")" marketplacehub
"$bin/pg_ctl" -D "$(native "$live_data")" -m immediate -w stop >/dev/null

# The stand-ins on PATH: sudo runs the command (install without owner/group), docker is the stub.
mkdir -p "$work/bin"
cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
if [[ "$1" == install ]]; then
  shift; args=()
  while (($#)); do case "$1" in -o|-g) shift 2 ;; *) args+=("$1"); shift ;; esac; done
  exec install "${args[@]}"
fi
exec "$@"
EOF
cp -- "$tests_dir/drill-roles-docker-stub.sh" "$work/bin/docker"
chmod +x "$work/bin/sudo" "$work/bin/docker"

make_secrets() { # role-layout | superuser-only
  local dir="$work/secrets-$1"
  mkdir -p "$dir"
  printf '%s' "$super_password" > "$dir/postgres_password.txt"
  printf 'k' > "$dir/credential_key.txt"; printf 'p' > "$dir/dp_certificate.pfx"; printf 'w' > "$dir/dp_certificate_password.txt"
  if [[ "$1" == role-layout ]]; then
    printf 'Host=postgres;Port=5432;Database=marketplacehub;Username=marketplacehub_app;Password=liveapppass1;Maximum Pool Size=25' > "$dir/app_db_connection.txt"
    printf 'Host=postgres;Port=5432;Database=marketplacehub;Username=marketplacehub_owner;Password=liveownerpass1;Maximum Pool Size=25' > "$dir/migrate_db_connection.txt"
  else
    printf 'Host=postgres;Port=5432;Database=marketplacehub;Username=marketplacehub;Password=%s;Maximum Pool Size=25' "$super_password" > "$dir/app_db_connection.txt"
  fi
  printf '%s' "$dir"
}
rehearse() { # <secrets dir> <migration sql file> <expected exit status>; sets status and output (printed when unexpected)
  status=0
  output="$(PATH="$work/bin:$PATH" DRILL_PG_BIN="$bin" DRILL_PG_PORT="$port" DRILL_SUPER_PASSWORD="$super_password" DRILL_DUMP="$dump" \
    DRILL_MIGRATION_SQL="$2" bash "$repository_root/deploy/backup/restore-drill.sh" --migration-only \
    20261211T000000Z "sha256:$(printf '0%.0s' {1..64})" "$1" marketplacehub_backup_staging 2>&1)" || status=$?
  [[ "$status" == "$3" ]] || printf '%s\n' "$output" >&2
}

normal="$work/normal.sql"
cat > "$normal" <<'SQL'
ALTER TABLE iam.tenants ADD COLUMN note text;
CREATE INDEX tenants_note_idx ON iam.tenants (note);
CREATE SCHEMA newschema;
CREATE TABLE newschema.t (id int);
INSERT INTO public."__EFMigrationsHistory" VALUES ('99990101000000_Fake', '10.0.0');
SQL
not_owned="$work/not-owned.sql"
echo "ALTER TYPE ops.status ADD VALUE 'b';" > "$not_owned"
needs_superuser="$work/needs-superuser.sql"
echo "CREATE ROLE sneaky;" > "$needs_superuser"

# (b) a normal migration passes, as the owner, and what it creates is reachable for the app role (default privileges).
start_cluster
rehearse "$(make_secrets role-layout)" "$normal" 0
assert_eq "0" "$status" "a normal migration passes the rehearsal"
assert_contains "$output" "migrate: logging in as marketplacehub_owner" "the migration logs in as the owner role"
assert_contains "$output" "roles=owner+app" "the passed line says the live role layout was used"
assert_not_contains "$output" "Password=" "no connection string is printed"
assert_eq "marketplacehub_owner" "$(sql -c "select pg_get_userbyid(relowner) from pg_class where oid = 'iam.tenants'::regclass")" "restored tables belong to the owner role afterwards"
assert_eq "t|t" "$(sql -c "select has_table_privilege('marketplacehub_app', 'newschema.t', 'SELECT'), has_schema_privilege('marketplacehub_app', 'newschema', 'USAGE')")" "a new schema and table of the migration reach the app role"
assert_eq "t|f" "$(sql -c "select rolcanlogin, rolsuper from pg_roles where rolname = 'marketplacehub_app'")" "the app role can log in and is no superuser"

# (a) a migration the owner role may not run fails the rehearsal with the database's own message.
for case_name in not_owned needs_superuser; do
  start_cluster
  case "$case_name" in
    not_owned) migration="$not_owned"; message="must be owner of type" ;;
    *) migration="$needs_superuser"; message="permission denied to create role" ;;
  esac
  rehearse "$(make_secrets role-layout)" "$migration" 1
  assert_eq "1" "$status" "$case_name: the rehearsal fails"
  assert_contains "$output" "prova: göç owner rolüyle düştü:" "$case_name: the failure names the owner role"
  assert_contains "$output" "$message" "$case_name: the failure carries the PostgreSQL error"
  assert_not_contains "$output" "Migration rehearsal passed" "$case_name: no passed line"
done

# The old way (everything as the superuser) lets the very same migrations through: this is what the change closes. It is
# also the path of a server whose owner has not switched the secrets yet, which stays as it was.
for case_name in not_owned needs_superuser; do
  start_cluster
  case "$case_name" in not_owned) migration="$not_owned" ;; *) migration="$needs_superuser" ;; esac
  rehearse "$(make_secrets superuser-only)" "$migration" 0
  assert_eq "0" "$status" "$case_name, roles not installed yet: passes as the superuser, as before"
  assert_contains "$output" "roles=superuser" "$case_name, roles not installed yet: the passed line says so"
  assert_not_contains "$output" "install-app-db-roles" "$case_name, roles not installed yet: no role setup is attempted"
done

# --keep-open: the set stays open for one workspace's recovery (extract-tenant.sh), at the release's schema and without API or Worker.
start_cluster
status=0
output="$(PATH="$work/bin:$PATH" DRILL_PG_BIN="$bin" DRILL_PG_PORT="$port" DRILL_SUPER_PASSWORD="$super_password" DRILL_DUMP="$dump" DRILL_REMOVED="$work/removed" \
  DRILL_MIGRATION_SQL="$normal" bash "$repository_root/deploy/backup/restore-drill.sh" --keep-open 20261211T000000Z "sha256:$(printf '0%.0s' {1..64})" "$(make_secrets role-layout)" 2>&1)" || status=$?
[[ "$status" == 0 ]] || printf '%s\n' "$output" >&2
assert_eq "0" "$status" "keep open: the set is opened"
assert_contains "$output" "Backup set open: 20261211T000000Z in marketplacehub_recover_20261211t000000z_db" "keep open: it says where"
assert_eq "1" "$(sql -c "select count(*) from public.\"__EFMigrationsHistory\" where \"MigrationId\" like '%_Fake'")" "keep open: the release's migrations ran"
assert_not_contains "$(cat "$work/removed")" "_db" "keep open: its database is not removed at the end"
: > "$work/removed"
status=0
output="$(PATH="$work/bin:$PATH" DRILL_SUPER_PASSWORD=x DRILL_PG_BIN="$bin" DRILL_REMOVED="$work/removed" DRILL_STANDS=marketplacehub_recover_20261211t000000z_db \
  bash "$repository_root/deploy/backup/restore-drill.sh" --keep-open 20261211T000000Z "sha256:$(printf '0%.0s' {1..64})" "$(make_secrets role-layout)" 2>&1)" || status=$?
assert_contains "$status $output" "1 Restore drill container already exists" "keep open: a second opening of the same set is refused"
assert_eq "" "$(cat "$work/removed")" "keep open: and leaves the first one standing"
status=0
output="$(PATH="$work/bin:$PATH" bash "$repository_root/deploy/backup/restore-drill.sh" --discard 20261211T000000Z 2>&1)" || status=$?
assert_contains "$status $output" "1 The backup set is not open" "discard: nothing is removed when the set is not open"

# --escrow: a restore whose secrets come from the escrow. An escrow without the APNs key (made before one was installed) restores all the
# same and says that it is missing; one with it says that it is there. The drill makes its own database password with openssl.
# shellcheck disable=SC2016
printf '#!/usr/bin/env bash\nprintf %%s "$DRILL_SUPER_PASSWORD"\n' > "$work/bin/openssl"
chmod +x "$work/bin/openssl"
escrow_dir="$(make_secrets superuser-only)"
echo KEEP=1 > "$escrow_dir/production.env"
echo "key body" > "$escrow_dir/apns_key.txt"
echo identity > "$work/identity.txt"
old_files=(credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env)
for case_name in old new; do
  files=("${old_files[@]}")
  [[ "$case_name" == old ]] || files+=(apns_key.txt)
  { printf 'age-encryption.org/v1\n'; tar -C "$escrow_dir" -cf - -- "${files[@]}"; } > "$work/$case_name.tar.age"
  start_cluster
  status=0
  output="$(PATH="$work/bin:$PATH" DRILL_PG_BIN="$bin" DRILL_PG_PORT="$port" DRILL_SUPER_PASSWORD="$super_password" DRILL_DUMP="$dump" \
    DRILL_MIGRATION_SQL="$normal" bash "$repository_root/deploy/backup/restore-drill.sh" --escrow "$work/$case_name.tar.age" "$work/identity.txt" \
    --migration-only 20261211T000000Z "sha256:$(printf '0%.0s' {1..64})" 2>&1)" || status=$?
  [[ "$status" == 0 ]] || printf '%s\n' "$output" >&2
  assert_eq "0" "$status" "$case_name escrow: the restore passes"
  assert_not_contains "$output" "key body" "$case_name escrow: no secret is printed"
  if [[ "$case_name" == old ]]; then
    assert_contains "$output" "the escrow holds no APNs key (apns_key.txt)" "old escrow: the missing key is said"
    assert_contains "$output" "install-apns-key.sh installs one" "old escrow: with what brings it back"
  else
    assert_contains "$output" "the escrow holds the APNs key" "new escrow: the key is said to be there"
  fi
done

finish "migration rehearsal with the live role layout"
