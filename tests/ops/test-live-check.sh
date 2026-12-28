#!/usr/bin/env bash
# .github/ship/live-check.sh, the read-only live check of the public Actions logs, against fake prod-logs and prod-sql answers
# that hold what must never reach a public log (a customer's name, phone, address, an order number, a token): only states,
# image tags, counts, error categories and the numbers of the checked-in queries are printed. Also the allow-list: the
# presets and the queries offered by live-check.yml, the composite action and the script are the same, and every checked-in
# query only counts.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "live check"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
check="$repository_root/.github/ship/live-check.sh"
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
unset GITHUB_STEP_SUMMARY GITHUB_OUTPUT

# What must never be printed.
secrets=("Ayşe Yılmaz" "+90 532 123 45 67" "5321234567" "Atatürk Cad. No:5" "TY-998877665" "eyJhbGciOiJIUzI1NiJ9" "ayse@example.com")
never_printed() {
  local out="$1" name="$2" secret
  for secret in "${secrets[@]}"; do
    if [[ "$out" == *"$secret"* ]]; then fail "$name (printed '$secret')"; return; fi
  done
  pass "$name"
}

# Fake read-only requests: the answer of "<verb>[-<service>]" is $FAKE_LIVE/<verb>[-<service>], its exit status
# $FAKE_LIVE/exit; every call is logged.
fake="$work/fake"
mkdir -p "$fake"
cat > "$work/prod-logs" <<'EOF'
#!/usr/bin/env bash
echo "prod-logs $*" >> "$FAKE_LIVE/calls.log"
# hang-once: this call never answers (a stalled ssh session), the next one does.
if [[ -f "$FAKE_LIVE/hang-once" ]]; then rm -f "$FAKE_LIVE/hang-once"; sleep 300; fi
name="$1"; [[ "$1" == logs || "$1" == journal ]] && name="$1-$2"
cat "$FAKE_LIVE/$name" 2>/dev/null
echo "ssh: Ayşe Yılmaz +90 532 123 45 67" >&2
exit "$(cat "$FAKE_LIVE/exit" 2>/dev/null || echo 0)"
EOF
cat > "$work/prod-sql" <<'EOF'
#!/usr/bin/env bash
echo "prod-sql $*" >> "$FAKE_LIVE/calls.log"
cat "$FAKE_LIVE/sql-$(basename "$1" .sql)" 2>/dev/null
exit "$(cat "$FAKE_LIVE/exit" 2>/dev/null || echo 0)"
EOF
export FAKE_LIVE="$fake" LIVE_CHECK_PROD_LOGS="$work/prod-logs" LIVE_CHECK_PROD_SQL="$work/prod-sql" LIVE_CHECK_POLL_SECONDS=0
live() { bash "$check" "$@" 2>&1; }

# --- status ----------------------------------------------------------------------------------------------------------------
cat > "$fake/status" <<'EOF'
marketplacehub-api-7  marketplacehub-app:manual-aaaaaaaaaaaa  running healthy  started 2026-12-20T08:00:00Z  restarts 0
marketplacehub-worker-1  marketplacehub-app:manual-aaaaaaaaaaaa  running  started 2026-12-20T08:00:01Z  restarts 2
marketplacehub-caddy-1  Ayşe:Yılmaz  running healthy  started 2026-12-20T08:00:02Z  restarts 0
Ayşe Yılmaz +90 532 123 45 67 Atatürk Cad. No:5 TY-998877665
marketplacehub-postgres-1  postgres:18.6  running healthy  started 2026-12-20T08:00:00Z  restarts 0 eyJhbGciOiJIUzI1NiJ9
EOF
out="$(live status)"
assert_contains "$out" "container=marketplacehub-api-7 image=marketplacehub-app:manual-aaaaaaaaaaaa state=running health=healthy restarts=0" "status prints a container's image, state, health and restarts"
assert_contains "$out" "container=marketplacehub-worker-1 image=marketplacehub-app:manual-aaaaaaaaaaaa state=running health=- restarts=2" "a container without a health check"
assert_contains "$out" "container=marketplacehub-caddy-1 image=(withheld)" "an image that is not an image name is withheld"
assert_contains "$out" "status: 3 container(s), 2 unexpected line(s) withheld" "every other line is only counted"
never_printed "$out" "status never prints a raw line"

