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
printf '#!/usr/bin/env bash\necho "REHEARSED $*"\nexit "${FAKE_REHEARSAL:-0}"\n' > "$work/bin/timeout"
chmod +x "$work"/bin/*
cat > "$work/case.sh" <<'CASE'
set -Eeuo pipefail
read_env_or() { printf '%s\n' "$2"; }
# shellcheck disable=SC2034 # read by the block
sudo_cmd=(sudo) app_image=image verified_backup_set=set repository_root=/x
source "$BLOCK"
echo "PRODUCTION MIGRATES"
CASE

# decide <mode> <disk percent or ""> <running revision or ""> <new revision> [web_only]: "<exit code> <what happened>", the output in $out.
decide() {
  local code=0 did=""
  out="$(cd "$repo" && PATH="$work/bin:$PATH" BLOCK="$work/block.sh" FAKE_DISK="$2" RAVENCIA_MIGRATION_REHEARSAL="$1" web_only="${5:-false}" \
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

# The real list: every file it names exists, so git diff looks at real paths (that it is complete is DeployDataPathsArchitectureTests' check).
real_list="$(tr -d '\r' < "$repository_root/$list" | grep -E '^src/')"
missing="$(while IFS= read -r file; do [[ -f "$repository_root/$file" ]] || echo "$file"; done <<<"$real_list")"
assert_eq "" "$missing" "every file in DatabaseMigrator.paths.txt exists"
assert_contains "$real_list" "$persistence/DatabaseMigrator.cs" "the migrator itself is in the list"

finish "migration rehearsal choice"
