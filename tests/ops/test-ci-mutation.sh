#!/usr/bin/env bash
# Mutation testing in CI (independent audit, 16 Dec 2026): its own workflow (.github/workflows/mutation.yml), never a
# job of Validate, so it cannot slow down or block a release. This test keeps the workflow in step with tests/mutation:
# every stryker-*.yaml is in the weekly and manual matrix, a config a push runs has a `paths` entry for every class it
# mutates and every test class its filter names, every mutated class has a threshold, the run has a time limit and its
# report is kept as an artifact.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
workflow="$repository_root/.github/workflows/mutation.yml"
mutation="$repository_root/tests/mutation"
echo "ci mutation"

text="$(cat "$workflow")"
validate="$(cat "$repository_root/.github/workflows/ci.yml")"
deploy="$(cat "$repository_root/.github/workflows/deploy.yml")"
thresholds="$(cat "$mutation/thresholds.json")"

# Outside Validate and outside the release path.
assert_not_contains "$validate" "stryker" "Validate runs no mutation testing"
assert_not_contains "$validate" "tests/mutation" "Validate does not read tests/mutation"
assert_contains "$deploy" "workflows: [Validate]" "Deploy follows Validate only"
assert_contains "$text" "workflow_dispatch:" "the workflow can be started by hand"
assert_contains "$text" 'branches: [main, "codex/**", "!codex/train-*"]' "the workflow runs on the branches Validate runs on, not on a ship train"
assert_not_contains "$text" "pull_request" "the workflow does not run a second time for a pull request"
assert_contains "$text" "timeout-minutes:" "the job has a time limit"
assert_contains "$text" "schedule:" "the workflow runs weekly"
assert_contains "$text" "timeout 50m dotnet stryker" "the Stryker step is cut before the job limit"
assert_contains "$text" "fail-fast: false" "a red config does not cancel the others"
assert_contains "$text" "node tests/mutation/check-scores.mjs" "the score of each class is checked"
assert_contains "$text" "actions/upload-artifact@" "the report is kept as an artifact"
assert_contains "$text" "if: always()" "the report is kept for a red run too"
assert_contains "$text" "- tests/mutation/**" "a change to the mutation setup runs the workflow"
assert_contains "$text" "- .github/workflows/mutation.yml" "a change to the workflow runs it"

# The lines of the workflow's `paths` list.
paths="$(awk '/^    paths:/ { inside = 1; next } inside && /^      - / { sub(/^      - /, ""); print; next } inside { exit }' "$workflow")"
has_path() { grep -qxF -- "$1" <<<"$paths"; }

# The matrix line holds two lists: the configs of a push, then those of the weekly and the manual run.
matrix_line="$(grep -m1 -E '^        config: ' "$workflow" || true)"
push_configs="${matrix_line#*\'[}"
push_configs="${push_configs%%]*}"
all_configs="${matrix_line##*\'[}"
all_configs="${all_configs%%]*}"
assert_contains "$matrix_line" "github.event_name == 'push' &&" "a push runs its own list of configs"
configs=0
for config_file in "$mutation"/stryker-*.yaml; do
  config="${config_file##*/stryker-}"
  config="${config%.yaml}"
  configs=$((configs + 1))
  assert_contains "$all_configs" "\"$config\"" "the weekly and manual run includes $config"
  on_push=false
  [[ "$push_configs" != *"\"$config\""* ]] || on_push=true
  assert_contains "$thresholds" "\"$config\":" "thresholds.json has the config $config"

  # Every mutated class: one tracked file, in `paths`, with a threshold.
  while IFS= read -r glob; do
    [[ -n "$glob" ]] || continue
    files="$(git -C "$repository_root" ls-files -- ":(glob)src/$glob")"
    if [[ "$(grep -c . <<<"$files")" == 1 ]]; then pass "$config: $glob is one file"; else fail "$config: $glob matches '$files', expected one file"; continue; fi
    if [[ "$on_push" == true ]]; then
      if has_path "$files"; then pass "$config: $files runs the workflow"; else fail "$config: $files is not in the workflow's paths"; fi
    elif has_path "$files"; then fail "$config: $files is in the workflow's paths, but a push does not run $config"; fi
    assert_contains "$thresholds" "\"${files##*/}\":" "$config: ${files##*/} has a threshold"
  done < <(awk '/^  mutate:/ { inside = 1; next } inside && /^    - / { gsub(/^    - "|"$/, ""); print; next } inside { exit }' "$config_file")

  # Every test class the filter names: its file is in `paths`. A term that names no class file is not an error here
  # (a FullyQualifiedName~ term may match a namespace or a class that lives in another file).
  while IFS= read -r term; do
    [[ -n "$term" && "$on_push" == true ]] || continue
    while IFS= read -r file; do
      [[ -n "$file" ]] || continue
      if has_path "$file"; then pass "$config: $file runs the workflow"; else fail "$config: $file (filter term $term) is not in the workflow's paths"; fi
    done < <(git -C "$repository_root" ls-files -- "tests/MarketplaceHub.Application.Tests/*${term}*.cs")
  done < <(grep -m1 'test-case-filter:' "$config_file" | grep -oE 'FullyQualifiedName~[A-Za-z0-9_.]+' | sed 's/^FullyQualifiedName~//')
done
assert_eq true "$([[ "$configs" -ge 3 ]] && echo true || echo false)" "the three configs are found"

# No stale entry: every src/ and tests/ path of the list is a tracked file.
while IFS= read -r path; do
  case "$path" in
    src/*|tests/MarketplaceHub.Application.Tests/*)
      if [[ -n "$(git -C "$repository_root" ls-files -- "$path")" ]]; then pass "$path exists"; else fail "$path is in the workflow's paths but not in the repository"; fi ;;
  esac
done <<<"$paths"

finish "ci mutation"