# --- images ----------------------------------------------------------------------------------------------------------------
new=aaaaaaaaaaaabbbbbbbbbbbbbbbbbbbbbbbbbbbb
printf '%s\n' "marketplacehub-edge:manual-aaaaaaaaaaaa" "marketplacehub-app:manual-aaaaaaaaaaaa" "marketplacehub-app:manual-aaaaaaaaaaaa" > "$fake/images"
out="$(live images)"
assert_eq "images: marketplacehub-edge:manual-aaaaaaaaaaaa marketplacehub-app:manual-aaaaaaaaaaaa marketplacehub-app:manual-aaaaaaaaaaaa" "$out" "images prints the three release images"
out="$(live images --expect "$new" --tries 1)"
assert_contains "$out" "live: marketplacehub-edge:manual-aaaaaaaaaaaa" "all three on the commit: live, as ship.sh says"
printf '%s\n' "marketplacehub-edge:manual-aaaaaaaaaaaa" "marketplacehub-app:manual-aaaaaaaaaaaa,Ayşe Yılmaz" "+90 532 123 45 67" > "$fake/images"
: > "$fake/calls.log"
status=0
out="$(live images --expect "$new" --tries 2)" || status=$?
assert_eq 1 "$status" "a release not on the commit is not live"
assert_contains "$out" "not live yet: marketplacehub-edge:manual-aaaaaaaaaaaa (withheld) (withheld)" "lines that are not image names are withheld"
never_printed "$out" "images never prints a raw line"
assert_eq 2 "$(grep -c '^prod-logs images$' "$fake/calls.log")" "it asks again until the tries run out"
# A read that never answers (a stalled ssh session; a Ship run's Live step hung 44 min on one, 21 Dec 2026) is stopped after
# LIVE_CHECK_READ_TIMEOUT and counts as a failed try; the next try reads the live release.
printf '%s\n' "marketplacehub-edge:manual-aaaaaaaaaaaa" "marketplacehub-app:manual-aaaaaaaaaaaa" "marketplacehub-app:manual-aaaaaaaaaaaa" > "$fake/images"
: > "$fake/calls.log"
touch "$fake/hang-once"
started="$(date +%s)"
status=0
out="$(LIVE_CHECK_READ_TIMEOUT=2 LIVE_CHECK_POLL_SECONDS=2 live images --expect "$new" --tries 3)" || status=$?
took=$(($(date +%s) - started))
assert_eq 0 "$status" "a hung read does not hang the live check"
assert_contains "$out" "live check failed: the read-only request did not answer within 2 s" "the hung try says it timed out"
assert_contains "$out" "live: marketplacehub-edge:manual-aaaaaaaaaaaa" "and the next try finds the release live"
assert_eq 2 "$(grep -c '^prod-logs images$' "$fake/calls.log")" "(two tries)"
if ((took < 30)); then pass "the hung read was stopped, not waited out ($took s)"; else fail "the hung read was stopped, not waited out ($took s)"; fi
# The tries share a time budget: reads that keep hanging cannot stretch the wait past the step's limit.
: > "$fake/calls.log"
cat > "$work/prod-logs-hang" <<'HANG'
#!/usr/bin/env bash
echo "prod-logs $*" >> "$FAKE_LIVE/calls.log"
sleep 300
HANG
status=0
out="$(LIVE_CHECK_PROD_LOGS="$work/prod-logs-hang" LIVE_CHECK_READ_TIMEOUT=1 LIVE_CHECK_POLL_SECONDS=1 live images --expect "$new" --tries 10)" || status=$?
assert_eq 1 "$status" "reads that always hang end the wait as not live"
n="$(grep -c '^prod-logs images$' "$fake/calls.log")"
if ((n < 10)); then pass "within the budget of tries x poll + one read's limit ($n of 10 tries)"; else fail "within the budget ($n of 10 tries)"; fi
status=0
out="$(live images --expect 'main; rm -rf /' --tries 1)" || status=$?
assert_eq 2 "$status" "only a full sha is expected"

