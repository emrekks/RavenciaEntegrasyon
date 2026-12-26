#!/usr/bin/env bash
# A main push of a commit that already passed Validate is not validated a second time (.github/scripts/prior-validate.sh, Validate's
# plan job); every other commit runs everything. The fake GitHub answers with every run it holds, whatever the query asks for, so
# the script itself must refuse a red, cancelled or foreign run, another sha, a pull request's run and its own.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ci="$repository_root/.github/workflows/ci.yml"
echo "ci prior validate"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"
cat > "$work/bin/gh" <<'EOF'
#!/usr/bin/env bash
# gh api <endpoint> --jq <filter>: $FAKE_RUNS through the filter; the first $FAKE_FAILS calls fail.
echo "$2" >> "$FAKE_CALLS"
(($(wc -l < "$FAKE_CALLS") > FAKE_FAILS)) || { echo "gh: Bad Gateway (HTTP 502)" >&2; exit 1; }
printf '%s' "$FAKE_RUNS" | jq -r "$4"
EOF
chmod +x "$work/bin/gh"
export PATH="$work/bin:$PATH" GITHUB_REPOSITORY=owner/repo GITHUB_RUN_ID=900 PRIOR_VALIDATE_RETRY_SECONDS=0 FAKE_CALLS="$work/calls"
sha="$(printf 'a%.0s' {1..40})" other="$(printf 'b%.0s' {1..40})"

# run [<jq assignment>]: a green push run of the commit on a release branch, changed by the assignment.
run() {
  jq -n -c --arg sha "$sha" --arg other "$other" "{id: 7, head_sha: \$sha, event: \"push\", status: \"completed\", conclusion: \"success\",
    path: \".github/workflows/ci.yml\", head_branch: \"codex/train-alone-1-1\", repository: {full_name: \"owner/repo\"}, head_repository: {full_name: \"owner/repo\"}}${1:+ | $1}"
}
# expect <true | false> <name> <calls that fail first> [<run>]...
expect() {
  local expected="$1" name="$2" fails="$3" IFS=,
  shift 3
  : > "$FAKE_CALLS"
  assert_eq "validated=$expected" "$(FAKE_FAILS="$fails" FAKE_RUNS="{\"workflow_runs\":[$*]}" bash "$repository_root/.github/scripts/prior-validate.sh" "$sha" 2>/dev/null)" "$name"
}

expect true "the same sha passed as a ship alone: not run again" 0 "$(run)"
expect false "a green run of codex/<topic> left the heavy checks out: everything runs" 0 "$(run '.head_branch = "codex/x"')"
expect false "as did one of a topic that only holds the word" 0 "$(run '.head_branch = "codex/my-train-1"')"
expect true "the same sha passed as a train" 0 "$(run '.head_branch = "codex/train-20261224122409-1-1"')"
expect true "a green run beside a cancelled one counts" 0 "$(run '.conclusion = "cancelled"')" "$(run '.id = 8')"
expect false "no earlier run: everything runs" 0
# shellcheck disable=SC2016 # $other belongs to jq
expect false "another sha (a merge commit, a different tree): everything runs" 0 "$(run '.head_sha = $other')"
expect false "the earlier run was red" 0 "$(run '.conclusion = "failure"')"
expect false "the earlier run was cancelled" 0 "$(run '.conclusion = "cancelled"')"
expect false "the earlier run still runs" 0 "$(run '.status = "in_progress" | .conclusion = null')"
expect false "a pull request's run never counts" 0 "$(run '.event = "pull_request"')"
expect false "a manual run never counts" 0 "$(run '.event = "workflow_dispatch"')"
expect false "a fork's run never counts" 0 "$(run '.head_repository.full_name = "stranger/repo"')"
expect false "a run whose fork is gone never counts" 0 "$(run '.head_repository = null')"
expect false "a branch outside main and codex/ never counts" 0 "$(run '.head_branch = "ship/x"')"
expect false "another workflow file never counts" 0 "$(run '.path = ".github/workflows/mutation.yml"')"
expect false "this run does not count for itself" 0 "$(run '.id = 900')"
expect true "an API failure is asked again" 2 "$(run)"
expect false "no answer at all: everything runs" 3 "$(run)"
assert_eq "validated=false" "$(FAKE_FAILS=0 FAKE_RUNS="{\"workflow_runs\":[$(run)]}" bash "$repository_root/.github/scripts/prior-validate.sh" 'a" or true' 2>/dev/null)" "a commit that is no sha: everything runs"

