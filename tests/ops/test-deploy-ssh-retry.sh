#!/usr/bin/env bash
# The "Deploy to server" step of .github/workflows/deploy.yml, which exists in three jobs (deploy, deploy-retry-1, deploy-retry-2):
# an SSH connection that never reached the server (TCP timeout or refusal, no banner, DNS) is tried once in round 1 and up to 3 times with
# growing waits (20 and 40 s) in the later rounds; any other failure, a session that dropped after login included, is NOT repeated (the server's
# deploy may be running, so it must not run twice). When a round never connected, the step ends green with unreachable=true and
# the next job tries again on a NEW runner (waiting on the same runner does not help when its path to the host is down); the
# last job turns that into a failure in its own step "SSH never connected", which ship.sh reads from the run's step list. The
# step's own script is cut out of the workflow and run against a fake ssh and sleep: nothing reaches a server.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
workflow="$repository_root/.github/workflows/deploy.yml"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/home"

echo "deploy ssh retry"

# The n-th "Deploy to server" step: its script (the lines under `run: |`, dedented) to $work/deploy-step-<n>.sh.
extract_step() {
  awk -v nth="$1" -v script_file="$work/deploy-step-$1.sh" '
    function indent(line) { match(line, /^ */); return RLENGTH }
    /^      - name: Deploy to server[ \t]*$/ { seen++; in_step = (seen == nth); in_run = 0; next }
    in_step && !in_run && /^        run: \|[ \t]*$/ { in_run = 1; next }
    in_run {
      if ($0 ~ /^[ \t]*$/) { print "" > script_file; next }
      if (indent($0) <= 8) exit
      print substr($0, 11) > script_file
    }
  ' "$workflow"
}
for n in 1 2 3; do extract_step "$n"; done
if [[ -s "$work/deploy-step-1.sh" ]]; then pass "the deploy step's script was found in the workflow"; else fail "the deploy step's script was found in the workflow"; fi
for n in 2 3; do
  if cmp -s "$work/deploy-step-1.sh" "$work/deploy-step-$n.sh"; then pass "round $n runs the same script as round 1"; else fail "round $n runs the same script as round 1"; fi
done

# The last job fails the run in a step of its own, named so that ship.sh can read it from `gh run view --json jobs` (names are not
# masked there; the log text is, and it prints each step's script source). It exists once, runs only after an unreachable round, and
# its name holds no secret's value (the server user "deploy", the host, "ubuntu").
step_header="$(grep -c '^      - name: SSH never connected$' "$workflow" || true)"
assert_eq "1" "$step_header" "the step 'SSH never connected' exists once, in the last job"
last_job="$(awk '/^  deploy-retry-2:/ { on = 1 } /^  notify-failure:/ { on = 0 } on' "$workflow")"
assert_contains "$last_job" "      - name: SSH never connected
        if: steps.ssh.outputs.unreachable == 'true'" "it runs only when the last round never connected"
assert_contains "$last_job" "          exit 1" "and fails"
assert_not_contains "$last_job" "unreachable == 'false'" "and is not weakened by another condition"
step_name="SSH never connected"
case "$step_name" in *deploy*|*ubuntu*|*[0-9].[0-9]*) fail "the step name holds no secret value" ;; *) pass "the step name holds no secret value" ;; esac

# How the rounds are chained in the workflow: each later round runs only when the one before it ended with unreachable=true.
workflow_text="$(cat "$workflow")"
assert_contains "$workflow_text" "if: needs.deploy.outputs.unreachable == 'true'" "round 2 starts only when round 1 never reached the server"
assert_contains "$workflow_text" "if: needs.deploy-retry-1.outputs.unreachable == 'true'" "round 3 starts only when round 2 never reached the server"
assert_contains "$workflow_text" "unreachable: \${{ steps.ssh.outputs.unreachable }}" "a round hands its result to the next job as an output"
assert_not_contains "$workflow_text" "strategy:" "no matrix or strategy: the rounds are explicit jobs"
assert_not_contains "$workflow_text" "actions: write" "the workflow does not widen its permissions to rerun itself"
assert_contains "$workflow_text" "group: production-deploy" "the concurrency group is kept"