# A web-only release: caddy on the commit, api and worker still on the release before it, and only web files between them.
repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
mkdir -p "$repo/src/MarketplaceHub.Api" "$repo/src/MarketplaceHub.Web"
echo api > "$repo/src/MarketplaceHub.Api/Program.cs"
echo web > "$repo/src/MarketplaceHub.Web/index.ts"
git -C "$repo" add --all && git -C "$repo" commit --quiet -m app
app="$(git -C "$repo" rev-parse HEAD)"
echo web2 > "$repo/src/MarketplaceHub.Web/index.ts"
git -C "$repo" commit --quiet -am web
web="$(git -C "$repo" rev-parse HEAD)"
echo api2 > "$repo/src/MarketplaceHub.Api/Program.cs"
git -C "$repo" commit --quiet -am api
backend="$(git -C "$repo" rev-parse HEAD)"
printf '%s\n' "marketplacehub-edge:manual-${web:0:12}" "marketplacehub-app:manual-${app:0:12}" "marketplacehub-app:manual-${app:0:12}" > "$fake/images"
out="$(cd "$repo" && live images --expect "$web" --tries 1)"
assert_contains "$out" "web-only release: api/worker keep ${app:0:12}" "a web-only release is live on caddy alone"
assert_contains "$out" "live: " "and called live"
# The server runs two workers: their images are one comma-joined line.
two() { printf '%s\n' "marketplacehub-edge:manual-${1:0:12}" "marketplacehub-app:manual-${2:0:12}" "marketplacehub-app:manual-${3:0:12},marketplacehub-app:manual-${4:0:12}" > "$fake/images"; }
two "$web" "$app" "$app" "$app"
out="$(cd "$repo" && live images --expect "$web" --tries 1)" || true
assert_contains "$out" "web-only release: api/worker keep ${app:0:12}" "a web-only release with two workers is live on caddy alone"
assert_contains "$out" "live: marketplacehub-edge" "and called live"
two "$web" "$web" "$web" "$web"
out="$(cd "$repo" && live images --expect "$web" --tries 1)" || true
assert_contains "$out" "live: marketplacehub-edge" "a full release with two workers is live"
two "$web" "$app" "$app" "$web"
status=0
out="$(cd "$repo" && live images --expect "$web" --tries 1)" || status=$?
assert_eq 1 "$status" "two workers on different releases are not live"
two "$backend" "$app" "$app" "$app"
status=0
out="$(cd "$repo" && live images --expect "$backend" --tries 1)" || status=$?
assert_eq 1 "$status" "a backend change is not live while two workers run the old release"
printf '%s\n' "marketplacehub-edge:manual-${backend:0:12}" "marketplacehub-app:manual-${app:0:12}" "marketplacehub-app:manual-${app:0:12}" > "$fake/images"
status=0
out="$(cd "$repo" && live images --expect "$backend" --tries 1)" || status=$?
assert_eq 1 "$status" "a backend change is not live while api and worker run the old release"
# A later main commit that carries this one is live (the next ship's Deploy replaced this one's): by the same rule.
printf '%s\n' "marketplacehub-edge:manual-${backend:0:12}" "marketplacehub-app:manual-${backend:0:12}" "marketplacehub-app:manual-${backend:0:12}" > "$fake/images"
out="$(cd "$repo" && live images --expect "$web" --tries 1)"
assert_contains "$out" "the release ${backend:0:12} carries ${web:0:12}" "a release that carries the commit counts"
assert_contains "$out" "live: " "and is called live"
git -C "$repo" checkout --quiet -b side "$app"
echo side > "$repo/src/MarketplaceHub.Web/side.ts"
git -C "$repo" add --all && git -C "$repo" commit --quiet -m side
side="$(git -C "$repo" rev-parse HEAD)"
printf '%s\n' "marketplacehub-edge:manual-${side:0:12}" "marketplacehub-app:manual-${side:0:12}" "marketplacehub-app:manual-${side:0:12}" > "$fake/images"
status=0
out="$(cd "$repo" && live images --expect "$web" --tries 1)" || status=$?
assert_eq 1 "$status" "a release that does not carry the commit is not live"
# A copy list is split on commas without the shell expanding it: a "*" is withheld, never a file name.
mkdir -p "$work/glob"
touch "$work/glob/marketplacehub-edge:manual-aaaaaaaaaaaa"
printf '%s\n' "*" "marketplacehub-app:manual-aaaaaaaaaaaa,*" "marketplacehub-app:manual-aaaaaaaaaaaa" > "$fake/images"
out="$(cd "$work/glob" && live images)"
assert_eq "images: (withheld) (withheld) marketplacehub-app:manual-aaaaaaaaaaaa" "$out" "a pattern in the answer is not expanded"

