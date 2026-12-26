#!/usr/bin/env bash
# deploy/scripts/readonly-entrypoint.sh (VERITABANI-DAGITIM-4, preparation): logs, errors, journal and images find a
# service's containers by their Compose labels. With one container (today's live host) they ask for exactly what the fixed
# marketplacehub-<service>-1 name asked for; with two api copies (a rollover under way) they cover both. docker and
# journalctl are stubs on PATH; the script runs as root in production, so the test copy skips its sudo re-exec.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "read-only entrypoint"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
# The production script re-executes itself through sudo unless root; the copy under test does not.
sed 's/(( EUID != 0 ))/(( 0 ))/' "$repository_root/deploy/scripts/readonly-entrypoint.sh" > "$work/entrypoint.sh"

# $STUB_DIR/containers: one "<service> <state> <name>" line per container. $STUB_DIR/log.<name>: that container's log.
cat > "$work/bin/docker" <<'EOF'
#!/usr/bin/env bash
echo "docker $*" >> "$STUB_DIR/calls"
service=""
for arg in "$@"; do
  case "$arg" in label=com.docker.compose.service=*) service="${arg#label=com.docker.compose.service=}" ;; esac
done
case "$1" in
  ps)
    [[ "$*" == *label=com.docker.compose.project=marketplacehub* ]] || { echo "ps without the project label" >&2; exit 1; }
    all=false; [[ "$2" == -a ]] && all=true
    while read -r svc state name; do
      [[ "$svc" == "$service" ]] || continue
      if [[ "$*" == *'{{.State}} {{.Names}}'* ]]; then echo "$state $name"
      elif [[ "$all" == true || "$state" == running ]]; then echo "$name"; fi
    done < "$STUB_DIR/containers"
    ;;
  logs) [[ ! -e "$STUB_DIR/slow" ]] || sleep 5; cat "$STUB_DIR/log.${*: -1}" 2>/dev/null || { echo "Error: No such container: ${*: -1}"; } ;;
  inspect) shift; shift; shift; printf 'img:%s\n' "$@" ;;
  exec)
    # printenv POSTGRES_DB answers the database name; psql keeps the SQL it was handed, in -c or on stdin.
    if [[ "$*" == *printenv* ]]; then echo marketplacehub; else
      while (( $# > 0 )) && [[ "$1" != -c ]]; do shift; done
      if (( $# > 0 )); then printf '%s\n' "$2"; else cat; fi > "$STUB_DIR/psql-in"
      if [[ -n "${STUB_ROWS:-}" ]]; then head -c "$STUB_ROWS" /dev/zero | tr '\0' x; fi
      exit "${STUB_PSQL_EXIT:-0}"
    fi ;;
  *) echo "unexpected docker $*" >&2; exit 1 ;;
esac
EOF
cat > "$work/bin/journalctl" <<'EOF'
#!/usr/bin/env bash
echo "journalctl $*" >> "$STUB_DIR/calls"
echo "journal line"
EOF
chmod +x "$work/bin/docker" "$work/bin/journalctl"

export STUB_DIR="$work/stub"
mkdir -p "$STUB_DIR"
run() { PATH="$work/bin:$PATH" bash "$work/entrypoint.sh" "$*"; }
calls() { cat "$STUB_DIR/calls" 2>/dev/null || true; }
reset() { rm -f "$STUB_DIR/calls"; }

# One container per service, as on the live host today.
cat > "$STUB_DIR/containers" <<'EOF'
api running marketplacehub-api-1
worker running marketplacehub-worker-1
caddy running marketplacehub-caddy-1
postgres running marketplacehub-postgres-1
EOF
printf '2026-12-09T10:00:01Z first\n2026-12-09T10:00:03Z {"@l":"Error","@m":"boom"}\n' > "$STUB_DIR/log.marketplacehub-api-1"
printf '2026-12-09T10:00:02Z worker line\n' > "$STUB_DIR/log.marketplacehub-worker-1"

echo "-- one container: the same requests as the -1 name"
reset
out="$(run logs api 1h)"
assert_eq $'2026-12-09T10:00:01Z first\n2026-12-09T10:00:03Z {"@l":"Error","@m":"boom"}' "$out" "logs api prints that container's log"
assert_contains "$(calls)" "docker logs --timestamps --since 1h marketplacehub-api-1" "logs asks docker for the -1 container with the same options"
reset
run logs api 2h 50 >/dev/null
assert_contains "$(calls)" "docker logs --timestamps --since 2h --tail 50 marketplacehub-api-1" "logs keeps --tail"
reset
out="$(run logs api 1h - "$(printf 'boom' | base64 -w0)")"
assert_eq '2026-12-09T10:00:03Z {"@l":"Error","@m":"boom"}' "$out" "logs keeps the base64 pattern filter"
reset
out="$(run logs api 1h - - 1)"
assert_eq '2026-12-09T10:00:03Z {"@l":"Error","@m":"boom"}' "$out" "logs keeps the line cap (the last line)"
reset
out="$(run errors 1h)"
assert_contains "$out" "== api" "errors names api"
assert_contains "$out" '"@l":"Error","@m":"boom"' "errors finds the Error line"
assert_contains "$out" "== worker" "errors names worker"
assert_contains "$(calls)" "docker logs --timestamps --since 1h marketplacehub-worker-1" "errors reads the worker's -1 container"
reset
out="$(run images)"
assert_eq $'img:marketplacehub-caddy-1\nimg:marketplacehub-api-1\nimg:marketplacehub-worker-1' "$out" "images prints one bare image per service (byte for byte what it printed before)"
reset
run journal api 30m >/dev/null
assert_contains "$(calls)" "journalctl --no-pager -o cat --since -30m CONTAINER_NAME=marketplacehub-api-1 + COM_DOCKER_COMPOSE_SERVICE=api" "journal asks for the -1 name and the Compose service field"
assert_eq "1" "$(calls | grep -c 'CONTAINER_NAME=marketplacehub-api-1 ')" "the -1 name is asked once"
reset
run journal caddy 2h >/dev/null
assert_contains "$(calls)" "since -2h CONTAINER_NAME=marketplacehub-caddy-1 + COM_DOCKER_COMPOSE_SERVICE=caddy" "journal works for the other services too"

echo "-- two api copies: the old one stopping, the new one running"
cat > "$STUB_DIR/containers" <<'EOF'
api exited marketplacehub-api-1
api running marketplacehub-api-2
worker running marketplacehub-worker-1
caddy running marketplacehub-caddy-1
EOF
printf '2026-12-09T10:00:01Z old copy\n2026-12-09T10:00:05Z old copy late\n' > "$STUB_DIR/log.marketplacehub-api-1"
printf '2026-12-09T10:00:03Z new copy\n' > "$STUB_DIR/log.marketplacehub-api-2"
reset
out="$(run logs api 1h)"
assert_eq $'2026-12-09T10:00:01Z old copy\n2026-12-09T10:00:03Z new copy\n2026-12-09T10:00:05Z old copy late' "$out" "logs merges both copies by timestamp"
reset
run journal api 1h >/dev/null
assert_contains "$(calls)" "CONTAINER_NAME=marketplacehub-api-1 CONTAINER_NAME=marketplacehub-api-2 + COM_DOCKER_COMPOSE_SERVICE=api" "journal asks for both names"
reset
out="$(run images)"
assert_contains "$out" "marketplacehub-api-2" "images names the running copy"
assert_not_contains "$out" "marketplacehub-api-1" "images does not name the stopped copy"
cat > "$STUB_DIR/containers" <<'EOF'
api running marketplacehub-api-1
api running marketplacehub-api-2
worker running marketplacehub-worker-1
caddy running marketplacehub-caddy-1
EOF
reset
out="$(run images)"
assert_eq $'img:marketplacehub-caddy-1\nimg:marketplacehub-api-1,img:marketplacehub-api-2\nimg:marketplacehub-worker-1' "$out" "images joins the images of two running copies on one line"
reset
out="$(run errors 1h)"
assert_contains "$out" "== api" "errors still reads the api"
# Both copies running (OPS-006: the few seconds between the new copy's health and the old copy's stop): the local
# /prod-logs sends the service name only, and the server reads every copy.
reset
out="$(run logs api 1h)"
assert_eq $'2026-12-09T10:00:01Z old copy\n2026-12-09T10:00:03Z new copy\n2026-12-09T10:00:05Z old copy late' "$out" "logs merges two running copies by timestamp"
assert_contains "$(calls)" "docker logs --timestamps --since 1h marketplacehub-api-2" "logs reads the new copy"
assert_contains "$(calls)" "docker logs --timestamps --since 1h marketplacehub-api-1" "and the old one"
assert_not_contains "$(cat "$repository_root/.claude/skills/prod-logs/run.sh")" "marketplacehub-" "/prod-logs sends service names, never container names"
assert_not_contains "$(cat "$repository_root/.claude/skills/prod-sql/run.sh")" "marketplacehub-" "/prod-sql sends no container name"

echo "-- refusals"
cat > "$STUB_DIR/containers" <<'EOF'
caddy running marketplacehub-caddy-1
EOF
status=0
run logs worker 1h >/dev/null 2>"$work/err" || status=$?
assert_eq "2" "$status" "a service without a container is refused"
assert_contains "$(cat "$work/err")" "no container of service worker" "and says so"
status=0
run logs nginx 1h >/dev/null 2>&1 || status=$?
assert_eq "2" "$status" "an unknown service is refused"
status=0
run logs api yesterday >/dev/null 2>&1 || status=$?
assert_eq "2" "$status" "a bad since is refused"
status=0
run restart api >/dev/null 2>&1 || status=$?
assert_eq "2" "$status" "an unknown request is refused"


# The sql request's second layer (the database role ravencia_ro is the boundary): the statement checks must hold for a
# request of any size. The side-effect check used to be `printf "$body" | grep -q` under pipefail: with a body larger
# than the pipe (64 KiB) grep left at its first match, printf died writing the rest, the pipeline counted as "no match"
# and the statement went on to psql.
echo "-- sql: the statement checks"
sql_request() { rm -f "$STUB_DIR/psql-in"; reset; status=0; out="$(run sql "$@" 2>&1)" || status=$?; }
# Lines of blanks: grep reads line by line, so only a match followed by further lines lets it leave early.
padding() { head -c "$(( $1 * 1024 ))" /dev/zero | tr '\0' ' ' | fold -w 63; }
sql_request <<<"SELECT 1;"
assert_eq "0" "$status" "a SELECT is accepted ($out)"
assert_eq $'BEGIN READ ONLY;\nSELECT 1;\n;\nROLLBACK;' "$(cat "$STUB_DIR/psql-in")" "and reaches psql inside BEGIN READ ONLY ... ROLLBACK"
assert_contains "$(calls)" "default_transaction_read_only=on" "on a read-only session"
assert_contains "$(calls)" "psql -U ravencia_ro" "as the read-only role"
assert_contains "$(calls)" "-c statement_timeout=60000 -c transaction_timeout=120000 " "with a limit for a statement and one for the whole request"
sql_request <<<"UPDATE t SET a = 1;"
assert_eq "2" "$status" "a statement that is not a read is refused"
assert_no_dir "$STUB_DIR/psql-in" "and never reaches psql"
sql_request <<<"SELECT pg_terminate_backend(1);"
assert_eq "2" "$status" "a function with side effects is refused"
assert_contains "$out" "server functions with side effects are not allowed" "with the reason"
assert_no_dir "$STUB_DIR/psql-in" "and never reaches psql"
for kib in 60 66 90; do
  for round in 1 2 3; do
    sql_request < <(printf 'SELECT pg_terminate_backend(1)\n'; padding "$kib"; printf ';\n')
    if [[ "$status" == 2 && "$out" == *"server functions with side effects are not allowed"* && ! -e "$STUB_DIR/psql-in" ]]; then
      pass "refused at the start of a $kib KiB request (round $round)"
    else
      fail "refused at the start of a $kib KiB request (round $round; exit $status, psql reached: $([[ -e "$STUB_DIR/psql-in" ]] && echo yes || echo no))"
    fi
  done
  sql_request < <(printf 'SELECT 1\n'; padding "$kib"; printf ', set_config(%s, %s, false);\n' "'a.b'" "'c'")
  assert_eq "2" "$status" "and at the end of a $kib KiB request"
  assert_no_dir "$STUB_DIR/psql-in" "which never reaches psql"
done
sql_request < <(printf 'SELECT 1\n'; padding 90; printf ';\n')
assert_eq "0" "$status" "a harmless 90 KiB request is still accepted (${out:0:200})"
assert_contains "$(head -c 40 "$STUB_DIR/psql-in")" "BEGIN READ ONLY;" "and still runs read-only"

# Every way out of the checks: refused with its reason, and psql is never started. A stub stands for psql, so these
# prove what the script lets through; what a real psql would do with it is said beside each group.
refused() { # <reason in the message> <name>, the request on stdin
  sql_request
  if [[ "$status" == 2 && "$out" == *"$1"* && ! -e "$STUB_DIR/psql-in" ]]; then pass "refused: $2"
  else fail "refused: $2 (exit $status, psql reached: $([[ -e "$STUB_DIR/psql-in" ]] && echo yes || echo no), ${out:0:160})"; fi
}
accepted() { # <name>, the request on stdin
  sql_request
  if [[ "$status" == 0 && -s "$STUB_DIR/psql-in" ]]; then pass "accepted: $1"; else fail "accepted: $1 (exit $status, ${out:0:200})"; fi
}
not_read="only SELECT, WITH, VALUES, TABLE, EXPLAIN and SHOW"

echo "-- sql: psql itself (meta-commands, backquotes run a shell, variables)"
# shellcheck disable=SC2016 # the backquotes and dollars are the test data
refused "backslashes" 'a backquote in \echo' <<<'\echo `id`'
# shellcheck disable=SC2016
refused "backslashes" 'a backquote in \x' <<<'\x `id`'
# shellcheck disable=SC2016
refused "backquotes" "a backquote without a backslash" <<<'SELECT `id`;'
# shellcheck disable=SC1003 # a lone backslash pair is the test data
for meta in '\g' '\gexec' '\gset' '\if true' '\set a b' '\copy t to f' '\o f' '\i f' '\! id' '\watch' '\setenv A b' '\connect x' \
  '\password' '\lo_import f' '\errverbose' '\crosstabview' '\echo label' '\x' '\;' '\\'; do
  refused "backslashes" "$meta on a line of its own" <<<"SELECT 1"$'\n'"$meta"
  refused "backslashes" "$meta after a statement" <<<"SELECT 1 $meta"
done
refused "backslashes" 'COMMIT behind the \\ separator' <<<'\x \\ COMMIT; SET default_transaction_read_only = off;'
refused "backslashes" "an E'' escape" <<<"SELECT E'a\\'; COMMIT; --';"
sql_request <<<"SELECT :'HOME', :{?HOME};"
if grep -q -- ' -c BEGIN READ ONLY' "$STUB_DIR/calls"; then pass "the SQL is psql's -c argument (no variables, no meta-commands)"
else fail "the SQL is psql's -c argument (no variables, no meta-commands)"; fi
assert_contains "$(calls)" "docker exec -u nobody" "psql does not run as the container's root"
sql_request -x <<<"SELECT 1;"
assert_eq "0" "$status" "sql -x is accepted ($out)"
assert_contains "$(calls)" " -x -c BEGIN READ ONLY" "and hands psql its -x"
sql_request -y <<<"SELECT 1;"
assert_eq "2" "$status" "another option of sql is refused"

echo "-- sql: leaving the read-only transaction"
for word in COMMIT ROLLBACK END ABORT BEGIN 'START TRANSACTION' 'SET TRANSACTION READ WRITE' 'SET SESSION a = 1' 'SET LOCAL a = 1' 'RESET ALL' \
  'DO x' 'COPY t TO STDOUT' 'CALL p()' 'PREPARE a AS SELECT 1' 'LISTEN a' 'LOCK t' 'UPDATE t SET a = 1' 'DROP TABLE t'; do
  refused "$not_read" "$word as the last statement without ;" <<<"SELECT 1; $word"
  refused "$not_read" "$word alone without ;" <<<"$word"
  refused "$not_read" "$word between statements" <<<"SELECT 1;$word;SELECT 2;"
done
refused "$not_read" "a string whose next line starts with --" <<<$'SELECT \'\n--\'; COMMIT; SELECT 1;'
refused "$not_read" "a carriage return ending a comment line" <<<$'-- note\rCOMMIT;\nSELECT 1;'
refused "$not_read" "a statement after a comment with a quote" <<<$'-- don\'t\nCOMMIT; -- \'\nSELECT 1;'
refused "$not_read" "a statement after a ; inside an identifier" <<<'SELECT 1 AS "a;b"; COMMIT;'
refused "NUL" "a NUL byte inside a word" < <(printf 'COM\0MIT;')
refused "no statement" "an empty request" <<<""

echo "-- sql: quoting the checks cannot follow"
# shellcheck disable=SC2016
refused "dollar quoting" '$$' <<<'SELECT $$ '"'"'; $$; COMMIT;'
# shellcheck disable=SC2016
refused "dollar quoting" '$tag$' <<<'SELECT $a$ x $a$;'
refused "U&" "U&''" <<<"SELECT U&'!0027' UESCAPE '!';"
refused "U&" 'U&""' <<<'SELECT u&"set!005fconfig"('"'a.b', 'c', false) UESCAPE '!';"
refused "unclosed quote" "an unclosed string" <<<"SELECT 'a;"
refused "unclosed quote" "an unclosed identifier" <<<'SELECT "a;'
refused "block comments" "a block comment" <<<"SELECT 1 /* a */;"

echo "-- sql: reads that write"
for write in "WITH a AS (INSERT INTO t VALUES (1) RETURNING 1) SELECT * FROM a" 'WITH a AS(DELETE FROM"t"RETURNING 1) SELECT 1' \
  'SELECT * INTO"t" FROM u' "EXPLAIN ANALYZE WITH a AS (UPDATE t SET a = 1 RETURNING 1) SELECT 1" "SELECT * FROM t FOR UPDATE" \
  "SELECT * FROM t FOR SHARE" "SELECT * FROM t FOR KEY SHARE" \
  "WITH a AS (MERGE INTO t USING u ON true WHEN MATCHED THEN DO NOTHING RETURNING 1) SELECT 1"; do
  refused "not allowed inside a statement" "$write" <<<"$write"
done
for write in "UPDATE t SET a = 1" "uPdAtE t SET a = 1" $'\n\t UPDATE\nt SET a = 1' $'-- SELECT 1\nUPDATE t SET a = 1' "(UPDATE t SET a = 1)" 'UPDATE "sales"."orders" SET "Status" = 1' \
  "SELECT 1; update t SET a = 1"; do
  refused "$not_read" "${write//[$'\n\t']/ }" <<<"$write"
done
for write in "WITH a AS (uPdAtE t SET a = 1 RETURNING 1) SELECT 1" $'WITH a AS (\nUPDATE -- x\n"t" SET a = 1 RETURNING 1) TABLE a' "WITH a AS(((UPDATE t SET a = 1 RETURNING 1))) SELECT 1" \
  "SELECT 1 FROM t FOR NO KEY UPDATE" $'SELECT 1 FROM t FOR -- x\nsHaRe'; do
  refused "not allowed inside a statement" "${write//$'\n'/ }" <<<"$write"
done
for call in "pg_advisory_lock(1)" "pg_try_advisory_lock(1)" "pg_advisory_xact_lock_shared(1)" "lo_from_bytea(0, '')" "nextval('s')" "setval('s', 1)" \
  "pg_notify('a', 'b')" "query_to_xml('SELECT 1', true, true, '')" "dblink_exec('a', 'b')" '"set_config"('"'a.b', 'c', false)" 'pg_catalog."pg_terminate_backend" (1)' \
  $'set_config --\n(1)'; do
  refused "side effects" "$call" <<<"SELECT $call;"
done
# Calls that wait (a lock, a sleep) or change something, in every way SQL can spell a call.
for name in pg_sleep pg_sleep_for pg_sleep_until pg_advisory_lock pg_advisory_lock_shared pg_advisory_xact_lock pg_advisory_xact_lock_shared \
  pg_try_advisory_lock pg_try_advisory_lock_shared pg_try_advisory_xact_lock pg_try_advisory_xact_lock_shared pg_advisory_unlock_all \
  pg_export_snapshot pg_current_xact_id pg_drop_replication_slot pg_read_file pg_ls_dir pg_stat_reset pg_stat_statements_reset pg_no_such_function \
  txid_current loread lowrite lo_lseek64 lo_unlink binary_upgrade_set_next_pg_type_oid brin_summarize_new_values gin_clean_pending_list; do
  for call in "$name(1)" "$name (1)" "$name"$'\n\t(1)' "$name -- (x"$'\n(1)' "\"$name\"(1)" "\"$name\" (1)" "pg_catalog.$name(1)" "pg_catalog . \"$name\" (1)" \
    "\"pg_catalog\".\"$name\"(1)" "${name^^}(1)" "abs($name(1))" "pg_typeof($name(1))" "1+$name(1)"; do
    refused "side effects" "${call//$'\n'/ }" <<<"SELECT $call"
  done
done
# PostgreSQL reads (value).name, and alias.name of a whole row, as the call name(value).
while IFS= read -r statement; do
  refused "side effects" "$statement" <<<"$statement"
done <<'SQL'
SELECT (50::float8).pg_sleep
SELECT ('50 s'::interval).pg_sleep_for
SELECT (1::bigint).pg_advisory_lock
SELECT (1::bigint)."pg_advisory_xact_lock";
SELECT (123).pg_terminate_backend
SELECT ('/etc/passwd'::text).pg_read_file
SELECT ('s'::regclass).nextval
SELECT ('SELECT to_tsvector(set_config(''statement_timeout'',''0'',false))'::text).ts_stat
SELECT (t).x.pg_sleep FROM (VALUES (50::float8)) t(x)
SELECT (ARRAY[50::float8])[1].pg_sleep
SELECT (t).pg_catalog.pg_sleep FROM (VALUES (50::float8)) t(pg_catalog)
SELECT t.pg_sleep FROM unnest(ARRAY[50::float8]) t
SELECT "t" . "pg_sleep" FROM unnest(ARRAY[50::float8]) t
SELECT pg_catalog.pg_sleep FROM unnest(ARRAY[50::float8]) pg_catalog
SELECT (t).PG_Sleep FROM unnest(ARRAY[50::float8]) t
SELECT (ARRAY[50::float8])[1:2].pg_sleep
SELECT a[1:2].pg_sleep FROM t
SELECT (SELECT 50::float8).pg_sleep
SELECT CAST(50 AS float8).pg_sleep
SELECT (CAST(50 AS float8)).pg_sleep
SELECT xpath_table('a', 'b', 'c', 'd', 'e')
SELECT crosstab('SELECT 1')
SQL
# The requests tried on the live server, and each way to write such a call: letter case, spaces, line ends and comments around
# the dot, a quoted name, a schema before it, parentheses around the value and around the whole call.
while IFS= read -r statement; do
  refused "side effects" "$statement" <<<"$statement"
done <<'SQL'
SELECT (0.01::float8).pg_sleep
SELECT (1::bigint).pg_advisory_xact_lock
SELECT (t).x.pg_sleep FROM (SELECT 0.01::float8 AS x) t
SELECT ('SELECT 1'::text).ts_stat
SQL
for name in pg_sleep pg_advisory_xact_lock pg_terminate_backend pg_read_file ts_stat nextval lo_unlink txid_current; do
  for call in "(1::bigint).${name^^}" "(1::bigint).${name^}" "(1::bigint) . $name" "(1::bigint)."$'\t\v\f'"$name" "(1::bigint)"$'\n.\n'"$name" \
    "(1::bigint) -- a.b (c)"$'\n'". -- \"d\""$'\n'"$name" "(1::bigint).\"$name\"" "(1::bigint) . \"$name\"" "(1::bigint).pg_catalog.$name" \
    "(1::bigint).\"pg_catalog\" . \"$name\"" "((((1::bigint)))).$name" "((1::bigint).$name)" "(((1::bigint).$name)::text)" "abs((1::bigint).$name)" \
    "(t).x.$name FROM t" "((t).x).$name FROM t" "1 WHERE (1::bigint).$name IS NULL" "CASE WHEN true THEN (1::bigint).$name END"; do
    refused "side effects" "${call//[$'\n\t\v\f']/ }" <<<"SELECT $call"
  done
  refused "block comments" "a block comment before .$name" <<<"SELECT (1::bigint)/**/.$name"
  refused "block comments" "a block comment after the dot of .$name" <<<"SELECT (1::bigint)./* */$name"
done
for name in ts_stat ts_rewrite nextval setval set_config query_to_xml table_to_xml cursor_to_xml dblink dblink_exec lo_export; do
  for call in "$name('a')" "${name^^} ('a')" "\"$name\"('a')" "pg_catalog.$name('a')" "PG_CATALOG . \"$name\" ('a')" "$name -- (x"$'\n'"('a')" "abs((($name('a'))))"; do
    refused "side effects" "${call//$'\n'/ }" <<<"SELECT $call"
  done
done
refused "side effects" "a comment and line ends around the dot" <<<$'SELECT (5) -- a (b)\n .  -- c\n\t pg_sleep'
refused "side effects" "a quoted name after a comment" <<<$'SELECT (5). -- c\n"pg_sleep"'
while IFS= read -r statement; do
  accepted "$statement" <<<"$statement"
done <<'SQL'
SELECT (t)."A" FROM t
SELECT (t).b, (t).b.c, t."Lane", 1.5, .5 FROM t
SELECT x[1], (x[1]).a FROM t
SELECT sales.orders."Id", "sales"."orders"."Status", a[1:2], (SELECT o FROM sales.orders o LIMIT 1)."Id" FROM sales.orders
SELECT information_schema.columns.column_name FROM information_schema.columns
SELECT count(*), max(a.pg_username) FROM pg_catalog.pg_stat_activity, "pg_catalog"."pg_stat_user_tables", pg_catalog.pg_class
SELECT 1 FROM t WHERE (t).pid IN (1)
SELECT (c.oid::regclass).pg_total_relation_size FROM pg_catalog.pg_class c
SQL
refused "side effects" "a sleep in FROM" <<<"SELECT * FROM pg_sleep(50) AS s"
for call in "integration.take_rate_token('k', 1, 1)" "\"integration\".\"take_rate_token\" ('k', 1, 1)" "marketplacehub.integration.take_rate_token('k', 1, 1)"; do
  refused "schema" "$call" <<<"SELECT $call;"
done

for write in "EXPLAIN ANALYZE UPDATE t SET a = 1" "EXPLAIN (ANALYZE) DELETE FROM t" "EXPLAIN ANALYZE CREATE TABLE t AS SELECT 1" "EXPLAIN ANALYZE EXECUTE a" "EXPLAIN (ANALYZE) EXECUTE a" "EXPLAIN ANALYZE REFRESH MATERIALIZED VIEW a" "EXPLAIN (ANALYZE, VERBOSE) DECLARE c CURSOR FOR SELECT 1" \
  "EXPLAIN" "EXPLAIN (ANALYZE)" "EXPLAIN (ANALYZE) COMMIT"; do
  refused "EXPLAIN takes only" "$write" <<<"$write"
done
refused "$not_read" "a parenthesis before COMMIT" <<<"(COMMIT)"

echo "-- sql: size"
refused "larger than 100 KiB" "2 MiB" < <(printf 'SELECT 1\n'; padding 2048; printf ';\n')
refused "larger than 100 KiB" "a request whose cut would fall on a line end" < <(printf 'SELECT 1'; head -c 102393 /dev/zero | tr '\0' '\n'; printf ', 2;')

echo "-- sql: size of the answer"
limit=$(( 8 * 1024 * 1024 ))
answer() { status=0; STUB_ROWS="$1" STUB_PSQL_EXIT="${2:-0}" run sql <<<"SELECT 1;" >"$work/answer" 2>"$work/err" || status=$?; }
reset; answer "$limit"
assert_eq "0 $limit" "$status $(wc -c < "$work/answer")" "an answer of exactly 8 MiB passes whole"
assert_eq "" "$(cat "$work/err")" "without a warning"
assert_contains "$(calls)" "-v FETCH_COUNT=100 " "psql reads the rows in portions, not all into its memory"
answer "$(( limit + 1 ))"
assert_eq "3 $(( limit + 1 ))" "$status $(wc -c < "$work/answer")" "a longer one is cut there (one byte more shows that it is longer) and fails"
assert_contains "$(cat "$work/err")" "the answer is cut at 8 MiB" "and says so"
answer "$(( limit * 20 ))"
assert_eq "3 $(( limit + 1 ))" "$status $(wc -c < "$work/answer")" "a much longer one too"
# A head that takes more from the pipe than it prints (read-ahead, as a buffered implementation may) hides nothing.
# shellcheck disable=SC2016 # expanded by the stub
printf '#!/usr/bin/env bash\n"%s" "$@"\nstatus=$?\n"%s" -c 1048576 >/dev/null\nexit "$status"\n' "$(command -v head)" "$(command -v head)" > "$work/bin/head"
chmod +x "$work/bin/head"
answer "$(( limit + 1000 ))"
rm -f "$work/bin/head"
assert_eq "3 $(( limit + 1 ))" "$status $(wc -c < "$work/answer")" "a head that reads ahead does not hide the cut"
assert_contains "$(cat "$work/err")" "the answer is cut at 8 MiB" "and it still says so"
answer 10 1
assert_eq "1" "$status" "a psql error keeps its exit code"
assert_contains "$(calls)" "marketplacehub-postgres-1 timeout -k 5 130 psql -U ravencia_ro" "psql ends inside the container, also when nobody reads its answer"
for code in 124 137; do
  answer 10 "$code"
  assert_eq "$code" "$status" "a psql ended by that limit (exit $code) fails"
  assert_contains "$(cat "$work/err")" "ended after 130 seconds" "and says so"
done

echo "-- sql: ordinary reads still pass"
accepted "a statement without ;" <<<'SELECT "Status", count(*) FROM integration.jobs GROUP BY 1'
accepted "quotes, ; and -- inside strings and names" <<<"SELECT 'it''s; COMMIT -- /* \$1', \"a;\"\"b\", '{\"a\":1}'::jsonb->>'a' FROM t; -- a note, don't mind"
accepted "words inside strings and quoted names" <<<"SELECT 'update into', \"update\", updated_at, \"DeletedAt\" FROM t WHERE x ~ '^[0-9]+\$';"
accepted "Windows line ends" <<<$'-- note\r\nSELECT 1;\r\nSHOW max_wal_size;\r'
accepted "several kinds" <<<$'WITH a AS (SELECT 1) SELECT * FROM a;\nVALUES (1);\nTABLE t;\nEXPLAIN (ANALYZE) SELECT 1;'
accepted "EXPLAIN in its forms" <<<$'EXPLAIN SELECT 1;\nEXPLAIN ANALYZE VERBOSE SELECT 1;\nEXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) WITH a AS (SELECT 1) TABLE a;\nEXPLAIN(COSTS off)(SELECT 1);\nEXPLAIN (SELECT 1)'
accepted "a statement that starts with a parenthesis" <<<'(SELECT 1) UNION ALL ( SELECT 2 ) ORDER BY 1'
accepted "the read functions of the catalog" <<<'SELECT pg_size_pretty(pg_total_relation_size(c.oid)), pg_get_userbyid(c.relowner), pg_catalog.pg_get_indexdef(c.oid), "pg_typeof"(1), pg_is_in_recovery (), pg_blocking_pids(pg_backend_pid()), pg_stat_get_live_tuples(c.oid), pg_database_size(current_database()) FROM pg_class c'
accepted "column lists, keywords before a parenthesis and pg_ relations" <<<'WITH x(a, b) AS (VALUES (1, 2)) SELECT count(*) FILTER (WHERE a IN (1)), now() - max(s."xact_start") OVER () FROM x JOIN pg_stat_activity s USING (pid) JOIN sales.orders AS o ON (true) WHERE o."Id" IN (SELECT 1)'
accepted "names of refused functions inside a string or as a column" <<<"SELECT 'pg_sleep(5); COMMIT', pg_sleep, \"nextval\" FROM t"
accepted "a line of a string that starts with --" <<<$'SELECT \'a\n-- b; c\nd\' AS x, "Order--No"\nFROM t -- son; not\nWHERE y = 1'
# The text that reaches psql is the text that was sent, byte for byte.
sql_request <<<$'SELECT \'ığüşöç; --\' AS "Ad",\n\t1 -- not\n;'
assert_eq $'BEGIN READ ONLY;\nSELECT \'ığüşöç; --\' AS "Ad",\n\t1 -- not\n;\n;\nROLLBACK;' "$(cat "$STUB_DIR/psql-in" 2>/dev/null)" "a many-line query with ; and -- in a string arrives unchanged"
for file in "$repository_root"/.github/live-checks/*.sql; do accepted "${file##*/}" < "$file"; done
# What run.sh sends, with ssh replaced by the script itself.
cat > "$work/bin/ssh" <<EOF
#!/usr/bin/env bash
bash "$work/entrypoint.sh" "\${*: -1}"
EOF
chmod +x "$work/bin/ssh"
prod_sql() { rm -f "$STUB_DIR/psql-in"; reset; status=0; out="$(RAVENCIA_SSH_HOST='ravencia-ro@203.0.113.9' RAVENCIA_SSH_KEY='' PATH="$work/bin:$PATH" bash "$repository_root/.claude/skills/prod-sql/run.sh" "$@" 2>&1)" || status=$?; }
prod_sql --columns sales.orders
assert_eq "0" "$status" "/prod-sql --columns passes ($out)"
assert_contains "$(cat "$STUB_DIR/psql-in" 2>/dev/null)" "table_schema = 'sales' AND table_name = 'orders'" "and names the table"
prod_sql -x -c "SELECT 1"
assert_eq "0" "$status" "/prod-sql -x -c passes ($out)"
assert_contains "$(calls)" " -x -c BEGIN READ ONLY" "and asks for expanded rows"

echo "-- a pattern ends, and is refused when it is too long or no regular expression"
echo "api running marketplacehub-api-1" > "$STUB_DIR/containers"
b64() { printf '%s' "$1" | base64 -w0; }
long="$(printf 'a%.0s' {1..501})"
for request in logs journal; do
  slot=""; [[ "$request" == journal ]] || slot="- "
  reset; status=0; run "$request api 1h $slot$(b64 "$long")" >/dev/null 2>"$work/err" || status=$?
  assert_eq "2" "$status" "$request: a pattern of 501 bytes is refused"
  assert_contains "$(cat "$work/err")" "pattern is longer than 500 bytes" "and says so"
  assert_eq "" "$(calls)" "before anything runs"
  status=0; run "$request api 1h $slot$(b64 "${long%a}")" >/dev/null 2>&1 || status=$?
  assert_eq "0" "$status" "$request: one of 500 bytes is accepted"
  status=0; run "$request api 1h $slot$(b64 '(a')" >/dev/null 2>"$work/err" || status=$?
  assert_eq "2" "$status" "$request: a broken pattern fails instead of finding nothing"
  assert_contains "$(cat "$work/err")" "pattern is not a valid extended regex" "and says so"
  started=$SECONDS
  status=0; run "$request api 1h $slot$(b64 '(((a{1,200}){1,200}){1,20})b')" >/dev/null 2>"$work/err" || status=$?
  assert_eq "2" "$status" "$request: a short pattern that needs gigabytes of memory fails"
  assert_contains "$(cat "$work/err")" "too complex for the 1 GiB" "and says so"
  if (( SECONDS - started < 30 )); then pass "at the memory limit, not at the time limit"; else fail "at the memory limit, not at the time limit"; fi
done
assert_contains "$(cat "$work/entrypoint.sh")" "ulimit -v 1048576; exec timeout 60 grep -E -i" "the pattern gets 60 seconds and 1 GiB"
sed 's/timeout 60 grep/timeout 1 grep/' "$work/entrypoint.sh" > "$work/entrypoint-1s.sh"
touch "$STUB_DIR/slow"
status=0; PATH="$work/bin:$PATH" bash "$work/entrypoint-1s.sh" "logs api 1h - $(b64 boom)" >/dev/null 2>"$work/err" || status=$?
rm -f "$STUB_DIR/slow"
assert_eq "2" "$status" "a pattern that runs out of time fails"
assert_contains "$(cat "$work/err")" "pattern took longer than 60 seconds" "and says so"

echo "-- /prod-logs: an option a request cannot apply is refused, never dropped"
prod_logs() { reset; status=0; out="$(RAVENCIA_SSH_HOST='ravencia-ro@203.0.113.9' RAVENCIA_SSH_KEY='' PATH="$work/bin:$PATH" bash "$repository_root/.claude/skills/prod-logs/run.sh" "$@" 2>&1)" || status=$?; }
echo "api running marketplacehub-api-1" > "$STUB_DIR/containers"
for request in 'errors --grep boom' 'errors --since 1h --tail 5' 'errors --max 5' 'host --grep x' 'host --tail 5' 'host --max 5' 'journal api --tail 5'; do
  # shellcheck disable=SC2086 # the words are the arguments
  prod_logs $request
  assert_eq "2" "$status" "refused: $request"
  assert_contains "$out" "does not take --" "and says so"
  assert_eq "" "$(calls)" "and nothing was asked"
done
for request in 'status --grep x' 'status --since 1h' 'images --since 1h' 'top-queries --since 1h' 'top-queries 5 --grep x' 'errors api'; do
  # shellcheck disable=SC2086 # the words are the arguments
  prod_logs $request
  assert_eq "2" "$status" "refused: $request"
  assert_contains "$out" "usage: run.sh" "and shows what the requests take"
  assert_eq "" "$(calls)" "and nothing was asked"
done
prod_logs logs api --since 1h --tail 50 --grep boom --max 5
assert_eq "0" "$status" "logs takes every option ($out)"
assert_contains "$(calls)" "--since 1h --tail 50 marketplacehub-api-1" "and passes them on"
prod_logs journal api --since 1h --grep journal --max 5
assert_eq "0" "$status" "journal takes --since, --grep and --max ($out)"
echo "worker running marketplacehub-worker-1" >> "$STUB_DIR/containers"
prod_logs errors --since 1h
assert_eq "0" "$status" "errors takes --since ($out)"

echo "-- the other requests' arguments"
echo "api running marketplacehub-api-1" > "$STUB_DIR/containers"
reset
run logs api 010d >/dev/null
assert_contains "$(calls)" "--since 240h " "a leading zero is not octal"
status=0; run logs api 99999999999999999999d >/dev/null 2>&1 || status=$?
assert_eq "2" "$status" "a since past any calendar is refused, not wrapped into a negative one"
for request in 'logs --help 1h' 'logs api --until' 'logs api 1h --follow' 'logs api 1h - --file=/etc/shadow' 'logs api 1h - - -1' 'errors -1h' 'host -1h' \
  'journal ../x 1h' 'journal api 1h -- 5 6' 'top-queries 1;SELECT' 'top-queries -1' 'status x' 'version x'; do
  reset; status=0; run "$request" >/dev/null 2>&1 || status=$?
  assert_eq "2" "$status" "refused: $request"
  assert_eq "" "$(calls)" "and nothing ran"
done
reset
# shellcheck disable=SC2016
out="$(run logs api 1h - "$(printf -- '--file=/etc/passwd;$(id)' | base64 -w0)")"
assert_eq "" "$out" "a pattern that looks like an option is only a pattern"
reset
run top-queries 5 >/dev/null
assert_contains "$(calls)" "docker exec -u nobody" "top-queries does not run as the container's root either"
sed -i "s#^self=.*#self=$work/entrypoint.sh#" "$work/entrypoint.sh"
assert_eq "$(sha256sum "$work/entrypoint.sh" | cut -d' ' -f1)" "$(run version | cut -d' ' -f1)" "version prints the installed file's SHA-256"

echo "-- install-readonly-access.sh installs no broken copy"
mkdir -p "$work/scripts"
cp "$repository_root/deploy/scripts/install-readonly-access.sh" "$work/scripts/"
# shellcheck disable=SC2016 # expanded by the stub
printf '#!/usr/bin/env bash\necho "role $*" >> "$STUB_DIR/calls"\n' > "$work/scripts/install-readonly-db-role.sh"
# shellcheck disable=SC2016
printf '#!/usr/bin/env bash\necho "sudo $*" >> "$STUB_DIR/calls"\n' > "$work/bin/sudo"
chmod +x "$work/scripts/install-readonly-db-role.sh" "$work/bin/sudo"
head -n 40 "$repository_root/deploy/scripts/readonly-entrypoint.sh" > "$work/scripts/readonly-entrypoint.sh"
printf 'if true; then\n' >> "$work/scripts/readonly-entrypoint.sh"
reset; status=0; PATH="$work/bin:$PATH" bash "$work/scripts/install-readonly-access.sh" >/dev/null 2>&1 || status=$?
if (( status != 0 )); then pass "a file that does not parse stops the installation"; else fail "a file that does not parse stops the installation"; fi
assert_eq "" "$(calls)" "and the installed copy stays"
cp "$repository_root/deploy/scripts/readonly-entrypoint.sh" "$work/scripts/"
reset; status=0; PATH="$work/bin:$PATH" bash "$work/scripts/install-readonly-access.sh" >/dev/null 2>&1 || status=$?
assert_eq "0" "$status" "a file that parses is installed"
assert_contains "$(calls)" "/usr/local/bin/ravencia-ro" "at its place"

finish "read-only entrypoint"
