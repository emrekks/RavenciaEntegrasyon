#!/usr/bin/env bash
set -Eeuo pipefail

# Creates or refreshes the PostgreSQL role "ravencia_ro" used by the read-only login's `sql`
# request (readonly-entrypoint.sh). The role, not the entrypoint's statement filter, is the boundary:
#   - LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS, at most 3 connections;
#   - SELECT on the application's tables, schema by schema, except the secret columns below (audit SEC-005: it used to
#     be a member of pg_read_all_data and read password hashes and session token hashes too). Order rows with the
#     buyer's data stay readable (the live checks need them); writes, COPY ... TO PROGRAM and server files never were
#     allowed; pg_read_all_stats and pg_read_all_settings (read-only statistics and settings) stay;
#   - default_transaction_read_only=on and statement_timeout=60s and transaction_timeout=120s (PostgreSQL 17+) as role settings;
#   - no password: it can only log in over the container's unix socket (pg_hba "local ... trust"),
#     i.e. through `docker exec`, which needs root. Network logins require a password (scram).
# Secret columns: a column with one of the names in secret_columns, in any table, and the table.column pairs in
# secret_table_columns. A table holding one gets SELECT on its other columns only, listed from pg_attribute at run
# time, so a migration that adds an ordinary column is covered by the next run; until then that column is not readable.
# `SELECT *` on such a table is refused (permission denied): name the columns (`/prod-sql --columns` lists the readable
# ones). Tables created later get SELECT on every column (default privileges of their owner role): after a migration
# that adds a secret column, add its name below and run the script again. MarketplaceHub.Application.Tests
# (ReadOnlyRoleSecretColumnsTests) fails when the EF model has a secret-looking column this list does not name.
# Idempotent; run as ubuntu (sudo) or root, again after a migration adding a secret column and after
# install-app-db-roles.sh --apply. Writes only role metadata and grants, no table data.
#   --print-sql  print the SQL and touch nothing

secret_columns=(PasswordHash SecurityStamp ProtectedTotpSecret PendingProtectedTotpSecret CodeDigest TokenHash ProtectedPayload ProtectedVerifierSecret RouteTokenHash DeviceToken)
secret_table_columns=(iam.user_tokens.Value)

sql_array() {
  local item out=""
  for item in "$@"; do
    [[ "$item" =~ ^[A-Za-z0-9_.]+$ ]] || { echo "Unexpected column name: $item" >&2; exit 1; }
    out+="${out:+, }'$item'"
  done
  printf 'ARRAY[%s]::text[]' "$out"
}

