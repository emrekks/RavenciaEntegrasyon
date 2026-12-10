#!/usr/bin/env bash
# The "Deploy to server" step of .github/workflows/deploy.yml: an SSH connection that never reached the server (TCP timeout or
# refusal, no banner, DNS) is tried again up to 6 times with growing waits (20, 40, 60, 80, 100 s: five minutes in all); any other
# failure, a session that dropped after login included, is NOT repeated (the server's deploy may be running, so it must not run
# twice). The step's own script is cut out of the workflow and run against a fake ssh and sleep: nothing reaches a server.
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

# The script of the step named "Deploy to server": the lines under its `run: |`, dedented.
awk '
  function indent(line) { match(line, /^ */); return RLENGTH }
  /^      - name: Deploy to server[ \t]*$/ { in_step = 1; next }
  in_step && !in_run && /^        run: \|[ \t]*$/ { in_run = 1; next }
  in_run {
    if ($0 ~ /^[ \t]*$/) { print ""; next }
    if (indent($0) <= 8) exit
    print substr($0, 11)
  }
' "$workflow" > "$work/deploy-step.sh"
if [[ -s "$work/deploy-step.sh" ]]; then pass "the deploy step's script was found in the workflow"; else fail "the deploy step's script was found in the workflow"; fi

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

# Runs the step with a plan; sets status, calls and waits (the waits joined with spaces).
timeout_line='255|ssh: connect to host 203.0.113.9 port 22: Connection timed out'
run_step() {
  rm -f "$work/count" "$work/sleeps"
  printf '%s\n' "$@" > "$work/plan"
  status=0
  output="$(HOME="$work/home" PATH="$work/bin:$PATH" STUB_DIR="$work" STUB_PLAN="$work/plan" \
    DEPLOY_USER=deploy DEPLOY_HOST=203.0.113.9 DEPLOY_SSH_KEY="not a real key" DEPLOY_KNOWN_HOSTS="203.0.113.9 ssh-ed25519 AAAA" \
    REQUEST="0123456789abcdef0123456789abcdef01234567" bash "$work/deploy-step.sh" 2>&1)" || status=$?
  calls="$(cat "$work/count" 2>/dev/null || echo 0)"
  waits=""
  if [[ -f "$work/sleeps" ]]; then waits="$(tr '\n' ' ' < "$work/sleeps")"; fi
  waits="${waits% }"
}

run_step "$timeout_line"
assert_eq "255" "$status" "a server that never answers fails the step after the last attempt"
assert_eq "6" "$calls" "a connection that never reaches the server is tried 6 times"
assert_eq "20 40 60 80 100" "$waits" "the waits grow by 20 s: five minutes in all"
assert_contains "$output" "SSH connection attempt 5 did not reach the server; trying again in 100 s" "each wait is announced"

run_step "$timeout_line" "$timeout_line" "0|"
assert_eq "0" "$status" "the deploy goes through when a later attempt connects"
assert_eq "3" "$calls" "and stops trying once it did"
assert_eq "20 40" "$waits" "after two waits"

for text in 'ssh: connect to host 203.0.113.9 port 22: Connection refused' \
            'ssh: Could not resolve hostname deploy.example: Name or service not known' \
            'Connection timed out during banner exchange' \
            'kex_exchange_identification: read: Connection reset by peer'; do
  run_step "255|$text" "0|"
  assert_eq "2" "$calls" "retried: ${text:0:48}"
done

# Nothing but a connection that never reached the server is repeated.
run_step "1|remote deploy failed"
assert_eq "1" "$status" "a failure of the server's deploy is its exit status"
assert_eq "1" "$calls" "and is not repeated"
assert_eq "" "$waits" "without a wait"

run_step "255|client_loop: send disconnect: Broken pipe"
assert_eq "255" "$status" "a session dropped after login keeps its status"
assert_eq "1" "$calls" "and is not repeated: the deploy may be running on the server"

run_step "255|Connection to 203.0.113.9 closed by remote host."
assert_eq "1" "$calls" "a session closed by the server is not repeated"

run_step "$timeout_line" "255|client_loop: send disconnect: Broken pipe"
assert_eq "255" "$status" "a drop after a retried connection fails the step"
assert_eq "2" "$calls" "and no third attempt follows it"
assert_eq "20" "$waits" "only the wait before the second attempt happened"

run_step "255|Permission denied (publickey)."
assert_eq "1" "$calls" "a refused key is not repeated"

finish "deploy ssh retry"
