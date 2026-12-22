#!/usr/bin/env bash
# When deploy/scripts/fast-deploy.sh rehearses the migration, skips it or stops the deploy. The decision block is cut out of the real
# script and run in a throwaway repository with a real git; df, sudo and timeout are fakes, so no disk, Docker or backup is touched.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1

awk '/^migration_rehearsal=/ { on = 1 } /^# Keep the currently serving API/ { exit } on' \
  "$repository_root/deploy/scripts/fast-deploy.sh" > "$work/block.sh"
assert_contains "$(cat "$work/block.sh")" "restore-drill.sh" "the decision block is found in fast-deploy.sh"

# A history whose every commit changes one kind of file.
persistence=src/MarketplaceHub.Infrastructure/Persistence
list="$persistence/DatabaseMigrator.paths.txt"
repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
mkdir -p -- "$repo/$persistence/Migrations" "$repo/src/MarketplaceHub.Api"
commit() { git -C "$repo" add --all; git -C "$repo" commit --quiet -m "$1"; git -C "$repo" rev-parse HEAD; }
echo 1 > "$repo/$persistence/Migrations/A.cs"
echo 1 > "$repo/$persistence/Repair.cs"
echo 1 > "$repo/src/MarketplaceHub.Api/Program.cs"
printf '# the data repairs\n%s\n' "$persistence/Repair.cs" > "$repo/$list"
base="$(commit base)"
echo 2 > "$repo/src/MarketplaceHub.Api/Program.cs"
code_only="$(commit code)"
echo 2 > "$repo/$persistence/Repair.cs"
repair="$(commit repair)"
echo 1 > "$repo/$persistence/Migrations/B.cs"
migration="$(commit migration)"
rm -- "$repo/$list"
no_list="$(commit "no list")"
echo 3 > "$repo/src/MarketplaceHub.Api/Program.cs"
still_no_list="$(commit "code without a list")"