# A changed workflow file is another commit, hence another sha: the green run of the commit before it does not count.
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null
git init --quiet --initial-branch=main "$work/repo"
mkdir -p "$work/repo/.github/workflows"
for text in one two; do
  echo "$text" > "$work/repo/.github/workflows/ci.yml"
  git -C "$work/repo" add --all
  git -C "$work/repo" commit --quiet -m "$text"
done
other="$(git -C "$work/repo" rev-parse HEAD^)" sha="$(git -C "$work/repo" rev-parse HEAD)"
# shellcheck disable=SC2016 # $other belongs to jq
expect false "ci.yml changed since the green run: everything runs" 0 "$(run '.head_sha = $other')"

# The workflow: asked only on a main push; what the skip leaves out and what it keeps.
job() { awk -v job="$1" '$0 ~ "^  " job ":$" { inside = 1; next } inside && /^  [a-z-]+:$/ { exit } inside { print }' "$ci"; }
step() { awk -v name="      - name: $1" '$0 == name { inside = 1; next } inside && /^      - / { exit } inside { print }' "$ci"; }
lookup="$(step "Look up an earlier green run of this commit")"
assert_contains "$lookup" "if: github.event_name == 'push' && github.ref == 'refs/heads/main'" "only a main push asks"
# shellcheck disable=SC2016 # the literal line of ci.yml
assert_contains "$lookup" 'run: bash .github/scripts/prior-validate.sh "$GITHUB_SHA" >> "$GITHUB_OUTPUT"' "with the pushed commit"
assert_contains "$(job plan)" "chain_needed: \${{ steps.prior-run.outputs.validated != 'true' }}" "an unanswered lookup asks for the chain jobs"
# The heavy checks: left out only on a push of a codex/** branch that is no codex/train-*, the very runs the script above refuses;
# and the green base whose jobs a run may skip is a full run too.
heavy="&& (github.event_name != 'push' || github.ref == 'refs/heads/main' || startsWith(github.ref, 'refs/heads/codex/train-')) }}"
for name in postgres:backend design:frontend; do
  half="$(job plan | sed -n "s/^      ${name#*:}_needed: \(.*\) }}\$/\1/p")"
  assert_eq "      ${name%:*}_needed: $half $heavy" "$(job plan | grep "^      ${name%:*}_needed:")" "${name%:*}_needed is ${name#*:}_needed on every run that may lead to main"
done
assert_contains "$(job backend-postgres)" "if: needs.plan.outputs.postgres_needed == 'true'" "the PostgreSQL lanes follow it"
assert_contains "$(job ui-design)" "if: needs.plan.outputs.design_needed == 'true'" "and the design slices"
assert_contains "$(step "Choose the jobs from the changed paths")" '. == "main" or startswith("codex/train-")' "a base counts as green only by a full run"
for half in "backend:needs.backend-postgres.result == 'success'" "frontend:needs.ui-design.result == 'success'"; do
  assert_contains "$(step "Remember passed ${half%%:*}")" "${half#*:}" "a run without the heavy checks writes no ${half%%:*} marker"
done
for name in backup-chain postgres-boot; do
  assert_contains "$(job "$name")" "if: needs.plan.outputs.chain_needed == 'true'" "$name runs once for a commit"
done
skipped=("Validate deployment shell scripts" "Test deployment shell scripts" "Systemd sandbox smoke test" "Install pinned Docker Compose 5.3.1" "Validate merged Compose manifests")
for name in "${skipped[@]}"; do
  assert_contains "$(job ops | grep -A1 -F -- "- name: $name")" "if: steps.prior-run.outputs.validated != 'true'" "ops: '$name' runs once for a commit"
done
assert_eq "${#skipped[@]}" "$(job ops | grep -c 'prior-run.outputs' || true)" "every other ops step runs on main too (the gates that compare with the previous main)"
# ops asks for itself, on the same terms as plan, and does not wait for plan (a main push then has two rounds of jobs, not three).
assert_not_contains "$(job ops)" "needs:" "ops starts beside plan"
assert_eq "$(sed '/^ *$/d; /^ *#/d' <<<"$lookup")" "$(sed '/^ *$/d; /^ *#/d' <<<"$(step "Ask for an earlier green run of this commit")")" "ops asks exactly as plan does"
# What only main does stays: its NuGet cache and its markers, which every branch reads.
assert_contains "$(job nuget-cache)" "if: github.event_name == 'push' && github.ref == 'refs/heads/main'" "main fills the NuGet cache"
assert_not_contains "$(job nuget-cache)" "needs" "whatever the plan says"
assert_eq 3 "$(job gate | grep -c "needs.plan.outputs.prior_validated == 'true'")" "the gate writes the three markers into main's cache"

finish "ci prior validate"
