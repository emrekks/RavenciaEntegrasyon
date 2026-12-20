#!/usr/bin/env bash
# .claude/skills/ship/ship.sh merge_main: a merge with origin/main that conflicts only in generated files (openapi.v1.json,
# the service snapshot, api-types.ts) is finished by generating them again from the merged sources; a conflict in any other
# file, a generator that fails or one that leaves a conflict marker aborts the merge and stops the ship as before. The
# function is cut out of the script (the script itself ships) and run in a throwaway repository with stand-in generators:
# no build, no push.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ship="$repository_root/.claude/skills/ship/ship.sh"
echo "ship merge regenerate"

definition="$(sed -n '/^generated_files=(/,/^)/p; /^merge_main() {/,/^}/p' "$ship")"
[[ "$definition" == *"merge_main() {"* && "$definition" == *"generated_files=("* ]] || { echo "merge_main not found in ship.sh" >&2; exit 1; }
eval "$definition"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1

openapi=tests/MarketplaceHub.Application.Tests/ApiContract/openapi.v1.json
services=tests/MarketplaceHub.Application.Tests/ServiceRegistrations.snapshot.txt
types=src/MarketplaceHub.Web/src/shared/api/generated/api-types.ts
other=src/MarketplaceHub.Api/Program.cs

repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
cd "$repo"
git config core.autocrlf false
for file in "$openapi" "$services" "$types" "$other"; do mkdir -p "$(dirname "$file")"; printf 'one\ntwo\nthree\n' > "$file"; done
git add --all
git commit --quiet -m "base"
base="$(git rev-parse HEAD)"

# Stand-in generators: each records its call and writes what "generating again" would; a status or a marker can be forced.
calls=""
fail_types=""
marker_types=""
# shellcheck disable=SC2317,SC2329 # called by merge_main, defined by the eval above
regen_openapi() { calls+="openapi "; printf 'merged contract\n' > "$openapi"; }
# shellcheck disable=SC2317,SC2329
regen_service_snapshot() { calls+="services "; printf 'merged services\n' > "$services"; }
# shellcheck disable=SC2317,SC2329
regen_api_types() {
  calls+="types "
  [[ -z "$fail_types" ]] || return 1
  if [[ -n "$marker_types" ]]; then printf '<<<<<<< HEAD\nleft\n' > "$types"; else printf 'merged types\n' > "$types"; fi
}

# A branch "ours" and a main "theirs" from the base, each changing the second line of the given files its own way.
scenario() {
  local name="$1" file
  shift
  calls="" fail_types="" marker_types=""
  git checkout --quiet -B "theirs-$name" "$base"
  for file in "$@"; do sed -i 's/^two$/two theirs/' "$file"; done
  git commit --quiet --all --allow-empty -m "theirs $name"
  git update-ref refs/remotes/origin/main HEAD
  git checkout --quiet -B "ours-$name" "$base"
  for file in "$@"; do sed -i 's/^two$/two ours/' "$file"; done
  git commit --quiet --all --allow-empty -m "ours $name"
  ours="$(git rev-parse HEAD)"
}
# Runs merge_main in this shell (it sets $calls), its output in a file.
run_merge() { code=0; merge_main > "$work/out" 2>&1 || code=$?; out="$(cat "$work/out")"; }
parents() { git rev-list --parents -n 1 HEAD | wc -w | tr -d ' '; }
clean_tree() { [[ -z "$(git status --porcelain)" ]] && ! git rev-parse --verify --quiet MERGE_HEAD > /dev/null && echo clean || echo dirty; }

scenario clean
sed -i 's/^two$/two ours/' "$types"
git commit --quiet --all -m "ours changes api-types.ts, main does not"
run_merge
assert_eq "0" "$code" "a merge without conflicts goes through"
assert_eq "" "$calls" "nothing is generated when nothing conflicts"
assert_eq "3" "$(parents)" "the merge commit has both parents"