# --- errors ----------------------------------------------------------------------------------------------------------------
cat > "$fake/logs-api" <<'EOF'
2026-12-20T08:01:00.000000000Z {"@t":"2026-12-20T08:01:00Z","@mt":"Order {OrderNumber} of {Customer} failed","@l":"Error","OrderNumber":"TY-998877665","Customer":"Ayşe Yılmaz","SourceContext":"MarketplaceHub.Api.Orders.OrderEndpoints","@x":"System.InvalidOperationException: Ayşe Yılmaz +90 532 123 45 67 Atatürk Cad. No:5"}
2026-12-20T08:02:00.000000000Z {"@t":"2026-12-20T08:02:00Z","@mt":"Order {OrderNumber} failed","@l":"Error","OrderNumber":"TY-998877665","SourceContext":"MarketplaceHub.Api.Orders.OrderEndpoints","@x":"System.InvalidOperationException: ayse@example.com"}
2026-12-20T08:03:00.000000000Z {"@t":"2026-12-20T08:03:00Z","@mt":"Token eyJhbGciOiJIUzI1NiJ9","@l":"Fatal","SourceContext":"Ayşe Yılmaz +90 532 123 45 67"}
2026-12-20T08:04:00.000000000Z Ayşe Yılmaz +90 532 123 45 67 "@l":"Error" not json
2026-12-20T08:04:30.000000000Z {"@t":"2026-12-20T08:04:30Z","@mt":"Unhandled exception for {Method} {Path}.","@l":"Error","Method":"POST","Path":"/api/v1/orders/TY-998877665/notes/ayse@example.com/ayse-yilmaz","SourceContext":"MarketplaceHub.Api.Security.ApiExceptionHandler","@x":"System.InvalidOperationException: Ayşe Yılmaz\n   at System.Linq.Enumerable.First()\n   at MarketplaceHub.Api.Orders.OrderEndpoints.NoteAsync(HttpContext context) in /src/a.cs:line 5"}
EOF
cat > "$fake/logs-worker" <<'EOF'
2026-12-20T08:05:00.000000000Z {"@t":"2026-12-20T08:05:00Z","@mt":"Job failed for 5321234567","@l":"Error","SourceContext":"MarketplaceHub.Worker.JobRunner","JobType":"TRENDYOL_ORDER_SYNC","@x":"Npgsql.PostgresException: 23505 duplicate key TY-998877665"}
2026-12-20T08:06:00.000000000Z {"@t":"2026-12-20T08:06:00Z","@mt":"Job failed","@l":"Error","SourceContext":"MarketplaceHub.Worker.JobRunner","JobType":"Ayşe Yılmaz","@x":"AyseYilmaz +90 532 123 45 67"}
EOF
: > "$fake/calls.log"
out="$(live errors --since 2h)"
assert_contains "$out" "errors api since 2h: 5 line(s)" "errors counts each service's Error and Fatal lines"
assert_contains "$out" "errors api count=2 level=Error source=MarketplaceHub.Api.Orders.OrderEndpoints exception=System.InvalidOperationException job=-" "grouped by level, logger, exception type and job type"
assert_contains "$out" "errors api count=1 level=Fatal source=other exception=- job=-" "a logger name that is not a class name becomes other"
assert_contains "$out" "errors api count=1 level=other source=other exception=- job=-" "a line that is not a log event is only counted"
assert_contains "$out" "errors worker since 2h: 2 line(s)" "the worker too"
assert_contains "$out" "exception=System.InvalidOperationException job=- route=POST:/api/v1/orders/{}/{}/{}/{} at=MarketplaceHub.Api.Orders.OrderEndpoints.NoteAsync" "an unhandled exception names its route without the values in it and the method that threw"
assert_contains "$out" "errors worker count=1 level=Error source=MarketplaceHub.Worker.JobRunner exception=Npgsql.PostgresException job=TRENDYOL_ORDER_SYNC" "a job type is kept"
assert_contains "$out" "errors worker count=1 level=Error source=MarketplaceHub.Worker.JobRunner exception=- job=-" "a job type or exception that does not look like one is dropped"
never_printed "$out" "errors never prints a message, a property or an exception text"
assert_contains "$(cat "$fake/calls.log")" "prod-logs logs api --since 2h --grep \"@l\":\"(Error|Fatal)\" --max 20000" "the read asks the server for error lines only"
status=0
out="$(live errors --since '2h; cat /etc/passwd')" || status=$?
assert_eq 2 "$status" "a window that is not a duration is refused"
# A service without errors has its total line only: no category is made up for the empty answer.
cp "$fake/logs-worker" "$work/logs-worker"
: > "$fake/logs-api"
: > "$fake/logs-worker"
assert_eq $'errors api since 30m: 0 line(s)\nerrors worker since 30m: 0 line(s)' "$(live errors)" "no error lines: no count= line"
cp "$work/logs-worker" "$fake/logs-worker"
out="$(live errors)"
assert_not_contains "$out" "errors api count=" "a service without errors beside one with errors has no count= line"
assert_eq 2 "$(grep -c '^errors worker count=1 ' <<<"$out")" "and the other service's errors are still counted"

