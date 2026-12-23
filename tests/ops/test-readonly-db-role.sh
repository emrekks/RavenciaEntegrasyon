#!/usr/bin/env bash
# deploy/scripts/install-readonly-db-role.sh (audit SEC-005): the read-only maintenance role reads the application's
# tables but not their secret columns, never holds pg_read_all_data again, and re-runs idempotently.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

script="$repository_root/deploy/scripts/install-readonly-db-role.sh"
echo "read-only database role"

sql="$(bash "$script" --print-sql)"
assert_contains "$sql" "REVOKE pg_read_all_data FROM ravencia_ro;" "pg_read_all_data is taken back"
assert_not_contains "$sql" "GRANT pg_read_all_data" "pg_read_all_data is never granted"
for forbidden in "pg_write_all_data TO" "pg_execute_server_program TO" "pg_read_server_files TO" "GRANT INSERT" "GRANT UPDATE" "GRANT DELETE" "INSERT, UPDATE" "TO ravencia_ro WITH" "GRANT ALL" "SUPERUSER INHERIT"; do
  assert_not_contains "$sql" "$forbidden" "grants nothing like '$forbidden'"
done
assert_contains "$sql" "NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS" "an ordinary role"
assert_contains "$sql" "ALTER ROLE ravencia_ro SET default_transaction_read_only = on;" "read-only sessions"
assert_contains "$sql" "ALTER ROLE ravencia_ro SET statement_timeout = '60s';" "a statement ends after 60 seconds"
assert_contains "$sql" "ALTER ROLE ravencia_ro SET transaction_timeout = '120s';" "and a transaction, however many statements it has, after 120"
assert_contains "$sql" "GRANT pg_read_all_stats, pg_read_all_settings TO ravencia_ro;" "statistics and settings stay readable"
assert_contains "$sql" "GRANT SELECT ON ALL TABLES IN SCHEMA %I TO ravencia_ro" "every application table is readable"
assert_contains "$sql" "REVOKE SELECT ON %I.%I FROM ravencia_ro" "a table with a secret column loses table-level SELECT"
assert_contains "$sql" "GRANT SELECT (%s) ON %I.%I TO ravencia_ro" "and gets its other columns back one by one"
assert_contains "$sql" "FROM pg_attribute a" "the column list is read from the catalog at run time"
assert_contains "$sql" "ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT SELECT ON TABLES TO ravencia_ro" "tables of later migrations are readable"
for column in PasswordHash SecurityStamp ProtectedTotpSecret PendingProtectedTotpSecret CodeDigest TokenHash ProtectedPayload ProtectedVerifierSecret RouteTokenHash iam.user_tokens.Value; do
  assert_contains "$sql" "'$column'" "$column is a secret column"
done
assert_eq "1" "$(grep -c '^BEGIN;$' <<<"$sql")" "one transaction"
assert_eq "1" "$(grep -c '^COMMIT;$' <<<"$sql")" "committed once"

status=0
bash "$script" --unknown >/dev/null 2>&1 || status=$?
assert_eq "2" "$status" "an unknown option is refused before anything runs"

# A run against a stub docker: psql reads exactly the printed SQL.
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cat > "$work/bin/sudo" <<'EOF'
#!/usr/bin/env bash
[[ "${1:-}" == -n ]] && shift
exec "$@"
EOF
cat > "$work/bin/docker" <<'EOF'
#!/usr/bin/env bash
case "$*" in
  *"printenv POSTGRES_USER"*|*"printenv POSTGRES_DB"*) echo marketplacehub ;;
  *psql*) cat > "$STUB_PSQL_LOG" ;;
  *) echo "unexpected docker $*" >&2; exit 1 ;;
esac
EOF
chmod +x "$work/bin/sudo" "$work/bin/docker"
status=0
PATH="$work/bin:$PATH" STUB_PSQL_LOG="$work/psql.log" bash "$script" >/dev/null 2>&1 || status=$?
assert_eq "0" "$status" "the run succeeds"
assert_eq "$sql" "$(cat "$work/psql.log")" "psql gets the printed SQL"

finish "read-only database role"