# The request of every round: the resolved sha plus one suffix rule. Never a job or step output holding "redeploy": GitHub drops
# an output that contains a secret's value (the server user "deploy"), and the retry round then sent an empty request.
# shellcheck disable=SC2016 # the literal expressions of the workflow
{
  assert_eq "  REQUEST_SUFFIX: \${{ github.event_name == 'workflow_dispatch' && inputs.redeploy && ' redeploy' || '' }}" \
    "$(grep -E '^ *REQUEST_SUFFIX:' "$workflow")" "the redeploy rule is written once, for the whole workflow"
  assert_eq '          REQUEST: ${{ steps.revision.outputs.sha }}${{ env.REQUEST_SUFFIX }}
          REQUEST: ${{ needs.deploy.outputs.sha }}${{ env.REQUEST_SUFFIX }}
          REQUEST: ${{ needs.deploy.outputs.sha }}${{ env.REQUEST_SUFFIX }}' "$(grep -E '^ *REQUEST:' "$workflow")" \
    "all three rounds build the request from the sha and that rule"
}
assert_not_contains "$workflow_text" "outputs.request" "no round reads the request from an output"
assert_not_contains "$workflow_text" 'echo "request=' "and none is written"

# A fake ssh: attempt N plays line N of $STUB_PLAN ("<exit status>|<text on stderr>"); the last line repeats.
cat > "$work/bin/ssh" <<'STUB'
#!/usr/bin/env bash
count_file="$STUB_DIR/count"
count=$(( $(cat "$count_file" 2>/dev/null || echo 0) + 1 ))
printf '%s' "$count" > "$count_file"
line="$(sed -n "${count}p" "$STUB_PLAN")"
[[ -n "$line" ]] || line="$(tail -n 1 "$STUB_PLAN")"
status="${line%%|*}"
text="${line#*|}"
# An attempt that got past the connection (the server's forced command was reached) is a real delivery.
if [[ "$status" == 0 || "$text" != *"ssh: connect to host"* && "$text" != *"Could not resolve hostname"* && "$text" != *"banner exchange"* && "$text" != kex_exchange_identification:* ]]; then
  printf 'x\n' >> "$STUB_DIR/deliveries"
fi
[[ -z "$text" ]] || printf '%s\n' "$text" >&2
exit "$status"
STUB
cat > "$work/bin/sleep" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$1" >> "$STUB_DIR/sleeps"
STUB
# The step makes ~/.ssh with `install -m 700 -d`; Git Bash on Windows cannot chmod there, and the mode is no part of this test.
cat > "$work/bin/install" <<'STUB'
#!/usr/bin/env bash
mkdir -p "${@: -1}"
STUB
chmod +x "$work/bin/ssh" "$work/bin/sleep" "$work/bin/install"

round_attempts="$(sed -n 's/^ *DEPLOY_ATTEMPTS: "\([0-9]*\)"$/\1/p' "$workflow")"
round_timeouts="$(sed -n 's/^ *DEPLOY_CONNECT_TIMEOUT: "\([0-9]*\)"$/\1/p' "$workflow")"
connect_timeouts="$(tr '\n' ' ' <<<"$round_timeouts")"
connect_timeouts="${connect_timeouts% }"
# Runs round $1 of the step; sets status, output and the step's outputs (unreachable). The fake ssh's counters keep counting.
run_round() {
  local round="$1"
  : > "$work/github-output"
  status=0
  # The step's own env values for this round.
  local attempts timeout
  attempts="$(sed -n "${round}p" <<<"$round_attempts")" timeout="$(sed -n "${round}p" <<<"$round_timeouts")"
  output="$(HOME="$work/home" PATH="$work/bin:$PATH" STUB_DIR="$work" STUB_PLAN="$work/plan" GITHUB_OUTPUT="$work/github-output" \
    DEPLOY_USER=deploy DEPLOY_HOST=203.0.113.9 DEPLOY_SSH_KEY="not a real key" DEPLOY_KNOWN_HOSTS="203.0.113.9 ssh-ed25519 AAAA" \
    REQUEST="${request-0123456789abcdef0123456789abcdef01234567}" DEPLOY_ROUND="$round" DEPLOY_ATTEMPTS="$attempts" DEPLOY_CONNECT_TIMEOUT="$timeout" \
    bash "$work/deploy-step-$round.sh" 2>&1)" || status=$?
  unreachable="no"
  if grep -q '^unreachable=true$' "$work/github-output"; then unreachable="yes"; fi
}