# --- tenancy ---------------------------------------------------------------------------------------------------------------
cat > "$fake/journal-api" <<'EOF'
{"@t":"2026-12-28T01:00:00.123Z","@m":"Tenant isolation checks since start: Ayşe Yılmaz","WriteMode":"shadow","Rows":5,"Foreign":0,"Moved":0,"Registered":1,"ScopeMode":"shadow","Scoped":10,"Unscoped":7,"Failed":0,"Paths":2,"List":"UnscopedQuery A.B 4, UnscopedQuery (not named) 3, UnscopedQuery Ayşe Yılmaz 9, ForeignRow +90 532 123 45 67 1"}
{"@t":"2026-12-28T00:30:00Z","WriteMode":"Ayşe Yılmaz","Rows":"5321234567","Foreign":2,"Moved":0,"Registered":0,"ScopeMode":"enforce","Scoped":1,"Unscoped":0,"Failed":0,"List":"ForeignRow C.D 2, UnscopedQuery A.B 6"}
{"@t":"2026-12-28T01:10:00Z","@m":"Store directory: the store of connection x (Ayşe Yılmaz)","ConnectionId":"TY-998877665","Platform":"Ayşe Yılmaz"}
Ayşe Yılmaz +90 532 123 45 67 not json
EOF
: > "$fake/journal-worker"
: > "$fake/calls.log"
out="$(live tenancy --since 24h)"
assert_contains "$out" "tenancy api since 24h: read, first 2026-12-28T00:30, last 2026-12-28T01:00 (UTC)" "tenancy says which hours it saw"
assert_contains "$out" "tenancy api: WriteMode=shadow ScopeMode=enforce,shadow Rows=seen Foreign=seen Moved=none Registered=seen Scoped=seen Unscoped=seen Failed=none StoreClashes=seen" "whether each counter saw something in the window"
assert_contains "$out" "tenancy api path=UnscopedQuery A.B" "a counted path by its name"
assert_contains "$out" "tenancy api path=UnscopedQuery (not named)" "the ones without a name too"
assert_contains "$out" "tenancy worker since 24h: no line, first -, last - (UTC)" "a service without a line says so"
assert_not_contains "$out" "tenancy worker: " "and no counter is made up for it"
[[ "$out" =~ (seen|none|B|named\))[=\ ][0-9] ]] && got=number || got=clean
assert_eq "clean" "$got" "and never how many"
never_printed "$out" "tenancy never prints a message, a connection or what is not a method's name"
assert_contains "$(cat "$fake/calls.log")" "prod-logs journal api --since 24h --grep Tenant isolation checks since start|Store directory: --max 20000" "the read covers the releases before too"
status=0
out="$(live tenancy --since '1d; id')" || status=$?
assert_eq 2 "$status" "a window that is not a duration is refused here too"

