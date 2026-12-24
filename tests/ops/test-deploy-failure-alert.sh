#!/usr/bin/env bash
# The failure alert of .github/workflows/deploy.yml (audit QA-003/OPS-008): job notify-failure sends "alert <kind> <sha>
# <run id>" to the deploy key's forced command only when a round failed AFTER its SSH connection worked (its "Deploy to
# server" or "Verify production" step failed); when SSH never reached the server it sends nothing and says that only
# GitHub's own failure e-mail (and the optional webhook) reports the run. The step's script is cut out of the workflow and
# run against a fake ssh: nothing reaches a server. The server side is tested in test-ci-entrypoint.sh.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
workflow="$repository_root/.github/workflows/deploy.yml"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/home"

echo "deploy failure alert"

workflow_text="$(cat "$workflow")"
notify_job="$(awk '/^  notify-failure:/ { on = 1 } on' "$workflow")"

# How the kind is chosen: every round reports alert_kind from its own steps' outcomes, the same expression in all three.
kind_expression="alert_kind: \${{ (steps.ssh.outcome == 'failure' || steps.ssh.outcome == 'cancelled') && 'ssh-step' || steps.verify.outcome == 'failure' && 'verify-step' || '' }}"
assert_eq "3" "$(grep -cF "      $kind_expression" "$workflow")" "each of the three rounds reports alert_kind with the same expression"
assert_eq "3" "$(grep -c '^        id: verify$' "$workflow")" "each round's Verify production step has the id the expression reads"
assert_contains "$notify_job" "if: \${{ always() && contains(needs.*.result, 'failure') }}" "notify-failure runs only when a round failed"
assert_contains "$notify_job" "ALERT_KIND: \${{ needs.deploy-retry-2.outputs.alert_kind || needs.deploy-retry-1.outputs.alert_kind || needs.deploy.outputs.alert_kind }}" "the kind comes from the round that connected"
assert_contains "$notify_job" "ALERT_SHA: \${{ needs.deploy.outputs.sha }}" "the SHA is the resolved revision"
assert_contains "$notify_job" "ALERT_RUN_ID: \${{ github.run_id }}" "the run id is the run's own"
# The step "SSH never connected" (the last round's failure when no round connected) leaves alert_kind empty: its ssh step ends
# green and Verify production is skipped.
last_job="$(awk '/^  deploy-retry-2:/ { on = 1 } /^  notify-failure:/ { on = 0 } on' "$workflow")"
assert_contains "$last_job" "unreachable=true" "an unreachable last round ends its ssh step green (no deploy-failed kind)"
assert_not_contains "$workflow_text" "ALERT_SMTP" "the workflow handles no mail setting"
assert_not_contains "$notify_job" "secrets.ALERT_RECIPIENT" "the workflow carries no recipient"

# GitHub drops a job output whose value contains a secret's value ("Skip output ... since it may contain secret"), and the server
# user (DEPLOY_USER) is "deploy": the alert's kind and the redeploy request were lost that way. So in every workflow that uses
# DEPLOY_USER no output may hold the word: neither a text in a job's outputs: block nor a fixed value written to $GITHUB_OUTPUT.
output_values() {
  awk '/^    outputs:/ { on = 1; next } on && /^      [A-Za-z_-]+:/ { sub(/^[^:]*:/, ""); print; next } { on = 0 }' "$1" \
    | while IFS= read -r value; do
        # What is quoted inside an expression, and what stands outside of one; names such as needs.deploy are no values.
        grep -oE "'[^']*'" <<<"$value" || true
        sed -E 's/\$\{\{([^}]|\}[^}])*\}\}//g' <<<"$value"
      done
  grep -E '>> *"?\$\{?GITHUB_OUTPUT' "$1" | sed -E 's/^[^=]*=//; s/>>.*//' || true
}
deploy_user_workflows="$(grep -rl 'secrets\.DEPLOY_USER' "$repository_root/.github" | sort)"
assert_contains "$deploy_user_workflows" "/deploy.yml" "deploy.yml is among the workflows that use DEPLOY_USER"
while IFS= read -r file; do
  assert_contains "$(output_values "$file")" "true" "${file##*/}: its output values were found"
  assert_eq "" "$(output_values "$file" | grep -i 'deploy' || true)" "${file##*/}: no output value contains the server user's name"
