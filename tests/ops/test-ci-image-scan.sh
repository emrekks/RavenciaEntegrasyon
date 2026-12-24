#!/usr/bin/env bash
# The weekly image scan (.github/workflows/image-scan.yml) tells findings from a scan that crashed: only a report opens or updates
# the findings issue. The step's script is cut out of the workflow and run against a fake gh. Also: Validate's ops job checks
# the scripts of .github/scripts with bash -n and shellcheck like the other script folders.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
workflows="$tests_dir/../../.github/workflows"
echo "ci image scan"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
awk '
  /^      - name: Open or update the findings issue$/ { in_step = 1; next }
  in_step && !in_run && /^        run: \|$/ { in_run = 1; next }
  in_run { if ($0 !~ /^ *$/ && $0 !~ /^          /) exit; print substr($0, 11) }
' "$workflows/image-scan.yml" > "$work/step.sh"
mkdir -- "$work/bin"
cat > "$work/bin/gh" <<'STUB'
#!/usr/bin/env bash
echo "$1 $2" >> "$GH_CALLS"
[[ "$2" != list ]] || printf '%s' "${GH_OPEN_ISSUE:-}"
STUB
chmod +x "$work/bin/gh"
# <open issue number or empty>: the gh calls of one run, then its output.
run_step() {
  : > "$work/calls"
  output="$(cd "$work" && PATH="$work/bin:$PATH" GH_CALLS="$work/calls" GH_OPEN_ISSUE="$1" GITHUB_REPOSITORY=o/r IMAGE=app REPORT=trivy-app.txt RUN_URL=https://run.invalid bash step.sh 2>&1)"
  calls="$(paste -sd, "$work/calls")"
}
run_step ""
assert_eq "" "$calls" "a crashed scan without a report touches no issue"
assert_contains "$output" "::error title=Image scan of app did not finish" "a crashed scan says so"
: > "$work/trivy-app.txt"
run_step 7
assert_eq "" "$calls" "an empty report is no finding"
echo "CVE-0000-0000 CRITICAL" > "$work/trivy-app.txt"
run_step ""
assert_eq "issue list,issue create" "$calls" "findings open an issue"
run_step 7
assert_eq "issue list,issue comment" "$calls" "findings comment on the open issue"
assert_contains "$(cat "$work/issue-body.md")" "CVE-0000-0000" "the issue holds the report"

lint="$(awk '/^      - name: Validate deployment shell scripts$/ { on = 1; next } on && /^ *$/ { exit } on { print }' "$workflows/ci.yml")"
assert_eq 2 "$(grep -cF '.github/scripts/*.sh' <<<"$lint")" "bash -n and shellcheck read .github/scripts"
finish "ci image scan"