role_sql() {
  cat <<'SQL'
\set ON_ERROR_STOP on
BEGIN;
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ravencia_ro') THEN
    CREATE ROLE ravencia_ro LOGIN;
  END IF;
END
$$;
ALTER ROLE ravencia_ro WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS INHERIT
  CONNECTION LIMIT 3 PASSWORD NULL;
ALTER ROLE ravencia_ro SET default_transaction_read_only = on;
ALTER ROLE ravencia_ro SET statement_timeout = '60s';
ALTER ROLE ravencia_ro SET transaction_timeout = '120s';
ALTER ROLE ravencia_ro SET idle_in_transaction_session_timeout = '60s';
-- SEC-005: no longer every column of every table.
REVOKE pg_read_all_data FROM ravencia_ro;
-- Statistics and settings, read only: other roles' query texts in pg_stat_statements (`ravencia-ro top-queries`) and
-- superuser-only settings such as shared_preload_libraries (docs/RUNBOOK-GERI-ALMA.md section 8).
GRANT pg_read_all_stats, pg_read_all_settings TO ravencia_ro;
SQL
  printf 'CREATE TEMP TABLE ravencia_ro_secret_names (secret_columns text[], secret_table_columns text[]) ON COMMIT DROP;\n'
  printf 'INSERT INTO ravencia_ro_secret_names VALUES (%s, %s);\n' "$(sql_array "${secret_columns[@]}")" "$(sql_array "${secret_table_columns[@]}")"
  cat <<'SQL'
DO $$
DECLARE
  names record;
  item record;
  readable text;
BEGIN
  SELECT * INTO names FROM ravencia_ro_secret_names;
  FOR item IN SELECT nspname FROM pg_namespace WHERE nspname NOT LIKE 'pg\_%' AND nspname <> 'information_schema' LOOP
    EXECUTE format('GRANT USAGE ON SCHEMA %I TO ravencia_ro', item.nspname);
    EXECUTE format('GRANT SELECT ON ALL TABLES IN SCHEMA %I TO ravencia_ro', item.nspname);
  END LOOP;
  -- Tables with a secret column: SELECT on the other columns only. REVOKE on the table also takes back the column grants
  -- of an earlier run, so a re-run lists the columns afresh.
  FOR item IN
    SELECT c.oid, n.nspname, c.relname
    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
      AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
                    AND (a.attname = ANY(names.secret_columns) OR n.nspname || '.' || c.relname || '.' || a.attname = ANY(names.secret_table_columns)))
  LOOP
    EXECUTE format('REVOKE SELECT ON %I.%I FROM ravencia_ro', item.nspname, item.relname);
    SELECT string_agg(format('%I', a.attname), ', ' ORDER BY a.attnum) INTO readable
    FROM pg_attribute a
    WHERE a.attrelid = item.oid AND a.attnum > 0 AND NOT a.attisdropped
      AND NOT (a.attname = ANY(names.secret_columns) OR item.nspname || '.' || item.relname || '.' || a.attname = ANY(names.secret_table_columns));
    IF readable IS NOT NULL THEN
      EXECUTE format('GRANT SELECT (%s) ON %I.%I TO ravencia_ro', readable, item.nspname, item.relname);
    END IF;
  END LOOP;
  -- Tables of later migrations (owned by marketplacehub, or by marketplacehub_owner after install-app-db-roles.sh).
  FOR item IN SELECT rolname FROM pg_roles WHERE rolname IN ('marketplacehub', 'marketplacehub_owner') LOOP
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT USAGE ON SCHEMAS TO ravencia_ro', item.rolname);
    EXECUTE format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT SELECT ON TABLES TO ravencia_ro', item.rolname);
  END LOOP;
END
$$;
COMMIT;
SELECT rolname, rolsuper, rolcreaterole, rolcreatedb, rolreplication, rolbypassrls, rolconnlimit,
       pg_has_role('ravencia_ro', 'pg_read_all_data', 'MEMBER') AS reads_all,
       pg_has_role('ravencia_ro', 'pg_write_all_data', 'MEMBER') AS writes_all,
       pg_has_role('ravencia_ro', 'pg_execute_server_program', 'MEMBER') AS server_program
FROM pg_roles WHERE rolname = 'ravencia_ro';
-- The columns ravencia_ro cannot read (expected: exactly the secret columns) and tables it cannot read at all (none).
SELECT n.nspname || '.' || c.relname AS hidden_in, a.attname AS hidden_column
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
WHERE c.relkind IN ('r', 'p') AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
  AND NOT has_column_privilege('ravencia_ro', c.oid, a.attnum, 'SELECT')
ORDER BY 1, 2;
SQL
}

case "${1:-}" in
  --print-sql) role_sql; exit 0 ;;
  '') ;;
  *) echo "Usage: $0 [--print-sql]" >&2; exit 2 ;;
esac

if (( EUID == 0 )); then docker_cmd=(docker); else docker_cmd=(sudo -n docker); fi
container="${RAVENCIA_POSTGRES_CONTAINER:-marketplacehub-postgres-1}"
admin_user="$("${docker_cmd[@]}" exec "$container" printenv POSTGRES_USER)"
database="$("${docker_cmd[@]}" exec "$container" printenv POSTGRES_DB)"

role_sql | "${docker_cmd[@]}" exec -i "$container" psql -X -q -v ON_ERROR_STOP=1 -U "$admin_user" -d "$database"
