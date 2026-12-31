#!/usr/bin/env bash
# The guide and document tests run on every change that can break them (independent audit, 16 Dec 2026). docs/ is not a
# backend input, on purpose: a docs-only change stays a web-only release (test-fast-deploy-web-only.sh). So Validate's
# `doc-tests` job runs GuideStructureTests, GuideBehaviourTests and DocReferenceTests alone whenever the backend jobs skip
# and the exact tree has not passed them; when the backend jobs run, `backend` runs them with the rest. The job is part of
# the gate, is never advisory, and fails when its filter selects nothing.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# shellcheck source=deploy/scripts/release-scope.sh
source "$repository_root/deploy/scripts/release-scope.sh"
ci="$repository_root/.github/workflows/ci.yml"
echo "ci doc tests"

# The text of one top-level job: from its "  <name>:" line to the next job or the comment above it.
job_text() {
  # The awk program is single-quoted on purpose: its $0 belongs to awk.
  # shellcheck disable=SC2016
  awk -v job="$1" '
    $0 ~ "^  " job ":[ \t]*$" { inside = 1; print; next }
    inside && (/^  [A-Za-z0-9_-]+:[ \t]*$/ || /^  #/) { exit }
    inside { print }
  ' "$ci"
}

plan="$(job_text plan)"
docs="$(job_text doc-tests)"
backend="$(job_text backend)"
gate="$(job_text gate)"
needs_line="$(grep -m1 -E '^    needs: \[' <<<"$gate" || true)"

assert_contains "$docs" "runs-on:" "the doc-tests job is found"
assert_not_contains "$docs" "continue-on-error" "doc-tests is not advisory"
assert_contains "$needs_line" "doc-tests" "doc-tests is in the needs of the gate"
assert_contains "$docs" "needs.plan.outputs.docs_needed == 'true'" "doc-tests runs when the plan asks for it"
assert_not_contains "$docs" "services:" "doc-tests needs no PostgreSQL"

# The plan: the whole tree is the key, and the job is asked for only when the backend jobs skip (no second run of the
# same tests) and this tree has not passed.
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'echo "docs=$(doc_inputs_hash HEAD)"' "the docs hash comes from release-scope.sh"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'key: validated-docs-${{ steps.hash.outputs.docs }}' "the plan looks up the docs marker"
docs_needed="$(grep -m1 -E '^      docs_needed:' <<<"$plan" || true)"
assert_contains "$docs_needed" "steps.backend-marker.outputs.cache-hit == 'true'" "doc-tests runs only when the backend jobs skip"
assert_contains "$docs_needed" "steps.docs-marker.outputs.cache-hit != 'true'" "a tree that already passed is not tested again"
assert_contains "$docs_needed" "steps.prior-run.outputs.validated != 'true'" "a commit that already passed Validate is not tested again"
# The backend job still runs them: each of its parts leaves out two categories only, and together the parts run every other test
# once (tests/ops/test-ci-lanes.sh).
assert_contains "$backend" "ci-lanes.mjs --filter backend" "each backend part asks for its filter"
parts="$(node "$repository_root/.github/scripts/ci-lanes.mjs" --lanes backend | jq -r '.[].filter')"
assert_eq "4" "$(grep -c '^Category!=PostgreSql&Category!=BackupChain&' <<<"$parts")" "the backend parts run every test without a database, the document tests among them"
assert_eq "0" "$(grep -cv '^Category!=PostgreSql&Category!=BackupChain&' <<<"$parts" || true)" "no backend part leaves out anything else"
assert_eq "0" "$(tr '&' '\n' <<<"$parts" | grep '!~' | grep -cv 'QueueReplayTests' || true)" "and the last part leaves out only the methods the other parts name"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$gate" 'key: validated-docs-${{ needs.plan.outputs.docs_hash }}' "the gate records a tree that passed"
assert_contains "$gate" "needs.doc-tests.result == 'success' || needs.backend.result == 'success'" "the docs marker is written only after the tests passed"

# The filter names the three classes, each of which exists under that name, and an empty selection fails.
for class in GuideStructureTests GuideBehaviourTests DocReferenceTests; do
  assert_contains "$docs" "FullyQualifiedName~.$class." "the filter selects $class"
  file="$repository_root/tests/MarketplaceHub.Application.Tests/$class.cs"
  if [[ -f "$file" ]] && grep -qE "^public sealed (partial )?class $class\$" "$file"; then pass "$class exists"; else fail "$class is not a class of $class.cs"; fi
done
assert_contains "$docs" "(( executed >= " "doc-tests fails when the filter selects too few tests"

# The key: any change anywhere changes it (the documents cite files all over the repository), and docs/ stays out of
# the backend inputs, so a docs-only change is still a web-only release.
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1
repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
mkdir -p -- "$repo/docs" "$repo/deploy/backup" "$repo/src/MarketplaceHub.Api"
echo guide > "$repo/docs/guide.md"
echo script > "$repo/deploy/backup/backup.sh"
echo api > "$repo/src/MarketplaceHub.Api/Program.cs"
commit() {
  git -C "$repo" add --all
  git -C "$repo" commit --quiet -m "$1"
  git -C "$repo" rev-parse HEAD
}
cd "$repo"
base="$(commit base)"
echo more >> docs/guide.md
docs_rev="$(commit docs)"
echo more >> deploy/backup/backup.sh
deploy_rev="$(commit deploy)"
git revert --no-edit "$deploy_rev" "$docs_rev" >/dev/null
back_rev="$(git rev-parse HEAD)"
assert_eq true "$([[ "$(doc_inputs_hash "$base")" != "$(doc_inputs_hash "$docs_rev")" ]] && echo true || echo false)" "a docs change changes the docs hash"
assert_eq "$(backend_inputs_hash "$base")" "$(backend_inputs_hash "$docs_rev")" "a docs change leaves the backend hash alone"
assert_eq true "$(web_only_change "$base" "$docs_rev" && echo true || echo false)" "a docs-only change is still a web-only release"
assert_eq true "$([[ "$(doc_inputs_hash "$docs_rev")" != "$(doc_inputs_hash "$deploy_rev")" ]] && echo true || echo false)" "a change to a file a document may cite changes the docs hash"
assert_eq "$(doc_inputs_hash "$base")" "$(doc_inputs_hash "$back_rev")" "the same content gives the same docs hash"
for input in "${backend_input_paths[@]}"; do
  [[ "$input" != docs && "$input" != docs/* && "$input" != README.md && "$input" != CLAUDE.md ]] || fail "$input must not be a backend input"
done
cd - >/dev/null

finish "ci doc tests"