mkdir -- "$work/bin"
cat > "$work/bin/df" <<'STUB'
#!/usr/bin/env bash
printf 'Use%%\n'
[[ -z "$FAKE_DISK" ]] || printf ' %s%%\n' "$FAKE_DISK"
STUB
printf '#!/usr/bin/env bash\necho sha256:fake\n' > "$work/bin/sudo"
# The rehearsal itself (timeout ... restore-drill.sh): notes the call and ends as told.
# shellcheck disable=SC2016 # expanded by the stub
printf '#!/usr/bin/env bash\necho "REHEARSED $*"\nprintf "%%b" "${FAKE_OUTPUT:-}" >&2\nexit "${FAKE_REHEARSAL:-0}"\n' > "$work/bin/timeout"
chmod +x "$work"/bin/*
cat > "$work/case.sh" <<'CASE'
set -Eeuo pipefail
read_env_or() { printf '%s\n' "$2"; }
# shellcheck disable=SC2034 # read by the block
sudo_cmd=(sudo) app_image=image verified_backup_set=set repository_root=/x
source "$SCOPE"
source "$BLOCK"
echo "PRODUCTION MIGRATES"
CASE

# decide <mode> <disk percent or ""> <running revision or ""> <new revision> [web_only]: "<exit code> <what happened>", the output in $out.
decide() {
  local code=0 did=""
  out="$(cd "$repo" && PATH="$work/bin:$PATH" BLOCK="$work/block.sh" SCOPE="$repository_root/deploy/scripts/release-scope.sh" FAKE_DISK="$2" RAVENCIA_MIGRATION_REHEARSAL="$1" web_only="${5:-false}" \
    previous_app_image="${3:+marketplacehub-app:manual-${3:0:12}}" full_revision="$4" bash "$work/case.sh" 2>&1)" || code=$?
  [[ "$out" != *"REHEARSED "* ]] || did+=" rehearsed"
  [[ "$out" != *"PRODUCTION MIGRATES"* ]] || did+=" migrated"
  result="$code${did:- stopped}"
}

echo "migration rehearsal: a change in what migrate runs"
for mode in auto always; do
  for change in "migration|$repair|$migration" "data repair|$code_only|$repair" "unknown release|ffffffffffff|$repair" \
    "first release||$repair" "list of repairs missing|$no_list|$still_no_list"; do
    IFS='|' read -r name from to <<<"$change"
    decide "$mode" 80 "$from" "$to"
    assert_eq "0 rehearsed migrated" "$result" "$mode, disk 80%, $name: rehearsed first"
    for disk in 81 ""; do
      decide "$mode" "$disk" "$from" "$to"
      assert_eq "1 stopped" "$result" "$mode, disk ${disk:-unreadable}, $name: the deploy stops"
      assert_contains "$out" "production was not migrated" "$mode, disk ${disk:-unreadable}, $name: the message says production was not migrated"
    done
  done
done

echo "migration rehearsal: nothing migrate runs changed"
decide auto 80 "$base" "$code_only"
assert_eq "0 migrated" "$result" "auto skips the rehearsal"
assert_contains "$out" "no migration or data repair changed" "auto says why"
decide auto 81 "$base" "$code_only"
assert_eq "0 migrated" "$result" "auto needs no disk space then"
decide always 80 "$base" "$code_only"
assert_eq "0 rehearsed migrated" "$result" "always rehearses anyway"
for disk in 81 ""; do
  decide always "$disk" "$base" "$code_only"
  assert_eq "0 migrated" "$result" "always, disk ${disk:-unreadable}: goes on, the schema is proven unchanged"
  assert_contains "$out" "::warning::Migration rehearsal skipped" "always, disk ${disk:-unreadable}: with a warning"
done

echo "migration rehearsal: the deliberate ways past it, and a rehearsal that fails"
decide never 81 "$repair" "$migration"
assert_eq "0 migrated" "$result" "never skips it (disaster recovery)"
decide always 81 "$repair" "$migration" true
assert_eq "0 migrated" "$result" "a web-only release has nothing to rehearse"
for failure in 1 124; do
  FAKE_REHEARSAL="$failure" decide always 80 "$repair" "$migration"
  assert_eq "1 rehearsed" "$result" "a rehearsal that ends with $failure stops the deploy"
done

echo "migration rehearsal: a data repair that failed on the copy"
export FAKE_OUTPUT="info: x[0]\n      Return card columns: 3 claims read\nwarn: Program[0]\n      Product model values were not refreshed\n      Npgsql.PostgresException: 42601\n"
for mode in auto always; do
  decide "$mode" 80 "$repair" "$migration"
  assert_eq "0 rehearsed migrated" "$result" "$mode goes on: the app tolerates it"
  assert_contains "$out" "::warning::Migration rehearsal: a data repair failed on the restored copy: Product model values were not refreshed" "$mode names the repair"
  assert_eq 1 "$(grep -c '::warning::' <<<"$out")" "$mode warns once, not for the repairs that worked"
done
FAKE_REHEARSAL=1 decide auto 80 "$repair" "$migration"
assert_eq "1 rehearsed" "$result" "a rehearsal that fails still stops the deploy behind the captured output"
unset FAKE_OUTPUT
decide auto 80 "$repair" "$migration"
assert_eq 0 "$(grep -c '::warning::' <<<"$out" || true)" "no warning when every repair worked"
# Every repair's failure line in the real migrator is one the deploy recognises (the lock retry's line is no repair).
messages="$(grep -oE 'LogWarning\(exception, "[^"]+"' "$repository_root/$persistence/DatabaseMigrator.cs" | grep -v 'Migration attempt' | cut -d'"' -f2)"
assert_eq 5 "$(wc -l <<<"$messages" | tr -d ' ')" "the migrator's repairs are found"
assert_eq "" "$(grep -vxE '[A-Z][A-Za-z ]+ were not (recomputed|refreshed|filled)' <<<"$messages" || true)" "each repair's failure line is recognised"

echo "rollback: data a changed repair wrote"
awk '/^# Migrations are forward-only/ { on = 1 } /^image_exists\(\)/ { exit } on' "$repository_root/deploy/scripts/rollback.sh" > "$work/rollback.sh"
cat > "$work/rollback-case.sh" <<'CASE'
set -Eeuo pipefail
# shellcheck disable=SC2034 # read by the block
migrations_path=src/MarketplaceHub.Infrastructure/Persistence/Migrations allow_schema_drift=false short_target="${full_target:0:12}"
source "$SCOPE"
source "$BLOCK"
echo "ROLLS BACK"
CASE
roll_back() {
  local code=0
  out="$(cd "$repo" && BLOCK="$work/rollback.sh" SCOPE="$repository_root/deploy/scripts/release-scope.sh" full_target="$1" current_head="$2" bash "$work/rollback-case.sh" 2>&1)" || code=$?
  result="$code"
}
roll_back "$code_only" "$repair"
assert_eq 0 "$result" "a changed repair does not stop the rollback"
assert_contains "$out" "ROLLS BACK" "it goes on"
assert_contains "$out" "what they wrote stays in the database" "it says the repair's data stays"
assert_contains "$out" "Repair.cs" "it names the file"
roll_back "$base" "$code_only"
assert_eq "ROLLS BACK" "$out" "nothing is said when no repair changed"
roll_back "$no_list" "$still_no_list"
assert_contains "$out" "could not be read" "an unreadable list is said, not taken for unchanged"
roll_back "$repair" "$migration"
assert_eq 1 "$result" "a changed migration still refuses the rollback"

# The real list: every file it names exists, so git diff looks at real paths (that it is complete is DeployDataPathsArchitectureTests' check).
real_list="$(tr -d '\r' < "$repository_root/$list" | grep -E '^src/')"
missing="$(while IFS= read -r file; do [[ -f "$repository_root/$file" ]] || echo "$file"; done <<<"$real_list")"
assert_eq "" "$missing" "every file in DatabaseMigrator.paths.txt exists"
assert_contains "$real_list" "$persistence/DatabaseMigrator.cs" "the migrator itself is in the list"

finish "migration rehearsal choice"
