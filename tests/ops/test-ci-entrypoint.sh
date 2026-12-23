#!/usr/bin/env bash
# Decisions of deploy/scripts/ci-entrypoint.sh (the deploy key's forced command),
# run against throwaway git repositories: a bare "origin" and a checkout whose
# deploy/scripts/fast-deploy.sh is a stub that records the deploy like the real
# one (.last-success) and exits with $STUB_EXIT.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
entrypoint="$repository_root/deploy/scripts/ci-entrypoint.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export HOME="$work/home"
mkdir -p -- "$HOME"
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1
origin="$work/origin.git"
checkout="$work/checkout"
author="$work/author"
state="$HOME/deploy-logs"

git init --quiet --bare --initial-branch=main "$origin"
git init --quiet --initial-branch=main "$author"
mkdir -p -- "$author/deploy/scripts"
cat > "$author/deploy/scripts/fast-deploy.sh" <<'STUB'
#!/usr/bin/env bash
set -Eeuo pipefail
echo "stub deploy of $DEPLOY_REVISION"
if [[ -n "${STUB_LOG:-}" ]]; then cat -- "$STUB_LOG"; fi
if [[ "${STUB_EXIT:-0}" == 0 ]]; then
  printf '%s\n' "$DEPLOY_REVISION" > "$HOME/deploy-logs/.last-success"
fi
exit "${STUB_EXIT:-0}"
STUB
commit() {
  printf '%s\n' "$1" > "$author/version.txt"
  git -C "$author" add --all
  git -C "$author" commit --quiet -m "$1"
  git -C "$author" rev-parse HEAD
}
push() { git -C "$author" push --quiet "$origin" main; }

rev_a="$(commit a)"
push
git clone --quiet "$origin" "$checkout"
rev_b="$(commit b)"
push

# Runs the entrypoint as sshd would; prints its output and "exit=<code>".
deploy() {
  local request="$1" status=0 output
  output="$(SSH_ORIGINAL_COMMAND="$request" RAVENCIA_REPOSITORY_ROOT="$checkout" \
    bash "$entrypoint" 2>&1)" || status=$?
  printf '%s\nexit=%s\n' "$output" "$status"
}

echo "ci-entrypoint decisions"

result="$(deploy "not-a-sha")"
assert_contains "$result" "exit=2" "rejects a request that is not a 40-character SHA"

result="$(deploy "$rev_b")"
assert_contains "$result" "stub deploy of $rev_b" "deploys a newer validated revision"
assert_contains "$result" "exit=0" "a successful deploy exits 0"
assert_eq "$rev_b" "$(git -C "$checkout" rev-parse HEAD)" "fast-forwards the checkout to the revision"
assert_eq "$rev_b" "$(head -c 40 "$state/.last-success")" "records the verified revision"

result="$(deploy "$rev_a")"
assert_contains "$result" "already live" "skips a revision the last verified deploy contains"
assert_not_contains "$result" "stub deploy" "does not redeploy a live revision"

result="$(deploy "$rev_b redeploy")"
assert_contains "$result" "stub deploy of $rev_b" "redeploys a live revision on request"

printf '%s\n' "$rev_b" > "$state/.hold"
result="$(deploy "$rev_b redeploy")"
assert_contains "$result" "is held after a rollback" "refuses a revision held after a rollback"
assert_contains "$result" "exit=0" "a held revision exits 0"

rev_c="$(commit c)"
push
result="$(deploy "$rev_c")"
assert_contains "$result" "stub deploy of $rev_c" "deploys a commit newer than the hold"
assert_contains "$result" "Rollback hold on ${rev_b:0:12} lifted" "a verified newer deploy lifts the hold"
if [[ -e "$state/.hold" ]]; then fail "removes the hold file"; else pass "removes the hold file"; fi

# HEAD is c but the last verified deploy is only a: b is older than HEAD and not live.
printf '%s\n' "$rev_a" > "$state/.last-success"
result="$(deploy "$rev_b")"
assert_contains "$result" "exit=1" "refuses an older revision when the newer deploy did not finish verified"
assert_contains "$result" "rollback.sh" "points to rollback.sh"

rev_d="$(commit d)"
push
result="$(STUB_EXIT=3 deploy "$rev_d")"
assert_contains "$result" "exit=3" "passes on a failed deploy's exit code"
assert_eq "$rev_a" "$(head -c 40 "$state/.last-success")" "a failed deploy does not move .last-success"