# Reads the fake ssh's counters: calls, deliveries and waits (the waits joined with spaces).
collect() {
  calls="$(cat "$work/count" 2>/dev/null || echo 0)"
  deliveries=0
  if [[ -f "$work/deliveries" ]]; then deliveries="$(wc -l < "$work/deliveries" | tr -d ' ')"; fi
  waits=""
  if [[ -f "$work/sleeps" ]]; then waits="$(tr '\n' ' ' < "$work/sleeps")"; fi
  waits="${waits% }"
}
new_plan() { rm -f "$work/count" "$work/sleeps" "$work/deliveries"; printf '%s\n' "$@" > "$work/plan"; }
run_step() { new_plan "$@"; run_round "${ROUND:-1}"; collect; }

# The chain the workflow builds: round n+1 runs only when round n ended green with unreachable=true. Sets rounds_run too.
run_chain() {
  new_plan "$@"
  rounds_run=0
  local round
  for round in 1 2 3; do
    run_round "$round"
    rounds_run=$round
    if [[ "$status" != 0 || "$unreachable" != yes ]]; then break; fi
    # The last job's step "SSH never connected" fails the run when even the last round never connected.
    if (( round == 3 )); then status=1; fi
  done
  collect
}

timeout_line='255|ssh: connect to host 203.0.113.9 port 22: Connection timed out'

echo "-- the first round tries once and hands over instead of failing or waiting"
run_step "$timeout_line"
assert_eq "0 yes 1 0" "$status $unreachable $calls $deliveries" "one attempt, green, unreachable=true, nothing delivered"
assert_eq "" "$waits" "without a wait: a fresh runner is the better second attempt"
assert_eq "10 20 20" "$connect_timeouts" "round 1 gives the connection 10 s, the later rounds 20 s"
assert_contains "$output" "never reached the server in 1 attempts; nothing ran on the server" "the hand-over is announced"

echo "-- a later round"
ROUND=2
run_step "$timeout_line"
assert_eq "0" "$status" "a round that never reaches the server ends green"
assert_eq "yes" "$unreachable" "and says so in its output unreachable=true"
assert_eq "3" "$calls" "a connection that never reaches the server is tried 3 times in a round"
assert_eq "20 40" "$waits" "with waits of 20 and 40 s"
assert_eq "0" "$deliveries" "and nothing reached the server"
assert_contains "$output" "SSH connection attempt 2 did not reach the server; trying again in 40 s" "each wait is announced"
assert_contains "$output" "never reached the server in 3 attempts; nothing ran on the server" "the hand-over is announced"

run_step "$timeout_line" "$timeout_line" "0|"
assert_eq "0" "$status" "the deploy goes through when a later attempt connects"
assert_eq "no" "$unreachable" "without a hand-over"
assert_eq "3" "$calls" "and stops trying once it did"
assert_eq "20 40" "$waits" "after two waits"
assert_eq "1" "$deliveries" "and delivers once"

for text in 'ssh: connect to host 203.0.113.9 port 22: Connection refused' \
            'ssh: connect to host 203.0.113.9 port 22: No route to host' \
            'ssh: Could not resolve hostname deploy.example: Name or service not known' \
            'Connection timed out during banner exchange' \
            'kex_exchange_identification: read: Connection reset by peer'; do
  run_step "255|$text" "0|"
  assert_eq "2" "$calls" "retried: ${text:0:48}"
done

echo "-- the request is checked before the server is contacted"
sha40=0123456789abcdef0123456789abcdef01234567
for request in "" " redeploy" "$sha40 other"; do
  for ROUND in 1 2 3; do
    run_step "0|"
    assert_eq "1 0 no" "$status $calls $unreachable" "round $ROUND, request '$request': fails without ssh and is not handed over"
  done