done <<<"$deploy_user_workflows"

# The step's script (the lines under `run: |`, dedented).
awk -v script_file="$work/alert-step.sh" '
  function indent(line) { match(line, /^ */); return RLENGTH }
  /^      - name: Alert through the server[ \t]*$/ { in_step = 1; next }
  in_step && !in_run && /^        run: \|[ \t]*$/ { in_run = 1; next }
  in_run {
    if ($0 ~ /^[ \t]*$/) { print "" > script_file; next }
    if (indent($0) <= 8) exit
    print substr($0, 11) > script_file
  }
' "$workflow"
if [[ -s "$work/alert-step.sh" ]]; then pass "the alert step's script was found"; else fail "the alert step's script was found"; fi
alert_script="$(cat "$work/alert-step.sh")"
# shellcheck disable=SC2016 # the literal script text is what is compared
assert_contains "$alert_script" '"alert $kind $ALERT_SHA $ALERT_RUN_ID"' "it sends only the verb, the kind, the SHA and the run id"
assert_not_contains "$alert_script" "ALERT_TEXT" "it sends no free text"

cat > "$work/bin/ssh" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "${@: -1}" >> "$STUB_DIR/requests"
exit "${STUB_SSH_EXIT:-0}"
STUB
cat > "$work/bin/sleep" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$1" >> "$STUB_DIR/sleeps"
STUB
cat > "$work/bin/install" <<'STUB'
#!/usr/bin/env bash
mkdir -p "${@: -1}"
STUB
chmod +x "$work/bin/ssh" "$work/bin/sleep" "$work/bin/install"

sha="0123456789abcdef0123456789abcdef01234567"
run_alert() {
  rm -f "$work/requests" "$work/sleeps"
  status=0
  output="$(HOME="$work/home" PATH="$work/bin:$PATH" STUB_DIR="$work" \
    DEPLOY_USER=deploy DEPLOY_HOST=203.0.113.9 DEPLOY_SSH_KEY="not a real key" DEPLOY_KNOWN_HOSTS="203.0.113.9 ssh-ed25519 AAAA" \
    ALERT_KIND="$1" ALERT_SHA="$2" ALERT_RUN_ID="$3" bash "$work/alert-step.sh" 2>&1)" || status=$?
  requests="$(cat "$work/requests" 2>/dev/null || true)"
}

run_alert ssh-step "$sha" 4242
assert_eq "0" "$status" "deploy-failed: the step ends green"
assert_eq "alert deploy-failed $sha 4242" "$requests" "deploy-failed: one request in the forced command's form"

run_alert verify-step "$sha" 4242
assert_eq "alert verify-failed $sha 4242" "$requests" "verify-failed: one request"

run_alert "" "$sha" 4242
assert_eq "0" "$status" "no kind (SSH never connected): the step ends green"
assert_eq "" "$requests" "no kind: no SSH call"
assert_contains "$output" "GitHub's own failure e-mail" "no kind: the warning names GitHub's own failure e-mail"

run_alert ssh-step "" 4242
assert_eq "" "$requests" "an unresolved SHA: no SSH call"
run_alert ssh-step "${sha^^}" 4242
assert_eq "" "$requests" "an upper-case SHA: no SSH call"
run_alert deploy-failed "$sha" 4242
assert_eq "" "$requests" "the server's own word is no output value: no SSH call"
run_alert test "$sha" 4242
assert_eq "" "$requests" "the test kind is for the operator only, never sent by the workflow"
run_alert 'ssh-step; id' "$sha" 4242
assert_eq "" "$requests" "an injected kind: no SSH call"
run_alert ssh-step "$sha" '42 x'
assert_eq "" "$requests" "a run id that is not digits: no SSH call"

STUB_SSH_EXIT=1 run_alert ssh-step "$sha" 4242
assert_eq "0" "$status" "a failed alert does not fail the step again"
assert_eq "2" "$(printf '%s\n' "$requests" | grep -c .)" "a failed alert is tried twice"
assert_contains "$output" "could not be sent" "and says so"

finish "deploy failure alert"