# The streamed copy (public Actions log) shows no row data; the log file on the server keeps it.
cat > "$work/rehearsal.log" <<'LOG'
::warning::Migration rehearsal: a warning line
pg_restore: error: COPY failed for table "orders": ERROR:  invalid input syntax for type integer: "Secret-One"
DETAIL:  Key ("Email")=(secret-two@example.invalid) already exists.
CONTEXT:  COPY orders, line 5, column Total: "secret-three"
ERROR:  value "secret-four" is out of range for type integer
2026-12-23 10:00:00 UTC [1] STATEMENT:  update x set y = 'secret-five'
Npgsql.PostgresException (0x80004005): 22P02: invalid input syntax for type uuid: "secret-six"
    Detail: secret-seven
    Where: secret-eight
ERROR:  relation "catalog.missing" does not exist
Migration rehearsal failed against the restored copy
LOG
rev_e="$(commit e)"
push
result="$(STUB_EXIT=4 STUB_LOG="$work/rehearsal.log" deploy "$rev_e")"
assert_not_contains "${result,,}" "secret-" "the streamed log shows no row value"
assert_contains "$result" 'COPY failed for table "orders": ERROR:  invalid input syntax for type integer: "[masked]"' "but the error and its table"
assert_contains "$result" 'relation "catalog.missing" does not exist' "and object names"
assert_contains "$result" "::warning::Migration rehearsal: a warning line" "and warnings"
assert_contains "$result" "Migration rehearsal failed against the restored copy" "up to the last line"
assert_contains "$result" "exit=4" "with the deploy's exit code"
# Values with line breaks: every line of them is masked, up to the next line that is a log line of its own.
multiline_log="$work/multiline.log"
{
  printf '%s\n' 'ERROR:  new row violates check constraint "ck_total"' 'DETAIL:  Failing row contains (1, Secret-Street 5' \
    'Secret-District' '' '  secret-city, 34000).' 'HINT:  a hint line'
  printf '%s\n' '2026-12-23 10:00:00.123 UTC [77] STATEMENT:  UPDATE x' "$(printf '\tSET y = %ssecret-tab%s' "'" "'")" ' WHERE z = 1' \
    '2026-12-23 10:00:01.456 UTC [77] LOG:  a server line'
  printf '%s\n' 'pg_restore: error: COPY failed for table "notes": ERROR:  invalid input syntax for type json: "secret-a' 'secret-b"' \
    'CONTEXT:  COPY notes, line 2, column Body: "secret-c' 'secret-d"' 'Restore drill: a script line'
  printf '%s\n' 'Npgsql.PostgresException (0x80004005): 23514: a constraint' '  Exception data:' '    Severity: ERROR' \
    '    MessageText: invalid input syntax for type uuid: "secret-e"' '    Detail: Failing row contains (secret-f' 'secret-g)' \
    '    TableName: orders' '    Where: secret-h' '  secret-i' '   at Npgsql.Internal.Read(Int32 x)' 'Migration rehearsal failed: the last line'
} > "$multiline_log"
rev_f="$(commit f)"
push
result="$(STUB_EXIT=4 STUB_LOG="$multiline_log" deploy "$rev_f")"
assert_not_contains "${result,,}" "secret-" "no line of a value with line breaks is shown"
assert_not_contains "$result" "WHERE z = 1" "nor the rest of a statement"
for line in 'violates check constraint "ck_total"' "HINT:  a hint line" "LOG:  a server line" "Restore drill: a script line" "TableName: orders" \
  "at Npgsql.Internal.Read(Int32 x)" "Migration rehearsal failed: the last line"; do
  assert_contains "$result" "$line" "the next log line is shown again: $line"
done
assert_eq "8" "$(cat "$state"/deploy-*"${rev_e:0:12}".log | grep -ci "secret-")" "the log file on the server keeps the full text"

# Failure alerts (audit QA-003/OPS-008): "alert <kind> <sha> <run id>", sent through a stub of send-alert.sh.
echo "ci-entrypoint failure alerts"
sent="$work/sent"
cat > "$work/send-alert-stub.sh" <<'STUB'
#!/usr/bin/env bash
printf '%s\n----\n' "$1" >> "$SENT_FILE"
[[ -z "${STUB_ALERT_OUTPUT:-}" ]] || echo "$STUB_ALERT_OUTPUT" >&2
exit "${STUB_ALERT_EXIT:-0}"
STUB
chmod +x "$work/send-alert-stub.sh"
alert() {
  local status=0 output
  output="$(SSH_ORIGINAL_COMMAND="$1" RAVENCIA_REPOSITORY_ROOT="$checkout" RAVENCIA_SEND_ALERT="$work/send-alert-stub.sh" \
    SENT_FILE="$sent" bash "$entrypoint" 2>&1)" || status=$?
  printf '%s\nexit=%s\n' "$output" "$status"
}
sent_count() { if [[ -f "$sent" ]]; then grep -c '^----$' "$sent"; else echo 0; fi; }
sha="0123456789abcdef0123456789abcdef01234567"
head_before="$(git -C "$checkout" rev-parse HEAD)"
logs_before="$(find "$state" -name 'deploy-*.log' | wc -l)"