# --- sql -------------------------------------------------------------------------------------------------------------------
cat > "$fake/sql-jobs-by-status" <<'EOF'
BEGIN
 pending | leased | retry_scheduled | blocked | manual_review | dead_24h | succeeded_24h
---------+--------+-----------------+---------+---------------+----------+---------------
       3 |      1 |               0 |       0 |             2 |        0 |          1450
(1 row)

ROLLBACK
EOF
: > "$fake/calls.log"
out="$(live sql jobs-by-status)"
assert_contains "$out" "sql jobs-by-status: pending=3" "a count query prints its columns and numbers"
assert_contains "$out" "sql jobs-by-status: succeeded_24h=1450" "every column"
assert_eq "prod-sql $repository_root/.github/live-checks/jobs-by-status.sql" "$(cat "$fake/calls.log")" "the checked-in file is what is run"
cat > "$fake/sql-open-issues" <<'EOF'
BEGIN
 open | acknowledged | resolved_24h
------+--------------+--------------
    2 | Ayşe Yılmaz  | +90 532 123 45 67
(1 row)

ROLLBACK
EOF
status=0
out="$(live sql open-issues)" || status=$?
assert_eq 1 "$status" "an answer with a value that is not a number is refused"
assert_contains "$out" "sql open-issues: refused: the answer is not a table of numbers (1 line(s) withheld)" "and only counted"
never_printed "$out" "sql never prints a row value"
printf 'ERROR:  permission denied for table customers Ayşe Yılmaz\n' > "$fake/sql-open-issues"
out="$(live sql open-issues)" || true
never_printed "$out" "nor an error text"
: > "$fake/calls.log"
for bad in "missing" "../../../etc/passwd" "SELECT * FROM customer.customers" "jobs-by-status.sql" "Jobs-By-Status" "jobs-by-status;drop" ""; do
  status=0
  out="$(live sql "$bad")" || status=$?
  assert_eq 2 "$status" "only a checked-in query runs: '$bad' is refused"
done
assert_eq "" "$(cat "$fake/calls.log")" "nothing refused reaches the server"

# --- a failed read ---------------------------------------------------------------------------------------------------------
echo 255 > "$fake/exit"
status=0
out="$(live status)" || status=$?
rm -f "$fake/exit"
assert_eq 1 "$status" "a failed read fails the check"
assert_eq "live check failed: the read-only request exited with 255 (other)" "$out" "and prints its exit status and an error class only, never ssh's error text"

# --- ssh's error classes and a runner that never reaches the server ----------------------------------------------------------
# 21 Dec 2026: a Ship run's Live step failed all 30 tries with exit 255 while the release was live; some GitHub runners never
# get a TCP answer from the host's port 22. The error is printed as a class, its text never (it may name the host or a user).
cat > "$work/prod-logs-ssh" <<'EOF2'
#!/usr/bin/env bash
echo "prod-logs $*" >> "$FAKE_LIVE/calls.log"
# answer-first: the first call answers with the images, every later one fails as ssh does.
if [[ -f "$FAKE_LIVE/answer-first" ]]; then rm -f "$FAKE_LIVE/answer-first"; cat "$FAKE_LIVE/images"; exit 0; fi
printf '%s\n' "$(cat "$FAKE_LIVE/ssh-error")" "Ayşe Yılmaz ravencia-ro@203.0.113.9" >&2
exit 255
EOF2
ssh_live() { LIVE_CHECK_PROD_LOGS="$work/prod-logs-ssh" live "$@"; }
while IFS='|' read -r text class; do
  printf '%s\n' "$text" > "$fake/ssh-error"
  status=0
  out="$(ssh_live status)" || status=$?
  assert_eq "live check failed: the read-only request exited with 255 ($class)" "$out" "ssh error class: $class"
  never_printed "$out" "($class: the text is not printed)"
  [[ "$out" != *203.0.113.9* ]] || fail "($class: the address is not printed)"
