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
  logs) cat "$STUB_DIR/log.${*: -1}" 2>/dev/null || { echo "Error: No such container: ${*: -1}"; } ;;
  inspect) shift; shift; shift; printf 'img:%s\n' "$@" ;;
  exec)
    # printenv POSTGRES_DB answers the database name; psql keeps what it was handed on stdin.
    if [[ "$*" == *printenv* ]]; then echo marketplacehub; else cat > "$STUB_DIR/psql-in"; fi ;;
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
sql_request() { rm -f "$STUB_DIR/psql-in"; reset; status=0; out="$(run sql 2>&1)" || status=$?; }
# Lines of blanks: grep reads line by line, so only a match followed by further lines lets it leave early.
padding() { head -c "$(( $1 * 1024 ))" /dev/zero | tr '\0' ' ' | fold -w 63; }
sql_request <<<"SELECT 1;"
assert_eq "0" "$status" "a SELECT is accepted ($out)"
assert_eq $'BEGIN READ ONLY;\nSELECT 1;\n;\nROLLBACK;' "$(cat "$STUB_DIR/psql-in")" "and reaches psql inside BEGIN READ ONLY ... ROLLBACK"
assert_contains "$(calls)" "default_transaction_read_only=on" "on a read-only session"
assert_contains "$(calls)" "psql -U ravencia_ro" "as the read-only role"
sql_request <<<"UPDATE t SET a = 1;"
assert_eq "2" "$status" "a statement that is not a read is refused"
assert_no_dir "$STUB_DIR/psql-in" "and never reaches psql"
sql_request <<<"SELECT pg_terminate_backend(1);"
assert_eq "2" "$status" "a function with side effects is refused"
assert_contains "$out" "server functions with side effects are not allowed" "with the reason"
assert_no_dir "$STUB_DIR/psql-in" "and never reaches psql"
for kib in 60 66 100 300 1000; do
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
sql_request < <(printf 'SELECT 1\n'; padding 1000; printf ';\n')
assert_eq "0" "$status" "a harmless 1000 KiB request is still accepted (${out:0:200})"
assert_contains "$(head -c 40 "$STUB_DIR/psql-in")" "BEGIN READ ONLY;" "and still runs read-only"

finish "read-only entrypoint"