for kind in deploy-failed verify-failed test; do
  result="$(alert "alert $kind $sha 4242")"
  assert_contains "$result" "exit=0" "accepts the kind $kind"
  assert_contains "$result" "Alert $kind for ${sha:0:12} sent" "reports $kind as sent with a fixed line"
done
assert_eq "3" "$(sent_count)" "one mail per accepted kind"
body="$(cat "$sent")"
assert_contains "$body" "Yayın BAŞARISIZ: ${sha:0:12}" "deploy-failed uses its fixed subject line"
assert_contains "$body" "Yayın doğrulaması BAŞARISIZ: ${sha:0:12}" "verify-failed uses its fixed subject line"
assert_contains "$body" "TEST: yayın alarmı denemesi" "the test kind is clearly marked as a test"
assert_contains "$body" "https://github.com/emrekks/RavenciaEntegrasyon/actions/runs/4242" "the mail carries the run URL"
assert_contains "$body" "Commit: $sha" "the mail carries the full SHA"
assert_eq "$head_before" "$(git -C "$checkout" rev-parse HEAD)" "an alert does not touch the checkout"
assert_eq "$logs_before" "$(find "$state" -name 'deploy-*.log' | wc -l)" "an alert does not start a deploy"

result="$(alert "alert deploy-failed $sha 4243")"
assert_contains "$result" "already sent; not sent again" "debounce: a second alert of the same kind and SHA is not sent"
assert_contains "$result" "exit=0" "a debounced alert exits 0"
assert_eq "3" "$(sent_count)" "debounce: no extra mail"
other_sha="fedcba9876543210fedcba9876543210fedcba98"
result="$(alert "alert deploy-failed $other_sha 4244")"
assert_eq "4" "$(sent_count)" "another SHA is alerted again"

before="$(sent_count)"
for bad in \
  "alert deploy-failed ${sha:0:39} 1" \
  "alert deploy-failed ${sha^^} 1" \
  "alert deploy-failed $sha 1 extra" \
  "alert deploy-failed $sha" \
  "alert unknown-kind $sha 1" \
  "alert deploy-failed $sha 0" \
  "alert deploy-failed $sha 123456789012345678901" \
  "alert deploy-failed $sha 1;id" \
  "alert deploy-failed $sha \$(id)" \
  "alert deploy-failed $sha 1 && touch $work/pwned" \
  "alert  deploy-failed $sha 1" \
  "alert deploy-failed $sha 1
id" \
  "alert test $sha 12x" \
  "alertdeploy-failed $sha 1" \
  "alert"; do
  result="$(alert "$bad")"
  assert_contains "$result" "exit=2" "rejects: ${bad//$'\n'/\\n}"
done
assert_eq "$before" "$(sent_count)" "no rejected request sends anything"
if [[ -e "$work/pwned" ]]; then fail "an injection attempt runs nothing"; else pass "an injection attempt runs nothing"; fi

# A failed or unconfigured channel: a fixed line, nothing from send-alert.sh's output, no debounce marker.
secret_line="recipient@example.invalid smtp detail"
result="$(STUB_ALERT_EXIT=1 STUB_ALERT_OUTPUT="$secret_line" alert "alert verify-failed $other_sha 5")"
assert_contains "$result" "exit=1" "a failed delivery exits 1"
assert_contains "$result" "could not be delivered" "a failed delivery says so"
assert_not_contains "$result" "recipient@example.invalid" "the output never shows send-alert.sh's own text (recipients, settings)"
assert_contains "$(cat "$state/alerts.log")" "$secret_line" "send-alert.sh's output goes to the server-side log only"
result="$(alert "alert verify-failed $other_sha 6")"
assert_contains "$result" "sent through" "a failed delivery leaves no debounce marker, so the next try sends"
result="$(STUB_ALERT_OUTPUT="No alert channel is configured (x); alert not sent: y" alert "alert test $other_sha 7")"
assert_contains "$result" "exit=1" "no configured channel exits 1"
assert_contains "$result" "No alarm channel is configured on the server" "no configured channel says so"

finish "ci-entrypoint decisions"