scenario types "$types"
run_merge
assert_eq "0" "$code" "a conflict only in api-types.ts is finished"
assert_eq "types " "$calls" "api-types.ts is generated again"
assert_eq "merged types" "$(cat "$types")" "the merge holds the generated api-types.ts"
assert_eq "3" "$(parents)" "the finished merge is a merge commit"
assert_eq "clean" "$(clean_tree)" "nothing is left staged or unmerged"
assert_contains "$out" "generated again: $types" "the output names the generated file"

scenario openapi "$openapi"
run_merge
assert_eq "0" "$code" "a conflict only in openapi.v1.json is finished"
assert_eq "openapi types " "$calls" "the contract is generated first, then api-types.ts from it"
assert_eq "merged contract|merged types" "$(cat "$openapi")|$(cat "$types")" "both files of the merge are the generated ones"
assert_eq "clean" "$(clean_tree)" "the generated api-types.ts is committed with the merge"

scenario services "$services" "$types"
run_merge
assert_eq "0" "$code" "conflicts in the service snapshot and api-types.ts are finished"
assert_eq "services types " "$calls" "each conflicted file is generated again, the contract is not"
assert_eq "merged services" "$(cat "$services")" "the merge holds the generated service snapshot"

scenario mixed "$types" "$other"
run_merge
assert_eq "1" "$code" "a conflict in any other file still stops the ship"
assert_contains "$out" "not pushed: merge conflict with main, resolve it and ship again" "with the same line as before"
assert_eq "" "$calls" "nothing is generated when another file conflicts"
assert_eq "$ours" "$(git rev-parse HEAD)" "the branch stays where it was"
assert_eq "clean" "$(clean_tree)" "the merge is aborted"

scenario other-only "$other"
run_merge
assert_eq "1" "$code" "a conflict in a source file alone still stops the ship"

scenario failing "$types"
fail_types=1
run_merge
assert_eq "1" "$code" "a generator that fails stops the ship"
assert_contains "$out" "again failed, resolve the merge by hand" "the failure is explained"
assert_eq "$ours" "$(git rev-parse HEAD)" "the branch stays where it was after a failed generator"
assert_eq "clean" "$(clean_tree)" "the merge is aborted after a failed generator"

scenario marker "$types"
marker_types=1
run_merge
assert_eq "1" "$code" "a generated file that still holds a conflict marker stops the ship"
assert_eq "clean" "$(clean_tree)" "the merge is aborted when a marker is left"

echo "the real script"
# shellcheck disable=SC2016 # the $full of the script's own line, not of this one
main_flow="$(sed -n '/^ *if ! git merge-base --is-ancestor origin\/main "\$full"; then/,/^ *fi$/p' "$ship")"
assert_contains "$main_flow" "merge_main || exit 1" "ship.sh merges main through merge_main"
assert_not_contains "$main_flow" "git merge --no-edit" "and nowhere else"
# shellcheck disable=SC2154 # generated_files is defined by the eval above
for file in "${generated_files[@]}"; do
  if [[ -f "$repository_root/$file" ]]; then pass "$file exists"; else fail "$file is listed in ship.sh but does not exist"; fi
done
script="$(cat "$ship")"
tests_project="$repository_root/tests/MarketplaceHub.Application.Tests"
assert_contains "$script" 'MARKETPLACEHUB_UPDATE_OPENAPI "FullyQualifiedName~ApiOpenApiDocumentTests.TheContractFileIsTheGeneratedDocument"' "the contract is made by its own test"
assert_contains "$(cat "$tests_project/ApiOpenApiDocumentTests.cs")" 'GetEnvironmentVariable("MARKETPLACEHUB_UPDATE_OPENAPI")' "which writes the file under that switch"
assert_contains "$script" 'MARKETPLACEHUB_UPDATE_SERVICE_SNAPSHOT "FullyQualifiedName~ServiceRegistrationSnapshotTests"' "the service snapshot is made by its own test"
assert_contains "$(cat "$tests_project/ServiceRegistrationSnapshotTests.cs")" 'GetEnvironmentVariable("MARKETPLACEHUB_UPDATE_SERVICE_SNAPSHOT")' "which writes the file under that switch"
assert_contains "$script" "node src/MarketplaceHub.Web/scripts/generate-api-types.mjs" "api-types.ts is made by its generator"

finish "test-ship-merge-regenerate"