done <<'CLASSES'
Host key verification failed.|host key verification failed
@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @|host key verification failed
ravencia-ro@203.0.113.9: Permission denied (publickey).|permission denied (publickey)
ssh: connect to host 203.0.113.9 port 22: Connection timed out|connection timed out
Connection timed out during banner exchange|connection timed out
ssh: connect to host 203.0.113.9 port 22: Connection refused|connection refused
ssh: connect to host 203.0.113.9 port 22: No route to host|no route to host
ssh: Could not resolve hostname example.invalid: Name or service not known|could not resolve
Load key "/home/runner/work/_temp/ravencia_ro": error in libcrypto|other
CLASSES

# A runner whose path is dead: after 4 failed reads of the same class the wait stops instead of running out its 30 tries.
printf '%s\n' "marketplacehub-edge:manual-aaaaaaaaaaaa" "marketplacehub-app:manual-aaaaaaaaaaaa" "marketplacehub-app:manual-aaaaaaaaaaaa" > "$fake/images"
echo "ssh: connect to host 203.0.113.9 port 22: Connection timed out" > "$fake/ssh-error"
: > "$fake/calls.log"
status=0
out="$(ssh_live images --expect "$new" --tries 30)" || status=$?
assert_eq 1 "$status" "no read answered and Deploy not verified: not live"
assert_contains "$out" "live check: 4 reads in a row failed (connection timed out); this runner does not reach the server, the wait stops" "the wait stops after 4 reads that never connected"
assert_contains "$out" "not live yet: no answer (read-only check unreachable: connection timed out)" "and says why it is not called live"
assert_eq 4 "$(grep -c '^prod-logs images$' "$fake/calls.log")" "(4 tries, not 30)"
# With --deploy-verified (the Ship workflow's Deploy run succeeded) the same runner ends live, with the reason.
: > "$fake/calls.log"
status=0
out="$(ssh_live images --expect "$new" --tries 30 --deploy-verified)" || status=$?
assert_eq 0 "$status" "Deploy verified and the read-only check unreachable: live"
assert_contains "$out" "live (deploy verified; read-only check unreachable: connection timed out)" "with the deploy-verified live line"
never_printed "$out" "the unreachable wait prints no error text"
# A read that answered and showed another release outweighs the deploy: not live, whatever later reads say.
printf '%s\n' "marketplacehub-edge:manual-cccccccccccc" "marketplacehub-app:manual-cccccccccccc" "marketplacehub-app:manual-cccccccccccc" > "$fake/images"
touch "$fake/answer-first"
status=0
out="$(ssh_live images --expect "$new" --tries 30 --deploy-verified)" || status=$?
assert_eq 1 "$status" "a read that showed another release is not overruled by the deploy"
assert_contains "$out" "not live yet: marketplacehub-edge:manual-cccccccccccc" "it ends not live, naming the release it read"
assert_not_contains "$out" "deploy verified" "(no deploy-verified line then)"
# An unclassified error does not stop the wait early (it may be passing), it only runs out the tries.
echo "something else" > "$fake/ssh-error"
: > "$fake/calls.log"
status=0
out="$(ssh_live images --expect "$new" --tries 6 --deploy-verified)" || status=$?
assert_eq 6 "$(grep -c '^prod-logs images$' "$fake/calls.log")" "an error of class other does not stop the wait early"
assert_contains "$out" "live (deploy verified; read-only check unreachable: other)" "and ends deploy-verified when no read answered"

# --- the allow-list --------------------------------------------------------------------------------------------------------
# Read as text (no YAML library on the runner): the dispatch's choice lists, the action's case labels and the run: blocks.
allow="$(python3 - "$repository_root" <<'PY'
import os, re, sys
root = sys.argv[1]
def text(path):
    with open(os.path.join(root, path), encoding="utf-8") as f:
        return f.read()
def options(doc, name):
    m = re.search(r"^      " + name + r":\n(?:        .*\n)*?        options: \[([^\]]*)\]", doc, re.M)
    return " ".join(sorted(o.strip() for o in m.group(1).split(","))) if m else "(none)"