done
assert_contains "$output" "::error::No valid deploy request; the server was not contacted." "and says why"
request="$sha40 redeploy"
ROUND=2 run_step "0|"
assert_eq "0 1" "$status $deliveries" "a redeploy request goes through in a retry round"
unset request
ROUND=2

echo "-- the last round ends like the others; its job fails in the next step"
ROUND=3 run_step "$timeout_line"
assert_eq "0" "$status" "the script of the last round also ends green when the server never answers"
assert_eq "yes" "$unreachable" "with unreachable=true, which the step 'SSH never connected' turns into the failure"
assert_eq "3" "$calls" "after 3 attempts"
assert_eq "0" "$deliveries" "nothing reached the server"

echo "-- nothing but a connection that never reached the server is repeated or handed over"
run_step "1|remote deploy failed"
assert_eq "1" "$status" "a failure of the server's deploy is its exit status"
assert_eq "1" "$calls" "and is not repeated"
assert_eq "" "$waits" "without a wait"
assert_eq "no" "$unreachable" "and is not handed over"
assert_not_contains "$output" "never reached the server in" "and says nothing of an unreachable server"

run_step "255|client_loop: send disconnect: Broken pipe"
assert_eq "255" "$status" "a session dropped after login keeps its status"
assert_eq "1" "$calls" "and is not repeated: the deploy may be running on the server"
assert_eq "no" "$unreachable" "nor handed over"

run_step "255|Connection to 203.0.113.9 closed by remote host."
assert_eq "1" "$calls" "a session closed by the server is not repeated"
assert_eq "no" "$unreachable" "nor handed over"

run_step "$timeout_line" "255|client_loop: send disconnect: Broken pipe"
assert_eq "255" "$status" "a drop after a retried connection fails the step"
assert_eq "2" "$calls" "and no third attempt follows it"
assert_eq "20" "$waits" "only the wait before the second attempt happened"
assert_eq "no" "$unreachable" "and it is not handed over to a new runner"

run_step "255|Permission denied (publickey)."
assert_eq "1" "$calls" "a refused key is not repeated"
assert_eq "no" "$unreachable" "nor handed over"

# A drop after login in the last attempt of a round, after earlier timeouts, must not become a hand-over either.
run_step "$timeout_line" "$timeout_line" "255|Connection to 203.0.113.9 closed by remote host."
assert_eq "255" "$status" "a drop in the last attempt fails the round"
assert_eq "no" "$unreachable" "and is not handed over: the deploy may be running"

unset ROUND
echo "-- the three rounds together: the request is delivered at most once"
run_chain "$timeout_line"
assert_eq "3" "$rounds_run" "a host that never answers uses all three rounds, each on its own runner"
assert_eq "1" "$status" "and fails the run"
assert_eq "7" "$calls" "after 7 attempts in all"
assert_eq "0" "$deliveries" "none of which reached the server"
assert_contains "$output" "never reached the server in 3 attempts" "the last round says so"

# Round 1 times out, round 2 connects: one delivery, no round 3.
run_chain "$timeout_line" "0|"
assert_eq "2" "$rounds_run" "a fresh runner that connects ends the chain"
assert_eq "0" "$status" "green"
assert_eq "1" "$deliveries" "with exactly one delivery"

# Round 1 times out, round 2 reaches the server but the session drops: no round 3.
run_chain "$timeout_line" "255|client_loop: send disconnect: Broken pipe"
assert_eq "2" "$rounds_run" "a drop after login in round 2 stops the chain"
assert_eq "255" "$status" "and fails the run"
assert_eq "1" "$deliveries" "with one delivery that is not repeated"

# Round 1 reaches the server and the deploy fails there: no round 2.
run_chain "1|remote deploy failed"
assert_eq "1" "$rounds_run" "a failed deploy on the server starts no later round"
assert_eq "1" "$deliveries" "and delivered once"

# Round 1 succeeds at once.
run_chain "0|"
assert_eq "1" "$rounds_run" "a deploy that goes through in round 1 starts no later round"
assert_eq "1" "$deliveries" "and delivered once"

finish "deploy ssh retry"