def run_blocks(doc):
    lines, out, i = doc.splitlines(), [], 0
    while i < len(lines):
        m = re.match(r"^(\s*)(?:- )?run:\s*(.*)$", lines[i])
        i += 1
        if not m:
            continue
        if m.group(2) not in ("|", ">", "|-", ">-"):
            out.append(m.group(2))
            continue
        while i < len(lines) and (not lines[i].strip() or len(lines[i]) - len(lines[i].lstrip()) > len(m.group(1))):
            out.append(lines[i])
            i += 1
    return out
workflow = text(".github/workflows/live-check.yml")
print("presets", options(workflow, "preset"))
print("queries", options(workflow, "query"))
print("action", " ".join(sorted(re.findall(r"^\s+([a-z]+)\)", text(".github/actions/live-check/action.yml"), re.M))))
# Neither the Ship nor the Live check workflow runs prod-logs, prod-sql or ssh itself: only live-check.sh reads the server.
direct = [os.path.basename(path)
          for path in (".github/workflows/ship.yml", ".github/workflows/live-check.yml", ".github/actions/live-check/action.yml")
          for line in run_blocks(text(path)) if re.search(r"prod-(logs|sql)|ravencia-ro|(^|[\s;&|(])ssh\s", line)]
print("direct", " ".join(direct))
print("runs", sum(len(run_blocks(text(p))) > 0 for p in (".github/workflows/ship.yml", ".github/actions/live-check/action.yml")))
PY
)"
# shellcheck disable=SC2016 # a sed pattern, not an expansion
script_verbs="$(sed -n '/^if \[\[ "${BASH_SOURCE\[0\]}" == "$0" \]\]; then/,/^fi/p' "$check" | grep -oE '^ +[a-z]+\)' | tr -d ' )' | sort | tr '\n' ' ')"
files="$(find "$repository_root/.github/live-checks" -name '*.sql' -printf '%f\n' | sed 's/\.sql$//' | sort | tr '\n' ' ')"
assert_eq "presets errors images sql status tenancy" "$(grep '^presets' <<<"$allow")" "live-check.yml offers the five presets"
assert_eq "action errors images sql status tenancy" "$(grep '^action' <<<"$allow")" "the composite action runs the same five"
assert_eq "errors images sql status tenancy " "$script_verbs" "and live-check.sh has no other"
assert_eq "queries ${files% }" "$(grep '^queries' <<<"$allow")" "the dispatch offers exactly the checked-in queries"
assert_eq "direct " "$(grep '^direct' <<<"$allow")" "no workflow step reads the server but through live-check.sh"
assert_eq "runs 2" "$(grep '^runs' <<<"$allow")" "(the run: blocks were found)"

# Every checked-in query only counts: comments are whole lines, one SELECT of count(*) columns, nothing that writes or reads
# a value out.
for file in "$repository_root"/.github/live-checks/*.sql; do
  name="${file##*/}"
  body="$(grep -v '^--' "$file")"
  problems=""
  [[ "$(cat "$file")" != *"/*"* ]] || problems+=" block-comment"
  grep -qE '\S\s*--' "$file" && problems+=" trailing-comment"
  [[ "$(head -1 <<<"$body")" == SELECT ]] || problems+=" not-a-select"
  [[ "$(grep -o ';' <<<"$body" | wc -l)" == 1 && "$body" =~ \;[[:space:]]*$ ]] || problems+=" not-one-statement"
  grep -qiE '\b(insert|update|delete|merge|alter|drop|create|grant|revoke|truncate|copy|call|do|set|lock|pg_[a-z_]+|dblink|lo_[a-z]+|current_setting|string_agg|array_agg|json[a-z_]*)\b' <<<"$body" \
    && problems+=" forbidden-word"
  columns="$(sed -n '2,/^FROM /p' <<<"$body" | sed '$d')"
  while IFS= read -r line; do
    [[ "$line" =~ ^\ +count\(\*\)(\ FILTER\ \(WHERE\ .*\))?\ AS\ [a-z_][a-z0-9_]*,?$ ]] || problems+=" column:[$line]"
  done <<<"$columns"
  [[ "$name" =~ ^[a-z0-9][a-z0-9-]{0,63}\.sql$ ]] || problems+=" bad-name"
  assert_eq "" "$problems" "$name only counts"
done

finish "live check"
